// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>The game language a player's Kiln game reported, on the server (0.2.0-dev.33.23, sailia's More Spells ask: server chat answers each player in
/// their language). The client puts the language of its game's texts in its HELLO as the handshake property "kiln.language". One engine plays both roles
/// over a loopback (as HeldHelloTests): what the client role sends is what the server role reads.</summary>
[Collection(nameof(SteamGuardRelayTests))]  // the engine's statics: never at once with the other engine tests
public sealed class PlayerLanguageTests : IDisposable
{
    private const uint Peer = 0x102, Entity = 0x4242;
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly Loop _loop = new();
    private readonly bool _modsLoaded = Lifecycle.ModsLoaded;
    private string? _language = "de-DE";

    private sealed class Loop : INetTransport
    {
        public readonly ConcurrentQueue<(uint From, byte[] Frame)> Inbox = new();
        public readonly ConcurrentQueue<(uint To, byte[] Frame)> Sent = new();

        public int Send(uint peer, byte[] frame)
        {
            Sent.Enqueue((peer, frame));
            if (peer == NetNative.PeerServer) Inbox.Enqueue((Peer, frame));           // client role -> server role
            else if (peer == Peer) Inbox.Enqueue((NetNative.PeerServer, frame));      // server role -> client role
            return NetNative.Ok;
        }

        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer | NetNative.RoleClient, MaxFrame = 1200 };
        // the client's machine, in the world as its player
        public NetNative.PeerInfo? Info(uint peer) => new NetNative.PeerInfo
            { Peer = peer, Flags = peer == Peer ? NetNative.PeerProved | NetNative.PeerHasPlayer : 0, Entity = peer == Peer ? Entity : 0 };
        public int Kick(uint peer, uint reason) => NetNative.Ok;

        public void Pump()
        {
            while (Inbox.TryDequeue(out var f)) NetEngine.OnFrame(f.From, f.Frame);
        }
    }

    public PlayerLanguageTests()
    {
        NetNative.TestTransport = _loop;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        Lifecycle.ModsLoaded = true;
        GameLanguageSource.Override = () => _language;  // what the client's game shows its texts in
    }

    public void Dispose()
    {
        NetEngine.OnPeer(NetNative.PeerServer, false);
        NetEngine.OnPeer(Peer, false);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        Lifecycle.ModsLoaded = _modsLoaded;
        GameLanguageSource.Override = null;
    }

    /// <summary>The client connects and sends its HELLO; the server's view of it.</summary>
    private NetPeer Connect()
    {
        NetEngine.OnPeer(Peer, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == Peer);
        NetEngine.RefreshInfo(p);
        NetEngine.OnPeer(NetNative.PeerServer, true);
        NetEngine.ServerLink!.NextHelloAt = DateTime.UtcNow.AddSeconds(-1);
        for (var frame = 0; frame < 3; frame++)
        {
            NetEngine.ClientUiFrame();
            _loop.Pump();
        }
        Assert.Equal(NetPeerState.Ready, p.State);
        return p;
    }

    [Fact]
    public void A_kiln_client_tells_the_server_the_language_of_its_game_in_its_hello()
    {
        var p = Connect();
        Assert.Equal("de-de", p.Properties.GetValueOrDefault("kiln.language"));
    }
}
