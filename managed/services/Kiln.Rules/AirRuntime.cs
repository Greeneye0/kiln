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
    internal static Func<uint>? FakeClock;
    internal static bool Running => _tick != null;

    private static long Extend(uint clock)
    {
        var now = _time.HasValue ? AirTimeline.Near(clock, _time.Value) : clock;
        _time = now;
        return now;
    }

    private static long Now()
    {
        if (FakeClock != null) return Extend(FakeClock());
        var t = RulesInternalNative.T;
        uint clock;
        if (!Capabilities.Is(AirCurrents.Capability) || t == null || t->AirStep(null, null, 0, 0, 0, &clock, null) != 0)
            throw ServiceCaps.Unavailable(AirCurrents.Capability, "Air currents need a server world with the glider movement stage.");
        return Extend(clock);
    }

    internal static AirCurrent Create(AirColumn column, EntityId[]? players, ModContext? mod)
    {
        var now = Now();
        HashSet<Join>? targets = players?.Select(Players.Find).OfType<Player>().Where(p => p.InGame)
            .Select(p => new Join(p)).ToHashSet();
        var info = new AirCurrentInfo(++_id, mod?.Info.Id ?? "kiln", column, AirTimeline.After(now + Lead, column.Delay),
            targets == null ? null : Array.AsReadOnly(targets.Select(j => j.Entity).ToArray()));
        var handle = new AirCurrent(info);
        lock (Gate)
        {
            var order = new Order(handle, targets);
            Orders.Add(info.Id, order);
            Publish(order, new(info.Id, info.StartClock, column));
        }
        _tick ??= ServiceTick.Add("kiln air currents", Tick);
        if (mod != null)
        {
            handle.Detach = () => mod.Retiring -= handle.Dispose;
            if (!mod.TryOnRetiring(handle.Dispose)) End(handle);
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
            var at = AirTimeline.After(now + Lead, column.Delay);
            handle.Info = new(old.Id, old.Owner, column, at, old.Players);
            Publish(order, new(old.Id, at, column));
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
        Edits.Add(new(++_revision, order, change,
            change.Column is { } c ? AirTimeline.After(change.At, c.Duration) : change.At));
    }

    internal static void End(AirCurrent handle)
    {
        lock (Gate)
        {
            if (handle.Ended) return;
            Volatile.Write(ref handle.Ended, true);
            if (Orders.Remove(handle.Info.Id, out var order))
                Publish(order, new(handle.Info.Id, _time.GetValueOrDefault() + Lead, null));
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
        if (!Network.Available) return AirSupport.Unavailable;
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
        if (Players.Find(id) is not { InGame: true } p) return new(AirSupport.Unavailable, default, 0, null);
        var who = new Join(p);
        var support = Support(id, out var peer);
        lock (Gate)
        {
            if (support == AirSupport.Ready && Seats.TryGetValue(id, out var s) && s.Who == who && s.Peer == peer)
                return new(s.Support, s.Pilot.Last, s.Pilot.Mismatches, s.Pilot.Matching());
            return new(support, default, Count(who), null);
        }
    }

    private static void Remove(Seat s)
    {
        Counts[s.Who.Entity] = (s.Who, s.Pilot.Mismatches);
        Seats.Remove(s.Who.Entity);
    }

    private static Seat? Sync(Join who, NetPeer? peer, long now, bool stage, bool failed)
    {
        lock (Gate)
        {
            if (Seats.TryGetValue(who.Entity, out var s) && (s.Who != who || s.Peer != peer))
            {
                Remove(s);
                s = null;
            }
            foreach (var e in Edits)
            {
                if (e.Revision <= (s?.Revision ?? 0) || e.Order.For?.Contains(who) == false) continue;
                if (s == null)
                {
                    if (e.Change.Column == null || e.Until <= now) continue;
                    // Already running when a player joins? Give that game advance notice too, keeping
                    // the original ramp and expiry. A freshly scheduled edit already has this lead.
                    var from = e.Change.At <= now ? now + Lead : Math.Min(now + Lead, e.Change.At);
                    Seats[who.Entity] = s = new(who, peer, ++_session, from, Count(who));
                }
                s.Pilot.Plan.Put(e.Change);
                if (peer != null) s.Outgoing.Enqueue(new(s.Pilot.Session, e.Change, s.Pilot.From));
            }
            if (s == null) return null;
            s.Revision = _revision;
            s.Pilot.Plan.Trim(now - (peer == null ? Replay : 8));
            if (s.Pilot.Plan.Empty && s.Outgoing.Count == 0)
            {
                Remove(s);
                return null;
            }
            if (failed) s.Failed = true;
            if (stage && peer == null && !s.Failed) s.Pilot.Confirm(s.Pilot.Session);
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
        foreach (var p in Players.All)
        {
            if (!p.InGame || Support(p.Entity, out var peer) != AirSupport.Ready) continue;
            var who = new Join(p);
            lock (Gate)
                if (!Seats.ContainsKey(p.Entity) && !Edits.Any(e => e.Change.Column != null && e.Order.For?.Contains(who) != false)) continue;
            present.Add(p.Entity);
            if (!fake) EnsureStages(server: true, prediction: peer == null);
            var s = Sync(who, peer, now, !fake && StagesReady(peer == null), !fake && StagesFailed(peer == null));
            if (peer == null || s == null || s.Failed || !StagesReady(false)) continue;
            while (s.Outgoing.TryPeek(out var message) && RulesNet.AirChannel?.SendTo(peer, message) == true)
                s.Outgoing.Dequeue();
        }
        bool idle;
        lock (Gate)
        {
            foreach (var s in Seats.Values.Where(s => !present.Contains(s.Who.Entity)).ToArray()) Remove(s);
            idle = Orders.Count == 0 && Seats.Count == 0;
            if (idle) Edits.Clear();
        }
        if (idle) Stop();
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
                _time = message.From;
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
            r.Failed |= failed || r.Who.Entity != local;
            var pilot = r.Pilot;
            pilot.Plan.Trim(now - Replay);
            empty = pilot.Plan.Empty;
            if (active && !r.Failed && local != EntityId.None) pilot.Confirm(pilot.Session);
            var ok = pilot.Confirmed && !r.Failed;
            if (ok || r.Failed)
            {
                var samples = ok ? pilot.TakeSamples() : [];
                if (_ack != ok || samples.Length != 0) report = new(pilot.Session, ok, samples);
            }
        }
        if (report is { } m && RulesNet.AirChannel?.SendToServer(m) == true) _ack = m.Active;
        if (empty) Disconnected();
    }

    internal static void Disconnected()
    {
        if (_remote == null) return;
        lock (Gate) _remote = null;
        _time = null;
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

    internal static AirReading Simulate(EntityId player, uint clock, WorldPosition p, bool open, bool confirmed, bool prediction)
    {
        if (FakeClock == null) throw new InvalidOperationException("An air step needs a harness.");
        if (Players.Find(player) is not { InGame: true } current) return Read(player);
        var s = Sync(new(current), null, Now(), confirmed, false);
        if (s == null) return Read(player);
        var pilot = s.Pilot;
        var sample = pilot.Move(prediction, AirTimeline.Near(clock, pilot.From), 1, p, open);
        return new(s.Support, sample, pilot.Mismatches, pilot.Matching());
    }
}
