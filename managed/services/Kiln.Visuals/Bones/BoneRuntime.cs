// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.34: what the bones of each character do. The server (a dedicated server or a host) holds the clips each
// character plays and sends them over kiln:bones; a joined client holds what it was sent; code turns are this PC's own. Every
// game that draws hands whole lists to the two sinks: BoneSinks.Own (the bones of mods' sets) and BoneSinks.Player (the
// player's own). Nothing here is saved.
using System.Numerics;

namespace Kiln;

/// <summary>The game and the network behind <see cref="BoneRuntime"/> (live: <see cref="BoneSync.LiveHost"/>; tests: a
/// fake).</summary>
internal interface IBoneHost
{
    /// <summary>This game holds the lists and sends them: a dedicated server, or a host.</summary>
    bool IsServer { get; }
    /// <summary>This game has a client world that draws: a host or a joined client.</summary>
    bool IsClient { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    int MaxMessageBytes { get; }
    /// <summary>The clock the sinks count by, in milliseconds: the performance counter, which is native's steady clock
    /// (kiln_own_bones.h, kiln_bone_layer.h). Another clock would put every clip at another place than this side thinks.</summary>
    long NowMs { get; }
    /// <summary><see cref="Environment.TickCount64"/>: what a mod reads.</summary>
    long TickMs { get; }
    /// <summary>The entity is in the server's world.</summary>
    bool Exists(EntityId entity);
    void Broadcast(ushort message, byte[] body);
    void Send(object peer, ushort message, byte[] body);
    void Raise(KilnEvent ev);
    void Log(LogLevel level, string text);
}

internal static class BoneRuntime
{
    private const int PruneEveryMs = 1000;
    private static int _epoch;

    /// <summary>Counts the server worlds that took their lists with them.</summary>
    internal static int Epoch => Volatile.Read(ref _epoch);
    // A joined client keeps a clip's start when a new frame says nearly the same: the age of a frame includes the trip.
    private const int SameStartMs = 250;

    /// <summary>One clip a character plays or is ending.</summary>
    private sealed class Play
    {
        public uint Clip;
        public float Weight, Speed, Place = float.NaN, FadeIn, FadeOut;
        public long Start, StartedTick, End;
        /// <summary>Joined client: its start was raised and its end not yet.</summary>
        public bool Announced;
    }

    private static readonly object Gate = new();
    private static IBoneHost _host = BoneSync.LiveHost.Instance;
    /// <summary>Server: what each character plays.</summary>
    private static readonly Dictionary<uint, List<Play>> Server = new();
    /// <summary>Server: whose list changed since it was last sent. A list goes out at most once a step, however often mods
    /// change it.</summary>
    private static readonly HashSet<uint> Changed = new();
    /// <summary>Joined client: what the server sent.</summary>
    private static readonly Dictionary<uint, List<Play>> Received = new();
    /// <summary>This PC's code turns, by character, mod (ordinal: the order they apply in) and joint.</summary>
    private static readonly Dictionary<uint, SortedDictionary<string, Dictionary<(uint Set, ushort Joint), BoneTurn>>> Turned = new();
    // The characters each sink holds a list that isn't empty for.
    private static readonly HashSet<uint> OwnClips = new(), PlayerClips = new(), OwnTurns = new(), PlayerTurns = new();
    private static IBoneSink? _ownTold, _playerTold;
    private static int _catalogTold = -1, _announcedFor = -1;
    private static bool _filesTold;
    private static readonly Dictionary<uint, int> Misses = new();
    private static readonly List<KilnEvent> Queued = new();
    private static readonly HashSet<string> Told = new(StringComparer.Ordinal);
    private static uint _clientSession, _serverSession;
    private static long _pruned;
    private static int _badFrames;

    internal static IBoneHost Host => _host;

    internal static void Reset(IBoneHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? BoneSync.LiveHost.Instance;
            Server.Clear();
            Changed.Clear();
            Received.Clear();
            VisualsRuntime.ResetLocalVisuals(turns: true);
            Turned.Clear();
            OwnClips.Clear();
            PlayerClips.Clear();
            OwnTurns.Clear();
            PlayerTurns.Clear();
            _ownTold = _playerTold = null;
            _catalogTold = _announcedFor = -1;
            _filesTold = false;
            Misses.Clear();
            Queued.Clear();
            Told.Clear();
            _clientSession = _serverSession = 0;
            _pruned = 0;
            _badFrames = 0;
        }
        BoneSync.Reset();
    }

    /// <summary>Tests: the characters with a miss counted, the once-lines remembered, and how many are.</summary>
    internal static int MissCount
    {
        get { lock (Gate) return Misses.Count; }
    }

    internal static int ToldCount
    {
        get { lock (Gate) return Told.Count; }
    }

    internal const int ToldLimit = 4096;

    // a character whose list ended: no more looks at it, and a miss it had is not the next one's with its id
    private static void DropServerLocked(uint entity)
    {
        Server.Remove(entity);
        Misses.Remove(entity);
    }

    /// <summary>A line said once (each <paramref name="key"/>). Keys name characters, so they are not kept for the life of
    /// the game: past <see cref="ToldLimit"/> they start again (a line may then be said once more).</summary>
    internal static void Once(string key, LogLevel level, string text)
    {
        lock (Gate)
        {
            if (Told.Contains(key)) return;
            if (Told.Count >= ToldLimit) Told.Clear();
            Told.Add(key);
        }
        _host.Log(level, text);
    }

    // ---- the server: what characters play ----

    internal static bool StartClip(EntityId character, BoneClipEntry clip, BonePlayOptions? o, float? held = null)
    {
        if (character.IsNone || !_host.Exists(character)) return false;
        BoneSync.EnsureStarted();
        List<KilnEvent> events = [];
        var changed = false;
        lock (Gate)
        {
            var now = _host.NowMs;
            if (Server.Count == 0) _serverSession = _host.ServerWorldSession;
            if (!Server.TryGetValue(character.Value, out var list)) Server[character.Value] = list = [];
            var weight = o?.Weight ?? clip.Weight;
            var speed = o?.Speed ?? clip.Speed;
            var fade = o?.Fade ?? clip.Fade;
            var place = held ?? o?.Place;
            var p = list.Find(x => x.Clip == clip.Number);
            if (p is null)
            {
                if (list.Count >= BoneWire.ClipsPer(_host.MaxMessageBytes))
                {
                    Once($"full:{character.Value}", LogLevel.Warn, $"bone clips: character {character.Value} already plays {list.Count} clips, as many as one message holds: {clip.Full} is not started");
                    if (list.Count == 0) DropServerLocked(character.Value);
                    return false;
                }
                list.Add(p = new Play { Clip = clip.Number, FadeIn = fade, FadeOut = fade, Weight = weight, Speed = speed, Start = now, StartedTick = _host.TickMs });
                p.Place = place ?? float.NaN;
                events.Add(new BoneClipStartedEvent(character, clip.Full, clip.DisplayName));
                changed = true;
            }
            else if (p.End != 0)
            {
                // it was ending: it starts again
                (p.Weight, p.Speed, p.FadeIn, p.FadeOut, p.Start, p.StartedTick, p.End) = (weight, speed, fade, fade, now, _host.TickMs, 0);
                p.Place = place ?? float.NaN;
                events.Add(new BoneClipStartedEvent(character, clip.Full, clip.DisplayName));
                changed = true;
            }
            else
            {
                var (start, startedTick, fadeIn) = (p.Start, p.StartedTick, p.FadeIn);
                var over = false;
                if (place is null)
                {
                    if (!float.IsNaN(p.Place)) start = now - At(p.Place, clip.Seconds, speed);                      // goes on from where it was held
                    else if (!clip.Loop) (start, startedTick, over) = (now, _host.TickMs, true);                    // a clip with an end starts over
                    else if (speed != p.Speed && speed > 0) start = now - (long)((now - p.Start) * (double)p.Speed / speed);  // keeps its place
                }
                // The fade counts from the start: when that moves, a clip that is all there must not fade in again.
                if (start != p.Start) fadeIn = FadeAt(p.FadeIn, now - p.Start, over ? 0 : now - start);
                var next = place ?? float.NaN;
                changed = weight != p.Weight || speed != p.Speed || fade != p.FadeOut || start != p.Start || !next.Equals(p.Place);
                (p.Weight, p.Speed, p.FadeOut, p.Start, p.StartedTick, p.FadeIn, p.Place) = (weight, speed, fade, start, startedTick, fadeIn, next);
            }
            if (changed) ChangedLocked(character.Value);
        }
        Raise(events);
        return true;

        static long At(float place, float seconds, float speed) => speed > 0 ? (long)(place * seconds * 1000 / speed) : 0;

        // The fade-in that is as far at age `to` as `fade` was at age `from`; 0: it is over.
        static float FadeAt(float fade, long from, long to) => from >= fade * 1000 ? 0 : from <= 0 ? fade : fade * to / from;
    }

    // Under Gate, server: this character's list goes to this game's sinks now, and to the joined clients with this step.
    private static void ChangedLocked(uint entity)
    {
        Changed.Add(entity);
        PushLocked(entity);
    }

    /// <summary>Server: puts a clip at a place for everyone, and starts it there when it doesn't play.</summary>
    internal static bool Hold(EntityId character, BoneClipEntry clip, float place)
    {
        if (character.IsNone || !_host.Exists(character)) return false;
        lock (Gate)
        {
            // already playing: only the place changes, the weight and speed stay as they were
            if (Server.TryGetValue(character.Value, out var list) && list.Find(x => x.Clip == clip.Number && x.End == 0) is { } p)
            {
                if (!p.Place.Equals(place))
                {
                    p.Place = place;
                    ChangedLocked(character.Value);
                }
                return true;
            }
        }
        return StartClip(character, clip, null, place);
    }

    internal static bool StopClip(EntityId character, BoneClipEntry clip, float? fade)
    {
        if (character.IsNone) return false;
        BoneClipEndedEvent ev;
        lock (Gate)
        {
            if (!Server.TryGetValue(character.Value, out var list) || list.Find(x => x.Clip == clip.Number && x.End == 0) is not { } p)
                return false;
            p.FadeOut = fade ?? clip.Fade;
            p.End = _host.NowMs;
            ev = new BoneClipEndedEvent(character, clip.Full, clip.DisplayName);
            ChangedLocked(character.Value);
        }
        Raise([ev]);
        return true;
    }

    /// <summary>Server: a character is gone (a player left): its list goes, so the next one with this id starts with none.</summary>
    internal static void Gone(EntityId character)
    {
        List<KilnEvent> events = [];
        lock (Gate) GoneLocked(character.Value, events);
        Raise(events);
    }

    private static void GoneLocked(uint entity, List<KilnEvent> events)
    {
        Misses.Remove(entity);
        // this PC's turns were the player's, not the slot's (a host: the next one in it starts unturned)
        if (Turned.Remove(entity)) PushLocked(entity);
        if (!Server.Remove(entity, out var gone)) return;
        foreach (var p in gone.Where(p => p.End == 0))
            if (BoneCatalog.FindClip(p.Clip) is { } c) events.Add(new BoneClipEndedEvent(new EntityId(entity), c.Full, c.DisplayName));
        ChangedLocked(entity);
    }

    /// <summary>Server: some character plays a clip.</summary>
    internal static bool Plays
    {
        get { lock (Gate) return Server.Count != 0; }
    }

    /// <summary>This PC turns some character's bones.</summary>
    internal static bool Turns
    {
        get { lock (Gate) return Turned.Count != 0; }
    }

    /// <summary>The clips this game knows a character to play (not those that are ending), in the order they apply.</summary>
    internal static IReadOnlyList<PlayingBoneClip> PlayingOf(EntityId character)
    {
        lock (Gate)
        {
            var table = _host.IsServer ? Server : Received;
            if (!table.TryGetValue(character.Value, out var list)) return [];
            return [.. Sorted(list.Where(p => p.End == 0)).Select(x => new PlayingBoneClip(x.Entry.Full, x.Play.Weight, x.Play.Speed,
                float.IsNaN(x.Play.Place) ? null : x.Play.Place, x.Play.StartedTick))];
        }
    }

    /// <summary>Server tick: a new world drops everything; a clip without a loop ends at its end; ended clips go once their fade
    /// is over; a character that is gone (seen gone twice, a second apart) takes its list with it. Then the lists that changed
    /// since the last step are sent. Without any list it does nothing.</summary>
    internal static void ServerTick()
    {
        var session = _host.ServerWorldSession;
        List<KilnEvent> events;
        var reset = false;
        List<uint>? check = null;
        lock (Gate)
        {
            reset = _serverSession != 0 && session != _serverSession;
            _serverSession = session;
            if (!reset && Server.Count == 0 && Changed.Count == 0)
            {
                TellSinksLocked();
                return;
            }
            events = [];
            List<uint> touched = [];
            var now = _host.NowMs;
            if (!reset)
            {
                foreach (var (entity, list) in Server)
                {
                    var change = false;
                    for (var i = list.Count - 1; i >= 0; i--)
                    {
                        var p = list[i];
                        if (p.End == 0)
                        {
                            if (BoneCatalog.FindClip(p.Clip) is not { Loop: false } c || !float.IsNaN(p.Place) || p.Speed <= 0 ||
                                now - p.Start < (long)(c.Seconds * 1000 / p.Speed)) continue;
                            p.End = now;
                            events.Add(new BoneClipEndedEvent(new EntityId(entity), c.Full, c.DisplayName));
                        }
                        else if (now - p.End < (long)(p.FadeOut * 1000)) continue;
                        else list.RemoveAt(i);
                        change = true;
                    }
                    if (change) touched.Add(entity);
                }
                foreach (var entity in touched)
                {
                    if (Server[entity].Count == 0) DropServerLocked(entity);
                    ChangedLocked(entity);
                }
                if (Server.Count != 0 && now - _pruned >= PruneEveryMs)
                {
                    _pruned = now;
                    check = [.. Server.Keys];
                }
            }
        }
        if (reset) ClearAll();
        if (check is not null)
            foreach (var entity in check)
            {
                var there = _host.Exists(new EntityId(entity));
                lock (Gate)
                {
                    if (there)
                    {
                        Misses.Remove(entity);
                        continue;
                    }
                    var misses = Misses.GetValueOrDefault(entity) + 1;
                    Misses[entity] = misses;
                    if (misses >= 2) GoneLocked(entity, events);
                }
            }
        SendChanged();
        Raise(events);
        lock (Gate) TellSinksLocked();
    }

    /// <summary>Server: a new server world (or none): every list goes. Joined clients drop theirs with their own world.</summary>
    internal static void ClearAll()
    {
        uint[] drop;
        lock (Gate)
        {
            drop = [.. Server.Keys];
            Server.Clear();
            Changed.Clear();
            _epoch++;
            Misses.Clear();
            _serverSession = 0;
            foreach (var entity in drop) PushLocked(entity);
        }
        if (drop.Length == 0 || !_host.IsServer) return;
        foreach (var f in BoneWire.EncodeClear(drop, _host.MaxMessageBytes)) _host.Broadcast(BoneWire.MsgClear, f);
    }

    /// <summary>Server: a Kiln client's kiln:bones is ready: it gets every list held, and nothing when there is none (what an
    /// earlier server sent went with the client's leaving it).</summary>
    internal static void SendSnapshot(object peer)
    {
        List<BoneWireEntity> entities;
        lock (Gate)
        {
            if (Server.Count == 0) return;
            var now = _host.NowMs;
            entities = [.. Server.Where(p => p.Value.Count != 0).OrderBy(p => p.Key).Select(p => Wire(p.Key, p.Value, now))];
        }
        foreach (var f in BoneWire.EncodeSnapshot(entities, _host.MaxMessageBytes)) _host.Send(peer, BoneWire.MsgSnapshot, f);
    }

    // Server: the lists that changed since the last step, together in as few frames as they fit in.
    private static void SendChanged()
    {
        List<BoneWireEntity> lists = [];
        List<uint> none = [];
        lock (Gate)
        {
            if (Changed.Count == 0) return;
            var now = _host.NowMs;
            foreach (var entity in Changed.Order())
                if (Server.TryGetValue(entity, out var list) && list.Count != 0) lists.Add(Wire(entity, list, now));
                else none.Add(entity);
            Changed.Clear();
        }
        if (!_host.IsServer) return;
        var limit = _host.MaxMessageBytes;
        if (lists.Count != 0) foreach (var f in BoneWire.EncodeSet(lists, limit)) _host.Broadcast(BoneWire.MsgSet, f);
        if (none.Count != 0) foreach (var f in BoneWire.EncodeClear([.. none], limit)) _host.Broadcast(BoneWire.MsgClear, f);
    }

    private static BoneWireEntity Wire(uint entity, List<Play> list, long now) => new(entity,
        [.. list.Select(p => new BoneWireClip(p.Clip, Age(now - p.Start), p.End == 0 ? 0u : Math.Max(1u, Age(now - p.End)), p.Weight, p.Speed,
            p.Place, p.End == 0 ? p.FadeIn : p.FadeOut))]);

    private static uint Age(long ms) => (uint)Math.Clamp(ms, 0L, uint.MaxValue);

    // ---- a joined client ----

    /// <summary>A joined client: a frame from the server. False when it was dropped (malformed, or sent to the server).</summary>
    internal static bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!fromServer || _host.IsServer) return false;   // strictly server -> client; a host draws from its own table
        switch (message)
        {
            case BoneWire.MsgSnapshot or BoneWire.MsgSet:
            {
                if (!BoneWire.TryDecodeLists(body, message == BoneWire.MsgSnapshot, out var reset, out var entities))
                    return Bad("a malformed bone clip frame");
                lock (Gate)
                {
                    var now = _host.NowMs;
                    // A fresh snapshot can beat the tick that observes the new world (including its loading state).
                    if (reset)
                    {
                        _clientSession = _host.ClientWorldSession;
                        foreach (var e in Received.Keys.ToList())
                        {
                            Received.Remove(e);
                            PushLocked(e);
                        }
                    }
                    else AdoptSessionLocked();
                    foreach (var e in entities)
                    {
                        Received.TryGetValue(e.Entity, out var had);
                        var list = new List<Play>(e.Clips.Count);
                        foreach (var c in e.Clips)
                        {
                            var was = had?.Find(x => x.Clip == c.Clip);
                            var play = new Play
                            {
                                Clip = c.Clip, Weight = c.Weight, Speed = c.Speed, Place = c.Place, FadeIn = c.Fade, FadeOut = c.Fade,
                                Start = now - c.AgeMs, StartedTick = _host.TickMs - c.AgeMs, End = c.EndingMs == 0 ? 0 : now - c.EndingMs,
                            };
                            play.Announced = was is { Announced: true };
                            if (was is not null && (was.End == 0 || play.End != 0))   // not one that was ending and starts again
                            {
                                // where this PC has the clip: a new speed goes on from the same place (as StartClip does)
                                var faster = was.Speed != c.Speed && was.Speed > 0 && c.Speed > 0;
                                var mine = faster ? now - (long)((now - was.Start) * (double)was.Speed / c.Speed) : was.Start;
                                if (Math.Abs(mine - play.Start) <= SameStartMs)
                                {
                                    (play.Start, play.StartedTick) = (mine, was.StartedTick);
                                    if (!faster) play.FadeIn = was.FadeIn;
                                }
                            }
                            list.Add(play);
                            if (play.Announced != (play.End == 0)) TellLocked(e.Entity, play);
                        }
                        foreach (var gone in had?.Where(x => x.Announced && list.All(n => n.Clip != x.Clip)) ?? [])
                            TellLocked(e.Entity, gone);
                        Received[e.Entity] = list;
                        PushLocked(e.Entity);
                    }
                }
                return true;
            }
            case BoneWire.MsgClear:
            {
                if (!BoneWire.TryDecodeClear(body, out var entities)) return Bad("a malformed bone clip clear");
                lock (Gate)
                {
                    AdoptSessionLocked();
                    foreach (var e in entities)
                    {
                        if (!Received.Remove(e, out var had)) continue;
                        foreach (var p in had.Where(p => p.Announced)) TellLocked(e, p);
                        PushLocked(e);
                    }
                }
                return true;
            }
            default:
                return Bad($"an unknown bone clip message {message}");
        }
    }

    // Joined client: a clip's start, or its end when the start was raised. A clip this game's mods don't have raises nothing.
    private static void TellLocked(uint entity, Play p)
    {
        if (BoneCatalog.FindClip(p.Clip) is not { } c) return;
        p.Announced = !p.Announced;
        Queued.Add(p.Announced ? new BoneClipStartedEvent(new EntityId(entity), c.Full, c.DisplayName)
            : new BoneClipEndedEvent(new EntityId(entity), c.Full, c.DisplayName));
    }

    /// <summary>A game that draws, every step: in a new client world this PC's turns go (on a joined client also what the last
    /// server sent). Then the events of the frames since the last step are raised (on the tick thread).</summary>
    internal static void ClientTick()
    {
        if (!_host.IsClient) return;
        List<KilnEvent>? events = null;
        lock (Gate)
        {
            var now = _host.ClientWorldSession;
            if (_clientSession == 0) _clientSession = now;   // frames before the client world was in game are the first world's
            else if (now != _clientSession)
            {
                _clientSession = now;
                Queued.Clear();
                DropClientLocked(received: !_host.IsServer);
            }
            if (_announcedFor != BoneCatalog.Version)
            {
                // a mod's clips are here again (or only now): what the server has them play starts for this game's mods
                _announcedFor = BoneCatalog.Version;
                foreach (var (entity, list) in Received)
                    foreach (var p in list.Where(p => p is { End: 0, Announced: false })) TellLocked(entity, p);
            }
            if (Queued.Count != 0)
            {
                events = [.. Queued];
                Queued.Clear();
            }
            TellSinksLocked();
        }
        if (events is not null) Raise(events);
    }

    /// <summary>A joined client left its server: what it sent goes, and this PC's turns with it.</summary>
    internal static void Disconnected()
    {
        if (_host.IsServer) return;
        lock (Gate)
        {
            _clientSession = 0;
            Queued.Clear();
            DropClientLocked(received: true);
        }
    }

    private static void DropClientLocked(bool received)
    {
        var entities = Turned.Keys.ToList();
        Turned.Clear();
        if (received)
        {
            entities.AddRange(Received.Keys);
            Received.Clear();
            // lists the sinks still hold from an earlier world of this game (it hosted, now it joined)
            entities.AddRange(OwnClips.Concat(PlayerClips).Concat(OwnTurns).Concat(PlayerTurns));
        }
        foreach (var e in entities.Distinct()) PushLocked(e);
    }

    private static void AdoptSessionLocked()
    {
        if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
    }

    // ---- this PC's code turns ----

    internal static void ForgetTurns(uint entity)
    {
        lock (Gate)
            if (Turned.Remove(entity)) PushLocked(entity);
    }

    internal static void SetTurn(uint entity, string mod, IReadOnlyList<(uint Set, ushort Joint)> joints, BoneTurn turn)
    {
        BoneSync.EnsureStarted();
        lock (Gate)
        {
            if (!Turned.TryGetValue(entity, out var mods)) Turned[entity] = mods = new(StringComparer.Ordinal);
            if (!mods.TryGetValue(mod, out var mine)) mods[mod] = mine = new();
            var changed = false;
            foreach (var j in joints)
            {
                if (mine.TryGetValue(j, out var was) && was == turn) continue;
                mine[j] = turn;
                changed = true;
                if (mods.Any(m => m.Key != mod && m.Value.ContainsKey(j)))
                    Once($"two:{j.Set}:{j.Joint}", LogLevel.Info, $"bones: two mods turn the same bone ({Name(j)}): their turns apply in the order of the mod ids, the later one wins");
            }
            if (changed) PushLocked(entity);
        }
    }

    internal static bool ClearTurn(uint entity, string mod, IReadOnlyList<(uint Set, ushort Joint)> joints)
    {
        lock (Gate)
        {
            if (!Turned.TryGetValue(entity, out var mods) || !mods.TryGetValue(mod, out var mine)) return false;
            var removed = false;
            foreach (var j in joints) removed |= mine.Remove(j);
            if (!removed) return false;
            if (mine.Count == 0) mods.Remove(mod);
            if (mods.Count == 0) Turned.Remove(entity);
            PushLocked(entity);
            return true;
        }
    }

    internal static void ClearTurns(uint entity, string mod)
    {
        lock (Gate)
        {
            if (!Turned.TryGetValue(entity, out var mods) || !mods.Remove(mod)) return;
            if (mods.Count == 0) Turned.Remove(entity);
            PushLocked(entity);
        }
    }

    internal static IReadOnlyList<(string Mod, BoneTurn Turn)> TurnsOf(uint entity, IReadOnlyList<(uint Set, ushort Joint)> joints)
    {
        lock (Gate)
        {
            if (!Turned.TryGetValue(entity, out var mods)) return [];
            List<(string, BoneTurn)> found = [];
            foreach (var (mod, mine) in mods)
                foreach (var j in joints)
                    if (mine.TryGetValue(j, out var turn) && !found.Contains((mod, turn))) found.Add((mod, turn));
            return found;
        }
    }

    private static string Name((uint Set, ushort Joint) j) => j.Set == 0 ? BodyBoneNames.Name(j.Joint) :
        BoneCatalog.FindSet(j.Set) is { } s ? s.Joints.FirstOrDefault(p => p.Value == j.Joint).Key is { } n ? $"{s.Full}/{n}" : $"{s.Full}/{j.Joint}" : $"{j.Joint}";

    internal static void OnModUnloaded(string mod)
    {
        lock (Gate)
            foreach (var entity in Turned.Keys.ToList())
            {
                if (!Turned[entity].Remove(mod)) continue;
                if (Turned[entity].Count == 0) Turned.Remove(entity);
                PushLocked(entity);
            }
    }

    /// <summary>A mod's sets and clips are gone from the catalogue: nothing of them plays or is turned any more. A joined client
    /// keeps what the server sent, undrawn: only the server ends a clip, and when the mod makes its blocks again here, the clip
    /// goes on.</summary>
    internal static void OnForgot(IReadOnlyList<BoneClipEntry> clips, IReadOnlyList<uint> sets)
    {
        if (clips.Count == 0 && sets.Count == 0) return;
        List<KilnEvent> events = [];
        lock (Gate)
        {
            foreach (var entity in Server.Keys.ToList())
            {
                var list = Server[entity];
                var gone = list.Where(p => clips.Any(c => c.Number == p.Clip)).ToList();
                if (gone.Count == 0) continue;
                foreach (var p in gone.Where(p => p.End == 0)) events.Add(Ended(entity, p));
                list.RemoveAll(gone.Contains);
                if (list.Count == 0) DropServerLocked(entity);
                ChangedLocked(entity);
            }
            foreach (var (entity, list) in Received)
            {
                var gone = list.Where(p => clips.Any(c => c.Number == p.Clip)).ToList();
                if (gone.Count == 0) continue;
                foreach (var p in gone.Where(p => p.Announced))
                {
                    p.Announced = false;
                    Queued.Add(Ended(entity, p));
                }
                PushLocked(entity);
            }
            foreach (var entity in Turned.Keys.ToList())
            {
                var mods = Turned[entity];
                var changed = false;
                foreach (var (mod, mine) in mods.ToList())
                {
                    foreach (var j in mine.Keys.Where(k => sets.Contains(k.Set)).ToList())
                        changed |= mine.Remove(j);
                    if (mine.Count == 0) mods.Remove(mod);
                }
                if (mods.Count == 0) Turned.Remove(entity);
                if (changed) PushLocked(entity);
            }
        }
        Raise(events);
        lock (Gate) TellSinksLocked();

        BoneClipEndedEvent Ended(uint entity, Play p)
        {
            var c = clips.First(x => x.Number == p.Clip);
            return new BoneClipEndedEvent(new EntityId(entity), c.Full, c.DisplayName);
        }
    }

    // ---- the sinks ----

    /// <summary>Tells a sink that is new, or both after the catalogue changed, everything again. While no mod has a set or a
    /// clip, they hear nothing.</summary>
    internal static void TellSinksLocked()
    {
        if (!_host.IsClient) return;
        var own = BoneSinks.Own;
        var player = BoneSinks.Player;
        var version = BoneCatalog.Version;
        if (ReferenceEquals(own, _ownTold) && ReferenceEquals(player, _playerTold) && version == _catalogTold) return;
        if (!ReferenceEquals(own, _ownTold)) { OwnClips.Clear(); OwnTurns.Clear(); }
        if (!ReferenceEquals(player, _playerTold)) { PlayerClips.Clear(); PlayerTurns.Clear(); }
        (_ownTold, _playerTold, _catalogTold) = (own, player, version);
        var sets = BoneCatalog.Sets.Where(s => s.Cooked.Length != 0).Select(s => new BoneSetFile(s.Number, s.Cooked)).ToList();
        var clips = BoneCatalog.Clips.Where(c => c.Cooked.Length != 0).Select(c => new BoneClipFile(c.Number, c.Set, c.Cooked)).ToList();
        var files = sets.Count != 0 || clips.Count != 0;
        if (files || _filesTold)
            foreach (var sink in new[] { own, player })
            {
                sink?.Sets(sets);
                sink?.Clips(clips);
            }
        _filesTold = files;
        var table = _host.IsServer ? Server : Received;
        foreach (var entity in table.Keys.Concat(Turned.Keys).Concat(OwnClips).Concat(PlayerClips).Concat(OwnTurns).Concat(PlayerTurns).Distinct().ToList())
            PushLocked(entity);
    }

    private static IEnumerable<(Play Play, BoneClipEntry Entry)> Sorted(IEnumerable<Play> plays) =>
        plays.Select(p => (Play: p, Entry: BoneCatalog.FindClip(p.Clip))).Where(x => x.Entry is not null)
            .Select(x => (x.Play, Entry: x.Entry!))
            .OrderBy(x => x.Entry.Order).ThenBy(x => x.Entry.Mod, StringComparer.Ordinal).ThenBy(x => x.Entry.Name, StringComparer.Ordinal);

    // Under Gate: this character's lists, whole, to each sink that has or gets any.
    private static void PushLocked(uint entity)
    {
        if (!_host.IsClient) return;
        VisualsRuntime.WatchLocalVisual(entity, turns: true, active: Turned.ContainsKey(entity));
        var own = BoneSinks.Own;
        var player = BoneSinks.Player;
        if (!ReferenceEquals(own, _ownTold) || !ReferenceEquals(player, _playerTold) || BoneCatalog.Version != _catalogTold)
        {
            TellSinksLocked();   // the sinks learn of the files before any row names one; it pushes this character too
            return;
        }
        var table = _host.IsServer ? Server : Received;
        List<BoneClipRow> ownRows = [], playerRows = [];
        if (table.TryGetValue(entity, out var list))
            foreach (var (p, c) in Sorted(list))
            {
                if (c.MovesOwn) ownRows.Add(Row(p, ownRows.Count));
                if (c.MovesPlayer) playerRows.Add(Row(p, playerRows.Count));
            }
        List<BoneTurnRow> ownTurns = [], playerTurns = [];
        if (Turned.TryGetValue(entity, out var mods))
        {
            var rank = 0;
            foreach (var mine in mods.Values)
            {
                foreach (var (j, turn) in mine.OrderBy(x => x.Key.Set).ThenBy(x => x.Key.Joint))
                    (j.Set == 0 ? playerTurns : ownTurns).Add(TurnRow(j, rank, turn));
                rank++;
            }
        }
        // Rows of a kind that isn't drawn here are said once, then nothing happens (the other sink still gets its own).
        if (own is null && (ownRows.Count != 0 || ownTurns.Count != 0))
            Once("sink:own", LogLevel.Info, "bones: the bones of mods' sets are not drawn here: native kiln.visuals has no own bones (an older core or another game build)");
        if (player is null && (playerRows.Count != 0 || playerTurns.Count != 0))
            Once("sink:player", LogLevel.Info, "bones: clips and turns on the player's bones are not drawn here: native kiln.visuals has no bone layer (an older core or another game build)");
        Tell(own, entity, ownRows, OwnClips, static (s, e, r) => s.Playing(e, r));
        Tell(player, entity, playerRows, PlayerClips, static (s, e, r) => s.Playing(e, r));
        Tell(own, entity, ownTurns, OwnTurns, static (s, e, r) => s.Turns(e, r));
        Tell(player, entity, playerTurns, PlayerTurns, static (s, e, r) => s.Turns(e, r));

        static BoneClipRow Row(Play p, int rank) => new(p.Clip, rank, p.Weight, p.Speed, p.Place, p.FadeIn, p.FadeOut, p.Start, p.End);

        static BoneTurnRow TurnRow((uint Set, ushort Joint) j, int rank, BoneTurn t)
        {
            var flags = (ushort)((t.Rotation is null ? 0 : 1) | (t.Offset is null ? 0 : 2) | (t.Scale is null ? 0 : 4) | (t.Replaces ? 8 : 0));
            return new BoneTurnRow(j.Set, j.Joint, flags, rank, t.Weight, t.Rotation ?? Quaternion.Identity, t.Offset ?? Vector3.Zero,
                t.Scale ?? Vector3.One);
        }
    }

    // A sink gets a character's list when it has rows, and one empty list when it had some before.
    private static void Tell<T>(IBoneSink? sink, uint entity, IReadOnlyList<T> rows, HashSet<uint> had, Action<IBoneSink, uint, IReadOnlyList<T>> send)
    {
        if (sink is null || rows.Count == 0 && !had.Contains(entity)) return;
        send(sink, entity, rows);
        if (rows.Count == 0) had.Remove(entity);
        else had.Add(entity);
    }

    /// <summary>Where a bone was drawn last on this PC.</summary>
    internal static DrawnBone? Drawn(uint entity, uint set, ushort joint)
    {
        if (!_host.IsClient) return null;
        var sink = set == 0 ? BoneSinks.Player : BoneSinks.Own;
        if (sink is null || !sink.Drawn(entity, set, joint, out var row)) return null;
        return new DrawnBone(row.Position, row.Rotation, row.LocalPosition, row.LocalRotation, row.LocalScale);
    }

    private static void Raise(IReadOnlyList<KilnEvent> events)
    {
        foreach (var e in events) _host.Raise(e);
    }

    private static bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"kiln:bones dropped {what}");
        return false;
    }
}
