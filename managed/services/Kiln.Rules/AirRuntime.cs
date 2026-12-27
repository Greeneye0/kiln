// SPDX-License-Identifier: MIT
namespace Kiln;

// All roster, wire and wrap operations run on the tick thread. A retiring mod may end an order
// from another thread. A host's prediction runs concurrently with the server (Gate protects the
// schedules and readings). Never send or install/remove a stage under that lock.
internal static unsafe partial class AirRuntime
{
    internal const int Lead = 45;
    private const int Replay = 256;
    private static readonly object Gate = new();
    private readonly record struct Join(EntityId Entity, uint Handle, ulong Joined)
    {
        internal Join(Player p) : this(p.Entity, p.Handle, p.JoinedStep) { }
    }

    private sealed record Order(AirCurrent Handle, HashSet<Join>? For);
    private sealed record Edit(ulong Revision, Order Order, AirChange Change, long Until);
    private sealed class Seat(Join who, NetPeer? peer, ulong session, long from, long count)
    {
        internal Join Who = who;
        internal readonly NetPeer? Peer = peer;
        internal readonly AirPilot Pilot = new(session, from, count);
        internal readonly Queue<AirMessage> Outgoing = new();
        internal ulong Revision;
        internal long SentUntil;
        internal bool Failed;
        internal AirSupport Support => Failed ? AirSupport.Unavailable : Pilot.Confirmed ? AirSupport.Ready : AirSupport.Pending;
    }

    private static readonly Dictionary<ulong, Order> Orders = [];
    private static readonly List<Edit> Edits = [];
    private static readonly Dictionary<EntityId, Seat> Seats = [];
    private static readonly Dictionary<EntityId, (Join Who, long Count)> Counts = [];
    private static ulong _id, _revision, _session;
    private static long? _time;
    private static IDisposable? _tick;
    private static Seat? _remote;
    private static bool? _ack;
    internal static int Warned; // one line per world about a column past the tested numbers
    internal static Func<uint>? FakeClock;
    internal static bool Running => _tick != null;
    private static long _reported; // the clock of the last report to the server

    private static long Extend(uint clock)
    {
        lock (Gate)
        {
            var now = _time.HasValue ? AirTimeline.Near(clock, _time.Value) : clock;
            _time = now;
            return now;
        }
    }

    private static bool TryNow(out long now)
    {
        now = 0;
        uint clock;
        if (FakeClock != null) clock = FakeClock();
        else
        {
            var t = RulesInternalNative.T;
            if (!Capabilities.Is(AirCurrents.Capability) || t == null || t->AirStep(null, null, 0, 0, 0, &clock, null) != 0)
                return false;
        }
        now = Extend(clock);
        return true;
    }

    private static long Now() => TryNow(out var now) ? now
        : throw ServiceCaps.Unavailable(AirCurrents.Capability, "Air currents need a server world with the glider movement stage.");

    internal static long Clock()
    {
        if (Game.IsTickThread && (FakeClock != null || !Client.IsRemote) && TryNow(out var now)) return now;
        lock (Gate) return _tick == null ? 0 : _time.GetValueOrDefault();
    }

    internal static IReadOnlyList<AirCurrentInfo> Announced(EntityId player)
    {
        if (player.IsNone) return [];
        var local = FakeClock == null && Client.IsRemote ? Client.LocalPlayer : EntityId.None;
        lock (Gate)
        {
            var s = _remote == null ? Seats.GetValueOrDefault(player) : local == player ? _remote : null;
            return s == null ? [] : s.Pilot.Plan.Announced(_time ?? s.Pilot.From, player);
        }
    }

    // The mod counts from its call. Anything sooner than the notice waits for it.
    private static long Start(long now, AirColumn column) => Math.Max(now + Lead, AirTimeline.After(now, column.Delay));

    internal static AirCurrent Create(AirColumn column, EntityId[]? players, ModContext? mod)
    {
        var now = Now();
        HashSet<Join>? targets = players?.Select(Players.Find).OfType<Player>().Where(p => p.InGame)
            .Select(p => new Join(p)).ToHashSet();
        var info = new AirCurrentInfo(++_id, mod?.Info.Id ?? "kiln", column, Start(now, column),
            targets == null ? null : Array.AsReadOnly(targets.Select(j => j.Entity).ToArray()));
        var handle = new AirCurrent(info);
        lock (Gate)
        {
            var order = new Order(handle, targets);
            Orders.Add(info.Id, order);
            Publish(order, new(info.Id, info.StartClock, column, info.Owner, targets != null));
        }
        _tick ??= ServiceTick.Add("kiln air currents", Tick);
        if (mod != null)
        {
            handle.Detach = () => mod.Retiring -= handle.Dispose;
            mod.Retiring += handle.Dispose;
            if (!mod.Alive) End(handle);  // it unloaded on another thread meanwhile
        }
        return handle;
    }

    internal static bool Change(AirCurrent handle, AirColumn column)
    {
        var now = Now();
        lock (Gate)
        {
            var old = handle.Info;
            if (handle.Ended || now >= old.EndClock || !Orders.TryGetValue(old.Id, out var order)) return false;
            var at = Start(now, column);
            handle.Info = new(old.Id, old.Owner, column, at, old.Players);
            Publish(order, new(old.Id, at, column, old.Owner, order.For != null));
            return true;
        }
    }

    // A replacement can overtake a delayed start. Late joiners get exactly the remaining intervals.
    private static void Publish(Order order, AirChange change)
    {
        for (var i = Edits.Count - 1; i >= 0; --i)
        {
            var e = Edits[i];
            if (e.Order != order) continue;
            if (e.Change.At >= change.At) Edits.RemoveAt(i);
            else if (e.Until > change.At) Edits[i] = e with { Until = change.At };
        }
        // A withdrawal can count from the very next clock. It stays until every seat has taken it.
        Edits.Add(new(++_revision, order, change,
            change.Column is { } c ? AirTimeline.After(change.At, c.Duration) : change.At + Lead));
    }

    internal static void End(AirCurrent handle)
    {
        lock (Gate)
        {
            if (handle.Ended) return;
            Volatile.Write(ref handle.Ended, true);
            var now = _time.GetValueOrDefault();
            var last = handle.Info;
            if (Orders.Remove(last.Id, out var order) && last.EndClock > now)
            {
                // Air that has not started never does. Air that blows keeps the notice, or ends where both sides
                // already expect it to: its own end, or the start of a version that now never comes.
                var stop = now + Lead;
                foreach (var e in Edits)
                {
                    var next = e.Change.At > now ? e.Change.At : e.Until;
                    if (e.Order == order && next > now) stop = Math.Min(stop, next);
                }
                handle.Info = new(last.Id, last.Owner, last.Column, last.StartClock, stop, true, last.Players);
                Publish(order, new(last.Id, stop, null));
            }
        }
        Interlocked.Exchange(ref handle.Detach, null)?.Invoke();
    }

    internal static IReadOnlyList<AirCurrentInfo> List(string? owner)
    {
        Game.AssertTickThread();
        lock (Gate) return Orders.Values.Select(o => o.Handle.Info).Where(i => owner == null || i.Owner == owner).ToArray();
    }

    private static long Count(Join join) =>
        Counts.TryGetValue(join.Entity, out var c) && c.Who == join ? c.Count : 0;

    private static AirSupport Support(EntityId id, out NetPeer? peer)
    {
        peer = null;
        if (FakeClock != null) return AirSupport.Ready;
        if (!Capabilities.Is(AirCurrents.Capability)) return AirSupport.Unavailable;
        if (Client.IsHosting && Client.LocalPlayer == id) return AirSupport.Ready;
        if (!Network.Available || !Capabilities.Is("players.input.replicated")) return AirSupport.Unavailable;
        peer = Network.PeerOf(id);
        return RulesNet.AirSupportOf(peer);
    }

    internal static AirReading Read(EntityId id)
    {
        if (FakeClock == null && Client.IsRemote)
        {
            if (id != Client.LocalPlayer) return new(AirSupport.Unavailable, default, 0, null);
            lock (Gate)
                if (_remote is { } r) return new(r.Support, r.Pilot.Predicted, 0, null);
            var server = Network.Server;
            return new(server is { State: NetPeerState.Ready } && server.HasChannel(Rules.ChannelName) &&
                server.Properties.GetValueOrDefault(AirCurrents.Capability) == "1" && Capabilities.Is(AirCurrents.Capability)
                ? AirSupport.Ready : server is null or { State: NetPeerState.Connecting } ? AirSupport.Pending : AirSupport.Unavailable,
                default, 0, null);
        }
        // a read, also behind Kiln's own rules answer: without kiln.players it says Unavailable instead of throwing
        if (!Players.Available || Players.Find(id) is not { InGame: true } p) return new(AirSupport.Unavailable, default, 0, null);
        var who = new Join(p);
        var support = Support(id, out var peer);
        lock (Gate)
        {
            if (support == AirSupport.Ready && Seats.TryGetValue(id, out var s) && s.Who == who && s.Peer == peer)
                return new(s.Support, s.Pilot.Last, s.Pilot.Mismatches, s.Pilot.Matching());
            if (support == AirSupport.Ready && _serverFailed) support = AirSupport.Unavailable;
            if (support == AirSupport.Ready && Orders.Values.Any(o => o.For?.Contains(who) != false)) support = AirSupport.Pending;
            return new(support, default, Count(who), null);
        }
    }

    private static void Remove(Seat s)
    {
        Counts[s.Who.Entity] = (s.Who, s.Pilot.Mismatches);
        Seats.Remove(s.Who.Entity);
    }

    private static Seat? Sync(Join who, NetPeer? peer, long now)
    {
        lock (Gate)
        {
            Seats.TryGetValue(who.Entity, out var s);
            s?.Pilot.Plan.Trim(now - Replay);
            if (s != null && (s.Who != who || s.Peer != peer || s.Pilot.Plan.Empty && s.Outgoing.Count == 0))
            {
                Remove(s);
                s = null;
            }
            foreach (var e in Edits)
            {
                if (e.Revision <= (s?.Revision ?? 0) || e.Order.For?.Contains(who) == false ||
                    _serverFailed && e.Change.Column != null) continue;
                if (s == null)
                {
                    if (e.Change.Column == null || e.Until <= now) continue;
                    // A player who arrives while air blows, or shortly before, gets the full notice too, keeping
                    // the original ramp and expiry. A freshly scheduled edit still has it, less a step or two.
                    var late = Edits.Any(x => x.Change.Column != null && x.Until > now && x.Change.At < now + Lead - 8 &&
                        x.Order.For?.Contains(who) != false);
                    Seats[who.Entity] = s = new(who, peer, ++_session, late ? now + Lead : now, Count(who));
                }
                s.Pilot.Plan.Put(e.Change);
                if (peer != null) s.Outgoing.Enqueue(new(s.Pilot.Session, e.Change, s.Pilot.From));
            }
            if (s == null) return null;
            s.Revision = _revision;
            if (s.Failed) s.Pilot.Last = default;
            else if (_serverFailed) Fail(s, now);
            // A stop can overtake every future version. Keep trying until the client has
            // heard it or even its last successfully sent version would have ended.
            if (s.Pilot.Plan.Empty && (s.Outgoing.Count == 0 || now >= s.SentUntil))
            {
                Remove(s);
                return null;
            }
            return s;
        }
    }

    private static void Tick(in TickInfo t)
    {
        var now = Extend(t.Clock);
        if (_remote != null) { ClientTick(now); return; }
        AirCurrent[] expired;
        lock (Gate)
        {
            expired = Orders.Values.Select(o => o.Handle).Where(h => h.Info.EndClock <= now).ToArray();
            Edits.RemoveAll(e => e.Until <= now);
        }
        foreach (var h in expired) End(h);
        var fake = FakeClock != null;
        var present = new HashSet<EntityId>();
        bool server = false, prediction = false, sending = false;
        foreach (var p in Players.All)
        {
            if (!p.InGame || Support(p.Entity, out var peer) != AirSupport.Ready) continue;
            var who = new Join(p);
            lock (Gate)
                if (!Seats.ContainsKey(p.Entity) && !Edits.Any(e => e.Change.Column != null && e.Order.For?.Contains(who) != false)) continue;
            present.Add(p.Entity);
            var s = Sync(who, peer, now);
            if (s == null) continue;
            // Keep the session for late diagnostics and replay across a gap between columns. The
            // server no longer needs a hook once even the oldest accepted packet is past the end.
            // A game that can't move its player this way still hears what blows where.
            var live = !s.Failed && s.Pilot.Plan.ExtendsPast(now - 8);
            server |= live;
            prediction |= !s.Failed && peer == null && !s.Pilot.Plan.Empty;
            if (fake) continue;
            if (live)
            {
                EnsureStages(server: true, prediction: peer == null);
                if (_serverFailed) lock (Gate) Fail(s, now);
                else if (peer == null && _predictionFailed) lock (Gate) { s.Failed = true; s.Pilot.Last = default; }
                else if (!StagesReady(peer == null)) continue;
                else if (peer == null) lock (Gate) s.Pilot.Confirm(s.Pilot.Session);
            }
            else lock (Gate) s.Pilot.Last = default;
            if (peer == null) continue;
            while (s.Outgoing.TryPeek(out var message) && RulesNet.AirChannel?.SendTo(peer, message) == true)
            {
                if (message.Change.Column is { } c)
                    s.SentUntil = Math.Max(s.SentUntil, AirTimeline.After(message.Change.At, c.Duration));
                s.Outgoing.Dequeue();
            }
            sending |= s.Outgoing.Count != 0;
        }
        bool idle;
        lock (Gate)
        {
            foreach (var s in Seats.Values.Where(s => !present.Contains(s.Who.Entity)).ToArray()) Remove(s);
            idle = Orders.Count == 0 && !server && !prediction && !sending;
            if (idle) Edits.Clear();
        }
        if (idle) Stop();
        else
        {
            if (!server) { _server?.Dispose(); _server = null; }
            if (!prediction) { _prediction?.Dispose(); _prediction = null; }
        }
    }

    // This server lost its movement stage. A game that already predicts the lift has to stop as well.
    private static void Fail(Seat s, long now)
    {
        s.Failed = true;
        s.Pilot.Last = default;
        foreach (var row in s.Pilot.Plan.Announced(now, s.Who.Entity))
        {
            AirChange stop = new(row.Id, now, null);
            s.Pilot.Plan.Put(stop);
            if (s.Peer != null) s.Outgoing.Enqueue(new(s.Pilot.Session, stop, s.Pilot.From));
        }
    }

    internal static void Receive(NetPeer peer, AirReport report)
    {
        lock (Gate)
        {
            if (!Seats.TryGetValue(peer.Player, out var s) || s.Peer != peer ||
                s.Pilot.Session != report.Session || s.Failed) return;
            if (!report.Active) { s.Failed = true; s.Pilot.Last = default; return; }
            s.Pilot.Confirm(report.Session);
            foreach (var sample in report.Samples)
                if (sample.Clock >= _time - Replay && sample.Clock <= _time + Replay) s.Pilot.Compare(true, sample);
        }
    }

    internal static void Receive(AirMessage message)
    {
        if (!Client.IsRemote || !Capabilities.Is(AirCurrents.Capability)) return;
        var local = Client.LocalPlayer;
        lock (Gate)
        {
            if (_remote == null || _remote.Pilot.Session < message.Session)
            {
                _remote = new(new(local, 0, 0), null, message.Session, message.From, 0);
                _time = _time is { } known ? AirTimeline.Near((uint)known, message.From) : message.From;
                _ack = null;
            }
            if (_remote.Pilot.Session != message.Session) return;
            _remote.Pilot.Plan.Put(message.Change);
        }
        _tick ??= ServiceTick.Add("kiln air currents", Tick);
    }

    private static void ClientTick(long now)
    {
        EnsureStages(server: false, prediction: true);
        var active = _prediction?.State == WrapState.Active;
        var failed = _predictionFailed;
        AirReport? report = null;
        bool empty;
        var local = Client.LocalPlayer;
        lock (Gate)
        {
            var r = _remote!;
            if (r.Who.Entity == EntityId.None) r.Who = new(local, 0, 0);
            // No local player for a moment (still loading) is no other player.
            r.Failed |= failed || local != EntityId.None && r.Who.Entity != local;
            var pilot = r.Pilot;
            pilot.Plan.Trim(now - Replay);
            empty = pilot.Plan.Empty;
            var ok = active && !r.Failed && local != EntityId.None;
            if (ok || r.Failed)
            {
                // The server compares a step in the air right when it takes it. Steps outside can travel together.
                var due = _ack != ok || pilot.Urgent || now - _reported >= 15 || now < _reported;
                var samples = ok && due ? pilot.TakeSamples() : [];
                if (_ack != ok || samples.Length != 0) report = new(pilot.Session, ok, samples);
            }
        }
        if (report is { } m && RulesNet.AirChannel?.SendToServer(m) == true)
        {
            lock (Gate)
            {
                if (_remote?.Pilot.Session != m.Session) return;
                _ack = m.Active;
                _reported = now;
                if (m.Active) _remote.Pilot.Confirm(m.Session);
            }
        }
        if (empty) Disconnected();
    }

    internal static void Disconnected()
    {
        if (_remote == null) return;
        lock (Gate)
        {
            _remote = null;
            _time = null;  // Clock and Announced read it from any thread
        }
        Stop();
    }

    private static void Stop()
    {
        _tick?.Dispose();
        _tick = null;
        RemoveStages();
    }

    internal static void Close()
    {
        AirCurrent[] handles;
        Warned = 0;
        lock (Gate)
        {
            handles = Orders.Values.Select(o => o.Handle).ToArray();
            Orders.Clear();
            Edits.Clear();
            Seats.Clear();
            Counts.Clear();
            _remote = null;
            _time = null;
        }
        foreach (var h in handles) End(h);
        Stop();
    }

    internal static AirReading Simulate(EntityId player, uint clock, uint ticks, WorldPosition p, bool open, bool confirmed, bool prediction)
    {
        if (FakeClock == null) throw new InvalidOperationException("An air step needs a harness.");
        if (Players.Find(player) is not { InGame: true } current) return Read(player);
        var s = Sync(new(current), null, Now());
        if (s == null) return Read(player);
        var pilot = s.Pilot;
        if (confirmed) pilot.Confirm(pilot.Session);
        if (!open)
        {
            // As in the game: a closed wing gives no clock, so no reading and nothing to compare.
            if (prediction) pilot.Predicted = default;
            else pilot.Last = default;
            return new(s.Support, default, pilot.Mismatches, null);
        }
        var sample = pilot.Move(prediction, AirTimeline.Near(clock, pilot.From), ticks, p, open);
        return new(s.Support, sample, pilot.Mismatches, pilot.Matching());
    }
}
