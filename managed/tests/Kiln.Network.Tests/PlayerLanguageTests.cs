// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Reflection;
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
        PlayerLanguage.ClientOverride = null;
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

    [Fact]
    public void Players_LanguageOf_reads_the_language_of_the_players_own_game()
    {
        PlayerLanguage.Start();
        Assert.Null(Players.LanguageOf(new EntityId(Entity)));   // before its game connected
        var p = Connect();
        Assert.Equal(new EntityId(Entity), p.Player);
        Assert.Equal("de-de", Players.LanguageOf(new EntityId(Entity)));
        Assert.Null(Players.LanguageOf(new EntityId(Entity + 1)));   // a player with no Kiln game of its own here
        Assert.Null(Players.LanguageOf(EntityId.None));               // the server's own console
    }

    [Fact]
    public void A_client_whose_hello_has_no_language_gives_null()
    {
        // a Kiln older than 0.2.0-dev.33.23 sends no "kiln.language"
        PlayerLanguage.Start();
        PlayerLanguage.ClientOverride = () => null;
        var p = Connect();
        Assert.False(p.Properties.ContainsKey(PlayerLanguage.Key));
        Assert.Null(Players.LanguageOf(new EntityId(Entity)));
    }

    [Fact]
    public void A_language_the_player_changes_reaches_the_server_at_the_next_ping()
    {
        PlayerLanguage.Start();
        var p = Connect();
        int Hellos() => _loop.Sent.Count(s => s.To == NetNative.PeerServer && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Hello);
        var link = NetEngine.ServerLink!;
        var timers = typeof(NetEngine).GetMethod("ClientTimers", BindingFlags.Static | BindingFlags.NonPublic)!;
        void Ping()
        {
            link.PingSentAt = DateTime.UtcNow.AddSeconds(-11);
            timers.Invoke(null, null);
            _loop.Pump();
        }

        var before = Hellos();
        Ping();
        Assert.Equal(before, Hellos());   // the same language: no HELLO again
        _language = "fr-FR";
        Ping();
        Assert.Equal(before + 1, Hellos());
        Assert.Equal("fr-fr", Players.LanguageOf(new EntityId(Entity)));
        Assert.Equal(NetPeerState.Ready, p.State);
    }

    [Theory]
    [InlineData("de-DE", "de-de")]
    [InlineData(" pt_BR ", "pt-br")]
    [InlineData("zh-hans-cn", "zh-hans-cn")]
    [InlineData("x", null)]
    [InlineData("-de", null)]
    [InlineData("1de", null)]
    [InlineData("de de", null)]
    [InlineData("<b>de</b>", null)]
    [InlineData("abcdefghijklm", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void What_a_peer_says_reaches_mods_only_as_a_language_key(string? said, string? read)
    {
        Assert.Equal(read, PlayerLanguage.Normalize(said));
        PlayerLanguage.Start();
        var p = Connect();
        p.Properties = new Dictionary<string, string> { [PlayerLanguage.Key] = said ?? "" };   // a peer's properties are its own word
        Assert.Equal(read, Players.LanguageOf(new EntityId(Entity)));
    }
}
