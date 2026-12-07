using System;
using System.Collections.Generic;
using AtProtoUnity;
using Mirror;
using UnityEngine;

// Stands in for Mirror's NetworkManagerHUD: hosting makes a lobby and starts the host, joining a lobby connects
// to its host. Everything after that is the unchanged Mirror game over AtmosphereTransport.
public class AtmosphereLobbyHUD : MonoBehaviour
{
    public NetworkManager Manager;
    public AtProtoLogin Login;
    public string LobbyName = "Mirror Pong";

    public string Status { get; private set; } = "Signing in...";
    public List<AtProtoLobby> Lobbies { get; private set; } = new();

    AtProtoLauncher Launcher => Login.Launcher;
    bool listed;

    void Update()
    {
        if (!listed && Launcher != null && Login.State == AtProtoLoginState.Authenticated)
        {
            listed = true;
            Status = "Signed in as @" + Launcher.Handle;
            Run(StartAsync());
        }
    }

    // -host and -join start or find a game without clicks.
    async Awaitable StartAsync()
    {
        await RefreshAsync();
        if (HasArgument("-host"))
            await HostAsync();
        while (HasArgument("-join") && !NetworkClient.active)
        {
            var lobby = Lobbies.Find(l => l.Name == LobbyName && l.Joinable);
            if (lobby != null)
                await JoinAsync(lobby);
            else
                await Awaitable.WaitForSecondsAsync(3, destroyCancellationToken);
            await RefreshAsync();
        }
    }

    static bool HasArgument(string name) => Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;

    async Awaitable RefreshAsync()
    {
        var lobbies = await Launcher.ListLobbiesAsync(Launcher.GameUri, cancellationToken: destroyCancellationToken);
        if (lobbies.Succeeded)
            Lobbies = lobbies.Value;
    }

    async Awaitable HostAsync()
    {
        var lobby = await Launcher.CreateLobbyAsync(new AtProtoLobbyOptions
        {
            Access = AtProtoLobbyAccess.Public,
            Name = LobbyName,
            Protocol = Launcher.GameUri,
            Transport = "udp-punch",
            MaxPlayers = 2
        }, destroyCancellationToken);
        if (!lobby.Succeeded)
        {
            Status = "Could not host: " + lobby.Error.Message;
            return;
        }
        var net = await Launcher.NetOpenAsync(lobby.Value.Uri, destroyCancellationToken);
        Status = net.Succeeded ? "Hosting" : "Could not open the net: " + net.Error.Message;
        if (net.Succeeded)
            Manager.StartHost();
    }

    async Awaitable JoinAsync(AtProtoLobby listed)
    {
        var lobby = await Launcher.JoinLobbyAsync(listed.Uri, destroyCancellationToken);
        if (!lobby.Succeeded)
        {
            Status = "Could not join: " + lobby.Error.Message;
            return;
        }
        var net = await Launcher.NetOpenAsync(listed.Uri, destroyCancellationToken);
        Status = net.Succeeded ? "Connecting to the host" : "Could not open the net: " + net.Error.Message;
        if (!net.Succeeded)
            return;
        Manager.networkAddress = listed.Host;
        Manager.StartClient();
    }

    async Awaitable StopAsync()
    {
        if (NetworkServer.active && NetworkClient.isConnected)
            Manager.StopHost();
        else
            Manager.StopClient();
        var lobby = Launcher.CurrentLobby;
        await Launcher.NetCloseAsync(destroyCancellationToken);
        if (lobby != null)
            await Launcher.LeaveLobbyAsync(lobby.Uri, destroyCancellationToken);
        Status = "Stopped";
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
        GUILayout.BeginArea(new Rect(10, 40, 360, 400));
        GUILayout.Label(Status);
        if (Launcher != null && Login.State == AtProtoLoginState.Authenticated)
        {
            if (!NetworkServer.active && !NetworkClient.active)
            {
                GUILayout.Label("Playing connects you directly to the other player, who can see your IP address.");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Host"))
                    Run(HostAsync());
                if (GUILayout.Button("Refresh"))
                    Run(RefreshAsync());
                GUILayout.EndHorizontal();
                foreach (var lobby in Lobbies)
                {
                    if (lobby.Joinable && GUILayout.Button("Join " + (lobby.Name ?? lobby.Id) + " (" + lobby.MemberCount + " in)"))
                        Run(JoinAsync(lobby));
                }
            }
            else
            {
                GUILayout.Label(NetworkServer.active ? "Host" : NetworkClient.isConnected ? "Client" : "Connecting...");
                foreach (var peer in Launcher.NetPeers.Values)
                    GUILayout.Label(peer.Did + ": " + peer.State + (peer.Path != null ? " over " + peer.Path : "")
                        + (peer.Rtt > 0 ? ", " + peer.Rtt.ToString("0.0") + " ms" : ""));
                if (NetworkClient.isConnected)
                    GUILayout.Label("Mirror RTT " + Math.Round(NetworkTime.rtt * 1000) + " ms");
                if (GUILayout.Button("Stop"))
                    Run(StopAsync());
            }
        }
        GUILayout.EndArea();
    }
}
