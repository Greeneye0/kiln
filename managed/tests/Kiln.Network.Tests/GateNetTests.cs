// SPDX-License-Identifier: MIT
// The channel kiln:gate's logic (GateNetCore.cs; DESIGN 2.6, 2.7): a client's request is refused unless a server-side mod
// accepts it (mechanism, not policy), a refusal vetoes, an accepted one runs under the accepting mod's owner with the
// source "client:<id> via <mod>" and its outcome goes back; a hostile client is rate-limited; views go to the peers whose
// interest set holds the key, within 4 KiB/s, nothing when no mod holds anything; the client sends its Gate's requests,
// passes outcomes and views on, and asks for a reset after a lost update.
using System.Reflection;
using Xunit;

namespace Kiln;

public sealed class GateNetTests
{
    private sealed class FakeNative : IGateNetNative
    {
        public bool Open;
        public readonly Queue<(ulong Ticket, string Body)> Outbox = new();
        public readonly List<(ulong Ticket, uint Outcome, string Reason)> Completed = [];
        public readonly List<string> Applied = [];
        public bool RefuseViews;
        public int Clears;
        public readonly List<(ulong Owner, string Request, string Source)> Accepted = [];
        public readonly Dictionary<ulong, (uint Outcome, string Reason)> Results = [];
        public List<(uint Kind, ulong A, ulong B)> Keys = [];
        public readonly List<(uint Peer, List<(uint, ulong, ulong)> Interest, int Budget, bool Reset)> Nexts = [];
        public Func<uint, int, bool, string?> Next = (_, _, _) => "{\"v\":1}";
        public readonly List<uint> Forgotten = [];
        private ulong _ticket = 9000;

        public void ClientChannel(bool open) => Open = open;
        public IReadOnlyList<(ulong Ticket, string Body)> TakeRequests()
        {
            var l = Outbox.ToList();
            Outbox.Clear();
            return l;
        }
        public void RequestResult(ulong ticket, uint outcome, string reason) => Completed.Add((ticket, outcome, reason));
        public bool ViewApply(string update, out string why)
        {
            Applied.Add(update);
            why = RefuseViews ? "gate:view: update 5 follows 4, this game took 3 last" : "";
            return !RefuseViews;
        }
        public void ViewClear() => Clears++;
        public bool Accept(ulong owner, string request, string source, out ulong ticket, out string why)
        {
            Accepted.Add((owner, request, source));
            ticket = ++_ticket;
            why = "";
            return true;
        }
        public bool Result(ulong ticket, out uint outcome, out string reason)
        {
            if (Results.TryGetValue(ticket, out var r))
            {
                (outcome, reason) = r;
                return true;
            }
            (outcome, reason) = (0, "");
            return true;  // queued
        }
        public IReadOnlyList<(uint Kind, ulong A, ulong B)> ViewKeys(out ulong serial)
        {
            serial = 1;
            return Keys;
        }
        public string? ViewNext(uint peer, IReadOnlyList<(uint Kind, ulong A, ulong B)> interest, int budget, bool reset)
        {
            Nexts.Add((peer, interest.ToList(), budget, reset));
            return Next(peer, budget, reset);
        }
        public void ViewForget(uint peer) => Forgotten.Add(peer);
        public readonly List<string> Checked = [];
        public string? Refusal(string reference)
        {
            Checked.Add(reference);
            return reference.StartsWith("cameraState[", StringComparison.Ordinal)
                ? "gate:client_owned: cameraState[e:7.1].distance lives in each client's own Gate" : null;
        }
    }

    private sealed class FakeSend : IGateNetSend
    {
        public readonly List<(uint Peer, ulong Ticket, uint Outcome, string Reason)> Results = [];
        public readonly List<(uint Peer, string Update)> Views = [];
        public readonly List<string> Requests = [];
        public int Resyncs;
        public bool FailRequest, FailResult;
        public bool Result(NetPeer peer, ulong ticket, uint outcome, string reason)
        {
            if (FailResult) return false;
            Results.Add((peer.Id, ticket, outcome, reason));
            return true;
        }
        public bool FailView;
        public bool View(NetPeer peer, string update)
        {
            if (FailView) return false;
            Views.Add((peer.Id, update));
            return true;
        }
        public bool Request(string request)
        {
            if (FailRequest) return false;
            Requests.Add(request);
            return true;
        }
        public void Resync() => Resyncs++;
    }

    private sealed class Ident : IGateIdentity
    {
        public readonly Dictionary<uint, WorldPosition> At = [];
        public readonly Dictionary<EntityRef, EntityId> ItemHolders = [];
        public IReadOnlyDictionary<EntityRef, EntityId>? HoldersOf(IReadOnlyList<EntityId> items) =>
            ItemHolders.Where(pair => items.Contains(pair.Key.Id)).ToDictionary();
        public WorldPosition? PositionOf(EntityId e) => At.TryGetValue(e.Value, out var p) ? p : null;
        public (ulong A, ulong B)? CharacterWordsOf(EntityId player) => player.Value == 7 ? (11UL, 22UL) : null;
        public string? CharacterTextOf(EntityId player) => player.Value == 7 ? "0110000100abcdef.hero" : null;
        public readonly List<(string Key, string? Args)> Pets = [];
        public GatePetTarget? PetOf(string key, string? args)
        {
            Pets.Add((key, args));
            return key == "pet:1" ? new GatePetTarget(new Guid("00000001-0000-0000-0000-000000000000"), CharacterTextOf(new EntityId(7))!, 8UL, true) : null;
        }
        public ulong SteamIdOf(EntityId player) => player.Value == 7 ? 76561198000000000UL : 0;
    }

    private static ModContext Mod(string id, ulong owner)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var logger = (Logger)typeof(Logger).GetConstructor(hidden, [typeof(ulong)])!.Invoke([owner]);
        var ctx = (ModContext)typeof(ModContext).GetConstructor(hidden, [typeof(ModInfo), typeof(Logger), typeof(string)])!
            .Invoke([new ModInfo(id, id, "1.0.0", AppContext.BaseDirectory), logger, AppContext.BaseDirectory]);
        typeof(ModContext).GetProperty("Owner", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(ctx, owner);
        return ctx;
    }

    private static NetPeer Peer(uint id, uint player, ulong account = 0x0110000100abcdef)
    {
        var p = new NetPeer(id) { State = NetPeerState.Ready, Player = new EntityId(player), AccountId = account, Name = $"p{id}" };
        return p;
    }

    private static string Request(ulong ticket, string reference, string mod = "client-mod", uint kind = 1) =>
        $$"""{"v":1,"ticket":{{ticket}},"ref":"{{reference}}","kind":{{kind}},"op":0,"value":75.0,"removal":0,"flags":0,"mod":"{{mod}}","source":"potion"}""";

    // the mods' handlers of one server, run as Events.Post runs them: each in its own mod's context
    private static Func<GateRequestEvent, GateRequestEvent> Mods(params (ModContext Mod, Action<GateRequestEvent> Handler)[] handlers) => ev =>
    {
        var current = typeof(ModContext).GetField("CurrentMod", BindingFlags.NonPublic | BindingFlags.Static)!;
        var outer = current.GetValue(null);
        try
        {
            foreach (var (mod, h) in handlers)
            {
                current.SetValue(null, mod);
                h(ev);
            }
        }
        finally
        {
            current.SetValue(null, outer);
        }
        return ev;
    };

    [Fact]
    public void A_pet_of_the_senders_character_targets_the_sender_and_an_admin_can_accept_other_pets()
    {
        var id = new Ident();
        var native = new FakeNative();
        var seen = new List<bool>();
        var server = new GateNetServer(native, new FakeSend(), () => id,
            Mods((Mod("admin", 4), e => { seen.Add(e.TargetsSender); e.Accept(); })));
        var sender = Peer(3, 7);
        server.OnRequest(sender, Request(1, "creatureState[e:7].health"), 0);
        Assert.Empty(id.Pets);
        const string args = """{"request":{"pet":"00000001-0000-0000-0000-000000000000"}}""";
        var body = System.Text.Json.JsonSerializer.Serialize(new { v = 1, ticket = 3, mod = "client", kind = 2, @ref = "petState[pet:1].summon", json = args });
        server.OnRequest(sender, Request(2, "petState[pet:1].order"), 0);
        server.OnRequest(sender, body, 0);
        server.OnRequest(Peer(4, 8), body, 0);
        server.OnRequest(sender, Request(4, "petState[pet:2].health"), 0);
        Assert.Equal([true, true, true, false, false], seen);
        Assert.Equal(("pet:1", args), id.Pets[1]);
        Assert.Equal(5, native.Accepted.Count);
        Assert.Equal(id.CharacterTextOf(sender.Player), server.AcceptedPet(9004)!.Owner);
        Assert.Null(server.AcceptedPet(9005));
        server.Left(sender);
        Assert.Null(server.AcceptedPet(9003));
        server.Pass([], GateNetServer.PendingTimeoutMs);
        Assert.Null(server.AcceptedPet(9004));
    }

    [Fact]
    public void A_request_no_mod_accepts_is_refused_server_owned()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        GateRequestEvent? seen = null;
        var server = new GateNetServer(native, send, () => new Ident(), Mods((Mod("watcher", 5), e => seen = e)));
        var sender = Peer(3, 7);
        server.OnRequest(sender, Request(501, "creatureState[e:7.1].attributes.stamina"), 0);
        Assert.Empty(native.Accepted);
        var r = Assert.Single(send.Results);
        Assert.Equal((3u, 501UL, 3u), (r.Peer, r.Ticket, r.Outcome));
        Assert.StartsWith("gate:server_owned", r.Reason);
        Assert.NotNull(seen);
        Assert.Equal(("creatureState", "e:7.1", "attributes.stamina"), (seen!.Registry, seen.Key, seen.Field));
        Assert.True(seen.TargetsSender);
        Assert.Equal(75.0, seen.Value);
        Assert.Equal("client-mod", seen.Mod);
        Assert.Same(sender, seen.Sender);
    }

    [Fact]
    public void A_request_for_a_client_owned_field_is_refused_client_owned_before_the_mods_see_it()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        GateRequestEvent? seen = null;
        var server = new GateNetServer(native, send, () => new Ident(), Mods((Mod("lenient", 1), e => { seen = e; e.Accept(); })));
        server.OnRequest(Peer(3, 7), Request(77, "cameraState[e:7.1].distance"), 0);
        Assert.Equal(["cameraState[e:7.1].distance"], native.Checked);
        Assert.Null(seen);  // no mod was asked: no mod can make the server write a client's own value
        Assert.Empty(native.Accepted);
        var r = Assert.Single(send.Results);
        Assert.Equal((3u, 77UL, 3u), (r.Peer, r.Ticket, r.Outcome));
        Assert.StartsWith("gate:client_owned", r.Reason);
        // a server-owned field still goes to the mods
        server.OnRequest(Peer(3, 7), Request(78, "creatureState[e:7.1].attributes.stamina"), 0);
        Assert.NotNull(seen);
        Assert.Single(native.Accepted);
    }

    [Fact]
    public void An_accepted_request_runs_under_the_accepting_mod_and_its_outcome_goes_back()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var guard = Mod("guard-mod", 1234);
        var server = new GateNetServer(native, send, () => new Ident(), Mods((guard, e => { if (e.TargetsSender) e.Accept(); })));
        var sender = Peer(3, 7);
        var body = Request(501, "creatureState[e:7.1].attributes.stamina");
        server.OnRequest(sender, body, 0);
        var a = Assert.Single(native.Accepted);
        Assert.Equal((1234UL, body, "client:76561198000000000 via guard-mod"), (a.Owner, a.Request, a.Source));
        Assert.Empty(send.Results);  // queued: the outcome comes from the Gate's turn
        server.Pass([sender], 50);
        Assert.Empty(send.Results);
        native.Results[9001] = (2, "gate:clamped by min hold of other-mod");
        server.Pass([sender], 100);
        var r = Assert.Single(send.Results);
        Assert.Equal((501UL, 2u), (r.Ticket, r.Outcome));
        Assert.Equal(0, server.Pending);
    }

    [Fact]
    public void A_refusal_vetoes_an_acceptance_and_another_players_key_is_not_the_senders()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        GateRequestEvent? seen = null;
        var server = new GateNetServer(native, send, () => new Ident(),
            Mods((Mod("lenient", 1), e => e.Accept()), (Mod("strict", 2), e => { seen = e; if (!e.TargetsSender) e.Refuse("only your own creature"); })));
        server.OnRequest(Peer(3, 7), Request(9, "creatureState[e:8.1].attributes.stamina"), 0);
        Assert.Empty(native.Accepted);
        Assert.False(seen!.TargetsSender);
        Assert.Equal("lenient", seen.AcceptedBy);
        Assert.StartsWith("gate:refused_by:strict: only your own creature", Assert.Single(send.Results).Reason);
        // the sender's own character counts as its own
        server.OnRequest(Peer(3, 7), Request(10, "playerState[c:0110000100abcdef.hero].level"), 0);
        Assert.True(seen.TargetsSender);
    }

    [Fact]
    public void A_hostile_client_is_rate_limited_and_garbage_is_dropped()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var server = new GateNetServer(native, send, () => new Ident(), Mods((Mod("yes", 1), e => e.Accept())));
        var p = Peer(3, 7);
        for (ulong i = 1; i <= 100; i++) server.OnRequest(p, Request(i, "creatureState[e:7.1].attributes.stamina"), 0);
        Assert.Equal((int)GateNetServer.RequestBurst, native.Accepted.Count);
        Assert.Equal(100 - (int)GateNetServer.RequestBurst, send.Results.Count(r => r.Reason.StartsWith("gate:rate_limit", StringComparison.Ordinal)));
        server.OnRequest(p, Request(200, "x[e:7.1].y"), 1000);  // a second later: 32 more
        Assert.Equal((int)GateNetServer.RequestBurst + 1, native.Accepted.Count);
        var before = send.Results.Count;
        server.OnRequest(p, "{not json", 1000);
        server.OnRequest(p, Request(0, "x[e:1.1].y"), 1000);       // ticket 0
        server.OnRequest(p, Request(300, "x[e:1.1].y", kind: 3), 1000);  // a raw write
        Assert.Equal(before, send.Results.Count);  // nothing to answer: dropped
        Assert.Equal((int)GateNetServer.RequestBurst + 1, native.Accepted.Count);
    }

    [Theory]
    [InlineData(true, 3u)]
    [InlineData(false, 6u)]
    public void Transport_failure_completes_the_client_ticket_once(bool failSend, uint expected)
    {
        var native = new FakeNative();
        var send = new FakeSend { FailRequest = failSend };
        var client = new GateNetClient(native, send);
        native.Outbox.Enqueue((701, Request(701, "test[world].field")));
        client.Pass(true, 0);
        if (!failSend)
        {
            Assert.Single(send.Requests);
            Assert.Empty(native.Completed);
            client.Pass(true, 30_000);
        }
        var result = Assert.Single(native.Completed);
        Assert.Equal((701UL, expected), (result.Ticket, result.Outcome));
        client.OnResult(701, 1, "");
        client.Pass(true, 60_000);
        Assert.Single(native.Completed);
        Assert.Equal(failSend ? 0 : 1, send.Requests.Count);
    }

    [Theory]
    [InlineData(true, 2u)]
    [InlineData(false, 3u)]
    public void Transport_retries_the_original_reply_without_reapplying(bool accept, uint expected)
    {
        var native = new FakeNative();
        var send = new FakeSend { FailResult = true };
        var server = new GateNetServer(native, send, () => new Ident(), Mods((Mod("guard", 1234), e =>
        {
            if (accept) e.Accept();
        })));
        var sender = Peer(3, 7);
        server.OnRequest(sender, Request(702, "test[world].field"), 0);
        native.Results[9001] = (2, "clamped");
        server.Pass([sender], 50);
        Assert.Empty(send.Results);
        native.Results.Clear();  // The Gate's result has been evicted by the next send attempt.
        send.FailResult = false;
        server.Pass([sender], 300);
        server.Pass([sender], 600);
        var reply = Assert.Single(send.Results);
        Assert.Equal((sender.Id, 702UL, expected), (reply.Peer, reply.Ticket, reply.Outcome));
        Assert.Equal(accept ? 1 : 0, native.Accepted.Count);
    }

    [Fact]
    public void An_outcome_that_never_comes_is_uncertain_after_twelve_seconds()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var server = new GateNetServer(native, send, () => new Ident(), Mods((Mod("yes", 1), e => e.Accept())));
        var p = Peer(3, 7);
        server.OnRequest(p, Request(5, "x[e:7.1].y"), 0);
        server.Pass([p], 11_999);  // a native write may say after 10 s that the game never took it: that is the answer then
        Assert.Empty(send.Results);
        server.Pass([p], 12_001);
        var r = Assert.Single(send.Results);
        Assert.Equal(6u, r.Outcome);
        Assert.StartsWith("gate:uncertain", r.Reason);
    }

    [Fact]
    public void A_carried_items_hold_follows_its_stamped_item_and_current_holder()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var identity = new Ident();
        var server = new GateNetServer(native, send, () => identity, Mods());
        var holder = Peer(3, 7);
        var neighbor = Peer(4, 8);
        var item = new EntityRef(new EntityId(9100), (2UL << 60) | 17);
        var key = (3u, (ulong)item.Id.Value, item.Serial);
        native.Keys = [key];
        identity.ItemHolders[item] = holder.Player;

        var pinned = 60;
        var lastPin = new Dictionary<uint, int?>();
        native.Next = (peer, _, reset) =>
        {
            int? current = native.Nexts[^1].Interest.Contains(key) ? pinned : null;
            if (!reset && current == lastPin.GetValueOrDefault(peer)) return null;
            lastPin[peer] = current;
            return current?.ToString() ?? "empty";
        };
        server.Pass([holder, neighbor], 0);
        Assert.Equal([(holder.Id, "60"), (neighbor.Id, "empty")], send.Views);

        send.Views.Clear();
        pinned = 45;
        server.Pass([holder, neighbor], 250);
        Assert.Equal([(holder.Id, "45")], send.Views);

        send.Views.Clear();
        identity.ItemHolders.Clear();
        identity.ItemHolders[new EntityRef(item.Id, item.Serial + 1)] = neighbor.Player;
        server.Pass([holder, neighbor], 500);
        Assert.Equal([(holder.Id, "empty")], send.Views);
    }

    [Fact]
    public void Views_follow_interest_sets_and_the_byte_budget()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var ident = new Ident();
        ident.At[7] = new WorldPosition(0, 0, 0);    // the player
        ident.At[100] = new WorldPosition(30, 0, 0);  // a wolf 30 m away
        ident.At[101] = new WorldPosition(90, 0, 0);  // a bear 90 m away
        var server = new GateNetServer(native, send, () => ident, Mods());
        var p = Peer(3, 7);
        server.Pass([p], 0);
        Assert.Empty(native.Nexts);  // no mod holds anything: nothing built, nothing sent
        native.Keys = [(1, 100, 1), (1, 101, 1), (1, 7, 1), (5, 0, 0), (2, 11, 22), (2, 99, 99)];
        server.Pass([p], 300);
        var first = Assert.Single(native.Nexts);
        Assert.True(first.Reset);
        Assert.Equal(GateNetServer.JoinSnapshotBytes, first.Budget);
        Assert.Equal(new List<(uint, ulong, ulong)> { (1, 100, 1), (1, 7, 1), (5, 0, 0), (2, 11, 22) }, first.Interest);  // not the bear, not another character
        Assert.Single(send.Views);
        // the budget: 4 KiB a second; an update of 3 KiB leaves 1 KiB, refilled at 4 KiB/s
        native.Next = (_, _, _) => new string('x', 3000);
        server.Pass([p], 600);
        Assert.Equal(GateNetServer.PeerBytesPerSecond, native.Nexts[^1].Budget);
        server.Pass([p], 900);
        Assert.InRange(native.Nexts[^1].Budget, 1096, 2400);  // 4096 - 3000 + 0.3 s of refill
        Assert.True(native.Nexts.All(n => n.Budget <= GateNetServer.JoinSnapshotBytes));
        // a lost update: the peer is started over (at most once a second)
        server.OnResync(p, 1000);
        server.OnResync(p, 1100);
        server.Pass([p], 1200);
        Assert.True(native.Nexts[^1].Reset);
        server.Pass([p], 2500);  // the start-over's bytes came out of the peer's 4 KiB/s: the next update waits for them
        Assert.False(native.Nexts[^1].Reset);
        server.Left(p);
        Assert.Equal([3u], native.Forgotten);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_view_send_recovers_when_the_hold_stays_unchanged(bool duringJoin)
    {
        var native = new FakeNative { Keys = [(5, 0, 0)] };
        var send = new FakeSend();
        var server = new GateNetServer(native, send, () => new Ident(), Mods());
        var peer = Peer(3, 7);
        int value = 50, baseline = 0;
        native.Next = (_, _, reset) =>
        {
            if (!reset && value == baseline) return null;
            baseline = value; // the native view builder advances as soon as it prepares an update
            return value.ToString();
        };
        if (!duringJoin) server.Pass([peer], 0);
        send.FailView = true;
        value = 75;
        server.Pass([peer], 250);
        send.FailView = false;
        server.Pass([peer], 500);
        server.Pass([peer], 750);
        Assert.Single(send.Views, v => v == (peer.Id, "75"));
        Assert.Equal(send.Views.Count, server.Updates);
    }

    [Fact]
    public void Start_overs_a_client_asks_for_stay_within_its_4_KiB_a_second()
    {
        // a client that asks to be started over every second (a hostile or broken one) gets at most its 4 KiB/s after the
        // one join snapshot: each start-over's snapshot is paid out of the same budget as the deltas (DESIGN 2.7)
        var native = new FakeNative();
        var send = new FakeSend();
        var server = new GateNetServer(native, send, () => new Ident(), Mods());
        var p = Peer(3, 7);
        native.Keys = [(5, 0, 0)];
        native.Next = (_, budget, reset) => new string('x', reset ? 60_000 : Math.Min(budget, 3000));
        server.Pass([p], 0);  // the join snapshot
        Assert.True(native.Nexts[^1].Reset);
        var joined = send.Views.Sum(v => v.Update.Length);
        for (long t = 250; t <= 20_000; t += 250)
        {
            if (t % 1000 == 0) server.OnResync(p, t);
            server.Pass([p], t);
        }
        var after = send.Views.Sum(v => v.Update.Length) - joined;
        // 20 s at 4 KiB/s, a full bucket, and one snapshot paid back later (the budget may go into debt by one)
        Assert.InRange(after, 1, GateNetServer.PeerBytesPerSecond * 21 + GateNetServer.JoinSnapshotBytes);
        Assert.True(native.Nexts.Count(n => n.Reset) >= 2);  // it is started over still, only less often
    }

    [Fact]
    public void The_client_sends_its_gates_requests_and_takes_outcomes_and_views()
    {
        var native = new FakeNative();
        var send = new FakeSend();
        var client = new GateNetClient(native, send);
        native.Outbox.Enqueue((501, "r1"));
        client.Pass(serverHasChannel: false, 0);
        Assert.False(native.Open);
        Assert.Empty(send.Requests);  // no channel: the core keeps refusing gate:server_owned
        client.Pass(serverHasChannel: true, 10);
        Assert.True(native.Open);
        Assert.Equal(["r1"], send.Requests);
        client.OnResult(501, 1, "");
        Assert.Equal((501UL, 1u), (native.Completed[0].Ticket, native.Completed[0].Outcome));
        client.OnResult(0, 1, "");
        client.OnResult(5, 0, "");  // queued is never an answer
        Assert.Single(native.Completed);
        client.OnView("u1", 20);
        Assert.Equal(0, send.Resyncs);
        native.RefuseViews = true;
        client.OnView("u3", 30);
        client.OnView("u4", 40);  // one ask a second
        Assert.Equal(1, send.Resyncs);
        client.Disconnected();
        Assert.False(native.Open);
        Assert.Equal(1, native.Clears);
    }

    [Fact]
    public void A_stale_kiln_saves_dll_is_named_as_the_reason_the_gate_tables_are_missing()
    {
        // G8's lab r1: the core rebuilt, the services not: kiln-saves.dll got no Kiln-internal tables, and kiln.log said
        // "the core has no kiln.internal.gate.net". The core's own row (kiln.caps kiln.saves.internal) names the stamps
        const string text = "kiln-saves.dll: build stamp '0.2.0-dev+20261129.ab35186' is not this core's '0.2.0-dev+20261129.189cfbc' " +
                            "(a stale or foreign service DLL): loaded without Kiln-internal tables";
        Assert.Equal("kiln-saves.dll has no Kiln-internal tables: its build stamp 0.2.0-dev+20261129.ab35186 is not this core's " +
                     "0.2.0-dev+20261129.189cfbc; stage the core and services from one build",
            GateTables.NoInternalTables(new Capability("kiln.saves.internal", CapabilityState.Unavailable, CapabilityReason.ServiceOlder, text, "core")));
        Assert.Equal("kiln-saves.dll has no Kiln-internal tables: an older one; stage the core and services from one build",
            GateTables.NoInternalTables(new Capability("kiln.saves.internal", CapabilityState.Unavailable, CapabilityReason.ServiceOlder, "an older one", "core")));
        Assert.Null(GateTables.NoInternalTables(new Capability("kiln.saves.internal", CapabilityState.Unavailable, CapabilityReason.Unknown, "", "")));  // no such row
    }

    [Fact]
    public void Refs_split_into_registry_key_and_field()
    {
        Assert.Equal(("worldState", "world", "timeOfDay"), GateRequestEvent.Split("worldState[world].timeOfDay"));
        Assert.Equal(("inventoryState", "h:c:01.02", ""), GateRequestEvent.Split("inventoryState[h:c:01.02]"));
        Assert.Equal(("", "", ""), GateRequestEvent.Split("nonsense"));
    }
}
