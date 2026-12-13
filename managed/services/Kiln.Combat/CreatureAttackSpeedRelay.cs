// SPDX-License-Identifier: MIT
// Creature attack speed on kiln:speed (ActionSpeedRelay's channel, v1, required: false): message CreatureInstances (7,
// since 0.2.0-dev.33). The authority sends the attack instances it plays at a rate (entity, sequence id, trigger time:
// the sequence runtime id the game replicates, the rate and this peer's replica create tick), never its local serials or incarnations:
//  - a snapshot (every instance now) to each client when its Kiln handshake is done (a client still on its loading screen
//    keeps it: the instances match nothing until the creature's replica plays them) and every 50 steps while any exist;
//  - in between, the changes of each step (1 means ended, 0 revokes the rate), numbered 1, 2, 3 ... in a session: a
//    client applies a change message only right after the one before it, and otherwise waits for the next snapshot. A
//    snapshot carries the number of the last change it includes (it takes no number of its own), so a snapshot sent to
//    one joining client leaves the others' numbering whole; a client applies a snapshot that is not older than what it
//    has.
// Every message carries the server world session; a client that sees another session, or leaves its server, drops what
// it kept. A client keeps an ended instance a few seconds (its own playback is behind the server's), then drops it.
// A host shares its authority's instances with its own client world here once (in process) and ignores its own copies.
// A client of an older Kiln drops message 7 and plays creatures at the game's timing; the server's hits stay the
// server's (presentation never decides a hit).
namespace Kiln;

internal static unsafe partial class CreatureAttackSpeedRelay
{
    public const ushort MsgCreatures = 7;
    internal const int MaxRows = CreatureSpeedNative.MaxInstances;
    internal const long LingerMs = 3000;   // a client keeps an ended instance this long
    internal const ulong SnapshotEvery = 50;

    internal readonly record struct Row(uint Entity, uint Sequence, long Trigger, float Rate, uint CreateTick = 0);
    internal sealed record CreatureMsg(byte Version, uint Session, uint Seq, bool Snapshot, Row[] Rows);

    private static readonly object Lock = new();
    private static readonly uint Salt = (uint)Random.Shared.Next();
    // server side: what the clients were told last, and the numbering
    private static Dictionary<(uint, uint, long), float> _sent = new();
    // At most one entry per rated body. A later Clear must revoke even a viewer's ended swings.
    private static readonly Dictionary<uint, (uint Incarnation, double Rate)> Ended = new();
    private static uint _seq;
    private static bool _snapshotDue;
    private static long _sentSession = -1, _serverEpoch;
    // a client (or a host's own client world): the instances it may play, with the time an ended one ended
    private static readonly Dictionary<(uint Entity, uint Sequence, long Trigger), (float Rate, long EndedAt, uint CreateTick, uint LocalIncarnation)> Kept = new();
    private static uint _session, _lastSeq;
    // A later snapshot from an earlier world on this connection must never move the viewer backwards.
    private static readonly HashSet<uint> Retired = new();
    private static bool _haveSession, _gap, _dirty, _ownView;
    private static long _received, _sentCount;

    // ---- seams (tests) ----
    internal static Func<long> Now = static () => Environment.TickCount64;
    internal static Func<bool> IsOwnCopy = static () =>
    {
        try
        {
            return ActionSpeedState.IsHosting();
        }
        catch (Exception)
        {
            return false;
        }
    };
    internal static Func<bool> IsServerSide = static () =>
    {
        try
        {
            return !ActionSpeedState.IsJoinedClient();
        }
        catch (Exception)
        {
            return false;
        }
    };
    internal static Func<CreatureMsg, int>? SendToAllHook;  // tests: what the server broadcasts

    public static long Received => Interlocked.Read(ref _received);
    public static long Sent => Interlocked.Read(ref _sentCount);

    /// <summary>The session id on the wire: the server world session of this process, salted per process (a restarted
    /// server's first session is not the last one's).</summary>
    internal static uint WireSession() => (uint)CreatureAttackSpeedState.Session() ^ Salt;

    // ---- the wire ----

    internal static void Encode(NetWriter w, CreatureMsg m)
    {
        w.Byte(m.Version).UInt32(m.Session).UInt32(m.Seq).Byte(m.Snapshot ? (byte)0 : (byte)1);
        w.UInt16((ushort)m.Rows.Length);
        foreach (var r in m.Rows) w.UInt32(r.Entity).UInt32(r.Sequence).Int64(r.Trigger).Single(r.Rate).UInt32(r.CreateTick);
    }

    internal static CreatureMsg Decode(ref NetReader r)
    {
        var version = r.Byte();
        if (version != ActionSpeedRelay.WireVersion)
            throw new NetFormatException($"{ActionSpeedRelay.ChannelName}: creature instances version {version}, this Kiln reads {ActionSpeedRelay.WireVersion}");
        var session = r.UInt32();
        var seq = r.UInt32();
        var kind = r.Byte();
        if (kind > 1) throw new NetFormatException($"{ActionSpeedRelay.ChannelName}: creature instances kind {kind}");
        int n = r.UInt16();
        if (n > MaxRows) throw new NetFormatException($"{ActionSpeedRelay.ChannelName}: {n} creature instances (at most {MaxRows})");
        var rows = new Row[n];
        for (var i = 0; i < n; i++) rows[i] = new Row(r.UInt32(), r.UInt32(), r.Int64(), r.Single(), r.UInt32());
        return new CreatureMsg(version, session, seq, kind == 0, rows);
    }

    // ---- server side (tick thread) ----

    /// <summary>The authority's instances now (kiln.combat.speed's creature_instances).</summary>
    internal static Func<Row[]> Poll = static () =>
    {
        var m = CreatureSpeedNative.M;
        if (m == null || m->CreatureInstances == null) return [];
        uint n = 0;
        if (m->CreatureInstances(null, 0, &n) != CreatureSpeedNative.Ok || n == 0) return [];
        var buf = new CreatureSpeedNative.Instance[Math.Min(n, (uint)MaxRows)];
        fixed (CreatureSpeedNative.Instance* p = buf)
            if (m->CreatureInstances(p, (uint)buf.Length, &n) != CreatureSpeedNative.Ok) return [];
        return buf.Take((int)Math.Min(n, (uint)buf.Length)).Select(i => new Row(i.Entity, i.Sequence, i.TriggerTime, i.Rate)).ToArray();
    };

    /// <summary>Every step (ActionSpeedRelay's sweep): on the server side the changes go out and, every 50 steps while any
    /// exist, a snapshot; a host's own client world gets its authority's instances; a client drops instances that ended
    /// a while ago.</summary>
    internal static void Tick(ulong step)
    {
        TrackReplicas();
        if (IsServerSide())
        {
            ServerTick(step);
            if (IsOwnCopy()) Expire();  // a host's client world
        }
        else
        {
            Expire();
        }
    }

    private static void ServerTick(ulong step)
    {
        // Never take the state gate inside the relay lock. A stop can race the
        // native poll even before Lifecycle has advanced its session number.
        var session = CreatureAttackSpeedState.Session();
        long epoch;
        lock (Lock)
        {
            if (_sentSession != -1 && _sentSession != session) ServerReset();
            epoch = _serverEpoch;
        }
        var applied = CreatureAttackSpeedState.Applied;
        var rated = applied.Count > 0;
        lock (Lock)
        {
            if (_sent.Count == 0 && Ended.Count == 0 && !rated && (!_snapshotDue || step % SnapshotEvery != 17)) return;
        }
        var now = rated ? Poll() : [];
        CreatureMsg? changes = null, snapshot = null;
        lock (Lock)
        {
            if (epoch != _serverEpoch || session != CreatureAttackSpeedState.Session()) return;
            if (session != _sentSession)
            {
                _sentSession = session;
                _sent = new Dictionary<(uint, uint, long), float>();
                _seq = 0;
            }
            var next = new Dictionary<(uint, uint, long), float>();
            SentEntities.Clear();
            foreach (var r in now)
            {
                next[(r.Entity, r.Sequence, r.Trigger)] = r.Rate;
                SentEntities.Add(r.Entity);
            }
            // A complete snapshot retires any lingering swings from the previous publication.
            var revokeEnded = Ended.Any(kv => !applied.TryGetValue(kv.Key, out var body) || kv.Value != body);
            var diff = new List<Row>();
            foreach (var (k, rate) in next)
                if (!_sent.TryGetValue(k, out var was) || was != rate) diff.Add(new Row(k.Item1, k.Item2, k.Item3, rate));
            foreach (var (k, previous) in _sent)
            {
                if (next.ContainsKey(k)) continue;
                // Let a delayed viewer finish an ordinary swing. A revoked rate must stop immediately.
                var ended = applied.TryGetValue(k.Item1, out var body) && (float)body.Rate == previous;
                if (ended) Ended[k.Item1] = body;
                diff.Add(new Row(k.Item1, k.Item2, k.Item3, ended ? 1.0f : 0.0f));
            }
            _sent = next;
            if (diff.Count > 0) changes = new CreatureMsg(ActionSpeedRelay.WireVersion, WireSession(), ++_seq, false, diff.Take(MaxRows).ToArray());
            _snapshotDue |= changes is not null;
            if (_replicaChanged || revokeEnded || (step % SnapshotEvery == 17 && (next.Count > 0 || _snapshotDue)))
            {
                if ((_replicaChanged || revokeEnded) && changes is null) ++_seq;
                // Keep one idle recovery if a peer lost its proof just as the last swing ended.
                _snapshotDue = revokeEnded || (_replicaChanged && next.Count == 0);
                Ended.Clear();
                _replicaChanged = false;
                snapshot = new CreatureMsg(ActionSpeedRelay.WireVersion, WireSession(), _seq, true, Snapshot(next));
            }
            // Publish the host view before allowing a concurrent reset to clear it.
            if (IsOwnCopy())
            {
                if (changes is not null) Apply(changes, own: true, applied);
                if (snapshot is not null) Apply(snapshot, own: true, applied);
            }
        }
        if (changes is not null) Broadcast(changes);
        // Backpressure can reject even the last, empty snapshot. Keep retrying on the
        // normal snapshot cadence while this world still owns the failed send.
        if (snapshot is not null && !Broadcast(snapshot))
            lock (Lock)
                if (_sentSession != -1 && snapshot.Session == WireSession()) _snapshotDue = true;
    }

    private static Row[] Snapshot(Dictionary<(uint, uint, long), float> list) =>
        list.OrderBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2).ThenBy(kv => kv.Key.Item3).Take(MaxRows)
            .Select(kv => new Row(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value)).ToArray();

    private static bool Broadcast(CreatureMsg m)
    {
        try
        {
            if (SendToAllHook is { } hook)
            {
                Interlocked.Add(ref _sentCount, hook(m));
                return true;
            }
            if (ActionSpeedRelay.Channel is not { } ch) return true;
            var complete = true;
            foreach (var peer in Network.Peers)
            {
                if (peer.State != NetPeerState.Ready || !peer.HasChannel(ActionSpeedRelay.ChannelName)) continue;
                if (ch.SendTo(peer, ForPeer(m, peer.Id))) Interlocked.Increment(ref _sentCount);
                else complete = false;
            }
            return complete;
        }
        catch (Exception e)
        {
            SpeedLog.Warn($"sending creature attack instances failed: {e.Message}");
            return false;
        }
    }

    /// <summary>A client's handshake is done: it gets every instance now (a snapshot, also an empty one: a new join knows
    /// the session).</summary>
    internal static CreatureMsg? InitialFor()
    {
        lock (Lock)
        {
            if (_sentSession != CreatureAttackSpeedState.Session()) return new CreatureMsg(ActionSpeedRelay.WireVersion, WireSession(), 0, true, []);
            // A handshake may fall between a body replacement and the next relay sweep. Never
            // relabel yesterday's instance with the replica generation of its replacement.
            var current = _sent.Count == 0 ? [] : Poll().Where(r =>
                _sent.TryGetValue((r.Entity, r.Sequence, r.Trigger), out var rate) && rate == r.Rate).ToArray();
            return new CreatureMsg(ActionSpeedRelay.WireVersion, WireSession(), _seq, true, current);
        }
    }

    /// <summary>The server world stopped: the next session numbers anew, and a host's own client world forgets.</summary>
    internal static void ServerReset()
    {
        lock (Lock)
        {
            _sent = new Dictionary<(uint, uint, long), float>();
            ++_serverEpoch;
            _seq = 0;
            Ended.Clear();
            _replicaChanged = _snapshotDue = false;
            _sentSession = -1;
            SentEntities.Clear();
            // Send tracking belongs to the world's peer events. The first Set may follow this world's creates.
            ClearRemote();  // Client.IsHosting may already be false while the server is stopping.
        }
    }

    // ---- client side (main thread) ----

    internal static void OnMessage(CreatureMsg m)
    {
        Interlocked.Increment(ref _received);
        if (IsOwnCopy()) return;  // a host plays its authority's instances already
        Apply(m, own: false);
    }

    private static void Apply(CreatureMsg m, bool own, IReadOnlyDictionary<uint, (uint Incarnation, double Rate)>? local = null)
    {
        uint Body(uint entity) => local is not null && local.TryGetValue(entity, out var body) ? body.Incarnation : 0;
        var now = Now();
        lock (Lock)
        {
            if (!_haveSession || m.Session != _session || own != _ownView)
            {
                if (Retired.Contains(m.Session)) return;
                if (_haveSession) Retired.Add(_session);
                // another server world (or the first message): nothing kept belongs to it
                Kept.Clear();
                _session = m.Session;
                _ownView = own;
                _haveSession = true;
                _lastSeq = 0;
                _gap = false;
                _dirty = true;
            }
            if (m.Snapshot)
            {
                if (m.Seq < _lastSeq) return;  // older than what was applied
                var present = new HashSet<(uint, uint, long)>();
                foreach (var r in m.Rows)
                {
                    if (!Playable(r)) continue;
                    var k = (r.Entity, r.Sequence, r.Trigger);
                    present.Add(k);
                    Kept[k] = (r.Rate, 0, r.CreateTick, Body(r.Entity));
                }
                foreach (var k in Kept.Keys.ToArray())
                    if (!present.Contains(k)) Kept.Remove(k);  // a snapshot can also revoke an ended swing
                _lastSeq = m.Seq;
                _gap = false;
                _dirty = true;
            }
            else
            {
                if (_gap || m.Seq != _lastSeq + 1)
                {
                    // a change message out of order (or after a missed one): wait for the next snapshot
                    if (m.Seq > _lastSeq)
                    {
                        _gap = true;
                        _lastSeq = m.Seq;  // a healing snapshot must cover every observed change
                        Kept.Clear();
                        _dirty = true;
                    }
                    PushIfDirty();
                    return;
                }
                foreach (var r in m.Rows)
                {
                    if (r.Entity == 0 || r.Sequence == 0) continue;
                    var k = (r.Entity, r.Sequence, r.Trigger);
                    if (r.Rate == 0.0f) Kept.Remove(k);
                    else if (r.Rate == 1.0f || !Playable(r))
                    {
                        if (Kept.TryGetValue(k, out var v) && v.EndedAt == 0) Kept[k] = (v.Rate, now, v.CreateTick, v.LocalIncarnation);
                    }
                    else
                    {
                        Kept[k] = (r.Rate, 0, r.CreateTick, Body(r.Entity));
                    }
                }
                _lastSeq = m.Seq;
                _dirty = true;
            }
        }
        PushIfDirty();
    }

    private static bool Playable(Row r) =>
        r.Entity > 1023 && r.Sequence != 0 && float.IsFinite(r.Rate) && r.Rate > 0 && r.Rate != 1.0f;

    /// <summary>Drops instances that ended more than <see cref="LingerMs"/> ago.</summary>
    internal static void Expire()
    {
        var now = Now();
        lock (Lock)
            // Dictionary permits removal during enumeration on this runtime.
            foreach (var (k, v) in Kept)
                if (v.EndedAt != 0 && now - v.EndedAt > LingerMs)
                {
                    Kept.Remove(k);
                    _dirty = true;
                }
        PushIfDirty();
    }

    private static void PushIfDirty()
    {
        CreatureSpeedNative.Instance[] list;
        lock (Lock)
        {
            if (!_dirty) return;
            _dirty = false;
            // Never let a lagging viewer's old swings crowd out current ones, or grow the retained list unbounded.
            if (Kept.Count > MaxRows)
                foreach (var key in Kept.OrderByDescending(kv => kv.Value.EndedAt == 0).ThenByDescending(kv => kv.Value.EndedAt)
                             .Skip(MaxRows).Select(kv => kv.Key).ToArray())
                    Kept.Remove(key);
            ViewedEntities.Clear();
            if (!_ownView)
                foreach (var key in Kept.Keys) ViewedEntities.Add(key.Entity);
            list = Kept.Where(kv => _ownView ? kv.Value.LocalIncarnation != 0 : (kv.Value.CreateTick != 0 && kv.Value.CreateTick == Generation(0, kv.Key.Entity)))
                .OrderBy(kv => kv.Key.Entity).Select(kv => new CreatureSpeedNative.Instance
            {
                Entity = kv.Key.Entity, Sequence = kv.Key.Sequence, TriggerTime = kv.Key.Trigger, Rate = kv.Value.Rate,
                LocalIncarnation = kv.Value.LocalIncarnation,
            }).ToArray();
            // Serialize the copy and the write together. A disconnect must not clear native state
            // between a host tick taking its copy and publishing that stale copy.
            var m = CreatureSpeedNative.M;
            if (m == null || m->SetRemoteCreatureInstances == null) return;
            fixed (CreatureSpeedNative.Instance* p = list)
                _dirty = m->SetRemoteCreatureInstances(p, (uint)list.Length) != CreatureSpeedNative.Ok;
        }
    }

    /// <summary>A client left its server (or a host's world stopped): everything kept goes.</summary>
    internal static void ClearRemote()
    {
        lock (Lock)
        {
            Kept.Clear();
            Retired.Clear();
            Generations.Remove(0);
            _ownView = _haveSession = false;
            _lastSeq = 0;
            _gap = false;
            _dirty = true;
        }
        PushIfDirty();
    }

    /// <summary>What this process may play now (tests, the status).</summary>
    internal static IReadOnlyDictionary<(uint Entity, uint Sequence, long Trigger), (float Rate, long EndedAt)> Playing
    {
        get
        {
            lock (Lock) return Kept.ToDictionary(kv => kv.Key, kv => (kv.Value.Rate, kv.Value.EndedAt));
        }
    }

    /// <summary>Tests: forget everything.</summary>
    internal static void Reset()
    {
        lock (Lock)
        {
            _sent = new Dictionary<(uint, uint, long), float>();
            _seq = 0;
            _snapshotDue = false;
            _sentSession = -1;
            Kept.Clear();
            Retired.Clear();
            _session = _lastSeq = 0;
            Ended.Clear();
            Generations.Clear();
            ViewedEntities.Clear();
            SentEntities.Clear();
            _trackSession = -1;
            _replicaChanged = _ownView = _haveSession = _gap = _dirty = false;
        }
    }

    /// <summary>Tests: the client's handling of a received message.</summary>
    internal static void Receive(CreatureMsg m) => OnMessage(m);
}
