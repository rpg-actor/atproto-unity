using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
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
    // Desktop talks over a named pipe on Windows or a Unix domain socket elsewhere, WebGL over a WebSocket.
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
        // The latest Join the player clicked on a friend or lobby in the launcher.
        public AtProtoLauncherJoin Join { get; private set; }
        // The lobby this game hosts, joined or is waiting for; null when it is in none.
        public AtProtoLobby CurrentLobby { get; private set; }
        // Goes up whenever CurrentLobby changes.
        public int LobbyVersion { get; private set; }
        // Lobby events as they arrive; the oldest are dropped past MaxLobbyEvents.
        public readonly Queue<AtProtoLobbyEvent> LobbyEvents = new();
        public const int MaxLobbyEvents = 64;

        // Realtime datagrams through the launcher, which hole-punches to the other players in a lobby.
        // Unreliable and unordered; players in the lobby can see each other's IP addresses.
        public const int MaxDatagram = 1200;
        // The lobby the net is open in, or null.
        public string NetLobby { get; private set; }
        // By peer id; peers that left are removed.
        public readonly Dictionary<ushort, AtProtoNetPeer> NetPeers = new();
        // Goes up whenever NetPeers or NetLobby changes.
        public int NetVersion { get; private set; }
        // Datagrams as they arrive; the oldest are dropped past MaxDatagrams.
        public readonly Queue<AtProtoDatagram> Datagrams = new();
        public const int MaxDatagrams = 4096;

        // The overlay the game draws itself, as the launcher last told it (see AtProtoLauncherOverlay).
        public bool OverlayOpen { get; private set; }
        // Where the launcher writes its frames: a mapping name on Windows, a file path elsewhere.
        public string OverlayMap { get; private set; }
        // The overlay page's size, which input coordinates are in.
        public int OverlayWidth { get; private set; }
        public int OverlayHeight { get; private set; }
        public int OverlayVersion { get; private set; }
        // Set while an AtProtoLauncherOverlay is enabled, which draws the overlay in exclusive fullscreen.
        public static bool OverlayInGame;
        readonly byte[] sendFrame = new byte[7 + MaxDatagram];

        readonly Dictionary<int, JObject> responses = new();
        int nextId;
#if UNITY_WEBGL && !UNITY_EDITOR
        public bool IsConnected => AtProtoLauncher_State() == 1;
#else
        readonly ConcurrentQueue<string> incoming = new();
        readonly ConcurrentQueue<byte[]> incomingBinary = new();
        Stream pipe;
        volatile bool closed;

        public bool IsConnected => pipe != null && !closed;

        static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        // A pipe name on Windows, a socket path elsewhere.
        public static string PipeName
        {
            get
            {
                var name = Environment.GetEnvironmentVariable("ATMOSPHERE_PIPE");
                if (!IsWindows)
                    return string.IsNullOrEmpty(name)
                        ? Path.Combine(Path.GetTempPath(), "atmosphere-" + Environment.UserName + ".sock")
                        : name;
                if (string.IsNullOrEmpty(name))
                    name = "atmosphere-" + Environment.UserName;
                return name.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase)
                    ? name.Substring(PipePrefix.Length)
                    : name;
            }
        }

        static Stream OpenPipe()
        {
            if (IsWindows)
            {
                var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(1000);
                return pipe;
            }
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(PipeName));
                return new NetworkStream(socket, true);
            }
            catch
            {
                socket.Dispose();
                throw;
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
                launcher.pipe = await Task.Run(OpenPipe, cancellationToken);
                new Thread(launcher.ReadFrames) { IsBackground = true, Name = "AtProtoLauncher" }.Start();
#endif
                var payload = WasLaunched
                    ? new JObject { ["launchToken"] = LaunchToken }
                    : new JObject { ["devGameUri"] = devGameUri.Trim(), ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id };
                // So no overlay window shows over the game before AtProtoLauncherOverlay says which it draws.
                payload["overlay"] = OverlayInGame && Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen ? "engine" : "desktop";
                var hello = await launcher.RequestAsync("hello", payload, cancellationToken);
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
                    var text = error?.Type == JTokenType.String ? (string)error : error?.ToString(Formatting.None);
                    var code = (string)response["code"];
                    return AtProtoResult<JToken>.Failure(new AtProtoRequestError(
                        "The launcher refused " + type + ": " + text,
                        0,
                        code == null ? null : new JObject { ["error"] = code, ["message"] = text }.ToString(Formatting.None)));
                }
                if (!IsConnected)
                    return AtProtoResult<JToken>.Failure(
                        new AtProtoRequestError("The launcher connection closed."));
                await Awaitable.NextFrameAsync(cancellationToken);
            }
        }

        // Sends a message that gets no answer.
        public void Notify(string type, JObject payload)
        {
            if (!IsConnected)
                return;
            var message = new JObject { ["type"] = type };
            if (payload != null)
                message.Merge(payload);
            Send(message.ToString(Formatting.None));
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

        public async Awaitable<AtProtoResult<AtProtoLobby>> CreateLobbyAsync(
            AtProtoLobbyOptions options,
            CancellationToken cancellationToken = default)
        {
            var crossplay = new JObject
            {
                ["protocol"] = options.Protocol,
                ["transport"] = string.IsNullOrEmpty(options.Transport) ? "atproto" : options.Transport
            };
            if (!string.IsNullOrEmpty(options.Relay))
                crossplay["relay"] = options.Relay;
            if (options.Connection != null)
                crossplay["connection"] = JObject.FromObject(options.Connection);
            var request = new JObject
            {
                ["access"] = options.Access.ToString().ToLowerInvariant(),
                ["crossplay"] = crossplay,
                ["joinable"] = options.Joinable
            };
            if (!string.IsNullOrEmpty(options.Name))
                request["name"] = options.Name;
            if (!string.IsNullOrEmpty(options.Game))
                request["game"] = options.Game;
            if (options.Games != null && options.Games.Length > 0)
                request["games"] = new JArray(options.Games);
            if (options.MaxPlayers > 0)
                request["maxPlayers"] = options.MaxPlayers;
            return await LobbyRequestAsync("lobbyCreate", request, true, cancellationToken);
        }

        // Lobbies the player may see, optionally only those for a game or cross-play protocol.
        public async Awaitable<AtProtoResult<List<AtProtoLobby>>> ListLobbiesAsync(
            string game = null,
            string protocol = null,
            CancellationToken cancellationToken = default)
        {
            var request = new JObject();
            if (!string.IsNullOrEmpty(game))
                request["game"] = game;
            if (!string.IsNullOrEmpty(protocol))
                request["protocol"] = protocol;
            var result = await RequestAsync("lobbyList", request, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<List<AtProtoLobby>>.Failure(result.Error);
            var lobbies = new List<AtProtoLobby>();
            foreach (var lobby in result.Value?["lobbies"] as JArray ?? new JArray())
                lobbies.Add(AtProtoLobby.Parse(lobby));
            return AtProtoResult<List<AtProtoLobby>>.Success(lobbies);
        }

        public Awaitable<AtProtoResult<AtProtoLobby>> GetLobbyAsync(
            string lobby,
            CancellationToken cancellationToken = default)
            => LobbyRequestAsync("lobbyGet", new JObject { ["lobby"] = lobby }, false, cancellationToken);

        // The lobby's You is Waiting when the join has to wait for the match to end.
        public Awaitable<AtProtoResult<AtProtoLobby>> JoinLobbyAsync(
            string lobby,
            CancellationToken cancellationToken = default)
            => LobbyRequestAsync("lobbyJoin", new JObject { ["lobby"] = lobby }, true, cancellationToken);

        // Leaving a lobby the player hosts closes it.
        public async Awaitable<AtProtoResult<bool>> LeaveLobbyAsync(
            string lobby,
            CancellationToken cancellationToken = default)
        {
            var result = await RequestAsync("lobbyLeave", new JObject { ["lobby"] = lobby }, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<bool>.Failure(result.Error);
            if (CurrentLobby?.Uri == lobby)
                SetCurrentLobby(null);
            return AtProtoResult<bool>.Success(true);
        }

        // Host only. Null leaves a value as it is; connection replaces the whole connection map.
        public Awaitable<AtProtoResult<AtProtoLobby>> UpdateLobbyAsync(
            string lobby,
            bool? joinable = null,
            string name = null,
            Dictionary<string, string> connection = null,
            CancellationToken cancellationToken = default)
        {
            var request = new JObject { ["lobby"] = lobby };
            if (joinable.HasValue)
                request["joinable"] = joinable.Value;
            if (name != null)
                request["name"] = name;
            if (connection != null)
                request["connection"] = JObject.FromObject(connection);
            return LobbyRequestAsync("lobbyUpdate", request, false, cancellationToken);
        }

        public Awaitable<AtProtoResult<AtProtoLobby>> KickFromLobbyAsync(
            string lobby,
            string did,
            CancellationToken cancellationToken = default)
            => LobbyRequestAsync("lobbyKick", new JObject { ["lobby"] = lobby, ["did"] = did }, false, cancellationToken);

        public async Awaitable<AtProtoResult<bool>> InviteToLobbyAsync(
            string lobby,
            string did,
            CancellationToken cancellationToken = default)
        {
            var result = await RequestAsync("lobbyInvite", new JObject { ["lobby"] = lobby, ["did"] = did }, cancellationToken);
            return result.Succeeded
                ? AtProtoResult<bool>.Success(true)
                : AtProtoResult<bool>.Failure(result.Error);
        }

        async Awaitable<AtProtoResult<AtProtoLobby>> LobbyRequestAsync(
            string type,
            JObject request,
            bool makeCurrent,
            CancellationToken cancellationToken)
        {
            var result = await RequestAsync(type, request, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<AtProtoLobby>.Failure(result.Error);
            var lobby = AtProtoLobby.Parse(type == "lobbyJoin" ? result.Value?["lobby"] : result.Value);
            var inside = lobby.You is AtProtoLobbyRole.Host or AtProtoLobbyRole.Member or AtProtoLobbyRole.Waiting;
            if (inside && (makeCurrent || CurrentLobby == null || CurrentLobby.Uri == lobby.Uri))
                SetCurrentLobby(lobby);
            else if (!inside && CurrentLobby?.Uri == lobby.Uri)
                SetCurrentLobby(null);
            return AtProtoResult<AtProtoLobby>.Success(lobby);
        }

        void SetCurrentLobby(AtProtoLobby lobby)
        {
            CurrentLobby = lobby;
            LobbyVersion++;
        }

        void OnLobbyEvent(AtProtoLobbyEventType type, JObject data)
        {
            var view = type == AtProtoLobbyEventType.Updated ? AtProtoLobby.Parse(data?["lobby"]) : null;
            var lobbyEvent = new AtProtoLobbyEvent
            {
                Type = type,
                Lobby = view?.Uri ?? (string)data?["lobby"],
                Did = (string)data?["did"],
                Kicked = data?.Value<bool?>("kicked") ?? false,
                Joinable = data?.Value<bool?>("joinable") ?? false,
                View = view
            };
            LobbyEvents.Enqueue(lobbyEvent);
            while (LobbyEvents.Count > MaxLobbyEvents)
                LobbyEvents.Dequeue();

            var current = CurrentLobby;
            if (current == null || current.Uri != lobbyEvent.Lobby)
                return;
            switch (type)
            {
                case AtProtoLobbyEventType.Updated:
                    SetCurrentLobby(view);
                    break;
                case AtProtoLobbyEventType.MemberJoined:
                    if (current.Members.Exists(member => member.Did == lobbyEvent.Did))
                        break;
                    current.Members.Add(new AtProtoLobbyMember { Did = lobbyEvent.Did });
                    current.MemberCount = current.Members.Count;
                    LobbyVersion++;
                    break;
                case AtProtoLobbyEventType.MemberLeft:
                    current.Members.RemoveAll(member => member.Did == lobbyEvent.Did);
                    current.MemberCount = current.Members.Count;
                    LobbyVersion++;
                    if (lobbyEvent.Did == Did)
                        SetCurrentLobby(null);
                    break;
                case AtProtoLobbyEventType.Joinable:
                    current.Joinable = lobbyEvent.Joinable;
                    LobbyVersion++;
                    break;
                case AtProtoLobbyEventType.Kicked:
                case AtProtoLobbyEventType.Closed:
                    SetCurrentLobby(null);
                    break;
            }
        }

        // Records in a space: the game's own Space or a lobby's (its Uri). Other players' records can be read in
        // lobbies the player is in; writes go to the player's own repo and need consent for the collection in a lobby.
        public async Awaitable<AtProtoResult<AtProtoSpaceRecord>> GetSpaceRecordAsync(
            string space,
            string repo,
            string collection,
            string rkey,
            CancellationToken cancellationToken = default)
        {
            var result = await SpaceAsync("GET", "getRecord", new JObject
            {
                ["space"] = space,
                ["repo"] = repo ?? Did,
                ["collection"] = collection,
                ["rkey"] = rkey
            }, cancellationToken);
            return result.Succeeded
                ? AtProtoResult<AtProtoSpaceRecord>.Success(
                    AtProtoSpaceRecord.Parse(result.Value, repo ?? Did, collection, rkey))
                : AtProtoResult<AtProtoSpaceRecord>.Failure(result.Error);
        }

        // Every record repo wrote to collection in the space, all pages.
        public async Awaitable<AtProtoResult<List<AtProtoSpaceRecord>>> ListSpaceRecordsAsync(
            string space,
            string repo,
            string collection,
            CancellationToken cancellationToken = default)
        {
            var records = new List<AtProtoSpaceRecord>();
            string cursor = null;
            do
            {
                var request = new JObject
                {
                    ["space"] = space,
                    ["repo"] = repo ?? Did,
                    ["collection"] = collection,
                    ["limit"] = "100"
                };
                if (cursor != null)
                    request["cursor"] = cursor;
                var result = await SpaceAsync("GET", "listRecords", request, cancellationToken);
                if (!result.Succeeded)
                    return AtProtoResult<List<AtProtoSpaceRecord>>.Failure(result.Error);
                foreach (var record in result.Value["records"] as JArray ?? new JArray())
                    records.Add(AtProtoSpaceRecord.Parse(record, repo ?? Did, collection, null));
                cursor = (string)result.Value["cursor"];
            } while (!string.IsNullOrEmpty(cursor));
            return AtProtoResult<List<AtProtoSpaceRecord>>.Success(records);
        }

        public Awaitable<AtProtoResult<AtProtoSpaceRecord>> PutSpaceRecordAsync(
            string space,
            string collection,
            string rkey,
            object record,
            CancellationToken cancellationToken = default)
            => WriteSpaceRecordAsync("putRecord", space, collection, rkey, record, cancellationToken);

        public Awaitable<AtProtoResult<AtProtoSpaceRecord>> CreateSpaceRecordAsync(
            string space,
            string collection,
            object record,
            CancellationToken cancellationToken = default)
            => WriteSpaceRecordAsync("createRecord", space, collection, null, record, cancellationToken);

        public async Awaitable<AtProtoResult<bool>> DeleteSpaceRecordAsync(
            string space,
            string collection,
            string rkey,
            CancellationToken cancellationToken = default)
        {
            var result = await SpaceAsync("POST", "deleteRecord", new JObject
            {
                ["space"] = space,
                ["repo"] = Did,
                ["collection"] = collection,
                ["rkey"] = rkey
            }, cancellationToken);
            return result.Succeeded
                ? AtProtoResult<bool>.Success(true)
                : AtProtoResult<bool>.Failure(result.Error);
        }

        async Awaitable<AtProtoResult<AtProtoSpaceRecord>> WriteSpaceRecordAsync(
            string nsid,
            string space,
            string collection,
            string rkey,
            object record,
            CancellationToken cancellationToken)
        {
            var value = record is JObject json ? (JObject)json.DeepClone() : JObject.FromObject(record);
            if (value["$type"] == null)
                value.AddFirst(new JProperty("$type", collection));
            var request = new JObject
            {
                ["space"] = space,
                ["repo"] = Did,
                ["collection"] = collection,
                ["record"] = value
            };
            if (rkey != null)
                request["rkey"] = rkey;
            var result = await SpaceAsync("POST", nsid, request, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<AtProtoSpaceRecord>.Failure(result.Error);
            var written = AtProtoSpaceRecord.Parse(result.Value, Did, collection, rkey);
            written.Value = value;
            return AtProtoResult<AtProtoSpaceRecord>.Success(written);
        }

        async Awaitable<AtProtoResult<JToken>> SpaceAsync(
            string method,
            string nsid,
            JObject data,
            CancellationToken cancellationToken)
        {
            nsid = "com.atproto.space." + nsid;
            var result = await RequestAsync("xrpc", new JObject
            {
                ["method"] = method,
                ["nsid"] = nsid,
                [method == "GET" ? "params" : "body"] = data
            }, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<JToken>.Failure(result.Error);
            var status = result.Value?.Value<long?>("status") ?? 0;
            var body = result.Value?["body"];
            if (status < 200 || status >= 300)
                return AtProtoResult<JToken>.Failure(new AtProtoRequestError(
                    "The launcher XRPC call to " + nsid + " failed with HTTP " + status + ".",
                    status,
                    body?.ToString(Formatting.None)));
            return AtProtoResult<JToken>.Success(body ?? new JObject());
        }

        // Opens the net in a lobby the player is in; peers then appear in NetPeers as the launcher reaches them.
        public async Awaitable<AtProtoResult<bool>> NetOpenAsync(
            string lobby,
            CancellationToken cancellationToken = default)
        {
            var result = await RequestAsync("netOpen", new JObject { ["lobby"] = lobby }, cancellationToken);
            if (!result.Succeeded)
                return AtProtoResult<bool>.Failure(result.Error);
            NetLobby = lobby;
            NetPeers.Clear();
            foreach (var peer in result.Value?["peers"] as JArray ?? new JArray())
                SetNetPeer(peer as JObject);
            NetVersion++;
            return AtProtoResult<bool>.Success(true);
        }

        public async Awaitable<AtProtoResult<bool>> NetCloseAsync(CancellationToken cancellationToken = default)
        {
            var result = await RequestAsync("netClose", new JObject(), cancellationToken);
            ClearNet();
            return result.Succeeded ? AtProtoResult<bool>.Success(true) : AtProtoResult<bool>.Failure(result.Error);
        }

        // Sends to one peer, or to every connected peer when peer is 0. False if it can't be sent.
        public bool NetSend(ushort peer, byte[] data, int offset, int count)
        {
            if (NetLobby == null || count > MaxDatagram || !IsConnected)
                return false;
#if UNITY_WEBGL && !UNITY_EDITOR
            const int start = 0;
#else
            const int start = 4;
            var length = 3 + count;
            sendFrame[0] = (byte)length;
            sendFrame[1] = (byte)(length >> 8);
            sendFrame[2] = (byte)(length >> 16);
            sendFrame[3] = (byte)((length >> 24) | 0x80);
#endif
            sendFrame[start] = 1;
            sendFrame[start + 1] = (byte)peer;
            sendFrame[start + 2] = (byte)(peer >> 8);
            Buffer.BlockCopy(data, offset, sendFrame, start + 3, count);
#if UNITY_WEBGL && !UNITY_EDITOR
            AtProtoLauncher_SendBinary(sendFrame, start + 3 + count);
#else
            Write(sendFrame, start + 3 + count);
#endif
            return true;
        }

        public bool NetSend(ushort peer, ArraySegment<byte> data) => NetSend(peer, data.Array, data.Offset, data.Count);

        void SetNetPeer(JObject data)
        {
            if (data == null)
                return;
            var id = data.Value<ushort>("id");
            var state = (string)data["state"] switch
            {
                "connected" => AtProtoNetPeerState.Connected,
                "lost" => AtProtoNetPeerState.Lost,
                "left" => AtProtoNetPeerState.Left,
                _ => AtProtoNetPeerState.Connecting
            };
            if (state == AtProtoNetPeerState.Left)
            {
                NetPeers.Remove(id);
                return;
            }
            NetPeers[id] = new AtProtoNetPeer
            {
                Id = id,
                Did = (string)data["did"],
                State = state,
                Path = (string)data["path"],
                Rtt = data.Value<float?>("rtt") ?? 0
            };
        }

        void ClearNet()
        {
            NetLobby = null;
            NetPeers.Clear();
            Datagrams.Clear();
            NetVersion++;
        }

        void OnDatagram(byte[] frame, int length)
        {
            if (length < 3 || frame[0] != 2 || NetLobby == null)
                return;
            var data = new byte[length - 3];
            Buffer.BlockCopy(frame, 3, data, 0, data.Length);
            Datagrams.Enqueue(new AtProtoDatagram { From = (ushort)(frame[1] | frame[2] << 8), Data = data });
            while (Datagrams.Count > MaxDatagrams)
                Datagrams.Dequeue();
        }

        // Drains incoming messages. Called by waiting requests and by AtProtoLogin every frame.
        public void Update()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            int length;
            while ((length = AtProtoLauncher_TakeBinary(receiveFrame, receiveFrame.Length)) >= 0)
                OnDatagram(receiveFrame, length);
#else
            while (incomingBinary.TryDequeue(out var frame))
                OnDatagram(frame, frame.Length);
#endif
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
                            Space = (string)data?["space"];
                            SessionVersion++;
                            LobbyEvents.Clear();
                            if (CurrentLobby != null)
                                SetCurrentLobby(null);
                            ClearNet();
                            break;
                        case "netPeer":
                            if ((string)data?["lobby"] != NetLobby)
                                break;
                            SetNetPeer(data);
                            NetVersion++;
                            break;
                        case "netClosed":
                            if ((string)data?["lobby"] == NetLobby)
                                ClearNet();
                            break;
                        case "join":
                            Join = new AtProtoLauncherJoin
                            {
                                Did = (string)data?["did"],
                                Handle = (string)data?["handle"],
                                Join = (string)data?["join"],
                                Lobby = (string)data?["lobby"]
                            };
                            break;
                        case "overlay":
                            OverlayOpen = data?.Value<bool?>("open") == true;
                            OverlayMap = (string)data?["map"];
                            OverlayWidth = data?.Value<int?>("width") ?? 0;
                            OverlayHeight = data?.Value<int?>("height") ?? 0;
                            OverlayVersion++;
                            break;
                        case "lobbyUpdated": OnLobbyEvent(AtProtoLobbyEventType.Updated, data); break;
                        case "lobbyMemberJoined": OnLobbyEvent(AtProtoLobbyEventType.MemberJoined, data); break;
                        case "lobbyMemberLeft": OnLobbyEvent(AtProtoLobbyEventType.MemberLeft, data); break;
                        case "lobbyJoinable": OnLobbyEvent(AtProtoLobbyEventType.Joinable, data); break;
                        case "lobbyKicked": OnLobbyEvent(AtProtoLobbyEventType.Kicked, data); break;
                        case "lobbyClosed": OnLobbyEvent(AtProtoLobbyEventType.Closed, data); break;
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
        readonly byte[] receiveFrame = new byte[3 + MaxDatagram];

        static void Send(string json) => AtProtoLauncher_Send(json);
        static string Take() => AtProtoLauncher_Take();

        [DllImport("__Internal")] static extern string AtProtoLauncher_TakeLaunchFragment();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Open(string url);
        [DllImport("__Internal")] static extern int AtProtoLauncher_State();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Send(string json);
        [DllImport("__Internal")] static extern string AtProtoLauncher_Take();
        [DllImport("__Internal")] static extern void AtProtoLauncher_Close();
        [DllImport("__Internal")] static extern void AtProtoLauncher_SendBinary(byte[] frame, int length);
        [DllImport("__Internal")] static extern int AtProtoLauncher_TakeBinary(byte[] frame, int capacity);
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
            Write(frame, frame.Length);
        }

        void Write(byte[] frame, int length)
        {
            try
            {
                pipe.Write(frame, 0, length);
                pipe.Flush();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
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
                    // Bit 31 marks a binary datagram frame; the rest is the length.
                    var binary = (header[3] & 0x80) != 0;
                    var length = header[0] | header[1] << 8 | header[2] << 16 | (header[3] & 0x7f) << 24;
                    if (length > MaxFrameBytes)
                        break;
                    var body = new byte[length];
                    if (!ReadExactly(body))
                        break;
                    if (binary)
                        incomingBinary.Enqueue(body);
                    else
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
        // Set when the player joined a lobby from the launcher; the player is already in it.
        public string Lobby;
    }

    public enum AtProtoLobbyAccess { Public, Friends, Invite }

    public enum AtProtoNetPeerState { Connecting, Connected, Lost, Left }

    public sealed class AtProtoNetPeer
    {
        // Small number the launcher gives each player while the net is open; NetSend takes it.
        public ushort Id;
        public string Did;
        public AtProtoNetPeerState State;
        // "lan" or "public" once connected.
        public string Path;
        // Milliseconds between the launchers.
        public float Rtt;
    }

    public sealed class AtProtoDatagram
    {
        public ushort From;
        public byte[] Data;
    }

    public enum AtProtoLobbyRole { None, Host, Member, Waiting, Kicked }

    public enum AtProtoLobbyEventType { Updated, MemberJoined, MemberLeft, Joinable, Kicked, Closed }

    [Serializable]
    public sealed class AtProtoLobbyOptions
    {
        public AtProtoLobbyAccess Access;
        // at:// URI of the cross-play protocol the players speak.
        public string Protocol;
        public string Name;
        // 0 for no limit, otherwise 2 to 64.
        public int MaxPlayers;
        public bool Joinable = true;
        public string Game;
        public string[] Games;
        // "atproto", or "udp-punch" for games that use the launcher's net.
        public string Transport = "atproto";
        public string Relay;
        // Up to 16 values players need to reach the host.
        public Dictionary<string, string> Connection;
    }

    public sealed class AtProtoLobby
    {
        // Also the lobby's space, for the space record calls.
        public string Uri;
        public string Id;
        public string Record;
        public string Host;
        public string App;
        public string Game;
        public List<string> Games = new();
        public string Name;
        public AtProtoLobbyAccess Access;
        public bool Joinable;
        public int MaxPlayers;
        public int MemberCount;
        public int WaitingCount;
        // Only filled for hosts and members.
        public List<AtProtoLobbyMember> Members = new();
        public string CrossplayUri;
        public string Transport;
        public string Protocol;
        public string ProtocolName;
        public string ProtocolVersion;
        public string Relay;
        public Dictionary<string, string> Connection = new();
        public AtProtoLobbyRole You;
        public string CreatedAt;
        public string UpdatedAt;

        public static AtProtoLobby Parse(JToken json)
        {
            var lobby = new AtProtoLobby();
            if (json is not JObject data)
                return lobby;
            lobby.Uri = (string)data["uri"];
            lobby.Id = (string)data["id"];
            lobby.Record = (string)data["record"];
            lobby.Host = (string)data["host"];
            lobby.App = (string)data["app"];
            lobby.Game = (string)data["game"];
            foreach (var game in data["games"] as JArray ?? new JArray())
                lobby.Games.Add((string)game);
            lobby.Name = (string)data["name"];
            lobby.Access = (string)data["access"] switch
            {
                "friends" => AtProtoLobbyAccess.Friends,
                "invite" => AtProtoLobbyAccess.Invite,
                _ => AtProtoLobbyAccess.Public
            };
            lobby.Joinable = data.Value<bool?>("joinable") ?? false;
            lobby.MaxPlayers = data.Value<int?>("maxPlayers") ?? 0;
            lobby.MemberCount = data.Value<int?>("memberCount") ?? 0;
            lobby.WaitingCount = data.Value<int?>("waitingCount") ?? 0;
            foreach (var member in data["members"] as JArray ?? new JArray())
                lobby.Members.Add(new AtProtoLobbyMember
                {
                    Did = (string)member["did"],
                    JoinedAt = (string)member["joinedAt"]
                });
            if (data["crossplay"] is JObject crossplay)
            {
                lobby.CrossplayUri = (string)crossplay["uri"];
                lobby.Transport = (string)crossplay["transport"];
                lobby.Protocol = (string)crossplay["protocol"]?["uri"];
                lobby.ProtocolName = (string)crossplay["protocol"]?["name"];
                lobby.ProtocolVersion = (string)crossplay["protocol"]?["version"];
                lobby.Relay = (string)crossplay["relay"];
                if (crossplay["connection"] is JObject connection)
                    foreach (var pair in connection)
                        lobby.Connection[pair.Key] = (string)pair.Value;
            }
            lobby.You = (string)data["you"] switch
            {
                "host" => AtProtoLobbyRole.Host,
                "member" => AtProtoLobbyRole.Member,
                "waiting" => AtProtoLobbyRole.Waiting,
                "kicked" => AtProtoLobbyRole.Kicked,
                _ => AtProtoLobbyRole.None
            };
            lobby.CreatedAt = (string)data["createdAt"];
            lobby.UpdatedAt = (string)data["updatedAt"];
            return lobby;
        }
    }

    public sealed class AtProtoLobbyMember
    {
        public string Did;
        public string JoinedAt;
    }

    public sealed class AtProtoLobbyEvent
    {
        public AtProtoLobbyEventType Type;
        public string Lobby;
        // MemberJoined and MemberLeft.
        public string Did;
        // MemberLeft, when the host kicked them.
        public bool Kicked;
        // Joinable.
        public bool Joinable;
        // Updated.
        public AtProtoLobby View;
    }

    public sealed class AtProtoSpaceRecord
    {
        public string Uri;
        public string Repo;
        public string Collection;
        public string Rkey;
        public string Cid;
        public JToken Value;

        public T ToObject<T>() => Value.ToObject<T>();

        public static AtProtoSpaceRecord Parse(JToken json, string repo, string collection, string rkey)
        {
            var uri = (string)json?["uri"];
            if (rkey == null)
                rkey = (string)json?["rkey"] ?? uri?.Substring(uri.LastIndexOf('/') + 1);
            return new AtProtoSpaceRecord
            {
                Uri = uri,
                Repo = repo,
                Collection = collection,
                Rkey = rkey,
                Cid = (string)json?["cid"],
                Value = json?["value"]
            };
        }
    }
}
