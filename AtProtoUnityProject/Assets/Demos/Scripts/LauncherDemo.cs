using System;
using System.Collections.Generic;
using System.Text;
using AtProtoUnity;
using UnityEngine;

public class LauncherDemo : MonoBehaviour
{
    public AtProtoLogin Login;
    public AtProtoReader Reader;
    public AtProtoLauncherOverlay Overlay;
    public string ServiceAuthAudience = "did:web:at-games.mhdante.com#atmosphere";
    // Protocol empty uses the game's URI.
    public AtProtoLobbyOptions LobbyOptions = new() { Name = "Demo lobby" };
    // Lobby spaces only take collections the player consented to for this game.
    public string LobbyCollection = "blue.checkmate.game";

    public string Status { get; private set; } = "Waiting for a session...";
    public AtProtoRecordPage Records { get; private set; }
    public string ServiceAuthToken { get; private set; }
    public string LobbyStatus { get; private set; } = "";
    public List<AtProtoLobby> Lobbies { get; private set; } = new();
    public List<AtProtoSpaceRecord> LobbyRecords { get; private set; } = new();
    public List<string> LobbyLog { get; } = new();

    AtProtoLauncher Launcher => Login.Launcher;
    AtProtoLauncherJoin handledJoin;
    string lobbyUri;
    Vector2 scroll;

    async Awaitable Start()
    {
        var cancellationToken = destroyCancellationToken;
        CaptureFromCommandLine();
        while (Login.State != AtProtoLoginState.Authenticated)
            await Awaitable.NextFrameAsync(cancellationToken);

        Status = "Signed in as @" + Login.Session.Handle + " (" + Login.Session.LoginMethod + ")";
        var page = await Reader.FetchRecordsAsync(Reader.CollectionNsid, Reader.Limit, null, cancellationToken);
        if (!page.Succeeded)
        {
            Status += "\nRead failed: " + page.Error.Message;
            return;
        }
        Records = page.Value;

        var token = await Login.AuthenticatedClient.GetServiceAuthAsync(
            ServiceAuthAudience,
            cancellationToken: cancellationToken);
        ServiceAuthToken = token.Succeeded ? token.Value : "failed: " + token.Error.Message;
    }

    void Update()
    {
        if (Launcher == null)
            return;
        if (Launcher.CurrentLobby?.Uri != lobbyUri)
        {
            lobbyUri = Launcher.CurrentLobby?.Uri;
            LobbyRecords = new List<AtProtoSpaceRecord>();
        }
        while (Launcher.LobbyEvents.Count > 0)
        {
            var lobbyEvent = Launcher.LobbyEvents.Dequeue();
            Log(lobbyEvent.Type + " " + lobbyEvent.Did + (lobbyEvent.Type == AtProtoLobbyEventType.Joinable ? " " + lobbyEvent.Joinable : ""));
        }
        // A lobby joined from the launcher window arrives as a join; fetching it makes it the current lobby.
        var join = Launcher.Join;
        if (join != handledJoin && join?.Lobby != null)
        {
            handledJoin = join;
            Run(GetJoinedLobbyAsync(join.Lobby));
        }
    }

    async Awaitable GetJoinedLobbyAsync(string uri)
    {
        var lobby = await Launcher.GetLobbyAsync(uri, destroyCancellationToken);
        LobbyStatus = lobby.Succeeded ? "Joined from the launcher" : "Could not read the joined lobby: " + lobby.Error;
    }

    public async Awaitable HostAsync()
    {
        if (string.IsNullOrEmpty(LobbyOptions.Protocol))
            LobbyOptions.Protocol = Launcher.GameUri;
        var lobby = await Launcher.CreateLobbyAsync(LobbyOptions, destroyCancellationToken);
        LobbyStatus = lobby.Succeeded ? "Hosting " + lobby.Value.Uri : "Host failed: " + lobby.Error;
    }

    public async Awaitable RefreshLobbiesAsync()
    {
        var lobbies = await Launcher.ListLobbiesAsync(cancellationToken: destroyCancellationToken);
        if (lobbies.Succeeded)
            Lobbies = lobbies.Value;
        LobbyStatus = lobbies.Succeeded ? lobbies.Value.Count + " lobbies" : "List failed: " + lobbies.Error;
    }

    public async Awaitable JoinAsync(string uri)
    {
        var lobby = await Launcher.JoinLobbyAsync(uri, destroyCancellationToken);
        LobbyStatus = lobby.Succeeded ? lobby.Value.You + " in " + uri : "Join failed: " + lobby.Error;
    }

    public async Awaitable LeaveAsync()
    {
        var left = await Launcher.LeaveLobbyAsync(Launcher.CurrentLobby.Uri, destroyCancellationToken);
        LobbyStatus = left.Succeeded ? "Left" : "Leave failed: " + left.Error;
    }

    public async Awaitable SetJoinableAsync(bool joinable)
    {
        var lobby = await Launcher.UpdateLobbyAsync(Launcher.CurrentLobby.Uri, joinable, cancellationToken: destroyCancellationToken);
        LobbyStatus = lobby.Succeeded ? "Joinable " + lobby.Value.Joinable : "Update failed: " + lobby.Error;
    }

    public async Awaitable WriteRecordAsync()
    {
        var record = new LobbyNote { note = "Hello from @" + Launcher.Handle, createdAt = DateTime.UtcNow.ToString("o") };
        var written = await Launcher.PutSpaceRecordAsync(
            Launcher.CurrentLobby.Uri, LobbyCollection, "demo", record, destroyCancellationToken);
        LobbyStatus = written.Succeeded ? "Wrote " + (written.Value.Uri ?? written.Value.Rkey) : "Write failed: " + written.Error;
    }

    public async Awaitable ReadRecordsAsync()
    {
        var lobby = Launcher.CurrentLobby;
        var records = new List<AtProtoSpaceRecord>();
        foreach (var member in lobby.Members)
        {
            var page = await Launcher.ListSpaceRecordsAsync(lobby.Uri, member.Did, LobbyCollection, destroyCancellationToken);
            if (!page.Succeeded)
            {
                LobbyStatus = "Read of " + member.Did + " failed: " + page.Error;
                return;
            }
            records.AddRange(page.Value);
        }
        LobbyRecords = records;
        LobbyStatus = records.Count + " records in the lobby";
    }

    public async Awaitable DeleteRecordAsync()
    {
        var deleted = await Launcher.DeleteSpaceRecordAsync(
            Launcher.CurrentLobby.Uri, LobbyCollection, "demo", destroyCancellationToken);
        LobbyStatus = deleted.Succeeded ? "Deleted" : "Delete failed: " + deleted.Error;
    }

    void Log(string line)
    {
        LobbyLog.Add(DateTime.Now.ToString("HH:mm:ss ") + line);
        if (LobbyLog.Count > 10)
            LobbyLog.RemoveAt(0);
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
    }

    // -screenshot <path>: what the game shows, every two seconds, for checking a fullscreen build remotely.
    async void CaptureFromCommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, "-screenshot");
        if (at < 0 || at + 1 >= args.Length)
            return;
        try
        {
            while (true)
            {
                ScreenCapture.CaptureScreenshot(args[at + 1]);
                await Awaitable.WaitForSecondsAsync(2, destroyCancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    void OnGUI()
    {
        // The overlay takes the input while it is open; gameplay input should stop too.
        GUI.enabled = Overlay == null || !Overlay.IsOpen;
        scroll = GUILayout.BeginScrollView(scroll);
        var text = new StringBuilder();
        text.AppendLine("Login: " + Login.State + (Login.LastError != null ? " - " + Login.LastError.Message : ""));
        text.AppendLine(Status);
        if (Records != null)
        {
            text.AppendLine(Records.Records.Count + " records in " + Records.CollectionNsid + ":");
            foreach (var record in Records.Records)
                text.AppendLine("  " + record.Uri);
        }
        if (ServiceAuthToken != null)
            text.AppendLine("Service auth: " + ServiceAuthToken);
        if (Overlay != null)
            text.AppendLine($"Overlay: {Screen.fullScreenMode}, {(Overlay.IsEngine ? "in game" : "launcher window")}, Shift+F8"
                + $" | frame {Overlay.FrameLatencyMs:F1} ms, upload {Overlay.UploadMs:F2} ms, input {Overlay.InputLatencyMs:F0} ms");
        GUILayout.Label(text.ToString());

        if (Login.State is AtProtoLoginState.SignedOut or AtProtoLoginState.Failed && GUILayout.Button("Login"))
            Login.Login();

        if (Launcher != null && Login.State == AtProtoLoginState.Authenticated)
            LobbyGUI();
        GUILayout.EndScrollView();
    }

    void LobbyGUI()
    {
        GUILayout.Label("Lobby: " + LobbyStatus);
        var lobby = Launcher.CurrentLobby;
        if (lobby == null)
        {
            GUILayout.BeginHorizontal();
            LobbyOptions.Access = (AtProtoLobbyAccess)GUILayout.Toolbar((int)LobbyOptions.Access, new[] { "Public", "Friends", "Invite" });
            if (GUILayout.Button("Host"))
                Run(HostAsync());
            if (GUILayout.Button("Refresh"))
                Run(RefreshLobbiesAsync());
            GUILayout.EndHorizontal();
            foreach (var listed in Lobbies)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label((listed.Name ?? listed.Id) + " (" + listed.Access + ", " + listed.MemberCount
                    + (listed.MaxPlayers > 0 ? "/" + listed.MaxPlayers : "") + ", host " + listed.Host + ")");
                if (listed.Joinable && GUILayout.Button("Join", GUILayout.Width(60)))
                    Run(JoinAsync(listed.Uri));
                GUILayout.EndHorizontal();
            }
        }
        else
        {
            var text = new StringBuilder();
            text.AppendLine((lobby.Name ?? lobby.Id) + " - " + lobby.You + ", " + lobby.Access + ", joinable " + lobby.Joinable);
            text.AppendLine(lobby.Uri);
            foreach (var member in lobby.Members)
                text.AppendLine("  " + member.Did + (member.Did == lobby.Host ? " (host)" : ""));
            foreach (var record in LobbyRecords)
                text.AppendLine("  " + record.Repo + " " + record.Rkey + ": " + record.Value?.ToString(Newtonsoft.Json.Formatting.None));
            GUILayout.Label(text.ToString());
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Leave"))
                Run(LeaveAsync());
            if (lobby.You == AtProtoLobbyRole.Host && GUILayout.Button(lobby.Joinable ? "Close joins" : "Open joins"))
                Run(SetJoinableAsync(!lobby.Joinable));
            if (GUILayout.Button("Write record"))
                Run(WriteRecordAsync());
            if (GUILayout.Button("Read records"))
                Run(ReadRecordsAsync());
            if (GUILayout.Button("Delete record"))
                Run(DeleteRecordAsync());
            GUILayout.EndHorizontal();
        }
        foreach (var line in LobbyLog)
            GUILayout.Label(line);
    }

    [Serializable]
    class LobbyNote
    {
        public string note;
        public string createdAt;
    }
}
