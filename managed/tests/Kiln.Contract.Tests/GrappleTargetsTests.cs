// SPDX-License-Identifier: MIT
// GrappleTargets (kiln.gameplay.grapple, 33.x): decisions, order, faults, facts, identity, the handshake's rules per role,
// readiness, unload, nesting, the native mirror and the capability rows. The game side is a fake IGrappleWorld; the
// native table is a fake table under a fake backend.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class GrappleTargetsTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly ModContext? _previousMod = ModContext.CurrentMod;
    private readonly List<ModContext> _mods = [];
    private readonly List<(ulong Owner, LogLevel Level, string Text)> _logs = [];
    private readonly FakeWorld _world = new();
    private static readonly EntityId P1 = new(1), P2 = new(2), P3 = new(3), Wolf = new(0x4100), Bat = new(0x4200);

    private sealed class FakeBackend(GrappleTargetsTests test) : IKilnBackend
    {
        public string Version => "0.2.0-dev.33.0";
        public bool IsTickThread => false;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (test._logs) test._logs.Add((owner, level, text));
        }
        public nint Service(string name, uint minVersion) => name == GrappleNative.Name && _table != null ? (nint)_table : 0;
        public ulong OwnerCreate(string id) { test._ownersCreated++; return 0x6700; }
    }

    internal sealed class FakeWorld : IGrappleWorld
    {
        public int State { get; set; } = GrappleNative.StateReady;
        public string Reason { get; set; } = "the Grounding Hook's pull-target check resolves on this build";
        public Action? OnLink;
        public bool Refuse;
        public int Sets, Clears;
        public bool Linked;
        public ClientState Role { get; set; } = ClientState.DedicatedServer;
        public EntityId LocalPlayer { get; set; }
        public GrapplePeers Peers { get; set; } = GrapplePeers.Empty;

        public bool SetDecider(out string why)
        {
            Sets++;
            why = Refuse ? "linking was refused (test)" : "";
            if (Refuse) return false;
            OnLink?.Invoke();
            Linked = true;
            if (State == GrappleNative.StateReady) State = GrappleNative.StateInstalled;
            return true;
        }

        public void ClearDecider()
        {
            Clears++;
            Linked = false;
        }
    }

    public GrappleTargetsTests()
    {
        Backend.Current = new FakeBackend(this);
        ModContext.CurrentMod = null;
        Capabilities.Reset();
        GrappleTargets.WorldOverride = _world;
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Retire();
        foreach (var sub in GrappleTargets.Subscriptions) sub.Dispose();
        GrappleTargets.WorldOverride = null;
        GrappleTargets.Publish(GrapplePeers.Empty);
        ModContext.CurrentMod = _previousMod;
        Backend.Current = _previousBackend;
        Capabilities.Reset();
        FreeTable();
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(mod);
        return mod;
    }

    private static IDisposable Sub(ModContext? mod, string id, Func<GrappleCandidate, GrappleDecision> decide,
        GrappleFacts requires = GrappleFacts.None, string revision = "1")
    {
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            return GrappleTargets.Subscribe(id, revision, requires, decide);
        }
        finally { ModContext.CurrentMod = outer; }
    }

    private static GrappleReadiness Readiness(ModContext? mod, string id)
    {
        var outer = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            return GrappleTargets.Readiness(id);
        }
        finally { ModContext.CurrentMod = outer; }
    }

    private static GrappleDecision Ask(EntityId player, EntityId target, bool original = false, bool flyingEnemy = false) =>
        GrappleTargets.Decide(player, target, original, flyingEnemy);

    private static GrappleReg Reg(string key, string revision = "1", GrappleFacts requires = GrappleFacts.None,
        GrappleFacts supplied = GrappleFacts.FlyingEnemy) => new(key, revision, (int)requires, (int)supplied);

    /// <summary>The authority's snapshot: each player's client declared <paramref name="regs"/>.</summary>
    private static GrapplePeers Clients(params (EntityId Player, GrappleReg[] Regs)[] clients)
    {
        var hs = Handshake();
        var peers = new List<NetPeer>();
        foreach (var (player, regs) in clients)
        {
            var peer = Peer((uint)peers.Count + 100, player.Value);
            Assert.True(hs.FromClient(peer, new GrappleHello(1, 7, 1, regs)));
            peers.Add(peer);
        }
        return hs.Snapshot(peers);
    }

    private static GrappleHandshake Handshake(Func<long>? clock = null) =>
        new(peer => peer.Player.IsPlayer ? peer.Id : 0, clock);

    private static NetPeer Peer(uint id, uint player = 0) => new(id)
    {
        State = NetPeerState.Ready, Player = new EntityId(player), Channels = new() { [GrappleNet.ChannelName] = 1 }
    };

    private GrapplePeers Server(params GrappleReg[] regs)
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        hs.Request(link, new GrappleHello(1, 8, 1, [.. regs.Select(r => r with { Supplied = (int)GrappleTargets.Supplied })]), _world.LocalPlayer);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 9, 1, regs, 8, 1)));
        return hs.Snapshot([]);
    }

    [Fact]
    public void RetiredModCannotReadTheReplacementsReadiness()
    {
        var old = Mod("a", 501);
        using var first = Sub(old, "x", _ => GrappleDecision.Reject);
        old.Retire();
        var next = Mod("a", 502);
        using var current = Sub(next, "x", _ => GrappleDecision.Accept);
        Assert.True(Readiness(next, "x").Ready);
        Assert.False(Readiness(old, "x").Ready);
    }

    [Fact]
    public void ObservingAChangedServerEndsTheOldAcknowledgement()
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.Request(link, request, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, request.Regs, 7, 1)));
        var peers = hs.Snapshot([]);
        Assert.NotNull(peers.ForServer(link).Server);
        Assert.Null(peers.ForServer(Peer(NetNative.PeerServer)).Server);
        Assert.Null(peers.ForServer(link).Server);
        Assert.False(hs.HasRequest(link));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJoinedDispatchStopsWhenAnEarlierCallbackOutlivesTheMatch(bool disconnect)
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P1;
        var link = Peer(NetNative.PeerServer);
        var hs = Handshake();
        var request = new GrappleHello(1, 7, 1, [Reg("a/x"), Reg("b/y")]);
        hs.Request(link, request, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, request.Regs, 7, 1)));
        _world.Peers = hs.Snapshot([]);
        using var x = Sub(Mod("a", 503), "x", _ =>
        {
            if (disconnect) link.State = NetPeerState.Closed;
            else _world.LocalPlayer = P2;
            return GrappleDecision.Original;
        });
        var called = false;
        using var y = Sub(Mod("b", 504), "y", _ => { called = true; return GrappleDecision.Accept; });
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.False(called);
        link.State = NetPeerState.Ready;
        _world.LocalPlayer = P1;
        Assert.False(hs.HasRequest(link));
    }

    [Fact]
    public void AnUnansweredRenewalRevokesThePreviouslyPublishedReply()
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.Request(link, request, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, request.Regs, 7, 1)));
        var published = hs.Snapshot([]);
        hs.Request(link, request with { Seq = 2 }, P1);
        Assert.NotNull(published.Server);
        hs.Request(link, request with { Seq = 3 }, P1);
        Assert.Null(published.Server);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 2, request.Regs, 7, 3)));
        Assert.Null(published.Server);
        Assert.NotNull(hs.Snapshot([]).Server);
    }

    [Fact]
    public void AnUnassignedLocalRequestCannotApproveTheNextPlayer()
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.Request(link, request, EntityId.None);
        hs.Worlds(0, 0, P1);
        Assert.False(hs.FromServer(link, new GrappleHello(1, 8, 1, request.Regs, 7, 1)));
        Assert.Null(hs.Snapshot([]).ForLocal(P1).Server);
        hs.Request(link, request with { Seq = 2 }, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 2, request.Regs, 7, 2)));
    }

    [Fact]
    public void AnUnassignedHelloCannotOutliveThePlayersDeparture()
    {
        var hs = Handshake();
        var peer = Peer(6);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.FromClient(peer, request);
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        peer.Player = P1;
        hs.PlayerLeft(P1); // the player's first assignment and departure both preceded the next publication
        _world.Peers = hs.Snapshot([peer]);
        using var x = Sub(Mod("a", 500), "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Null(hs.Snapshot([peer]).Reply(peer, request));
        Assert.True(hs.FromClient(peer, request with { Seq = 2 }));
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Fact]
    public void ALabStandInSpeaksForItsOwnBotAndNobodyElseDoes()
    {
        const uint lab = 0x80000004; // the bit is in the id the server's lab port gives, not in anything a client sends
        var bot = new Player { Entity = P1, State = PlayerState.InGame, Handle = 64, JoinedStep = 23 };
        var raw = new PlayerSlotRaw(64, 7, 3, 0, 0, P1.Value, 0, 0, 0, 0, 0, 0);
        Assert.NotEqual(0UL, GrappleNet.Assignment(Peer(lab, P1.Value), bot, raw));
        Assert.Equal(GrappleNet.Assignment(Peer(7, P1.Value), bot, raw), GrappleNet.Assignment(Peer(lab, P1.Value), bot, raw));

        Assert.Equal(0UL, GrappleNet.Assignment(Peer(6, P1.Value), bot, raw));    // an ordinary peer, another connection's slot
        Assert.Equal(0UL, GrappleNet.Assignment(Peer(6), bot, raw));
        Assert.Equal(0UL, GrappleNet.Assignment(Peer(lab, P2.Value), bot, raw));  // stands in for a different player
        Assert.Equal(0UL, GrappleNet.Assignment(Peer(lab), bot, raw));            // stands in for nobody any more
        Assert.Equal(0UL, GrappleNet.Assignment(Peer(lab, P1.Value), bot, raw with { State = 1 }));
        Assert.Equal(0UL, GrappleNet.Assignment(Peer(lab, P1.Value), bot, raw with { Handle = 128 }));
    }

    [Fact]
    public void AuthorityNeedsAMatchingLiveSlotAndPlayerSessionEvenOnTheSameConnection()
    {
        var peer = Peer(6, P1.Value);
        var player = new Player { Entity = P1, State = PlayerState.InGame, Handle = 64, JoinedStep = 23 };
        var raw = new PlayerSlotRaw(64, peer.Id, 3, 0, 0, P1.Value, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0UL, GrappleNet.Assignment(peer, player, null));
        Assert.Equal(0UL, GrappleNet.Assignment(peer, player, raw with { Handle = 128 }));
        Assert.Equal(0UL, GrappleNet.Assignment(peer, player, raw with { Peer = 9 }));
        Assert.Equal(0UL, GrappleNet.Assignment(peer, player, raw with { State = 1 }));
        Assert.Equal(0UL, GrappleNet.Assignment(peer, player, raw with { Entity = 0 }));

        PlayerSlotRaw? slot = null;
        var hs = new GrappleHandshake(p => GrappleNet.Assignment(p, player, slot));
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        Assert.False(hs.FromClient(peer, request));
        Assert.Null(hs.Snapshot([peer]).Reply(peer, request));
        slot = raw;
        Assert.False(hs.FromClient(peer, request));
        Assert.True(hs.FromClient(peer, request with { Seq = 2 }));
        _world.Peers = hs.Snapshot([peer]);
        using var x = Sub(Mod("a", 505), "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        player = player with { JoinedStep = 24 };
        hs.ValidateAssignments();
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Null(hs.Snapshot([peer]).Reply(peer, request));
        Assert.True(hs.FromClient(peer, request with { Seq = 3 }));
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        slot = null;
        hs.ValidateAssignments();
        slot = raw;
        hs.ValidateAssignments();
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.False(hs.FromClient(peer, request with { Seq = 3 }));
    }

    [Fact]
    public void AuthorityCannotAcknowledgeAConflictedSlotForPrediction()
    {
        var hs = Handshake();
        var matched = Peer(6, P1.Value);
        var other = Peer(7, P1.Value);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        var declaration = new GrappleHello(1, 8, 1, request.Regs);
        Assert.True(hs.FromClient(matched, request));
        var published = hs.Snapshot([matched, other]);
        Assert.Empty(published.ByPlayer);
        Assert.True(published.SameConnections([matched, other]));
        Assert.False(published.SameConnections([matched]));
        Assert.False(published.SameConnections([matched, Peer(7, P1.Value)]));
        Assert.Null(published.Reply(matched, declaration));
        other.State = NetPeerState.Closed;
        published = hs.Snapshot([matched, other]);
        Assert.NotNull(published.Reply(matched, declaration));
        other.State = NetPeerState.Ready;
        Assert.Null(published.Reply(matched, declaration));
    }

    // ---- decisions ----

    [Fact]
    public void WithoutSubscribersTheGameAnswersAndNothingIsLinked()
    {
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));
        Assert.Equal(0, _world.Sets);
        Assert.Empty(GrappleTargets.Subscriptions);
    }

    [Fact]
    public void FirstSubscriptionLinksAndTheLastUnlinks()
    {
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        var a = Mod("a", 11);
        var b = Mod("b", 12);
        var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Equal((1, 0, true), (_world.Sets, _world.Clears, _world.Linked));
        var y = Sub(b, "y", _ => GrappleDecision.Reject);
        Assert.Equal(1, _world.Sets);
        x.Dispose();
        Assert.True(_world.Linked);
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        y.Dispose();
        y.Dispose();  // twice: no-op
        Assert.Equal((1, 1, false), (_world.Sets, _world.Clears, _world.Linked));
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));
    }

    [Fact]
    public void TwoModsTheLastExplicitAnswerWinsAndOriginalKeepsTheOneBefore()
    {
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        var a = Mod("a", 21);
        var b = Mod("b", 22);
        var answerA = GrappleDecision.Accept;
        var answerB = GrappleDecision.Original;
        var order = new List<string>();
        using var x = Sub(a, "x", c => { order.Add("a"); return answerA; });
        using var y = Sub(b, "y", c => { order.Add("b"); return answerB; });
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        Assert.Equal(["a", "b"], order);
        answerB = GrappleDecision.Reject;
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        answerA = GrappleDecision.Reject;
        answerB = GrappleDecision.Accept;
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        answerA = GrappleDecision.Original;
        answerB = (GrappleDecision)77;  // not a decision: counts as Original
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
    }

    [Fact]
    public void OneModsSubscriptionsRunInTheOrderItMadeThem()
    {
        _world.Peers = Clients((P1, [Reg("a/one"), Reg("a/two")]));
        var a = Mod("a", 23);
        var order = new List<string>();
        using var two = Sub(a, "two", _ => { order.Add("two"); return GrappleDecision.Reject; });
        using var one = Sub(a, "one", _ => { order.Add("one"); return GrappleDecision.Accept; });
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf, original: false));
        Assert.Equal(["two", "one"], order);
    }

    [Fact]
    public void TheCandidateCarriesTheGamesFacts()
    {
        _world.Peers = Clients((P1, [Reg("a/x", requires: GrappleFacts.FlyingEnemy)]));
        var seen = new List<GrappleCandidate>();
        using var x = Sub(Mod("a", 24), "x", c => { seen.Add(c); return GrappleDecision.Original; }, GrappleFacts.FlyingEnemy);
        Ask(P1, Wolf, original: true, flyingEnemy: false);
        Ask(P1, Bat, original: false, flyingEnemy: true);
        Assert.Equal(2, seen.Count);
        Assert.Equal((P1, Wolf, true, true, (bool?)false), (seen[0].Player, seen[0].Target, seen[0].Original, seen[0].HasPullAnchor, seen[0].FlyingEnemy));
        Assert.Equal((Bat, false, (bool?)true), (seen[1].Target, seen[1].Original, seen[1].FlyingEnemy));
        Assert.All(seen, c => Assert.Equal(GrappleFacts.FlyingEnemy, c.Facts));
        Assert.All(seen, c => Assert.False(string.IsNullOrWhiteSpace(c.DisplayName)));
    }

    [Fact]
    public void AThrowingSubscriberKeepsTheGamesAnswerAndIsLoggedOnce()
    {
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        var a = Mod("a", 31);
        using var x = Sub(Mod("b", 32), "y", _ => throw new InvalidOperationException("boom"));
        using var y = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Single(_logs, l => l.Level == LogLevel.Error && l.Text.Contains("boom") && l.Owner == 32);
    }

    [Fact]
    public void AThrowingLastSubscriberVoidsEarlierRejections()
    {
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        using var x = Sub(Mod("a", 33), "x", _ => GrappleDecision.Reject);
        using var y = Sub(Mod("b", 34), "y", _ => throw new InvalidOperationException("late"));
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));
    }

    [Fact]
    public void AMissingRequiredFactSkipsTheSubscriber()
    {
        _world.Peers = Clients((P1, [Reg("a/x", requires: GrappleFacts.FlyingEnemy, supplied: GrappleFacts.None), Reg("a/y", requires: GrappleFacts.FlyingEnemy)]));
        var a = Mod("a", 35);
        var asked = 0;
        using var x = Sub(a, "x", _ => { asked++; return GrappleDecision.Accept; }, GrappleFacts.FlyingEnemy);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Equal(0, asked);
        using var y = Sub(a, "y", _ => GrappleDecision.Reject, GrappleFacts.FlyingEnemy);
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(0, asked);
        Assert.Contains("0 of 1", Readiness(a, "x").Reason);
    }

    [Fact]
    public void AnUnknownPlayerOrTargetKeepsTheGamesAnswer()
    {
        _world.Peers = Clients((P1, [Reg("a/x")]));
        var asked = 0;
        using var x = Sub(Mod("a", 36), "x", _ => { asked++; return GrappleDecision.Reject; });
        Assert.Equal(GrappleDecision.Original, Ask(EntityId.None, Wolf, original: true));
        Assert.Equal(GrappleDecision.Original, Ask(P1, EntityId.None, original: true));
        Assert.Equal(0, asked);
    }

    // ---- roles and the handshake's rule ----

    [Fact]
    public void ADedicatedServerAsksOnlyForPlayersWhoseClientsMatch()
    {
        _world.Role = ClientState.DedicatedServer;
        _world.Peers = Clients(
            (P1, [Reg("a/x")]),
            (P2, [Reg("a/x", revision: "2")]),                                   // another revision
            (P3, [Reg("a/x", requires: GrappleFacts.FlyingEnemy)]));               // other facts
        var askedFor = new List<EntityId>();
        using var x = Sub(Mod("a", 41), "x", c => { askedFor.Add(c.Player); return GrappleDecision.Accept; });
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        Assert.Equal(GrappleDecision.Original, Ask(P3, Wolf));
        Assert.Equal(GrappleDecision.Original, Ask(new EntityId(9), Wolf));  // no client declared anything (vanilla)
        Assert.Equal([P1], askedFor);
    }

    [Fact]
    public void AClientThatDoesNotSupplyARequiredFactIsUnmatched()
    {
        _world.Peers = Clients((P1, [Reg("a/x", requires: GrappleFacts.FlyingEnemy, supplied: GrappleFacts.None)]));
        using var x = Sub(Mod("a", 42), "x", _ => GrappleDecision.Accept, GrappleFacts.FlyingEnemy);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
    }

    [Fact]
    public void AHostAsksForItsOwnPlayerWithoutAPeerAndForOthersOnlyWhenTheyMatch()
    {
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        _world.Peers = Clients((P2, [Reg("a/x")]));
        var askedFor = new List<EntityId>();
        var a = Mod("a", 43);
        using var x = Sub(a, "x", c => { askedFor.Add(c.Player); return GrappleDecision.Reject; });
        // the host's own player: the server world and the client world's prediction both ask (local acknowledgement)
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(GrappleDecision.Reject, Ask(P2, Wolf, original: true));
        Assert.Equal(GrappleDecision.Original, Ask(P3, Wolf, original: true));
        Assert.Equal([P1, P1, P2], askedFor);
        Assert.True(Readiness(a, "x").Ready);
    }

    [Fact]
    public void AJoinedClientPredictsOnlyWhenTheServerDeclaredTheSameRegistration()
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P2;
        var a = Mod("a", 44);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));  // nothing from the server yet
        Assert.Contains("declared no registration", Readiness(a, "x").Reason);
        _world.Peers = Server(Reg("a/x", revision: "0"));
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        Assert.Contains("revision \"0\"", Readiness(a, "x").Reason);
        _world.Peers = Server(Reg("a/x", requires: GrappleFacts.FlyingEnemy));
        Assert.Contains("the server requires Flying enemy", Readiness(a, "x").Reason);
        _world.Peers = Server(Reg("a/x"));
        Assert.Equal(GrappleDecision.Accept, Ask(P2, Wolf));
        var r = Readiness(a, "x");
        Assert.True(r.Ready);
        Assert.Equal((GrappleFacts.None, GrappleFacts.None, GrappleFacts.None), (r.Local, r.Authority, r.Matched));
    }

    [Fact]
    public void JoinedClientReadinessReportsTheFactsBothSidesSupply()
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P1;
        var a = Mod("a", 45);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept, GrappleFacts.FlyingEnemy);
        _world.Peers = Server(Reg("a/x", requires: GrappleFacts.FlyingEnemy, supplied: GrappleFacts.None));
        var r = Readiness(a, "x");
        Assert.False(r.Ready);
        Assert.Equal((GrappleFacts.FlyingEnemy, GrappleFacts.None, GrappleFacts.None), (r.Local, r.Authority, r.Matched));
        Assert.Contains("lacks Flying enemy", r.Reason);
        _world.Peers = Server(Reg("a/x", requires: GrappleFacts.FlyingEnemy));
        r = Readiness(a, "x");
        Assert.True(r.Ready);
        Assert.Equal((GrappleFacts.FlyingEnemy, GrappleFacts.FlyingEnemy, GrappleFacts.FlyingEnemy), (r.Local, r.Authority, r.Matched));
    }

    [Fact]
    public void TheMenuAsksNoOneAndReadinessSaysWhy()
    {
        _world.Role = ClientState.Menu;
        _world.Peers = Clients((P1, [Reg("a/x")]));
        var a = Mod("a", 46);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        var r = Readiness(a, "x");
        Assert.False(r.Ready);
        Assert.Contains("No world runs", r.Reason);
        Assert.Contains("No live subscription", Readiness(a, "nope").Reason);
        Assert.False(string.IsNullOrWhiteSpace(Readiness(a, "").DisplayName));
    }

    [Fact]
    public void AuthorityReadinessCountsTheMatchingClients()
    {
        _world.Peers = Clients((P1, [Reg("a/x")]), (P2, []), (P3, [Reg("a/x", revision: "9")]));
        var a = Mod("a", 47);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        var r = Readiness(a, "x");
        Assert.True(r.Ready);
        Assert.Contains("1 of 3", r.Reason);
    }

    [Fact]
    public void ReadinessDropsClosedConnectionsBeforeTheNextPublishedSnapshot()
    {
        var hs = Handshake();
        var peer = Peer(6, P1.Value);
        var vanilla = Peer(7, P2.Value);
        vanilla.State = NetPeerState.Vanilla;
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 7, 1, [Reg("a/x")])));
        _world.Peers = hs.Snapshot([peer, vanilla]);
        var a = Mod("a", 411);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Contains("1 of 2", Readiness(a, "x").Reason);
        peer.State = NetPeerState.Closed;
        Assert.Contains("0 of 1", Readiness(a, "x").Reason);
        vanilla.State = NetPeerState.Closed;
        Assert.Equal(0, _world.Peers.Connected);
    }

    [Fact]
    public void RemoteRequiresThisClientsKnownPlayerAndALiveLink()
    {
        _world.Role = ClientState.Remote;
        using var rule = Sub(Mod("a", 37), "x", _ => GrappleDecision.Accept);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        _world.LocalPlayer = P1;
        _world.Peers = Server(Reg("a/x"));
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        _world.State = GrappleNative.StateFailed;
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
    }

    [Fact]
    public void AFailedRuleVoidsTheCandidateEvenWhenAnotherModAccepts()
    {
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        using var a = Sub(Mod("a", 38), "x", _ => GrappleDecision.Accept);
        using var b = Sub(Mod("b", 39), "y", _ => throw new InvalidOperationException("offline"));
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
    }

    [Fact]
    public void DuplicateKeysAndUnknownFactBitsCannotEstablishReadiness()
    {
        var hs = Handshake();
        Assert.False(hs.FromClient(Peer(5, P1.Value), new GrappleHello(1, 1, 1, [Reg("a/x"), Reg("a/x", "2")])));
        var link = Peer(NetNative.PeerServer);
        hs.Request(link, new GrappleHello(1, 3, 1, []), P1);
        Assert.False(hs.FromServer(link, new GrappleHello(1, 1, 1, [Reg("a/x", supplied: (GrappleFacts)255)], 3, 1)));
    }

    [Fact]
    public void ThePredictionFoldsMatchingRulesInAuthorityOrder()
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P1;
        _world.Peers = Server(Reg("b/y"), Reg("a/x"));
        using var a = Sub(Mod("a", 48), "x", _ => GrappleDecision.Accept);
        using var b = Sub(Mod("b", 49), "y", _ => GrappleDecision.Reject);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Fact]
    public void PredictionUsesOnlyTheAcknowledgedSubsetInServerOrder()
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P1;
        var mod = Mod("a", 101);
        using var x = Sub(mod, "x", _ => GrappleDecision.Accept);
        using var y = Sub(mod, "y", _ => GrappleDecision.Reject);
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        // The second subscription was added while the reply to the first was in flight.
        hs.Request(link, new GrappleHello(1, 7, 1, [Reg("a/x")]), P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, [Reg("a/x"), Reg("a/y")], 7, 1)));
        _world.Peers = hs.Snapshot([]);
        Assert.True(Readiness(mod, "x").Ready);
        Assert.False(Readiness(mod, "y").Ready);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Fact]
    public void UnloadingRulesStopAdvertisingBeforeRetirement()
    {
        var mod = Mod("a", 102);
        using var sub = Sub(mod, "x", _ => GrappleDecision.Accept);
        var changes = 0;
        void Changed() => changes++;
        GrappleTargets.Changed += Changed;
        try
        {
            Assert.Null(mod.BeginUnload());
            Assert.False(Readiness(mod, "x").Ready);
            Assert.Empty(GrappleNet.Declaration(1, 2).Regs);
            Assert.Equal(1, changes);
        }
        finally { GrappleTargets.Changed -= Changed; }
    }

    [Fact]
    public void RetryingARequestRetainsTheServersSessionAndSequence()
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.Request(link, request, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 10, request.Regs, 7, 1)));
        hs.Request(link, request with { Seq = 2 }, P1);
        hs.Request(link, request with { Seq = 3 }, P1);
        Assert.False(hs.FromServer(link, new GrappleHello(1, 9, 11, request.Regs, 7, 3)));
        Assert.False(hs.FromServer(link, new GrappleHello(1, 8, 9, request.Regs, 7, 3)));
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 11, request.Regs, 7, 3)));
    }

    [Fact]
    public void AnAlreadyPublishedMatchExpiresWithoutAnotherServiceTick()
    {
        long now = 1;
        var hs = Handshake(() => now);
        var peer = Peer(5, P1.Value);
        using var sub = Sub(Mod("a", 103), "x", _ => GrappleDecision.Accept);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 2, 1, [Reg("a/x")])));
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        now += GrappleHandshake.RenewMs * 3;
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
    }

    [Fact]
    public void ADelayedRenewalCannotExtendAnExpiredPrediction()
    {
        long now = 1;
        var hs = Handshake(() => now);
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        hs.Request(link, request, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, request.Regs, 7, 1)));
        var published = hs.Snapshot([]);
        Assert.NotNull(published.Server);
        now += GrappleHandshake.RenewMs * 3;
        Assert.Null(published.Server);
        hs.Request(link, request with { Seq = 2 }, P1);
        Assert.Null(hs.Snapshot([]).Server);
    }

    [Fact]
    public void ADeclarationDoesNotMoveToADifferentPlayerOnTheSameConnection()
    {
        var hs = Handshake();
        var peer = Peer(6, P1.Value);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        Assert.True(hs.FromClient(peer, request));
        Assert.Single(hs.Snapshot([peer]).ByPlayer);
        peer.Player = P2;
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        Assert.False(hs.FromClient(peer, request));
        Assert.True(hs.FromClient(peer, request with { Seq = 2 }));
        Assert.True(hs.Snapshot([peer]).ByPlayer.ContainsKey(P2.Value));
    }

    private sealed class BrokenException : Exception
    {
        public override string Message => throw new InvalidOperationException("cannot format");
    }

    [Fact]
    public void EvenAnExceptionWhoseMessageThrowsKeepsTheGameAnswer()
    {
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        using var a = Sub(Mod("a", 110), "x", _ => GrappleDecision.Accept);
        using var b = Sub(Mod("b", 111), "y", _ => throw new BrokenException());
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Null(ModContext.CurrentMod);
    }

    [Fact]
    public void InvalidatingClientPredictionKeepsTheHostsOtherMatches()
    {
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        using var x = Sub(Mod("a", 301), "x", _ => GrappleDecision.Accept);
        var hs = Handshake();
        hs.Worlds(7, 8);
        var peer = Peer(6, P2.Value);
        var link = Peer(NetNative.PeerServer);
        var hello = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        Assert.True(hs.FromClient(peer, hello));
        hs.Request(link, hello, P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 8, 1, hello.Regs, 7, 1)));
        GrappleTargets.Publish(hs.Snapshot([peer]));
        Assert.NotNull(GrappleTargets.Published.Server);

        GrappleNet.Invalidate();
        _world.Peers = GrappleTargets.Published.ForWorld(ClientState.Hosting, 7, 8);
        Assert.Null(_world.Peers.Server);
        Assert.Equal(GrappleDecision.Accept, Ask(P2, Wolf));
        peer.State = NetPeerState.Closed;
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
    }

    // ---- the handshake ----

    [Fact]
    public void HandshakeEveryJoinOrderEndsMatched()
    {
        var regs = new[] { Reg("a/x") };
        // (a) the hello before the player has an id, (b) after, (c) the player id first then a re-sent hello
        foreach (var order in new[] { "hello-then-id", "id-then-hello", "both-twice" })
        {
            var hs = Handshake();
            var peer = Peer(5, P1.Value);
            GrapplePeers snap;
            switch (order)
            {
                case "hello-then-id":
                    peer.Player = EntityId.None;
                    Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, regs)));
                    Assert.Empty(hs.Snapshot([peer]).ByPlayer);
                    peer.Player = P1;
                    Assert.Empty(hs.Snapshot([peer]).ByPlayer);
                    Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, regs)));
                    Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 2, regs))); // normal unanswered retry
                    snap = hs.Snapshot([peer]);
                    break;
                case "id-then-hello":
                    Assert.Empty(hs.Snapshot([peer]).ByPlayer);
                    Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 1, regs)));
                    snap = hs.Snapshot([peer]);
                    break;
                default:
                    Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 1, regs)));
                    Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, regs)));  // the same again: stale, kept
                    snap = hs.Snapshot([peer]);
                    break;
            }
            Assert.True(snap.ByPlayer.ContainsKey(P1.Value), order);
            Assert.Equal(1, snap.Connected);
        }
    }

    [Fact]
    public void HandshakeAStaleDeclarationIsDroppedAndANewSessionIsTaken()
    {
        var hs = Handshake();
        var peer = Peer(5, 1);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 3, [Reg("a/x", revision: "2")])));
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 2, [Reg("a/x", revision: "1")])));  // late, older
        Assert.Equal("2", hs.Snapshot([peer]).ByPlayer[1][0].Revision);
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 2, 1, []))); // another session cannot replace a live connection
        hs.Snapshot([]);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 2, 1, [])));  // the client restarted: its own new session
        Assert.Empty(hs.Snapshot([peer]).ByPlayer[1]);
        // the server side of a client
        var link = Peer(NetNative.PeerServer);
        hs.Request(link, new GrappleHello(1, 7, 1, []), P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 50, 10, [Reg("a/x")], 7, 1)));
        Assert.False(hs.FromServer(link, new GrappleHello(1, 50, 9, [], 7, 1)));
        Assert.Single(hs.Snapshot([]).Server!);
        Assert.False(hs.FromServer(link, new GrappleHello(1, 51, 1, [], 7, 1)));
        hs.ForgetServer();
        hs.Request(link, new GrappleHello(1, 7, 1, []), P1);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 51, 1, [], 7, 1)));  // another server (session): taken
        Assert.Empty(hs.Snapshot([]).Server!);
    }

    [Fact]
    public void HandshakeRefusesMalformedDeclarations()
    {
        var hs = Handshake();
        var peer = Peer(5, 1);
        Assert.False(hs.FromClient(peer, null));
        Assert.False(hs.FromClient(peer, new GrappleHello(2, 1, 1, [])));  // another format
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, null!)));
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, [new GrappleReg("", "1", 0, 0)])));
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, [new GrappleReg("a/x", "bad revision", 0, 0)])));
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, Enumerable.Repeat(Reg("a/x"), 257).ToArray())));
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, [null!])));
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 1, Enumerable.Range(0, 257).Select(i => Reg($"a/{i}")).ToArray())));
    }

    [Fact]
    public void HandshakeAGoneConnectionLosesItsDeclarationAndAReusedSlotStartsUnmatched()
    {
        var hs = Handshake();
        var peer = Peer(5, 1);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 1, [Reg("a/x")])));
        Assert.True(hs.Snapshot([peer]).ByPlayer.ContainsKey(1));
        // player 1 leaves; another connection gets the same player slot and has not declared yet
        var next = Peer(5, 1); // same machine handle, new connection, no intervening empty snapshot
        var after = hs.Snapshot([next]);
        Assert.False(after.ByPlayer.ContainsKey(1));
        Assert.Equal(1, after.Connected);
        // the old connection does not come back from the dead
        Assert.False(hs.Snapshot([next, Peer(7, 2)]).ByPlayer.ContainsKey(1));
        Assert.True(hs.FromClient(next, new GrappleHello(1, 3, 1, [Reg("a/x")])));
        Assert.True(hs.Snapshot([next]).ByPlayer.ContainsKey(1));
    }

    [Fact]
    public void JoinedPredictionRequiresAnEchoForThisConnectionAndDeclaration()
    {
        var host = Handshake();
        var joined = Handshake();
        var link = Peer(NetNative.PeerServer);
        var peer = Peer(8, P2.Value);
        var request = new GrappleHello(1, 2, 1, [Reg("a/x")]);
        var declaration = new GrappleHello(1, 4, 8, [Reg("a/x")]);
        joined.Request(link, request, P2);
        Assert.Null(host.Snapshot([peer]).Reply(peer, declaration));
        Assert.False(joined.FromServer(link, declaration));
        Assert.True(host.FromClient(peer, request));
        var reply = Assert.IsType<GrappleHello>(host.Snapshot([peer]).Reply(peer, declaration));
        Assert.False(joined.FromServer(Peer(NetNative.PeerServer), reply));
        Assert.True(joined.FromServer(link, reply));
        Assert.True(joined.Acknowledged(link));
        joined.Request(link, request with { Seq = 2, Regs = [] }, P2);
        Assert.Null(joined.Snapshot([]).Server);
        Assert.False(joined.FromServer(link, reply with { Seq = 9 }));
        joined.Worlds(0, 2);
        Assert.False(joined.FromServer(link, reply with { Seq = 10, AckSeq = 2 }));
    }

    [Fact]
    public void LostRenewalsExpireAndAnOlderDeclarationCannotRestoreTheMatch()
    {
        long now = 1;
        var hs = Handshake(() => now);
        var peer = Peer(8, P2.Value);
        var registration = new GrappleHello(1, 8, 7, [Reg("a/x")]);
        var reply = new GrappleHello(1, 7, 8, [Reg("a/x")]);
        Assert.True(hs.FromClient(peer, registration));
        Assert.Single(hs.Snapshot([peer]).ByPlayer);
        now += GrappleHandshake.RenewMs * 3;
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        Assert.Null(hs.Snapshot([peer]).Reply(peer, reply));
        Assert.False(hs.FromClient(peer, registration));
        Assert.True(hs.FromClient(peer, registration with { Seq = 8 }));
        Assert.Single(hs.Snapshot([peer]).ByPlayer);
    }

    [Fact]
    public void APaddedChannelRoundTripPreservesTheAcknowledgementAndAuthorityOrder()
    {
        var channel = new NetChannel(GrappleNet.ChannelName, "1", false, null, 0).RegisterJson<GrappleHello>();
        var codec = channel.ByType[typeof(GrappleHello)];
        GrappleHello Send(GrappleHello message)
        {
            var writer = new NetWriter();
            codec.Encode(message, writer);
            byte[] body = [.. writer.WrittenSpan, 0, 0, 0];
            return Assert.IsType<GrappleHello>(codec.Decode(body));
        }
        var peer = Peer(8, P2.Value);
        var link = Peer(NetNative.PeerServer);
        var server = Handshake();
        var client = Handshake();
        var rule = Reg("a/x", "sha256:" + new string('c', 64));
        var request = new GrappleHello(1, 8, 3, [rule, Reg("b/y")]);
        var declaration = new GrappleHello(1, 7, 5, [Reg("b/y"), rule]);
        client.Request(link, request, P2);
        Assert.True(server.FromClient(peer, Send(request)));
        Assert.True(client.FromServer(link, Send(server.Snapshot([peer]).Reply(peer, declaration)!)));
        Assert.Equal(declaration.Regs, client.Snapshot([]).Server);
        client.Request(link, request with { Seq = 4 }, P2);
        Assert.Equal(declaration.Regs, client.Snapshot([]).Server); // identical renewal in flight
        client.Request(link, request with { Seq = 5 }, P2);
        Assert.Null(client.Snapshot([]).Server); // missed reply
    }

    [Fact]
    public void APublishedMatchStopsAtDisconnectSlotReassignmentChannelLossOrWorldChange()
    {
        var hs = Handshake();
        hs.Worlds(1, 2);
        var peer = Peer(8, P2.Value);
        Assert.True(hs.FromClient(peer, new GrappleHello(1, 1, 1, [Reg("a/x")])));
        using var sub = Sub(Mod("a", 55), "x", _ => GrappleDecision.Accept);
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P2, Wolf));
        peer.Player = P1;
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        peer.Player = P2;
        peer.Channels = new();
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        peer.Channels = new() { [GrappleNet.ChannelName] = 1 };
        Assert.Empty(hs.Snapshot([peer, Peer(9, P2.Value)]).ByPlayer);
        Assert.Same(GrapplePeers.Empty, _world.Peers.ForWorld(ClientState.Hosting, 2, 2));
        hs.Worlds(2, 2);
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        Assert.False(hs.FromClient(peer, new GrappleHello(1, 1, 1, [Reg("a/x")])));
        peer.State = NetPeerState.Closed;
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
    }

    [Fact]
    public void AConflictingLivePlayerAssignmentCannotUseTheOtherConnectionsMatch()
    {
        var hs = Handshake();
        var matched = Peer(6, P1.Value);
        var other = Peer(7, P2.Value);
        var a = Mod("a", 410);
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.True(hs.FromClient(matched, new GrappleHello(1, 7, 1, [Reg("a/x")])));
        _world.Peers = hs.Snapshot([matched, other]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        other.Player = P1;
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Contains("0 of 2", Readiness(a, "x").Reason);
        _world.Peers = hs.Snapshot([matched, other]);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        other.State = NetPeerState.Closed;
        _world.Peers = hs.Snapshot([matched, other]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWorkerObservingAssignmentOrChannelLossRevokesTheDeclaration(bool reassigned)
    {
        var hs = Handshake();
        using var x = Sub(Mod("a", 303), "x", _ => GrappleDecision.Accept);
        var peer = Peer(8, P1.Value);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        Assert.True(hs.FromClient(peer, request));
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        if (reassigned) peer.Player = P2;
        else peer.Channels = new();
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        peer.Player = P1;
        peer.Channels = new() { [GrappleNet.ChannelName] = 1 };
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Empty(hs.Snapshot([peer]).ByPlayer);
        Assert.Null(hs.Snapshot([peer]).Reply(peer, request));
        Assert.False(hs.FromClient(peer, request));
        Assert.True(hs.FromClient(peer, request with { Seq = 2 }));
        _world.Peers = hs.Snapshot([peer]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Fact]
    public void LeavingEndsPublishedMatchesEvenBeforeTheConnectionDisappears()
    {
        var hs = Handshake();
        using var x = Sub(Mod("a", 306), "x", _ => GrappleDecision.Accept);
        var first = Peer(8, P1.Value);
        var other = Peer(9, P2.Value);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        Assert.True(hs.FromClient(first, request));
        Assert.True(hs.FromClient(other, request));
        _world.Peers = hs.Snapshot([first, other]);
        hs.PlayerLeft(P1);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Equal(GrappleDecision.Accept, Ask(P2, Wolf));
        Assert.False(hs.FromClient(first, request));
        Assert.Null(hs.Snapshot([first, other]).Reply(first, request));
        Assert.True(hs.FromClient(first, request with { Seq = 2 }));
        _world.Peers = hs.Snapshot([first, other]);
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        hs.Worlds(2, 1);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
    }

    [Fact]
    public void AJoinedAcknowledgementCannotFollowAReassignedLocalPlayer()
    {
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P1;
        var mod = Mod("a", 302);
        using var x = Sub(mod, "x", _ => GrappleDecision.Accept);
        _world.Peers = Server(Reg("a/x"));
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
        _world.LocalPlayer = P2;
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf));
        Assert.False(Readiness(mod, "x").Ready);
        _world.LocalPlayer = P1;
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));
        _world.Peers = Server(Reg("a/x"));
        Assert.True(Readiness(mod, "x").Ready);
    }

    [Fact]
    public void AnInflightEchoCannotAcknowledgeAReplacementPlayer()
    {
        var hs = Handshake();
        var link = Peer(NetNative.PeerServer);
        var request = new GrappleHello(1, 7, 1, [Reg("a/x")]);
        var reply = new GrappleHello(1, 8, 1, request.Regs, 7, 1);
        hs.Worlds(0, 1, P1);
        hs.Request(link, request, P1);
        hs.Worlds(0, 1, P2);
        Assert.False(hs.FromServer(link, reply));
        hs.Request(link, request with { Seq = 2 }, P2);
        Assert.True(hs.FromServer(link, reply with { AckSeq = 2 }));
        var published = hs.Snapshot([]);
        Assert.NotNull(published.ForServer(link).ForLocal(P2).Server);
        Assert.Null(published.ForLocal(EntityId.None).Server);
        Assert.Null(published.ForLocal(P2).Server);
        Assert.False(hs.HasRequest(link));
    }

    [Fact]
    public void RetirementDuringFirstLinkCannotLeaveADeadSubscription()
    {
        var mod = Mod("a", 304);
        _world.OnLink = mod.Retire;
        Assert.Throws<InvalidOperationException>(() => Sub(mod, "x", _ => GrappleDecision.Accept));
        Assert.Empty(GrappleTargets.Subscriptions);
        Assert.False(_world.Linked);
        _world.OnLink = null;
        using var replacement = Sub(Mod("a", 305), "x", _ => GrappleDecision.Accept);
        Assert.True(_world.Linked);
    }

    [Fact]
    public void SessionsMenuHostAMenuJoinHostBThenAStartClean()
    {
        // one process: what each session declared never decides for the next
        var hs = Handshake();
        var a = Mod("a", 51);
        var askedFor = new List<(ClientState, EntityId)>();
        using var x = Sub(a, "x", c => { askedFor.Add((_world.Role, c.Player)); return GrappleDecision.Reject; });

        // menu
        _world.Role = ClientState.Menu;
        _world.Peers = hs.Snapshot([]);
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));

        // host A: player 1 is the host, a matched client joins as player 2
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        var first = Peer(10, P2.Value);
        Assert.True(hs.FromClient(first, new GrappleHello(1, 100, 1, [Reg("a/x")])));
        _world.Peers = hs.Snapshot([first]);
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(GrappleDecision.Reject, Ask(P2, Wolf, original: true));

        // back to the menu: the clients are gone
        _world.Role = ClientState.Menu;
        _world.LocalPlayer = EntityId.None;
        _world.Peers = hs.Snapshot([]);
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf, original: true));

        // join a server that never declared: the prediction keeps the game's answer
        _world.Role = ClientState.Remote;
        _world.LocalPlayer = P3;
        _world.Peers = hs.Snapshot([]);
        Assert.Equal(GrappleDecision.Original, Ask(P3, Wolf, original: true));
        // it declares, then the connection ends (Disconnected)
        var link = Peer(NetNative.PeerServer);
        hs.Request(link, GrappleNet.Declaration(8, 1), P3);
        Assert.True(hs.FromServer(link, new GrappleHello(1, 200, 40, [Reg("a/x")], 8, 1)));
        _world.Peers = hs.Snapshot([]);
        Assert.Equal(GrappleDecision.Reject, Ask(P3, Wolf, original: true));
        hs.ForgetServer();

        // host B: the joined server's declaration does not count here; player 2 is someone else now
        _world.Role = ClientState.Hosting;
        _world.LocalPlayer = P1;
        _world.Peers = hs.Snapshot([Peer(11, P2.Value)]);
        Assert.Null(_world.Peers.Server);
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf, original: true));
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));

        // and A again: the earlier client of A (connection 10) is not remembered
        var again = Peer(12, P2.Value);
        _world.Peers = hs.Snapshot([again]);
        Assert.Equal(GrappleDecision.Original, Ask(P2, Wolf, original: true));
        Assert.True(hs.FromClient(again, new GrappleHello(1, 100, 2, [Reg("a/x")])));
        _world.Peers = hs.Snapshot([again]);
        Assert.Equal(GrappleDecision.Reject, Ask(P2, Wolf, original: true));

        Assert.Equal(
            [(ClientState.Hosting, P1), (ClientState.Hosting, P2), (ClientState.Remote, P3), (ClientState.Hosting, P1), (ClientState.Hosting, P2)],
            askedFor);
    }

    [Fact]
    public void TheDeclarationListsLiveRegistrationsOnlyWhileTheLinkIsUsable()
    {
        var a = Mod("a", 52);
        var x = Sub(a, "x", _ => GrappleDecision.Accept, GrappleFacts.FlyingEnemy, revision: "r1");
        using var y = Sub(a, "y", _ => GrappleDecision.Accept);
        var hello = GrappleNet.Declaration(77, 3);
        Assert.Equal((1, 77L, 3L), (hello.Format, hello.Session, hello.Seq));
        Assert.Equal([Reg("a/x", "r1", GrappleFacts.FlyingEnemy), Reg("a/y")], hello.Regs);
        x.Dispose();
        Assert.Equal([Reg("a/y")], GrappleNet.Declaration(77, 4).Regs);
        _world.State = GrappleNative.StateFailed;
        Assert.Empty(GrappleNet.Declaration(77, 5).Regs);
    }

    [Fact]
    public void ChangesAreAnnounced()
    {
        var changes = 0;
        void Count() => changes++;
        GrappleTargets.Changed += Count;
        try
        {
            var x = Sub(Mod("a", 53), "x", _ => GrappleDecision.Accept);
            x.Dispose();
            Assert.Equal(2, changes);
        }
        finally { GrappleTargets.Changed -= Count; }
    }

    // ---- lifetime, nesting ----

    [Fact]
    public void UnloadClosesAdmissionAndRetireRemovesEverySubscription()
    {
        _world.Peers = Clients((P1, [Reg("u/x"), Reg("u/y")]));
        var mod = Mod("u", 61);
        var asked = 0;
        Sub(mod, "x", _ => { asked++; return GrappleDecision.Reject; });
        Sub(mod, "y", _ => { asked++; return GrappleDecision.Reject; });
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(2, asked);
        Assert.Null(mod.BeginUnload());
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));
        Assert.Equal(2, asked);
        Assert.Throws<InvalidOperationException>(() => Sub(mod, "z", _ => GrappleDecision.Accept));
        mod.Retire();
        Assert.Empty(GrappleTargets.Subscriptions);
        Assert.False(_world.Linked);
    }

    [Fact]
    public void AnInflightCallbackDefersTheUnloadUntilItReturns()
    {
        _world.Peers = Clients((P1, [Reg("u/x")]));
        var mod = Mod("u", 62);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Sub(mod, "x", _ =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return GrappleDecision.Accept;
        });
        var result = GrappleDecision.Original;
        var worker = new Thread(() => result = Ask(P1, Wolf)) { IsBackground = true };
        worker.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Contains("kiln.gameplay.grapple", mod.BeginUnload());
            Assert.Contains("kiln.gameplay.grapple", mod.UnloadWaitsFor());
            Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf));  // closed: a new call does not enter
        }
        finally
        {
            release.Set();
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(GrappleDecision.Accept, result);
        Assert.Null(mod.UnloadWaitsFor());
        mod.Retire();
        Assert.Empty(GrappleTargets.Subscriptions);
    }

    [Fact]
    public void ACallbackThatDisposesItselfFinishesAndIsNotAskedAgain()
    {
        _world.Peers = Clients((P1, [Reg("a/x")]));
        var asked = 0;
        IDisposable? self = null;
        self = Sub(Mod("a", 63), "x", _ =>
        {
            asked++;
            self!.Dispose();
            return GrappleDecision.Reject;
        });
        Assert.Equal(GrappleDecision.Reject, Ask(P1, Wolf, original: true));
        Assert.Equal(GrappleDecision.Original, Ask(P1, Wolf, original: true));
        Assert.Equal(1, asked);
        Assert.False(_world.Linked);
    }

    [Fact]
    public void NestedCallsSeeTheirOwnModAndRestoreTheCallers()
    {
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        var a = Mod("a", 71);
        var b = Mod("b", 72);
        var outer = Mod("outer", 73);
        var seen = new List<(string, string?)>();
        var depth = 0;
        using var x = Sub(a, "x", c =>
        {
            seen.Add(("a-before", ModContext.CurrentMod?.Info.Id));
            if (depth++ == 0)
            {
                // the game's targeting runs again on this thread (another world, or a mod that asks Kiln)
                var inner = Ask(P1, Bat);
                seen.Add(("inner=" + inner, ModContext.CurrentMod?.Info.Id));
            }
            seen.Add(("a-after", ModContext.CurrentMod?.Info.Id));
            return GrappleDecision.Accept;
        });
        using var y = Sub(b, "y", c =>
        {
            seen.Add(("b", ModContext.CurrentMod?.Info.Id));
            return c.Target == Bat ? GrappleDecision.Reject : GrappleDecision.Original;
        });
        ModContext.CurrentMod = outer;
        try
        {
            Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
            Assert.Same(outer, ModContext.CurrentMod);
        }
        finally { ModContext.CurrentMod = null; }
        Assert.Equal([("a-before", "a"), ("a-before", "a"), ("a-after", "a"), ("b", "b"), ("inner=Reject", "a"), ("a-after", "a"), ("b", "b")], seen);
    }

    // ---- arguments, capability rows ----

    [Fact]
    public void ALongRegistrationWithAConfigurationDigestCanMatch()
    {
        var id = "targeting." + new string('a', 64);
        var revision = "sha256:" + new string('c', 64);
        var mod = Mod("a", 321);
        using var rule = Sub(mod, id, _ => GrappleDecision.Accept, revision: revision);
        _world.Peers = Clients((P1, [Reg("a/" + id, revision)]));
        Assert.Equal(GrappleDecision.Accept, Ask(P1, Wolf));
    }

    [Fact]
    public void SubscribeChecksItsArguments()
    {
        var a = Mod("a", 81);
        Assert.Throws<ArgumentNullException>(() => Sub(a, "x", null!));
        Assert.Throws<ArgumentException>(() => Sub(a, "", _ => GrappleDecision.Accept));
        Assert.Throws<ArgumentException>(() => Sub(a, "a b", _ => GrappleDecision.Accept));
        Assert.Throws<ArgumentException>(() => Sub(a, "x/y", _ => GrappleDecision.Accept));
        Assert.Throws<ArgumentException>(() => Sub(a, "x", _ => GrappleDecision.Accept, revision: "bad revision"));
        Assert.Throws<ArgumentException>(() => Sub(a, "x", _ => GrappleDecision.Accept, revision: ""));
        Assert.Throws<ArgumentException>(() => Sub(a, "x", _ => GrappleDecision.Accept, (GrappleFacts)8));
        using var x = Sub(a, "x", _ => GrappleDecision.Accept, revision: "v1.2+cfg=3");
        Assert.Throws<ArgumentException>(() => Sub(a, "x", _ => GrappleDecision.Reject));
        using var other = Sub(Mod("b", 82), "x", _ => GrappleDecision.Reject);  // another mod may use the same id
        Assert.Equal(2, GrappleTargets.Subscriptions.Length);
    }

    [Fact]
    public void AnUnusableOrRefusedLinkThrowsUnavailable()
    {
        var a = Mod("a", 83);
        _world.State = GrappleNative.StateUnbound;
        _world.Reason = "sigdb gameplay.grapple_pull_check does not resolve on this game build";
        Assert.False(GrappleTargets.Available);
        var e = Assert.Throws<KilnUnavailableException>(() => Sub(a, "x", _ => GrappleDecision.Accept));
        Assert.Contains("grapple_pull_check", e.Message);
        _world.State = GrappleNative.StateReady;
        _world.Refuse = true;
        Assert.True(GrappleTargets.Available);
        Assert.Throws<KilnUnavailableException>(() => Sub(a, "x", _ => GrappleDecision.Accept));
        Assert.Empty(GrappleTargets.Subscriptions);
        _world.Refuse = false;
        using var x = Sub(a, "x", _ => GrappleDecision.Accept);
        Assert.Single(GrappleTargets.Subscriptions);
    }

    [Fact]
    public void TheRowsFollowTheLink()
    {
        GrappleTargets.ReportRows();
        Assert.Equal(CapabilityState.Available, Capabilities.Get(GrappleTargets.EligibilityCapability).State);
        Assert.Equal(CapabilityState.Available, Capabilities.Get(GrappleTargets.FlyingEnemyCapability).State);
        _world.State = GrappleNative.StateFailed;
        _world.Reason = "linking the Grounding Hook's pull-target check failed";
        GrappleTargets.ReportRows();
        Assert.Equal(CapabilityState.Unavailable, Capabilities.Get(GrappleTargets.EligibilityCapability).State);
        Assert.Equal(CapabilityState.Unavailable, Capabilities.Get(GrappleTargets.FlyingEnemyCapability).State);
    }

    [Fact]
    public void DisplayNamesAreNeverEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(GrappleTargets.DisplayName));
        foreach (var d in Enum.GetValues<GrappleDecision>().Append((GrappleDecision)9)) Assert.False(string.IsNullOrWhiteSpace(d.DisplayName()));
        foreach (var f in new[] { GrappleFacts.None, GrappleFacts.FlyingEnemy, (GrappleFacts)7 })
            Assert.False(string.IsNullOrWhiteSpace(f.DisplayName()));
        Assert.Equal("Pull target 5 for player 1", new GrappleCandidate(P1, new EntityId(5), false, true, null, "").DisplayName);
        var derived = new GrappleCandidate(P1, new EntityId(5), false, true, null, "  ");
        Assert.Equal("Pull target 6 for player 2", (derived with { Player = P2, Target = new EntityId(6) }).DisplayName);
        Assert.Equal("Bat", (derived with { DisplayName = "Bat", Target = new EntityId(6) }).DisplayName);
        var r = new GrappleReadiness(GrappleFacts.None, GrappleFacts.None, GrappleFacts.None, " ", null!);
        Assert.False(string.IsNullOrWhiteSpace(r.Reason));
        Assert.False(string.IsNullOrWhiteSpace(r.DisplayName));
    }

    // ---- the native mirror ----

    private int _ownersCreated;
    [Fact]
    public void RetryingARefusedInstallReusesTheServiceOwner()
    {
        MakeTable();
        var native = NativeGrappleWorld.Instance;
        _table->SetDecider = &RefuseDecider;
        Assert.False(native.SetDecider(out _));
        _table->SetDecider = &SetDecider;
        Assert.True(native.SetDecider(out _));
        native.ClearDecider();
        Assert.Equal(1, _ownersCreated);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RefuseDecider(ulong owner, delegate* unmanaged[Cdecl]<GrappleNative.Candidate*, void*, uint> fn, void* user, ulong* handle)
        => GrappleNative.Unavailable;

    private static GrappleNative.Table* _table;
    private static readonly List<(ulong Handle, ulong Owner, nint Fn, nint User)> Deciders = [];
    private static uint _state = GrappleNative.StateReady;

    private static void MakeTable()
    {
        _table = (GrappleNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(GrappleNative.Table));
        _table->Header.Size = (uint)sizeof(GrappleNative.Table);
        _table->Header.Version = 1;
        _table->SetDecider = &SetDecider;
        _table->Clear = &Clear;
        _table->GetStatus = &Status;
        Deciders.Clear();
        _state = GrappleNative.StateReady;
    }

    private static void FreeTable()
    {
        if (_table == null) return;
        NativeMemory.Free(_table);
        _table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetDecider(ulong owner, delegate* unmanaged[Cdecl]<GrappleNative.Candidate*, void*, uint> fn, void* user, ulong* handle)
    {
        var h = (ulong)Deciders.Count + 40;
        Deciders.Add((h, owner, (nint)fn, (nint)user));
        *handle = h;
        _state = GrappleNative.StateInstalled;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clear(ulong handle) => Deciders.RemoveAll(d => d.Handle == handle) > 0 ? 0 : GrappleNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(GrappleNative.Status* s)
    {
        if (s->Size < (uint)sizeof(GrappleNative.Status)) return GrappleNative.InvalidArgument;
        s->State = _state;
        s->Deciders = (uint)Deciders.Count;
        var text = "the Grounding Hook's pull-target check resolves on this build"u8;
        for (var i = 0; i < text.Length; i++) s->Reason[i] = text[i];
        return 0;
    }

    [Fact]
    public void ADelayedNativeCallCannotEnterAReplacementDecider()
    {
        MakeTable();
        var native = NativeGrappleWorld.Instance;
        var calls = 0;
        _world.Peers = Clients((P1, [Reg("a/x")]));
        var first = Mod("a", 91);
        using var original = Sub(first, "x", _ => GrappleDecision.Reject);
        Assert.True(native.SetDecider(out _));
        var previous = Assert.Single(Deciders);
        // Native admission happened before clear. The callback itself may reach managed code after BUSY.
        first.Retire();
        native.ClearDecider();
        using var replacement = Sub(Mod("a", 92), "x", _ => { calls++; return GrappleDecision.Accept; });
        Assert.True(native.SetDecider(out _));
        try
        {
            var current = Assert.Single(Deciders);
            var c = new GrappleNative.Candidate { Size = 20, Player = P1.Value, Target = Wolf.Value, Anchor = 16 };
            var fn = (delegate* unmanaged[Cdecl]<GrappleNative.Candidate*, void*, uint>)previous.Fn;
            Assert.Equal(GrappleNative.Original, fn(&c, (void*)previous.User));
            Assert.Equal(0, calls);
            Assert.Equal(GrappleNative.Accept, fn(&c, (void*)current.User));
            Assert.Equal(1, calls);
        }
        finally { native.ClearDecider(); }
    }

    [Fact]
    public void TheMirrorMatchesTheAbi()
    {
        Assert.Equal(20, sizeof(GrappleNative.Candidate));
        Assert.Equal(304, sizeof(GrappleNative.Status));
        Assert.Equal(32, sizeof(GrappleNative.Table));
        Assert.Equal(8, (int)Marshal.OffsetOf<GrappleNative.Table>(nameof(GrappleNative.Table.SetDecider)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GrappleNative.Table>(nameof(GrappleNative.Table.Clear)));
        Assert.Equal(24, (int)Marshal.OffsetOf<GrappleNative.Table>(nameof(GrappleNative.Table.GetStatus)));
        Assert.Equal(4, (int)Marshal.OffsetOf<GrappleNative.Candidate>(nameof(GrappleNative.Candidate.Player)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GrappleNative.Candidate>(nameof(GrappleNative.Candidate.Original)));
        Assert.Equal(17, (int)Marshal.OffsetOf<GrappleNative.Candidate>(nameof(GrappleNative.Candidate.FlyingEnemy)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GrappleNative.Status>(nameof(GrappleNative.Status.Reason)));
    }

    [Fact]
    public void TheNativeWorldSetsOneDeciderThatAnswersThroughTheSubscribers()
    {
        MakeTable();
        var native = NativeGrappleWorld.Instance;
        Assert.Equal(GrappleNative.StateReady, native.State);
        Assert.Contains("resolves", native.Reason);
        // A native hook alone cannot decide which players are eligible for a managed call.
        Assert.False(GrappleTargets.Usable(native, out var why));
        Assert.Contains("kiln.client", why);
        Assert.True(native.SetDecider(out _));
        Assert.True(native.SetDecider(out _));  // idempotent
        Assert.Single(Deciders);
        Assert.Equal(0x6700ul, Deciders[0].Owner);
        Assert.Equal(GrappleNative.StateInstalled, native.State);

        // the decider answers through GrappleTargets (here on the fake world's roles and peers)
        _world.Peers = Clients((P1, [Reg("a/x")]));
        using var x = Sub(Mod("a", 91), "x", c => c.FlyingEnemy == false ? GrappleDecision.Reject : GrappleDecision.Accept);
        var fn = (delegate* unmanaged[Cdecl]<GrappleNative.Candidate*, void*, uint>)Deciders[0].Fn;
        var user = (void*)Deciders[0].User;
        var c = new GrappleNative.Candidate { Size = 20, Player = P1.Value, Target = Wolf.Value, Anchor = 0x9000, Original = 1 };
        Assert.Equal(GrappleNative.Reject, fn(&c, user));
        c.FlyingEnemy = 1;
        Assert.Equal(GrappleNative.Accept, fn(&c, user));
        c.Anchor = 0;
        Assert.Equal(GrappleNative.Original, fn(&c, user));
        c.Anchor = 0x9000;
        c.Player = 0;
        Assert.Equal(GrappleNative.Original, fn(&c, user));
        c.Player = P1.Value;
        c.FlyingEnemy = 2;
        Assert.Equal(GrappleNative.Original, fn(&c, user));
        c.FlyingEnemy = 1;
        c.Original = 2;
        Assert.Equal(GrappleNative.Original, fn(&c, user));
        c.Original = 1;
        c.Size = 8;  // short, with every other field valid
        Assert.Equal(GrappleNative.Original, fn(&c, user));
        Assert.Equal(GrappleNative.Original, fn(null, user));
        c.Size = 20;
        Assert.Equal(GrappleNative.Accept, fn(&c, user));
        _world.Peers = Clients((P1, [Reg("a/x"), Reg("b/y")]));
        using var y = Sub(Mod("b", 92), "y", _ => throw new InvalidOperationException("bad answer"));
        Assert.Equal(GrappleNative.Abort, fn(&c, user));

        native.ClearDecider();
        native.ClearDecider();
        Assert.Empty(Deciders);
    }

    [Theory]
    [InlineData(0, 32, true)]
    [InlineData(1, 24, true)]
    [InlineData(1, 32, false)]
    public void RejectsOldShortAndIncompleteTables(int version, int size, bool complete)
    {
        MakeTable();
        _table->Header.Version = (uint)version;
        _table->Header.Size = (uint)size;
        if (!complete) _table->Clear = null;
        Assert.True(GrappleNative.T == null);
    }

    [Fact]
    public void TheNativeWorldWithoutTheTableSaysWhy()
    {
        FreeTable();
        var native = NativeGrappleWorld.Instance;
        Assert.Equal(GrappleNative.StateNoTable, native.State);
        Assert.Contains("kiln.gameplay.grapple is not loaded", native.Reason);
        Assert.False(native.SetDecider(out var why));
        Assert.Contains("not loaded", why);
        Assert.Equal(ClientState.Menu, native.Role);  // no kiln.client here
        Assert.True(native.LocalPlayer.IsNone);
    }
}
