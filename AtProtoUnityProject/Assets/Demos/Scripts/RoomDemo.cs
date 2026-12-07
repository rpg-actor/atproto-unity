using System;
using System.Collections.Generic;
using AtProtoUnity;
using RpgActorUnity;
using UnityEngine;

// A shared room: the players in a lobby see each other's rpg.actor characters walk around, over the launcher's net.
public class RoomDemo : MonoBehaviour
{
    public AtProtoLogin Login;
    public RpgActor Player;
    public RpgActor RemotePrefab;
    public string LobbyName = "RPG room";
    public float SendRate = 30;
    public float InterpolationDelay = 0.1f;

    public string Status { get; private set; } = "Signing in...";
    public List<AtProtoLobby> Lobbies { get; private set; } = new();

    const int StateSize = 23;

    readonly Dictionary<ushort, Remote> remotes = new();
    readonly byte[] packet = new byte[StateSize];
    AtProtoLauncherJoin handledJoin;
    float nextSend;
    float retryNetAt;
    bool busy;

    AtProtoLauncher Launcher => Login.Launcher;

    class Remote
    {
        public RpgActor Actor;
        public string Did;
        public float Offset = float.MaxValue;
        public readonly List<Snapshot> Snapshots = new();
    }

    struct Snapshot
    {
        public float Time;
        public Vector3 Position;
        public RpgActorDirection Direction;
        public bool Walking;
        public float FrameDuration;
    }

    async Awaitable Start()
    {
        while (Login.State != AtProtoLoginState.Authenticated)
            await Awaitable.NextFrameAsync(destroyCancellationToken);
        Player.Handle = Login.Session.Handle;
        // -wander walks the player around by itself, for machines nobody is sitting at.
        if (HasArgument("-wander"))
        {
            Player.GetComponent<PlayerInput25D>().enabled = false;
            var wander = Player.gameObject.AddComponent<Wander25D>();
            wander.Walker = Player.GetComponent<Walker25D>();
            wander.Pace = 0.8f;
        }
        Status = "Signed in as @" + Login.Session.Handle;
        await RefreshAsync();

        // -host and -join start or find a room without clicks.
        if (HasArgument("-host"))
            await HostAsync();
        while (HasArgument("-join") && Launcher.CurrentLobby == null)
        {
            var room = Lobbies.Find(lobby => lobby.Name == LobbyName && lobby.Joinable);
            if (room != null)
                await JoinAsync(room.Uri);
            else
                await Awaitable.WaitForSecondsAsync(3, destroyCancellationToken);
            await RefreshAsync();
        }
    }

    static bool HasArgument(string name) => Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;

    void Update()
    {
        if (Launcher == null)
            return;
        Launcher.Update();

        var join = Launcher.Join;
        if (join != handledJoin && join?.Lobby != null)
        {
            handledJoin = join;
            Run(GetLobbyAsync(join.Lobby));
        }

        var lobby = Launcher.CurrentLobby;
        var inside = lobby != null && lobby.You is AtProtoLobbyRole.Host or AtProtoLobbyRole.Member;
        if (inside && Launcher.NetLobby != lobby.Uri && !busy && Time.time > retryNetAt)
            Run(OpenNetAsync(lobby.Uri));

        Receive();
        SyncRemotes();
        FallBack(Player);
        foreach (var remote in remotes.Values)
            FallBack(remote.Actor);
        if (Launcher.NetLobby != null && Time.time >= nextSend && Player.Status == RpgActorStatus.Ready)
        {
            nextSend = Time.time + 1 / SendRate;
            Send();
        }
        foreach (var remote in remotes.Values)
            Interpolate(remote);
    }

    void Send()
    {
        var position = Player.transform.position;
        BitConverter.TryWriteBytes(packet.AsSpan(1), Time.time);
        BitConverter.TryWriteBytes(packet.AsSpan(5), position.x);
        BitConverter.TryWriteBytes(packet.AsSpan(9), position.y);
        BitConverter.TryWriteBytes(packet.AsSpan(13), position.z);
        packet[17] = (byte)Player.Direction;
        packet[18] = (byte)(Player.IsWalking ? 1 : 0);
        BitConverter.TryWriteBytes(packet.AsSpan(19), Player.FrameDuration);
        Launcher.NetSend(0, packet, 0, packet.Length);
    }

    void Receive()
    {
        while (Launcher.Datagrams.Count > 0)
        {
            var datagram = Launcher.Datagrams.Dequeue();
            var data = datagram.Data;
            if (data.Length != StateSize || data[0] != 0 || !remotes.TryGetValue(datagram.From, out var remote))
                continue;
            var snapshot = new Snapshot
            {
                Time = BitConverter.ToSingle(data, 1),
                Position = new Vector3(BitConverter.ToSingle(data, 5), BitConverter.ToSingle(data, 9), BitConverter.ToSingle(data, 13)),
                Direction = (RpgActorDirection)Mathf.Min(data[17], 3),
                Walking = data[18] != 0,
                FrameDuration = BitConverter.ToSingle(data, 19)
            };
            // The fastest arrival anchors the sender's clock to ours; slower ones wait in the buffer.
            remote.Offset = Mathf.Min(remote.Offset, Time.time - snapshot.Time);
            var snapshots = remote.Snapshots;
            if (snapshots.Count > 0 && snapshot.Time <= snapshots[^1].Time)
                continue;
            snapshots.Add(snapshot);
            if (snapshots.Count > 64)
                snapshots.RemoveAt(0);
            if (snapshots.Count == 1)
                remote.Actor.transform.position = snapshot.Position;
        }
    }

    void Interpolate(Remote remote)
    {
        var snapshots = remote.Snapshots;
        if (snapshots.Count == 0)
            return;
        var time = Time.time - remote.Offset - InterpolationDelay;
        while (snapshots.Count > 2 && snapshots[1].Time <= time)
            snapshots.RemoveAt(0);
        var from = snapshots[0];
        var to = snapshots.Count > 1 ? snapshots[1] : from;
        var t = to.Time > from.Time ? Mathf.Clamp01((time - from.Time) / (to.Time - from.Time)) : 1;
        var current = t < 1 ? from : to;
        remote.Actor.transform.position = Vector3.Lerp(from.Position, to.Position, t);
        remote.Actor.Direction = current.Direction;
        remote.Actor.IsWalking = current.Walking;
        remote.Actor.FrameDuration = current.FrameDuration;
    }

    void SyncRemotes()
    {
        foreach (var peer in Launcher.NetPeers.Values)
        {
            if (remotes.ContainsKey(peer.Id))
                continue;
            var actor = Instantiate(RemotePrefab, Player.transform.position, Quaternion.identity);
            actor.name = "Remote " + peer.Did;
            remotes[peer.Id] = new Remote { Actor = actor, Did = peer.Did };
            Run(LoadActorAsync(actor, peer.Did));
        }
        List<ushort> gone = null;
        foreach (var (id, remote) in remotes)
            if (!Launcher.NetPeers.TryGetValue(id, out var peer) || peer.Did != remote.Did)
                (gone ??= new List<ushort>()).Add(id);
        if (gone == null)
            return;
        foreach (var id in gone)
        {
            Destroy(remotes[id].Actor.gameObject);
            remotes.Remove(id);
        }
    }

    static Texture2D placeholder;

    // Players without an rpg.actor character still need a body: a plain figure, labelled with their handle.
    static void FallBack(RpgActor actor)
    {
        if (actor.Status != RpgActorStatus.Failed || actor.Source == RpgActorSource.Texture)
            return;
        if (!placeholder)
        {
            placeholder = new Texture2D(96, 128, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            var pixels = new Color32[96 * 128];
            for (var y = 0; y < 128; y++)
            for (var x = 0; x < 96; x++)
            {
                int fx = x % 32 - 16, fy = y % 32;
                var head = fx * fx + (fy - 22) * (fy - 22) < 30;
                var body = Mathf.Abs(fx) < 6 && fy > 2 && fy < 17;
                pixels[y * 96 + x] = head ? new Color32(240, 200, 160, 255) : body ? new Color32(70, 120, 220, 255) : default;
            }
            placeholder.SetPixels32(pixels);
            placeholder.Apply();
        }
        actor.Sheet = placeholder;
        actor.Source = RpgActorSource.Texture;
    }

    // The character loads by handle when the profile names one, so the label reads well; otherwise by DID.
    async Awaitable LoadActorAsync(RpgActor actor, string did)
    {
        var profile = await Launcher.RequestAsync("xrpc", new Newtonsoft.Json.Linq.JObject
        {
            ["method"] = "GET",
            ["nsid"] = "app.bsky.actor.getProfile",
            ["params"] = new Newtonsoft.Json.Linq.JObject { ["actor"] = did }
        }, destroyCancellationToken);
        var handle = profile.Succeeded ? (string)profile.Value?["body"]?["handle"] : null;
        if (actor)
            actor.Handle = string.IsNullOrEmpty(handle) ? did : handle;
    }

    async Awaitable OpenNetAsync(string lobby)
    {
        busy = true;
        try
        {
            var opened = await Launcher.NetOpenAsync(lobby, destroyCancellationToken);
            Status = opened.Succeeded ? "In the room" : "Could not connect: " + opened.Error.Message;
            if (!opened.Succeeded)
                retryNetAt = Time.time + 5;
        }
        finally
        {
            busy = false;
        }
    }

    async Awaitable GetLobbyAsync(string uri)
    {
        var lobby = await Launcher.GetLobbyAsync(uri, destroyCancellationToken);
        if (!lobby.Succeeded)
            Status = "Could not read the joined lobby: " + lobby.Error.Message;
    }

    async Awaitable RefreshAsync()
    {
        var lobbies = await Launcher.ListLobbiesAsync(Launcher.GameUri, cancellationToken: destroyCancellationToken);
        if (lobbies.Succeeded)
            Lobbies = lobbies.Value;
        else
            Status = "Could not list rooms: " + lobbies.Error.Message;
    }

    async Awaitable HostAsync()
    {
        var lobby = await Launcher.CreateLobbyAsync(new AtProtoLobbyOptions
        {
            Access = AtProtoLobbyAccess.Public,
            Name = LobbyName,
            Protocol = Launcher.GameUri,
            Transport = "udp-punch"
        }, destroyCancellationToken);
        Status = lobby.Succeeded ? "Hosting" : "Could not host: " + lobby.Error.Message;
    }

    async Awaitable JoinAsync(string uri)
    {
        var lobby = await Launcher.JoinLobbyAsync(uri, destroyCancellationToken);
        Status = lobby.Succeeded ? "Joined" : "Could not join: " + lobby.Error.Message;
    }

    async Awaitable LeaveAsync()
    {
        var uri = Launcher.CurrentLobby.Uri;
        await Launcher.NetCloseAsync(destroyCancellationToken);
        await Launcher.LeaveLobbyAsync(uri, destroyCancellationToken);
        Status = "Left the room";
        await RefreshAsync();
    }

    async void Run(Awaitable task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
    }

    void OnGUI()
    {
        GUILayout.BeginArea(new Rect(10, 10, 420, Screen.height - 20), GUI.skin.box);
        GUILayout.Label(Status);
        if (Launcher != null && Login.State == AtProtoLoginState.Authenticated)
        {
            var lobby = Launcher.CurrentLobby;
            if (lobby == null)
            {
                GUILayout.Label("Rooms connect you directly to the other players in them, who can see your IP address.");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Host a room"))
                    Run(HostAsync());
                if (GUILayout.Button("Refresh"))
                    Run(RefreshAsync());
                GUILayout.EndHorizontal();
                foreach (var listed in Lobbies)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label((listed.Name ?? listed.Id) + " (" + listed.MemberCount + " in, " + listed.Transport + ")");
                    if (listed.Joinable && GUILayout.Button("Join", GUILayout.Width(60)))
                        Run(JoinAsync(listed.Uri));
                    GUILayout.EndHorizontal();
                }
            }
            else
            {
                GUILayout.Label((lobby.Name ?? lobby.Id) + " - " + lobby.You + ", " + lobby.MemberCount + " in the room");
                GUILayout.Label("Players here can see your IP address.");
                foreach (var peer in Launcher.NetPeers.Values)
                {
                    var name = remotes.TryGetValue(peer.Id, out var remote) && !string.IsNullOrEmpty(remote.Actor.Handle)
                        ? "@" + remote.Actor.Handle
                        : peer.Did;
                    GUILayout.Label(name + ": " + peer.State + (peer.Path != null ? " over " + peer.Path : "")
                        + (peer.Rtt > 0 ? ", " + peer.Rtt.ToString("0.0") + " ms" : ""));
                }
                if (GUILayout.Button("Leave"))
                    Run(LeaveAsync());
            }
        }
        GUILayout.EndArea();
    }
}
