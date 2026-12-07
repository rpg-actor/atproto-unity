using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AtProtoUnity
{
    // Connection to the local atmosphere launcher, which holds the account session.
    // Desktop talks over a named pipe, WebGL over a WebSocket.
    public sealed class AtProtoLauncher : IDisposable
    {
        public const string WebSocketUrl = "ws://127.0.0.1:47823";
        const string PipePrefix = @"\\.\pipe\";
        const int MaxFrameBytes = 16 * 1024 * 1024;

        public static string LaunchToken { get; private set; }
        public static string LaunchGameUri { get; private set; }
        public static string LaunchJoin { get; private set; }
        public static bool WasLaunched => LaunchToken != null;

        public string Did { get; private set; }
        public string Handle { get; private set; }
        public string GameUri { get; private set; }
        public int SessionVersion { get; private set; }
        // The game's private space; pass it as the space param of com.atproto.space.* calls.
        public string Space { get; private set; }
        // The latest Join the player clicked on a friend in the launcher.
        public AtProtoLauncherJoin Join { get; private set; }

        readonly Dictionary<int, JObject> responses = new();
        int nextId;
#if UNITY_WEBGL && !UNITY_EDITOR
        public bool IsConnected => AtProtoLauncher_State() == 1;
#else
        readonly ConcurrentQueue<string> incoming = new();
        NamedPipeClientStream pipe;
        volatile bool closed;

        public bool IsConnected => pipe != null && !closed && pipe.IsConnected;

        public static string PipeName
        {
            get
            {
                var name = Environment.GetEnvironmentVariable("ATMOSPHERE_PIPE");
                if (string.IsNullOrEmpty(name))
                    name = "atmosphere-" + Environment.UserName;
                return name.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase)
                    ? name.Substring(PipePrefix.Length)
                    : name;
            }
        }
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ReadLaunchParameters()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            LaunchToken = null;
            LaunchGameUri = null;
            LaunchJoin = null;
            var fragment = AtProtoLauncher_TakeLaunchFragment();
            foreach (var pair in (fragment ?? string.Empty).Split('&'))
            {
                var split = pair.IndexOf('=');
                if (split < 0)
                    continue;
                var value = Uri.UnescapeDataString(pair.Substring(split + 1));
                switch (pair.Substring(0, split))
                {
                    case "atmosphereLaunchToken": LaunchToken = value; break;
                    case "atmosphereGame": LaunchGameUri = value; break;
                    case "atmosphereJoin": LaunchJoin = value; break;
                }
            }
#else
            LaunchToken = Environment.GetEnvironmentVariable("ATMOSPHERE_LAUNCH_TOKEN");
            LaunchGameUri = Environment.GetEnvironmentVariable("ATMOSPHERE_GAME");
            LaunchJoin = Environment.GetEnvironmentVariable("ATMOSPHERE_JOIN");
#endif
            if (string.IsNullOrEmpty(LaunchToken))
                LaunchToken = null;
            if (string.IsNullOrEmpty(LaunchGameUri))
                LaunchGameUri = null;
            if (string.IsNullOrEmpty(LaunchJoin))
                LaunchJoin = null;
        }

        // Uses the launch token when the launcher started this process, otherwise devGameUri (launcher dev mode).
        public static async Awaitable<AtProtoResult<AtProtoLauncher>> ConnectAsync(
            string devGameUri,
            CancellationToken cancellationToken = default)
        {
            if (!WasLaunched && string.IsNullOrWhiteSpace(devGameUri))
                return AtProtoResult<AtProtoLauncher>.Failure(new AtProtoRequestError(
                    "The game was not started by the launcher and no dev game URI is set."));

            var launcher = new AtProtoLauncher();
            try
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                AtProtoLauncher_Open(WebSocketUrl);
                while (AtProtoLauncher_State() == 0)
                    await Awaitable.NextFrameAsync(cancellationToken);
                if (!launcher.IsConnected)
                    throw new IOException("Nothing is listening at " + WebSocketUrl + ".");
#else
                launcher.pipe = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await Task.Run(() => launcher.pipe.Connect(1000), cancellationToken);
                new Thread(launcher.ReadFrames) { IsBackground = true, Name = "AtProtoLauncher" }.Start();
#endif
                var hello = await launcher.RequestAsync(
                    "hello",
                    WasLaunched
                        ? new JObject { ["launchToken"] = LaunchToken }
                        : new JObject { ["devGameUri"] = devGameUri.Trim() },
                    cancellationToken);
                if (!hello.Succeeded)
                {
                    launcher.Dispose();
                    return AtProtoResult<AtProtoLauncher>.Failure(hello.Error);
                }

                launcher.Did = (string)hello.Value?["did"];
                launcher.Handle = (string)hello.Value?["handle"];
                launcher.GameUri = (string)hello.Value?["gameUri"];
                launcher.Space = (string)hello.Value?["space"];
                return AtProtoResult<AtProtoLauncher>.Success(launcher);
            }
            catch (OperationCanceledException)
            {
                launcher.Dispose();
                throw;
            }
            catch (Exception exception)
            {
                launcher.Dispose();
                return AtProtoResult<AtProtoLauncher>.Failure(
                    new AtProtoRequestError("Could not connect to the launcher.", exception));
            }
        }

        public async Awaitable<AtProtoResult<JToken>> RequestAsync(
            string type,
            JObject payload,
            CancellationToken cancellationToken = default)
        {
            var id = ++nextId;
            var message = new JObject { ["id"] = id, ["type"] = type };
            if (payload != null)
                message.Merge(payload);
            if (!IsConnected)
                return AtProtoResult<JToken>.Failure(new AtProtoRequestError("The launcher is not connected."));
            Send(message.ToString(Formatting.None));

            while (true)
            {
                Update();
                if (responses.Remove(id, out var response))
                {
                    if (response.Value<bool?>("ok") == true)
                        return AtProtoResult<JToken>.Success(response["result"]);
                    var error = response["error"];
                    return AtProtoResult<JToken>.Failure(new AtProtoRequestError(
                        "The launcher refused " + type + ": "
                        + (error?.Type == JTokenType.String ? (string)error : error?.ToString(Formatting.None))));
                }
                if (!IsConnected)
                    return AtProtoResult<JToken>.Failure(
                        new AtProtoRequestError("The launcher connection closed."));
                await Awaitable.NextFrameAsync(cancellationToken);
            }
        }

        // Sends an XRPC call through the launcher's session; url is the PDS URL the SDK would have called.
        public async Awaitable<AtProtoResult<AtProtoHttpResponse>> XrpcAsync(
            string method,
            string url,
            byte[] body,
            string contentType,
            CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !uri.AbsolutePath.StartsWith("/xrpc/", StringComparison.Ordinal))
                return AtProtoResult<AtProtoHttpResponse>.Failure(
                    new AtProtoRequestError("Launcher requests must target an XRPC endpoint."));

            var request = new JObject
            {
                ["method"] = method.Trim().ToUpperInvariant(),
                ["nsid"] = uri.AbsolutePath.Substring("/xrpc/".Length)
            };
            var parameters = new JObject();
            foreach (var pair in uri.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var split = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(split < 0 ? pair : pair.Substring(0, split));
                var value = split < 0 ? string.Empty : Uri.UnescapeDataString(pair.Substring(split + 1));
                switch (parameters[key])
                {
                    case null: parameters[key] = value; break;
                    case JArray values: values.Add(value); break;
                    default: parameters[key] = new JArray(parameters[key], value); break;
                }
            }
            if (parameters.Count > 0)
                request["params"] = parameters;
            if (body != null)
            {
                if (!string.IsNullOrEmpty(contentType))
                    request["contentType"] = contentType;
                if (contentType != null && contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                    request["body"] = JToken.Parse(Encoding.UTF8.GetString(body));
                else
                    request["bodyBase64"] = Convert.ToBase64String(body);
            }

            var result = await RequestAsync("xrpc", request, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<AtProtoHttpResponse>.Failure(result.Error);

            var status = result.Value.Value<long?>("status") ?? 0;
            var responseType = (string)result.Value["contentType"];
            var bodyBase64 = (string)result.Value["bodyBase64"];
            var bytes = bodyBase64 != null
                ? Convert.FromBase64String(bodyBase64)
                : Encoding.UTF8.GetBytes(result.Value["body"]?.ToString(Formatting.None) ?? string.Empty);
            var text = Encoding.UTF8.GetString(bytes);
            var headers = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(responseType))
                headers["Content-Type"] = responseType;

            if (status < 200 || status >= 300)
                return AtProtoResult<AtProtoHttpResponse>.Failure(new AtProtoRequestError(
                    "The launcher XRPC call to " + request["nsid"] + " failed with HTTP " + status + ".",
                    status,
                    text,
                    headers));
            return AtProtoResult<AtProtoHttpResponse>.Success(
                new AtProtoHttpResponse(status, text, bytes, headers));
        }

        // A service auth token for aud, signed by the player's account. Steam's auth ticket equivalent.
        public async Awaitable<AtProtoResult<string>> ServiceAuthAsync(
            string aud,
            string lxm = null,
            long? exp = null,
            CancellationToken cancellationToken = default)
        {
            var request = new JObject { ["aud"] = aud };
            if (!string.IsNullOrEmpty(lxm))
                request["lxm"] = lxm;
            if (exp.HasValue)
                request["exp"] = exp.Value;
            var result = await RequestAsync("serviceAuth", request, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<string>.Failure(result.Error);
            var token = (string)result.Value?["token"];
            return string.IsNullOrEmpty(token)
                ? AtProtoResult<string>.Failure(new AtProtoRequestError("The launcher returned no service auth token."))
                : AtProtoResult<string>.Success(token);
        }

        // Drains incoming messages. Called by waiting requests and by AtProtoLogin every frame.
        public void Update()
        {
            string json;
            while ((json = Take()) != null)
            {
                JObject message;
                try
                {
                    message = JObject.Parse(json);
                }
                catch (JsonException)
                {
                    continue;
                }

                if ((string)message["type"] == "event")
                {
                    var data = message["data"] as JObject;
                    switch ((string)message["name"])
                    {
                        case "sessionChanged":
                            Did = (string)data?["did"];
                            Handle = (string)data?["handle"];
                            SessionVersion++;
                            break;
                        case "join":
                            Join = new AtProtoLauncherJoin
                            {
                                Did = (string)data?["did"],
                                Handle = (string)data?["handle"],
                                Join = (string)data?["join"]
                            };
                            break;
                    }
                    continue;
                }

                if (message["id"]?.Type == JTokenType.Integer)
                    responses[(int)message["id"]] = message;
            }
        }

        public void Dispose()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            AtProtoLauncher_Close();
#else
            closed = true;
            pipe?.Dispose();
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        static void Send(string json) => AtProtoLauncher_Send(json);
        static string Take() => AtProtoLauncher_Take();

        [DllImport("__Internal")] static extern string AtProtoLauncher_TakeLaunchFragment();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Open(string url);
        [DllImport("__Internal")] static extern int AtProtoLauncher_State();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Send(string json);
        [DllImport("__Internal")] static extern string AtProtoLauncher_Take();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Close();
#else
        void Send(string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var frame = new byte[4 + body.Length];
            frame[0] = (byte)body.Length;
            frame[1] = (byte)(body.Length >> 8);
            frame[2] = (byte)(body.Length >> 16);
            frame[3] = (byte)(body.Length >> 24);
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            try
            {
                pipe.Write(frame, 0, frame.Length);
                pipe.Flush();
            }
            catch (IOException)
            {
                closed = true;
            }
        }

        string Take() => incoming.TryDequeue(out var json) ? json : null;

        void ReadFrames()
        {
            try
            {
                var header = new byte[4];
                while (ReadExactly(header))
                {
                    var length = header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24;
                    if (length < 0 || length > MaxFrameBytes)
                        break;
                    var body = new byte[length];
                    if (!ReadExactly(body))
                        break;
                    incoming.Enqueue(Encoding.UTF8.GetString(body));
                }
            }
            catch (Exception)
            {
            }
            closed = true;
        }

        bool ReadExactly(byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = pipe.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                    return false;
                offset += read;
            }
            return true;
        }
#endif
    }

    public sealed class AtProtoLauncherJoin
    {
        public string Did;
        public string Handle;
        public string Join;
    }
}
