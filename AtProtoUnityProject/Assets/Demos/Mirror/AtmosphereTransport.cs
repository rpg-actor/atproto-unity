using System;
using System.Collections.Generic;
using AtProtoUnity;
using kcp2k;
using Mirror;
using UnityEngine;

// A Mirror transport over the Atmosphere launcher's net. The lobby's host is the server and every other player
// connects to the host's DID; Mirror connection ids are the launcher's peer ids. Launcher datagrams are
// unreliable, so kcp2k runs on top of them for Mirror's reliable channel, as it does over UDP in KcpTransport.
public class AtmosphereTransport : Transport
{
    public AtProtoLogin Login;
    public float ConnectTimeout = 20;

    readonly KcpConfig config = new(
        DualMode: false,
        Mtu: AtProtoLauncher.MaxDatagram,
        NoDelay: true,
        Interval: 10,
        SendWindowSize: 4096,
        ReceiveWindowSize: 4096,
        MaxRetransmits: Kcp.DEADLINK * 2);

    readonly Dictionary<int, KcpServerConnection> connections = new();
    readonly List<int> closed = new();
    bool serverActive;
    Client client;
    string hostDid;
    float connectDeadline;

    AtProtoLauncher Launcher => Login ? Login.Launcher : null;

    // kcp2k's client with its socket swapped for launcher datagrams.
    class Client : KcpClient
    {
        public ushort Peer;
        public readonly Queue<byte[]> Inbox = new();
        readonly AtmosphereTransport transport;

        public Client(AtmosphereTransport transport, KcpConfig config) : base(
            () => transport.OnClientConnected?.Invoke(),
            (message, channel) => transport.OnClientDataReceived?.Invoke(message, KcpTransport.FromKcpChannel(channel)),
            () => transport.ClientClosed(),
            (error, message) => transport.OnClientError?.Invoke(KcpTransport.ToTransportError(error), message),
            config)
        {
            this.transport = transport;
        }

        protected override bool RawReceive(out ArraySegment<byte> segment)
        {
            segment = Inbox.Count > 0 ? new ArraySegment<byte>(Inbox.Dequeue()) : default;
            return segment.Array != null;
        }

        protected override void RawSend(ArraySegment<byte> data) => transport.Launcher?.NetSend(Peer, data);
    }

    public override bool Available() => Application.platform != RuntimePlatform.WebGLPlayer;

    public override int GetMaxPacketSize(int channelId = Channels.Reliable) => channelId == Channels.Unreliable
        ? KcpPeer.UnreliableMaxMessageSize(config.Mtu)
        : KcpPeer.ReliableMaxMessageSize(config.Mtu, config.ReceiveWindowSize);

    public override int GetBatchThreshold(int channelId = Channels.Reliable) => KcpPeer.UnreliableMaxMessageSize(config.Mtu);

    // Hands each datagram to the connection it belongs to.
    void Pump()
    {
        var launcher = Launcher;
        if (launcher == null)
            return;
        launcher.Update();
        while (launcher.Datagrams.Count > 0)
        {
            var datagram = launcher.Datagrams.Dequeue();
            if (serverActive)
            {
                if (!connections.TryGetValue(datagram.From, out var connection))
                    connections[datagram.From] = connection = NewConnection(datagram.From);
                connection.RawInput(new ArraySegment<byte>(datagram.Data));
            }
            else if (client != null && datagram.From == client.Peer)
                client.Inbox.Enqueue(datagram.Data);
        }
    }

    KcpServerConnection NewConnection(int id) => new(
        _ => OnServerConnected?.Invoke(id),
        (message, channel) => OnServerDataReceived?.Invoke(id, message, KcpTransport.FromKcpChannel(channel)),
        () =>
        {
            closed.Add(id);
            OnServerDisconnected?.Invoke(id);
        },
        (error, message) => OnServerError?.Invoke(id, KcpTransport.ToTransportError(error), message),
        data => Launcher?.NetSend((ushort)id, data),
        config,
        Common.GenerateCookie(),
        null);

    // Client: address is the host's DID.
    public override void ClientConnect(string address)
    {
        hostDid = address;
        connectDeadline = Time.unscaledTime + ConnectTimeout;
    }

    public override bool ClientConnected() => client != null && client.connected;

    public override void ClientSend(ArraySegment<byte> segment, int channelId = Channels.Reliable) =>
        client?.Send(segment, KcpTransport.ToKcpChannel(channelId));

    public override void ClientDisconnect()
    {
        if (client != null)
            client.Disconnect();
        else if (hostDid != null)
            ClientClosed();
    }

    void ClientClosed()
    {
        client = null;
        hostDid = null;
        OnClientDisconnected?.Invoke();
    }

    public override void ClientEarlyUpdate()
    {
        Pump();
        // The client starts its handshake once the launcher has punched through to the host.
        if (client == null && hostDid != null && Launcher != null)
        {
            foreach (var peer in Launcher.NetPeers.Values)
            {
                if (peer.Did != hostDid || peer.State != AtProtoNetPeerState.Connected)
                    continue;
                client = new Client(this, config) { Peer = peer.Id };
                client.Connect("127.0.0.1", 9);
                break;
            }
            if (client == null && Time.unscaledTime > connectDeadline)
            {
                OnClientError?.Invoke(TransportError.Timeout, "Could not reach the host");
                ClientClosed();
            }
        }
        client?.TickIncoming();
    }

    public override void ClientLateUpdate() => client?.TickOutgoing();

    // Server.
    public override Uri ServerUri() => new("atmosphere:" + Launcher?.Did);

    public override bool ServerActive() => serverActive;

    public override void ServerStart() => serverActive = true;

    public override void ServerSend(int connectionId, ArraySegment<byte> segment, int channelId = Channels.Reliable)
    {
        if (connections.TryGetValue(connectionId, out var connection))
            connection.SendData(segment, KcpTransport.ToKcpChannel(channelId));
    }

    public override void ServerDisconnect(int connectionId)
    {
        if (connections.TryGetValue(connectionId, out var connection))
            connection.Disconnect();
    }

    public override string ServerGetClientAddress(int connectionId) =>
        Launcher != null && Launcher.NetPeers.TryGetValue((ushort)connectionId, out var peer) ? peer.Did : "";

    public override void ServerStop()
    {
        foreach (var connection in new List<KcpServerConnection>(connections.Values))
            connection.Disconnect();
        connections.Clear();
        closed.Clear();
        serverActive = false;
    }

    public override void ServerEarlyUpdate()
    {
        Pump();
        foreach (var connection in connections.Values)
            connection.TickIncoming();
        RemoveClosed();
    }

    public override void ServerLateUpdate()
    {
        foreach (var connection in connections.Values)
            connection.TickOutgoing();
        RemoveClosed();
    }

    void RemoveClosed()
    {
        foreach (var id in closed)
            connections.Remove(id);
        closed.Clear();
    }

    public override void Shutdown()
    {
        ServerStop();
        ClientDisconnect();
    }
}
