// SPDX-License-Identifier: MIT
// Instance data: values that stay with one item (InstanceData.cs is the mod's face). In a session an item is its entity id
// plus the stamp kiln.items gives that entity; every access compares both. Across a load the item is found again by its
// holder, its flat slot, its item id and the fingerprint of its save record (InstanceMatcher.cs). World holders' records ride
// the world's generation as bundles "instances/<mod>", players' as "character-instances/<character>/<mod>", staged and
// committed with every other bundle (Store.cs), so kill -9 gives the old or the new generation, never a mix.
// Format and rules: docs/kiln/services/saves.md "Instance data".
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>One value of one key on one item: its last JSON that fit, and the live object a mod holds.</summary>
internal sealed class InstanceSlot
{
    private string? _json;
    private object? _value;

    public string? Json
    {
        get => _json;
        set
        {
            _json = value;
            SerializedVersion = DirtyVersion;
        }
    }

    public object? Value
    {
        get => _value;
        set
        {
            _value = value;
            if (value is not null) DirtyVersion++;
            else ExternallyExposed = false;
        }
    }

    public Type? Type;

    /// <summary><see cref="Persist.Session"/>: never written.</summary>
    public bool Session;

    /// <summary><see cref="Persist.Carried"/>: this world's committed copy of a value that may leave with the character. The
    /// scope is the value's, written with it (a record's <c>"carried"</c> list), so a key declared again with another
    /// <see cref="Persist"/> never reads these bytes as its own. Old records have none: World.</summary>
    public bool Carried;

    /// <summary>The scope a key of <paramref name="info"/> gives a new slot.</summary>
    internal static InstanceSlot For(InstanceKeyInfo info) =>
        new() { Session = info.Persist == Persist.Session, Carried = info.Persist == Persist.Carried };

    /// <summary>True when the stored scope is the one <paramref name="info"/> declares (Session aside: it is never stored).</summary>
    internal bool ScopeOf(InstanceKeyInfo info) => Carried == (info.Persist == Persist.Carried);

    /// <summary>Bytes of the newest form that did not fit under the cap (0: it fits); its last form that fit is written.</summary>
    public int TooBig;
    internal bool SerializationFailed;

    /// <summary>Monotonic dirty version bumped whenever the live object is replaced or handed out for mutation.</summary>
    internal long DirtyVersion;

    /// <summary>The <see cref="DirtyVersion"/> that <see cref="_json"/> was last serialized from.</summary>
    internal long SerializedVersion;

    /// <summary>True when a live object reference was passed to or returned to external mod code that may mutate it in place
    /// without calling Get/Set again; cleared when <see cref="Value"/> is cleared.</summary>
    internal bool ExternallyExposed;

    /// <summary>The <see cref="InstanceStore.SyncPass"/> at which this slot was last serialized for sync.</summary>
    internal long LastSyncPass;

    internal bool NeedsSerialize => _value is not null && (DirtyVersion != SerializedVersion || _json is null);

    internal void MarkDirty() => DirtyVersion++;

    internal void MarkSerialized() => SerializedVersion = DirtyVersion;

    internal void SetLive(object value, Type type, bool markDirty)
    {
        _value = value;
        Type = type;
        if (markDirty)
        {
            DirtyVersion++;
            ExternallyExposed = true;
        }
    }

    internal void SetSerializedJson(string json)
    {
        if (!string.Equals(_json, json, StringComparison.Ordinal))
            _json = json;
        SerializedVersion = DirtyVersion;
    }
}

/// <summary>An item's (or a record's) values: mod id -> key -> slot.</summary>
internal sealed class InstanceValues
{
    public readonly SortedDictionary<string, SortedDictionary<string, InstanceSlot>> ByMod = new(StringComparer.Ordinal);

    public bool IsEmpty => ByMod.Values.All(k => k.Count == 0);

    public bool HasPersistent => ByMod.Values.Any(k => k.Values.Any(s => !s.Session));

    public void Take(InstanceValues other)
    {
        foreach (var (mod, keys) in other.ByMod)
        {
            if (!ByMod.TryGetValue(mod, out var mine)) ByMod[mod] = mine = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
            foreach (var (k, s) in keys) mine[k] = s;
        }
        other.ByMod.Clear();
    }

    public IEnumerable<(string Mod, IReadOnlyList<string> Keys)> Parts =>
        ByMod.Where(kv => kv.Value.Count > 0).Select(kv => (kv.Key, (IReadOnlyList<string>)kv.Value.Keys.ToList()));
}

/// <summary>A declared key: its type and options, held for the mod that declared it until that mod unloads.</summary>
internal sealed class InstanceKeyInfo(ModContext mod, string name, Type type, Persist persist, IReadOnlyList<ItemId>? items)
{
    public readonly ModContext Mod = mod;
    public readonly string Name = name;
    public readonly Type Type = type;
    public readonly Persist Persist = persist;
    public readonly HashSet<ItemId>? Items = items is null ? null : [.. items];
    public object? Key;

    /// <summary>Who gets the values on their game (dev.27; InstanceSync.cs), and how near "nearby" is, in metres.</summary>
    public InstanceSync Sync { get; init; }

    public double NearbyRadius { get; init; } = InstanceKeyOptions.DefaultNearbyRadius;

    /// <summary>Reads the server's JSON on a client (SyncedItem.TryGet), on any thread: options of its own, as the store's
    /// per-mod ones are the tick thread's. They go with the key when its mod unloads.</summary>
    public readonly JsonSerializerOptions SyncJson = new() { IncludeFields = true };

    public string ModId => Mod.Info.Id;

    public bool SameOptions(Persist persist, IReadOnlyList<ItemId>? items) =>
        persist == Persist && (items is null ? Items is null : Items is not null && Items.SetEquals(items));

    public bool SameSync(InstanceSync sync, double radius) => sync == Sync && (sync != InstanceSync.Nearby || radius.Equals(NearbyRadius));
}

/// <summary>An item that carries data in this session.</summary>
internal sealed class LiveItem
{
    public required ItemInstanceRef Ref;
    public required string RecordId;
    public readonly InstanceValues Values = new();
    public IDisposable? Follow;
    public InstancePlace Place;
    public InstanceFields Fields;
    public HolderIdentity Holder;

    /// <summary>Its newest observation: the save that read it in <see cref="SeenEntry"/>'s holder (0: none), and its slot
    /// in that same read. A record is always written with a slot and a seen from one read, in one holder.</summary>
    public uint Seen;

    public int SeenSlot = -1;
    public HolderEntry? SeenEntry;

    public bool Fresh;  // read fresh, placed, in the save being staged
}

/// <summary>A saved record that waits for its item, or is set aside.</summary>
internal sealed partial class SavedRecord
{
    public required string Id;
    public int Slot;
    public InstanceFields Fields;
    public uint Seen;
    public bool Aside;
    public string Reason = "";
    public int Missed;
    public uint Since;
    public bool OnlyTrusted;
    public int MissSession = -1;

    /// <summary>A player's record: the visit that left it waiting (session memory; a saved one has <see cref="Missed"/>).</summary>
    public ulong WaitedVisit;

    /// <summary>A player's record that waited through an earlier visit: nobody followed its item there, so its states no
    /// longer tell it from a look-alike (<see cref="MatchRecord"/>).</summary>
    public bool SatOut;

    /// <summary>A player's record: its slot (-1: not there) at every other state the client may bring back.</summary>
    public List<(uint Seen, int Slot)> Alt = [];

    // A partial inventory has no saved list to compare again. Before 33.41 a slot or "nothing like it"
    // could overlook a 57 beside a 55. At the cap, trust that exclusion only for a cap it covered.
    public int BlindCap;

    public IReadOnlyList<(uint Seen, int Slot)>? Alternatives(int highest, Dictionary<uint, Witness> witnesses)
    {
        if (Alt.Count == 0) return null;
        if (Fields.Level < highest || (BlindCap > 0 && BlindCap <= highest) || Alt.All(a => witnesses.ContainsKey(a.Seen))) return Alt;
        return Alt.Select(a => witnesses.ContainsKey(a.Seen) ? a : (a.Seen, InstanceMatcher.NotReadSlot)).ToArray();
    }

    public readonly InstanceValues Values = new();
}

/// <summary>A player's inventory as one state the client may bring back as its character file: the join of the current
/// visit, or a save after it. Item entity -> flat slot; null for a save that could not read the inventory (blind: a record
/// with such a state is never attached by its slot). <paramref name="Known"/>: in a blind state, the items the save did read
/// in this inventory (item entity -> flat slot and what kind of item it was), so that state's file holds them; the rest of
/// its list is not known. <paramref name="OwnWhole"/>: they are the player's own inventory whole, and only their extra
/// storage is not known. Session memory: entity ids belong to this visit.</summary>
internal sealed record InventoryState(uint Id, EntityId Entity, Dictionary<uint, int>? SlotOf,
    Dictionary<uint, (int Slot, StableFingerprint Kind)>? Known = null, ulong Visit = 0, bool PreInit = false, bool OwnWhole = false)
{
    /// <summary>The slot a record of this item is written with for this state (-1: not in the inventory then).
    /// <paramref name="kind"/>: what the item is now. A blind state gives a slot, or "nothing like it was there", only when
    /// no other item it read is of that kind (the one item of the kind at the next join could be that other one), and when
    /// the item was already of that kind or the inventory was read whole (a look-alike could have stood there unread).</summary>
    public int SlotFor(uint item, StableFingerprint kind, int highest = int.MaxValue)
    {
        if (SlotOf is not null) return SlotOf.GetValueOrDefault(item, -1);
        var loaded = kind.AtMost(highest);
        if (Known is null || Known.Any(k => k.Key != item && k.Value.Kind.AtMost(highest) == loaded)) return InstanceMatcher.NotReadSlot;
        if (Known.TryGetValue(item, out var read) && (OwnWhole || read.Kind == kind)) return read.Slot;
        return OwnWhole ? InstanceMatcher.NothingLikeItSlot : InstanceMatcher.NotReadSlot;
    }
}

/// <summary>Who a holder is across sessions: a world holder's template and position, or a player's character.</summary>
internal readonly record struct HolderKey(HolderKind Kind, Guid Template, WorldPosition Position, bool Mobile, CharacterKey Character)
{
    public const double StaticRadius = 0.05, MobileRadius = 16;
    internal const double LegacyStaticRadius = 0.5;

    public static HolderKey Of(in HolderIdentity h) => new(h.Kind, h.Template, h.Position, h.Mobile, h.Character);

    public static HolderKey OfCharacter(CharacterKey c) => new(HolderKind.Player, Guid.Empty, default, false, c);

    public double Radius => Mobile ? MobileRadius : StaticRadius;

    /// <summary>The same holder key (a world holder: the same template at the same spot within 1 cm).</summary>
    public bool Same(in HolderKey o) => Kind == o.Kind && (Kind == HolderKind.Player
        ? Character == o.Character
        : Template == o.Template && Mobile == o.Mobile && Position.DistanceTo(o.Position) < 0.01);

    public string Text => Kind == HolderKind.Player
        ? $"character {Character}"
        : $"{Template} at ({Position.X:F1}, {Position.Y:F1}, {Position.Z:F1})";

    public override string ToString() => Text;
}

/// <summary>The saved records of one holder, and the witnesses they were saved with.</summary>
internal sealed class HolderEntry
{
    public HolderKey Key;
    public string? Name;
    public EntityId Bound;
    public ulong BoundVisit; // player slots can be reused, even by the same character

    /// <summary>The matcher ran over its records since it was bound (a player's entry is bound by a save before its
    /// join is seen; the next tick matches it).</summary>
    public bool Matched;

    public int Missed;
    public bool MissCounted;
    public bool FindUnavailable; // this session cannot count towards dropping records
    public string? Aside;
    public bool Crowded;
    public double? CrowdRadius;
    public bool LegacyCrowded;
    public uint LastWitness;

    /// <summary>A player: the step after which the game's own saves last read the inventory, and those saves (session
    /// memory). A shutdown save with no step since vouches for them.</summary>
    public ulong ReadStep;
    public readonly List<uint> ReadAtStep = [];

    /// <summary>A load (until <see cref="InstanceStore.OnLoaded"/>): a saved holder object of this key without a holder-level
    /// aside was read, so the holder-level flags come from such objects only (B1, 0.2.0-dev.33.16).</summary>
    public bool AbsorbedClean;

    /// <summary>A world holder: searches in a row that found no free entity of its template within reach, and the tick
    /// pass it is looked for again (session memory; <see cref="InstanceStore.ResolveBackoffPasses"/>).</summary>
    public int ResolveMisses;
    public ulong ResolveNext;

    /// <summary>A player: joins counted, for the ids of join states (<see cref="InstanceStore.JoinIdBase"/>).</summary>
    public uint Joins;

    /// <summary>A player: monotonic sequence assigned to each recorded witness so interleaved save generations and
    /// join/storage witnesses have an exact chronological order.</summary>
    public ulong WitnessOrder;

    /// <summary>A player: the states of the current visit the client may bring back, oldest first (session memory).</summary>
    public readonly List<InventoryState> States = [];

    public readonly Dictionary<uint, Witness> Witness = new();
    public readonly List<SavedRecord> Records = [];

    public bool IsBound => !Bound.IsNone;

    /// <summary>A save the game asked for between two steps read this player's whole inventory into witness
    /// <paramref name="gen"/>; <paramref name="step"/> is the step before it.</summary>
    public void NoteRead(uint gen, ulong step)
    {
        if (ReadStep != step) ReadAtStep.Clear();
        ReadStep = step;
        ReadAtStep.Add(gen);
    }

    public string Describe => Name is null ? Key.Text : $"{Name} {Key.Text}";
}

internal sealed partial class InstanceStore
{
    internal const string Capability = "saves.instance_data";

    /// <summary>Tests: observes the thread building the save's instance JSON, after its live values are captured.</summary>
    internal static Action? EncodingHook;

    /// <summary>Kiln's own owner of the Gate's item marks (InstanceStore.Gate.cs): no mod id has a ':'.</summary>
    internal const string GateOwner = "kiln:gate", GateKeyName = "key";
    /// <summary>Kiln's own owner of per-item colours (Kiln.Visuals/VisualsItemColors.cs): no mod id has a ':'.</summary>
    internal const string VisualsOwner = "kiln:visuals";
    internal const string WorldPrefix = "instances/", CharacterPrefix = "character-instances/";
    internal const int Format = 1;
    internal const int MaxRecordsPerHolderPerMod = 256;
    internal const int MaxValueBytes = 64 * 1024;

    /// <summary>A world holder not found this long after a load counts one missed session (found later, that is undone).
    /// Wall-clock time, as EntityData's window: a window counted in steps assumed 25 steps a second and ended after about
    /// 4.3 minutes on a server, which runs about 58 (a player's log, 0.2.0-dev.33.15). Since 0.2.0-dev.33.16 missed
    /// sessions are only counted and listed: no record is ever dropped for them (an admin drops one nobody wants with
    /// /instances discard).</summary>
    internal static readonly TimeSpan MatchWindow = TimeSpan.FromMinutes(10);

    /// <summary>The monotonic clock of the match window.</summary>
    internal static TimeSpan SystemClock() => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>The match window's clock: <see cref="SystemClock"/>; tests set their own, so no test waits.</summary>
    internal Func<TimeSpan> Clock { get; set; } = SystemClock;

    /// <summary>A player's item that is gone: destroyed if the player is still in game this many steps later.</summary>
    internal const ulong LeaveWindowSteps = 50;

    /// <summary>Witness ids of a player's join states have this bit set (save witnesses are generation numbers).</summary>
    internal const uint JoinIdBase = InstanceMatcher.JoinIdBase;

    /// <summary>A player's states kept as possible character files: the join and the saves after it, the newest this many.
    /// A client brings back the file of the last save it received; the server times out a dead connection well within
    /// this many autosaves.</summary>
    internal const int PlayerStatesKept = 5;

    /// <summary>World holders not found yet are looked for all session, this many per tick (about a second), in turn: one
    /// kiln.spawn search per template among them (a single holder of its template: its own radius find), and one read of
    /// the holder's items when exactly one entity fits.</summary>
    internal const int ResolvePerTick = 16;

    /// <summary>A world holder whose search found nothing this many times in a row is looked for less often: every 2,
    /// then <see cref="ResolveBackoffMaxPasses"/> tick passes. Never dropped for it (only the match window counts missed
    /// sessions). A search of its template for another holder that finds a free entity within its reach makes it due
    /// on the next pass, so a holder that streams in late waits at most that many passes (about 4 s; one more when more
    /// than <see cref="ResolvePerTick"/> are due at once), inside the ~7 s that 100 waiting holders took before the back-off.
    /// The window before a player can move its items out of the chest is what this bounds.</summary>
    internal const int ResolveFullRateMisses = 5;
    internal const int ResolveBackoffMaxPasses = 4;

    internal static ulong ResolveBackoffPasses(int misses) =>
        misses <= ResolveFullRateMisses ? 1UL : (ulong)Math.Min(ResolveBackoffMaxPasses, 1 << Math.Min(misses - ResolveFullRateMisses, 16));

    /// <summary>Conservative safety sweep cadence (in 4 Hz sync passes, ~4 s) to catch silent in-place mutations made through
    /// a cached reference returned by public Get/TryGet/All/Set without calling Get or Set again.</summary>
    internal const long ExposedSafetySweepPasses = 16;

    private long _syncPass;
    internal long SyncPass => _syncPass;

    private readonly WorldStore _owner;
    private IInstanceWorld? _world;
    private readonly Dictionary<uint, LiveItem> _live = new();
    // An item whose last value was removed in this session, by entity id: its ref and its record id. Given a value again, the
    // same item (the same stamp) keeps its record, as an item that never lost its last value does: a mod that removes its
    // value and sets it again leaves the item the item a carried snapshot was made of (InstanceStore.Carried.cs). One per
    // entity id; another stamp on the id is another item, with a record of its own.
    private readonly Dictionary<uint, (EntityRef Entity, string Id)> _emptied = new();
    private readonly List<HolderEntry> _holders = [];
    private readonly Dictionary<uint, HolderEntry> _byEntity = new();
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<ModContext, Dictionary<string, InstanceKeyInfo>> _keys = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _noted = new(StringComparer.Ordinal);
    private uint _loadedGeneration;
    private DataMatch _loadedMatch;
    private bool _playerGenerationTrusted = true;
    private int _session;
    private bool _matching, _windowCounted;
    private TimeSpan? _windowEnd;
    private int _resolveCursor;
    private ulong _resolvePass;
    private long _visualsVersion;
    private Dictionary<uint, (HolderIdentity Identity, KilnUnavailableException? Error)>? _stagingHolders;

    /// <summary>Monotonic counter bumped whenever <see cref="VisualsOwner"/> data changes in live or parked storage
    /// (set, remove, world/character load, parked-record attach, claim, Build journal restore, paid change, or clear)
    /// so Kiln.Visuals can wake from zero-scan idle state without polling.</summary>
    internal long VisualsVersion => Volatile.Read(ref _visualsVersion);

    internal void BumpVisualsVersion() => Interlocked.Increment(ref _visualsVersion);

    private bool HasAnyVisuals()
    {
        foreach (var l in _live.Values)
            if (l.Values.ByMod.ContainsKey(VisualsOwner)) return true;
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (r.Values.ByMod.ContainsKey(VisualsOwner)) return true;
        foreach (var p in _pending)
            if (p.Item.Values.ByMod.ContainsKey(VisualsOwner)) return true;
        return false;
    }

    private bool TrackPlayerInventories => _keys.Count != 0 || _holders.Any(h => h.Records.Count != 0);

    private sealed class Pending
    {
        public required LiveItem Item;
        public required CharacterKey Character;
        public required EntityId Player;
        public required ulong Visit;
        public required ulong Deadline;
        public required bool InventoryAlive;
    }

    public InstanceStore(WorldStore owner) => _owner = owner;

    /// <summary>The game behind the store; null until kiln.items supplies item instances (then InstanceData is off).</summary>
    internal IInstanceWorld? World
    {
        get => _world;
        set
        {
            if (ReferenceEquals(_world, value)) return;
            if (_world is not null)
            {
                _world.Moved -= OnMoved;
                _world.Gone -= OnGone;
            }
            _world = value;
            if (value is not null)
            {
                value.Moved += OnMoved;
                value.Gone += OnGone;
            }
            if (ReferenceEquals(_owner, SavesRuntime.Store)) InstanceCapabilities.Refresh();
        }
    }

    public int LiveCount => _live.Count;
    public int HolderCount => _holders.Count;
    public int WaitingCount => _holders.Sum(h => h.Records.Count(r => !r.Aside));
    public int AsideCount => _holders.Sum(h => h.Records.Count(r => r.Aside));
    public string Summary => $"instance data: {_live.Count} items, {WaitingCount} records waiting, {AsideCount} set aside, in {_holders.Count} holders";

    internal IReadOnlyList<HolderEntry> Holders => _holders;

    internal LiveItem? LiveOf(ItemInstanceRef item) =>
        _live.TryGetValue(item.Entity.Id.Value, out var l) && l.Ref.Entity.Serial == item.Entity.Serial ? l : null;

    internal IEnumerable<LiveItem> Live => _live.Values;

    /// <summary>The world closed or another one opens: nothing of this one stays (declared keys do: they are the mods').</summary>
    public void Clear()
    {
        // What still waits to be told (the bus refused it earlier) is told now, about the world it happened in. What
        // cannot be told now either is dropped: it must not arrive in the next world.
        if (_passes == 0 && !_draining && _housekeeping == 0) Drain();
        _afterPass.Clear();
        _housekeepingEvents = false;
        _cleared++;
        _world?.ResetLevelCap();
        var hadVisuals = HasAnyVisuals();
        foreach (var l in _live.Values) Unfollow(l);
        foreach (var p in _pending) Unfollow(p.Item);
        _live.Clear();
        _emptied.Clear();
        _holders.Clear();
        _inactiveCharacters.Clear();
        _origins.Clear();
        _retiredVisits.Clear();
        _byEntity.Clear();
        _pending.Clear();
        _departed.Clear();
        _departedRefs.Clear();
        _departedMarked.Clear();
        _byUid.Clear();
        _noted.Clear();
        _loadedGeneration = 0;
        _loadedMatch = DataMatch.None;
        _playerGenerationTrusted = true;
        _matching = _windowCounted = false;
        _windowEnd = null;
        // the world holders' turn order and back-off passes are this world's: the next one starts at its first holder
        _resolveCursor = 0;
        _resolvePass = 0;
        if (hadVisuals) BumpVisualsVersion();
    }

    /// <summary>A test-kit session ends: the declared keys go too (the next session's mods declare their own).</summary>
    internal void EndSession()
    {
        Clear();
        _keys.Clear();
        Clock = SystemClock;
    }

    // ------------------------------------------------------------------------------------------------ keys ----

    internal InstanceKey<T> Declare<T>(ModContext mod, string name, InstanceKeyOptions options) where T : class, new()
    {
        if (!_keys.TryGetValue(mod, out var map))
        {
            _keys[mod] = map = new Dictionary<string, InstanceKeyInfo>(StringComparer.Ordinal);
            _owner.JsonFor(mod);  // watches the mod: its values are frozen and its keys dropped when it unloads
        }
        if (map.TryGetValue(name, out var have))
        {
            CheckSame<T>(mod, name, options, have);
            return (InstanceKey<T>)have.Key!;
        }
        var key = Undeclared<T>(mod, name, options);
        map[name] = key.Info;
        return key;
    }

    /// <summary><see cref="Declare{T}"/>'s checks of a name <paramref name="mod"/> declared before, without declaring: for the
    /// retired instance's own <see cref="InstanceData.Key{T}"/>, which then declares nothing (R6, rule (b)). Nothing is
    /// created or watched.</summary>
    internal void CheckRedeclare<T>(ModContext mod, string name, InstanceKeyOptions options) where T : class, new()
    {
        if (_keys.TryGetValue(mod, out var map) && map.TryGetValue(name, out var have)) CheckSame<T>(mod, name, options, have);
    }

    private static void CheckSame<T>(ModContext mod, string name, InstanceKeyOptions options, InstanceKeyInfo have) where T : class, new()
    {
        if (have.Type != typeof(T))
            throw new ArgumentException($"instance key '{name}' of {mod.Info.Id} is already declared with type {have.Type.FullName}, not {typeof(T).FullName}", nameof(name));
        if (!have.SameOptions(options.Persist, options.Items) || !have.SameSync(options.Sync, options.NearbyRadius))
            throw new ArgumentException($"instance key '{name}' of {mod.Info.Id} is already declared with other options (Persist {have.Persist}" +
                                        $"{(have.Items is null ? "" : $", {have.Items.Count} items")}, Sync {have.Sync})", nameof(name));
    }

    /// <summary>A key of <paramref name="mod"/> that is declared nowhere (<see cref="IsDeclared"/> false): what a late
    /// <see cref="InstanceData.Key{T}"/> of the mod's unloaded instance answers. Nothing keeps it but its caller.</summary>
    internal static InstanceKey<T> Undeclared<T>(ModContext mod, string name, InstanceKeyOptions options) where T : class, new()
    {
        var info = new InstanceKeyInfo(mod, name, typeof(T), options.Persist, options.Items) { Sync = options.Sync, NearbyRadius = options.NearbyRadius };
        var key = new InstanceKey<T>(info);
        info.Key = key;
        return key;
    }

    /// <summary>Tests: a key of <paramref name="mod"/> is declared here (its map of keys exists).</summary>
    internal bool HoldsKeysOf(ModContext mod) => _keys.ContainsKey(mod);

    internal bool IsDeclared(InstanceKeyInfo info) =>
        info.Mod.Alive && _keys.TryGetValue(info.Mod, out var map) && map.TryGetValue(info.Name, out var have) && ReferenceEquals(have, info);

    /// <summary>A mod unloads: its live objects become JSON (they belong to its load context) and its keys go.</summary>
    internal void Retire(ModContext mod, JsonSerializerOptions? opts)
    {
        var id = mod.Info.Id;
        foreach (var l in _live.Values) Freeze(l.Values, id, opts, l.RecordId);
        foreach (var p in _pending) Freeze(p.Item.Values, id, opts, p.Item.RecordId);
        foreach (var h in _holders)
            foreach (var r in h.Records)
                Freeze(r.Values, id, opts, r.Id);
        _keys.Remove(mod);
    }

    private void Freeze(InstanceValues values, string mod, JsonSerializerOptions? opts, string record)
    {
        if (!values.ByMod.TryGetValue(mod, out var keys)) return;
        foreach (var (k, s) in keys)
        {
            if (s.Value is null) continue;
            Serialize(s, opts, mod, k, record, force: true);
            s.Value = null;
            s.Type = null;
        }
    }

    /// <summary>Brings a live object's JSON up to date, unless it grew past the cap: then its last form that fit stays
    /// (logged once per item and key, listed by the admin command).</summary>
    private string? Serialize(InstanceSlot s, JsonSerializerOptions? opts, string mod, string key, string record, bool force = false)
    {
        if (s.Value is null) return s.Json;
        if (!force && !s.NeedsSerialize) return s.Json;
        string json;
        try
        {
            json = JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), opts);
        }
        catch (Exception e)
        {
            s.SerializationFailed = true;
            s.MarkSerialized();
            Note($"ser:{record}:{mod}:{key}", LogLevel.Error, $"Kiln.Saves: instance data {mod} key '{key}' (record {record}) could not be serialized ({e.Message}); its last form is kept");
            SaveFailures.Failed(e);
            return s.Json;
        }
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxValueBytes)
        {
            s.TooBig = bytes;
            s.MarkSerialized();
            Note($"big:{record}:{mod}:{key}", LogLevel.Warn, $"Kiln.Saves: instance data {mod} key '{key}' (record {record}) is {bytes} bytes, over {MaxValueBytes}: " +
                                                          "its last form that fit is saved");
            return s.Json;
        }
        s.TooBig = 0;
        s.SerializationFailed = false;
        s.SetSerializedJson(json);
        return json;
    }

    /// <summary>The JSON a value would be written as; ArgumentException when it is over the cap.</summary>
    internal string JsonForSet<T>(InstanceKeyInfo info, T value) where T : class
    {
        var json = JsonSerializer.Serialize(value, typeof(T), _owner.JsonFor(info.Mod));
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxValueBytes)
            throw new ArgumentException($"the value for instance key '{info.Name}' is {bytes} bytes as JSON; at most {MaxValueBytes} are kept per value", nameof(value));
        return json;
    }

    internal T Materialize<T>(InstanceSlot s, InstanceKeyInfo info, string record, bool create, bool markDirty = true) where T : class, new()
    {
        CheckScope(s, info);
        if (s.Value is T t)
        {
            if (markDirty)
            {
                s.MarkDirty();
                s.ExternallyExposed = true;
            }
            return t;
        }
        var opts = _owner.JsonFor(info.Mod);
        if (s.Value is not null)
        {
            Serialize(s, opts, info.ModId, info.Name, record, force: true);
            s.Value = null;
            s.Type = null;
        }
        T? v;
        try
        {
            v = s.Json is null ? null : JsonSerializer.Deserialize<T>(s.Json, opts);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"instance data {info.ModId} key '{info.Name}' does not read as {typeof(T).Name}: {e.Message} (the stored data is kept)", e);
        }
        if (v is null)
        {
            if (!create) throw new InvalidDataException($"instance data {info.ModId} key '{info.Name}' is null");
            v = new T();
            s.SetLive(v, typeof(T), markDirty: true);
            if (!markDirty) s.ExternallyExposed = false;
            return v;
        }
        s.SetLive(v, typeof(T), markDirty);
        return v;
    }

    /// <summary>A detached copy for <see cref="InstanceData.Parked{T}"/>: null when the stored JSON does not read as T.</summary>
    internal T? Copy<T>(InstanceSlot s, InstanceKeyInfo info) where T : class
    {
        try
        {
            var json = s.Value is null ? s.Json : JsonSerializer.Serialize(s.Value, s.Type ?? s.Value.GetType(), _owner.JsonFor(info.Mod));
            return json is null ? null : JsonSerializer.Deserialize<T>(json, _owner.JsonFor(info.Mod));
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------------- access ----

    /// <summary>Throws <see cref="KilnUnavailableException"/> (saves.instance_data) when there is no item source.</summary>
    internal IInstanceWorld RequireWorld()
    {
        var w = _world ?? throw new KilnUnavailableException(Capability,
            "kiln.items does not supply item instances in this process (items.instances): stamps, locations and save records of items are needed");
        try
        {
            w.Require();
        }
        catch (KilnUnavailableException e)
        {
            throw new KilnUnavailableException(Capability, $"{e.Capability} is off: {e.Reason ?? "no reason given"}", e);
        }
        return w;
    }

    /// <summary>The item's data in this session, by (entity id, stamp). Null when the ref is stale (the item is gone or the
    /// id belongs to another item now), or when it has none and <paramref name="create"/> is false.</summary>
    /// <exception cref="ArgumentException">A none ref, a ref without a stamp, an item the key does not allow.</exception>
    internal LiveItem? Lookup(ItemInstanceRef item, InstanceKeyInfo? info, bool create)
    {
        if (item.IsNone) throw new ArgumentException("no item (ItemInstanceRef.None)", nameof(item));
        if (!item.Entity.HasSerial)
            throw new ArgumentException($"{item} carries no stamp: take item refs from kiln.items' reads and results", nameof(item));
        var w = RequireWorld();
        var id = item.Entity.Id.Value;
        if (_live.TryGetValue(id, out var live) && live.Ref.Entity.Serial == item.Entity.Serial)
        {
            CheckAllowed(info, live.Fields.Item, item);
            return live;
        }
        var now = w.Read(item);
        if (now is not { } n) return null;
        if (live is not null) OnGone(live.Ref, live.Place, w.Step);  // the id carries another item now: the old one is gone
        CheckAllowed(info, n.Fields.Item, item);
        MatchHolderOf(w, n);
        if (_live.TryGetValue(id, out live) && live.Ref.Entity.Serial == item.Entity.Serial) return live;
        if (!create) return null;
        var holder = HolderOf(w, n.Place.Holder);
        if (holder.Kind == HolderKind.Player && holder.Visit == 0 && !holder.Character.IsNone && !holder.Character.IsAccountOnly &&
            EntryOfCharacter(holder.Character, create: false) is { } holderEntry)
        {
            var resolved = ResolveVisitFromItems(holderEntry, n.Place.Holder, [n]);
            if (resolved != 0) holder = holder with { Visit = resolved };
        }
        live = new LiveItem
        {
            Ref = new ItemInstanceRef(item.Entity, n.Fields.Item),
            RecordId = _emptied.TryGetValue(id, out var was) && was.Entity.Serial == item.Entity.Serial ? was.Id : NewRecordId(),
            Place = n.Place,
            Fields = n.Fields,
            Holder = holder,
        };
        if (live.Holder.Kind == HolderKind.Player && RetiredVisit(live.Place.Holder, live.Holder.Visit)) return null;
        live.Follow = w.Follow(live.Ref);
        _live[id] = live;
        _emptied.Remove(id);
        return live;
    }

    /// <summary>Drops an item that has no value left. Given one again, the same item keeps its record (<see cref="_emptied"/>).</summary>
    private void DropEmptied(LiveItem live)
    {
        _live.Remove(live.Ref.Entity.Id.Value);
        Unfollow(live);
        _emptied[live.Ref.Entity.Id.Value] = (live.Ref.Entity, live.RecordId);
    }

    private static void CheckAllowed(InstanceKeyInfo? info, ItemId actual, ItemInstanceRef item)
    {
        if (info?.Items is { } allowed && !allowed.Contains(actual))
            throw new ArgumentException($"instance key '{info.Name}' of {info.ModId} is only for {allowed.Count} item type(s); {item} is {actual}", nameof(item));
    }

    /// <summary>Throws <see cref="InvalidDataException"/> when <paramref name="s"/> was stored under another scope than
    /// <paramref name="info"/> declares now (World against Carried): the bytes stay as they were, for inspection.</summary>
    internal static void CheckScope(InstanceSlot s, InstanceKeyInfo info)
    {
        if (s.ScopeOf(info)) return;
        throw new InvalidDataException($"instance data {info.ModId} key '{info.Name}' was stored as Persist.{(s.Carried ? "Carried" : "World")} " +
                                       $"and the key is declared Persist.{info.Persist} now: the stored value is kept as it was and is not read " +
                                       "as the other kind (declare the key as before, or remove the value)");
    }

    internal static InstanceSlot? SlotOf(LiveItem live, InstanceKeyInfo info, bool create)
    {
        if (!live.Values.ByMod.TryGetValue(info.ModId, out var keys))
        {
            if (!create) return null;
            live.Values.ByMod[info.ModId] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
        }
        if (keys.TryGetValue(info.Name, out var s)) return s;
        if (!create) return null;
        return keys[info.Name] = InstanceSlot.For(info);
    }

    internal bool Remove(LiveItem live, InstanceKeyInfo info)
    {
        if (!live.Values.ByMod.TryGetValue(info.ModId, out var keys) || !keys.Remove(info.Name)) return false;
        if (keys.Count == 0) live.Values.ByMod.Remove(info.ModId);
        if (live.Values.IsEmpty) DropEmptied(live);
        if (info.ModId == VisualsOwner) BumpVisualsVersion();
        return true;
    }

    internal bool HasAnyOf(InstanceKeyInfo info)
    {
        if (_live.Count == 0) return false;
        foreach (var l in _live.Values)
            if (l.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.ContainsKey(info.Name))
                return true;
        return false;
    }

    internal IEnumerable<(LiveItem Item, InstanceSlot Slot)> AllOf(InstanceKeyInfo info)
    {
        if (_live.Count == 0) yield break;
        List<(LiveItem Item, InstanceSlot Slot)>? matched = null;
        foreach (var l in _live.Values)
            if (l.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.TryGetValue(info.Name, out var s))
                (matched ??= []).Add((l, s));
        if (matched is null) yield break;
        if (matched.Count > 1) matched.Sort(static (a, b) => a.Item.Ref.Entity.Id.Value.CompareTo(b.Item.Ref.Entity.Id.Value));
        for (var i = 0; i < matched.Count; i++) yield return matched[i];
    }

    internal bool HasLive(InstanceKeyInfo info) => HasAnyOf(info);

    internal bool HasParked(InstanceKeyInfo info)
    {
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (r.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.ContainsKey(info.Name))
                    return true;
        foreach (var p in _pending)
            if (p.Item.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.ContainsKey(info.Name))
                return true;
        return false;
    }

    internal IEnumerable<(HolderEntry? Holder, SavedRecord? Record, LiveItem? Pending, InstanceSlot Slot)> ParkedOf(InstanceKeyInfo info)
    {
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (r.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.TryGetValue(info.Name, out var s))
                    yield return (h, r, null, s);
        foreach (var p in _pending)
            if (p.Item.Values.ByMod.TryGetValue(info.ModId, out var keys) && keys.TryGetValue(info.Name, out var s))
                yield return (null, null, p.Item, s);
    }

    // ------------------------------------------------------------------------- claim and discard (dev.27) ----

    /// <summary>The saved record with this id, in its holder; null when no holder has it now.</summary>
    internal (HolderEntry Holder, SavedRecord Record)? FindRecord(string id)
    {
        foreach (var h in _holders)
            foreach (var r in h.Records)
                if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) return (h, r);
        return null;
    }

    /// <summary><see cref="ClaimRecord"/>'s throws, moving nothing: for the retired instance's own InstanceData.ClaimUid,
    /// which then moves nothing (R6, rule (b)). A record made for the item by this check alone is let go.</summary>
    internal void CheckClaim(HolderEntry h, SavedRecord r, string? mod, ItemInstanceRef item, InstanceKeyInfo? info)
    {
        var (live, existed) = ClaimTarget(h, r, mod, item, info);
        if (existed is null && live.Values.IsEmpty) DropEmptied(live);
    }

    // the record still parked, and the item's live record (made when it had none): ClaimRecord's checks
    private (LiveItem Live, LiveItem? Existed) ClaimTarget(HolderEntry h, SavedRecord r, string? mod, ItemInstanceRef item, InstanceKeyInfo? info)
    {
        if (!IsParked(h, r, mod)) throw new ArgumentException($"record {r.Id} is no longer parked", nameof(item));
        var existed = item.IsNone ? null : LiveOf(item);
        var live = Lookup(item, info, create: true)
                   ?? throw new ArgumentException($"{item} is stale: the item is gone, or its id belongs to another item now", nameof(item));
        return (live, existed);
    }

    /// <summary>Whether the record still waits in its holder with values of <paramref name="mod"/> (null: any mod).</summary>
    internal bool IsParked(HolderEntry h, SavedRecord r, string? mod) =>
        _holders.Contains(h) && h.Records.Contains(r) && (mod is null ? !r.Values.IsEmpty : r.Values.ByMod.TryGetValue(mod, out var k) && k.Count > 0);

    /// <summary>Moves the values of <paramref name="mod"/> (null: every mod) from a parked record onto an item. Nothing moves
    /// when the item already has a value of one of those keys. The record goes once it holds nothing. With
    /// <paramref name="mod"/> = <see cref="UidOwner"/> only the record's item id moves (InstanceData.ClaimUid; the admin's
    /// claim of a record that holds only an id takes the same path), by the rules of <see cref="UidRefusal"/>.</summary>
    /// <exception cref="ArgumentException">The record is not parked any more, or the item is none, stamp-less, stale or of a
    /// type <paramref name="info"/> does not allow.</exception>
    internal InstanceClaimResult ClaimRecord(HolderEntry h, SavedRecord r, string? mod, ItemInstanceRef item, InstanceKeyInfo? info, string by)
    {
        var (live, existed) = ClaimTarget(h, r, mod, item, info);
        // Kiln's item id is not one of the parts: it goes along below when the item has none (InstanceStore.Uid.cs)
        var parts = r.Values.ByMod.Where(kv => kv.Value.Count > 0 && (mod is null || kv.Key == mod) && kv.Key != UidOwner).ToList();
        var taken = new List<string>();
        foreach (var (m, keys) in parts)
            if (live.Values.ByMod.TryGetValue(m, out var have))
                taken.AddRange(keys.Keys.Where(have.ContainsKey).Select(k => mod is null ? $"{m}:{k}" : k));
        var names = parts.SelectMany(kv => kv.Value.Keys.Select(k => mod is null ? $"{kv.Key}:{k}" : k)).ToList();
        if (taken.Count == 0 && parts.Count == 0 && UidRefusal(r, live) is { } refusal)
        {
            // the admin's claim of a record that holds only an item id the item cannot take
            if (existed is null && live.Values.IsEmpty) DropEmptied(live);  // made for this claim only
            return new InstanceClaimResult(live.Ref, r.Id, mod ?? "", [mod is null ? $"{UidOwner}:{UidKeyName}" : UidKeyName], false, refusal);
        }
        if (taken.Count > 0)
        {
            if (existed is null && live.Values.IsEmpty) DropEmptied(live);  // made for this claim only
            return new InstanceClaimResult(live.Ref, r.Id, mod ?? "", taken, false,
                $"the item already has {string.Join(", ", taken)}: remove {(taken.Count == 1 ? "it" : "them")} first");
        }
        var offer = CarriedOfferOf(h, r);
        if (offer is null && IsKeptOffer(r))
        {
            if (existed is null) DropIfEmpty(live);
            return new InstanceClaimResult(live.Ref, r.Id, mod ?? "", names, false, "the carried offer index is unavailable");
        }
        if (offer is not null && CarriedClaimRefusal(h, r, offer, live, parts) is { } carried)
        {
            if (existed is null) DropIfEmpty(live);
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: record {r.Id} of {h.Describe} (kept carried offer {offer.Id}) not claimed by {by}: {carried}");
            return new InstanceClaimResult(live.Ref, r.Id, mod ?? "", names, false, carried);
        }
        foreach (var (m, keys) in parts)
        {
            if (!live.Values.ByMod.TryGetValue(m, out var mine))
                live.Values.ByMod[m] = mine = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
            foreach (var (k, slot) in keys) mine[k] = slot;
            r.Values.ByMod.Remove(m);
            if (m == VisualsOwner) BumpVisualsVersion();
        }
        var detail = $"claimed by {by}: record {r.Id} of {h.Describe} slot {r.Slot} ({(r.Aside ? "set aside" : "waiting")})";
        if (offer is null && MoveUid(r, live, detail) && (mod is null || mod == UidOwner)) names.Add(mod is null ? $"{UidOwner}:{UidKeyName}" : UidKeyName);
        if (r.Values.IsEmpty) h.Records.Remove(r);
        if (offer is not null) _owner.Carried.Resolved(h.Key.Character, offer, r.Id);
        if (offer is null && !r.Values.ByMod.ContainsKey(GateOwner)) Returned(r.Id, live.Values, live.Ref);  // Kiln's mark moved with it
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: instance data {string.Join(", ", names)} {detail} onto {live.Ref}");
        if (Events.HasSubscribers<InstanceDataRestoredEvent>())
            foreach (var (m, keys) in parts.Where(p => Told(p.Key)))
                foreach (var k in keys.Keys)
                    Post(new InstanceDataRestoredEvent(live.Ref, m, k, InstanceMatch.Claimed, detail));
        return new InstanceClaimResult(live.Ref, r.Id, mod ?? "", names, true, null);
    }

    /// <summary>Drops the values of <paramref name="mod"/> (null: every mod) from a parked record; the record goes once it
    /// holds nothing. What was dropped, per mod; empty when the record is not parked (any more).</summary>
    internal IReadOnlyList<(string Mod, IReadOnlyList<string> Keys)> DiscardRecord(HolderEntry h, SavedRecord r, string? mod, string by)
    {
        if (!IsParked(h, r, mod)) return [];
        var gone = new InstanceValues();
        foreach (var (m, keys) in r.Values.ByMod.Where(kv => kv.Value.Count > 0 && (mod is null || kv.Key == mod)).ToList())
        {
            gone.ByMod[m] = keys;
            r.Values.ByMod.Remove(m);
        }
        if (r.Values.IsEmpty) h.Records.Remove(r);
        var offer = CarriedOfferOf(h, r);
        if (offer is not null) _owner.Carried.Resolved(h.Key.Character, offer, r.Id);
        var detail = $"discarded by {by}: record {r.Id} of {h.Describe} slot {r.Slot} ({(r.Aside ? "set aside" : "waiting")})" +
                     (offer is null ? "" : $", of kept carried offer {offer.Id}");
        var told = gone;
        if (UidIn(gone) is { } id && UidKeptBy(id) is { } keeper)
        {
            // a damaged save's copy of an id: the id itself is not lost, so no ItemUidLostEvent (a mod would drop its data)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: item id {id:D} {detail}: a copy only, the id stays with {keeper}");
            told = new InstanceValues();
            foreach (var (m, keys) in gone.ByMod.Where(kv => kv.Key != UidOwner)) told.ByMod[m] = keys;
        }
        if (!told.IsEmpty) Lost(told, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Discarded, detail);
        return gone.Parts.ToList();
    }

    private static string NewRecordId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static void Unfollow(LiveItem l)
    {
        try
        {
            l.Follow?.Dispose();
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            // the item source is gone; nothing is followed any more
        }
        l.Follow = null;
    }

    private HolderIdentity HolderOf(IInstanceWorld w, EntityId holder)
    {
        if (_stagingHolders is not { } cache) return w.Holder(holder);
        if (!cache.TryGetValue(holder.Value, out var answer))
        {
            try
            {
                answer = (w.Holder(holder), null);
            }
            catch (KilnUnavailableException e)
            {
                answer = (default, e);
            }
            cache[holder.Value] = answer;
        }
        if (answer.Error is { } error) throw error;
        return answer.Identity;
    }

    // ------------------------------------------------------------------------------------- moves and gone ----

    private void OnMoved(ItemInstanceRef item, InstancePlace from, InstancePlace to)
    {
        if (LiveOf(item) is not { } live || _world is not { } w) return;
        // "Exists, placed nowhere" (its holder's teardown, maybe a drag): changes nothing the store knows of its place.
        if (to.Holder.IsNone) return;
        HolderIdentity identity;
        try
        {
            identity = HolderOf(w, to.Holder);
            if (LeftByTeardown(w, live, to, identity)) return;
        }
        catch (KilnUnavailableException)
        {
            return; // the next staging re-reads it; unavailable is not a new identity
        }
        var same = to.Holder == live.Place.Holder;
        live.Place = to;
        live.Holder = Kept(live.Holder, same, identity);
    }

    /// <summary>A player's item read in a holder without identity while the player's entity has no inventory any more: the
    /// leave's teardown, not a move. The player entity goes first (its item entities live on until the next step), and an
    /// item in a bag the player wore then reads as in the bag's own inventory (a player's log, 2026-12-04: the shutdown save
    /// after a quit found an item "in entity 8452: the holder has no persistent identity", 8452 being in the player's worn
    /// links). It keeps its place with the player, as an item placed nowhere does.</summary>
    /// <exception cref="KilnUnavailableException">The reads cannot tell now.</exception>
    private static bool LeftByTeardown(IInstanceWorld w, LiveItem live, InstancePlace to, in HolderIdentity identity) =>
        live.Holder.Kind == HolderKind.Player && identity.Kind == HolderKind.None && !live.Place.Holder.IsNone &&
        to.Holder != live.Place.Holder && !w.HasInventory(live.Place.Holder);

    /// <summary><see cref="LeftByTeardown"/> for the last place of an item that went: the tracker's last read, which saw the
    /// item in the worn bag (kiln.items reports the move before Kiln.Saves keeps the place). False when the reads cannot
    /// tell.</summary>
    private bool LeftByTeardownAt(LiveItem live, InstancePlace last)
    {
        if (_world is not { } w || live.Holder.Kind != HolderKind.Player || last.Holder == live.Place.Holder) return false;
        try
        {
            return LeftByTeardown(w, live, last, HolderOf(w, last.Holder));
        }
        catch (KilnUnavailableException)
        {
            return false;
        }
    }

    /// <summary>A holder identity read again. While the item stays in the same holder entity (ids are never used twice in a
    /// world), a known identity is never replaced by a lesser one: none, or a player without a full character (a leaving
    /// player whose record was reset, a lookup that could not answer).</summary>
    internal static HolderIdentity Kept(in HolderIdentity old, bool sameHolder, in HolderIdentity fresh)
    {
        if (!sameHolder) return fresh;
        var oldKnown = old.Kind == HolderKind.World || (old.Kind == HolderKind.Player && !old.Character.IsNone && !old.Character.IsAccountOnly);
        var freshLess = fresh.Kind == HolderKind.None || (fresh.Kind == HolderKind.Player && (fresh.Character.IsNone || fresh.Character.IsAccountOnly));
        if (oldKnown && freshLess) return old;
        return sameHolder && old.Kind == HolderKind.Player && fresh.Kind == HolderKind.Player &&
            old.Character == fresh.Character && fresh.Visit == 0 ? fresh with { Visit = old.Visit } : fresh;
    }

    private void OnGone(ItemInstanceRef item, InstancePlace last, ulong step)
    {
        if (LiveOf(item) is not { } live) return;
        _live.Remove(item.Entity.Id.Value);
        Unfollow(live);
        // An unplaced last read keeps the last placed location; so does a last read in a worn bag's own inventory after the
        // player's entity went (the teardown, as in OnMoved), so the record keeps the states of the player's inventory.
        if (!last.Holder.IsNone && !LeftByTeardownAt(live, last)) live.Place = last;
        if (live.Holder.Kind == HolderKind.Player)
        {
            if (live.Holder.Character.IsNone || live.Holder.Character.IsAccountOnly)
            {
                Lost(live.Values, live.Fields.Item, live.Ref, InstanceLossReason.Unmatched,
                    "gone from a player whose character has no id on this build (account-only), so it cannot wait for the character");
                return;
            }
            // Destroyed, or the player is leaving: not decided in this step. A live, initialized inventory at the step the
            // item went means it was not the leave's teardown, so that one is never parked as "the player left".
            var alive = false;
            try
            {
                if (_world is { } w && HolderOf(w, live.Place.Holder) is { Kind: HolderKind.Player } current &&
                    current.Character == live.Holder.Character && current.Visit != 0 && current.Visit == live.Holder.Visit)
                    w.ReadHolder(live.Place.Holder, out alive);
            }
            catch (KilnUnavailableException)
            {
                // No positive evidence that this visit's inventory is still alive.
            }
            _pending.Add(new Pending
            {
                Item = live, Character = live.Holder.Character, Player = live.Place.Holder, Visit = live.Holder.Visit,
                Deadline = step + LeaveWindowSteps, InventoryAlive = alive,
            });
            Departed(live);  // the Gate asks after its old ref (InstanceStore.Gate.cs)
            return;
        }
        // Gone together with its world holder (owner 11-29: the holder's area unloaded, or the holder was taken down with its
        // items; the holder goes one step before its items): not destroyed. The record waits with the holder, as after a load:
        // the all-session holder search attaches it when the holder streams in again; sessions without it are counted, never
        // a reason to drop it (0.2.0-dev.33.16).
        if (live.Holder.Kind == HolderKind.World && HolderLeft(live))
        {
            ParkWithHolder(live);
            return;
        }
        Lost(live.Values, live.Fields.Item, live.Ref, InstanceLossReason.Destroyed, $"the item is gone (last in {live.Holder.Name ?? live.Place.Holder.ToString()} slot {live.Place.FlatSlot})");
    }

    /// <summary>The world holder an item went from is no longer there (or is another entity now); kiln.spawn unable to tell
    /// counts as gone too, so an unknown is never taken for a destruction.</summary>
    private bool HolderLeft(LiveItem live)
    {
        if (_world is not { } w || live.Place.Holder.IsNone) return true;
        try
        {
            var now = HolderOf(w, live.Place.Holder);
            return now.Kind != HolderKind.World || now.Template != live.Holder.Template;
        }
        catch (KilnUnavailableException)
        {
            return true;
        }
    }

    /// <summary>An item that left the game with its world holder: its record waits in the holder's entry (unbound: the holder
    /// entity is gone), with the item's newest observation there, so the holder's next match finds it.</summary>
    /// <remarks>An item no save has read in this holder yet (put there after the last autosave, and its area unloaded
    /// before the next) has no observation: when the holder comes back, its record is set aside
    /// (<see cref="InstanceMatcher.NoListReason"/>), to be claimed with /instances claim. That stays so (B7, checked for
    /// 0.2.0-dev.33.16): the holder entity goes one step before its items, so when the first of them goes the holder's
    /// list can no longer be read, and an older list or one put together from the items Kiln follows (only those with
    /// data) cannot show a look-alike without data that stood beside it then; rule 2 without that could give the item's
    /// data to the look-alike.</remarks>
    private void ParkWithHolder(LiveItem live)
    {
        var key = HolderKey.Of(live.Holder);
        // An entry of this spot set aside in an earlier session (not certain which entity it was) never traps an item that
        // was on the holder in this one (B1, 0.2.0-dev.33.16): an entry not set aside comes first, and one set aside is
        // looked for again (ReopenAside). Its earlier records stay aside, each by its own flag.
        var entry = _byEntity.TryGetValue(live.Place.Holder.Value, out var bound) && bound.Key.Kind == HolderKind.World && bound.Key.Template == key.Template
            ? bound
            : _holders.FirstOrDefault(x => x.Key.Same(key) && x.Aside is null) ?? _holders.FirstOrDefault(x => x.Key.Same(key));
        if (entry is null) _holders.Add(entry = new HolderEntry { Key = key, Name = live.Holder.Name });
        if (entry.IsBound) Unbind(entry);
        ReopenAside(entry, $"item {live.Ref} that carries data left the game with it");
        var (seen, slot, alt, _) = Observe(live, entry);
        var r = new SavedRecord
        {
            Id = live.RecordId,
            Slot = slot,
            Fields = live.Fields,
            Seen = seen,
            Alt = alt,
            Reason = "its holder left the game with it (its area unloaded, or it was taken down): it waits for the holder",
            Since = _owner.Generation,
        };
        r.Values.Take(live.Values);
        entry.Records.Add(r);
        Departed(live);  // the Gate asks after its old ref (InstanceStore.Gate.cs)
        Parked(entry, r, InstanceParkReason.HolderAway);
    }

    // ----------------------------------------------------------------------------------------- the passes ----

    // The store's own work runs in passes: a tick's bookkeeping, a match of one holder's records, the staging of a save.
    // A pass keeps lists of its own while it runs (the outcomes of a match, the items of a save), and its events used to
    // go out in the middle of it. A handler may claim or discard a parked record (InstanceData.Claim, Discard): that
    // changed records the pass was still going to act on (a claim was overwritten by the attach planned before it; a
    // record claimed during staging was in neither half of the save), and broke loops over the records. So the events of
    // a pass wait until the outermost pass is finished, and then go out in order: a handler finds the store as the pass
    // left it. What it changes then belongs to the next pass (for a save: the next save).
    private int _passes, _housekeeping;
    private bool _draining, _housekeepingEvents;
    private readonly Queue<Action> _afterPass = new();
    private int _cleared;  // counts Clear(): a handler that closed the world emptied the queue under the loop below

    internal void BeginPass() => _passes++;

    internal void EndPass()
    {
        if (--_passes > 0 || _draining || _housekeeping != 0 || _housekeepingEvents) return;
        Drain();
    }

    // One queue, delivered in order by one loop. A handler may start a pass of its own (touching an item matches its
    // holder) or claim and discard: those events join the end of the queue and go out when the ones already waiting
    // have, from this loop, never from inside the handler. (Delivered from inside, they overtook the ones waiting, and a
    // chain of them ran into the event bus's nesting limit.)
    private void Drain()
    {
        _draining = true;
        try
        {
            while (_afterPass.TryPeek(out var post))
            {
                var cleared = _cleared;
                post();
                if (cleared == _cleared) _afterPass.Dequeue();  // else the queue is another one by now
            }
        }
        catch (Exception e)
        {
            // The bus isolates handlers, so this is the bus itself refusing (nested too deep in a caller's own event).
            // The event stays first in line for the next pass's end; nothing behind it is lost.
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {_afterPass.Count} item data event(s) wait for the next step: {e.Message}");
        }
        finally
        {
            _draining = false;
        }
    }

    // Always through the queue: an event posted outside a pass (a discard) must not overtake ones that still wait
    // because the bus refused them at the end of an earlier pass.
    private void Post<T>(T ev) where T : KilnEvent
    {
        _afterPass.Enqueue(() => Events.Post(ev));
        if (_housekeeping != 0) _housekeepingEvents = true;
        if (_passes == 0 && !_draining && _housekeeping == 0 && !_housekeepingEvents) Drain();
    }

    // ------------------------------------------------------------------------------------------- the tick ----

    /// <summary>A world load: holders are looked for from now on (a world holder not found within <see cref="MatchWindow"/>
    /// counts a missed session).</summary>
    public void StartMatching()
    {
        _session++;
        _matching = true;
        _windowCounted = false;
        _windowEnd = null;
        _resolveCursor = 0;  // a world load starts the holders' turn order at the first one (never reset within a session)
        foreach (var h in _holders)
        {
            h.MissCounted = h.FindUnavailable = false;
            h.ResolveMisses = 0;
            h.ResolveNext = 0;
        }
    }

    /// <summary>Tick thread, about once a second: players who left or joined, world holders that streamed in, the end of
    /// the match window.</summary>
    public void Tick()
    {
        _housekeepingEvents = false; // Only the ordinary tick may release native-housekeeping notices.
        BeginPass();
        try
        {
            TickPass();
        }
        finally
        {
            EndPass();
        }
    }

    private void TickPass()
    {
        if (_world is not { } w) return;
        try
        {
            w.Require();
            var step = w.Step;
            var now = Clock();
            if (_matching && _windowEnd is null) _windowEnd = now + MatchWindow;
            var players = w.PlayersInGame();
            ResolvePending(step, players);
            CheckBound(w, players);
            JoinPlayers(w, players);
            // World holders are looked for all session; the window only decides when one not found yet counts as missed.
            if (_matching) ResolveWorldHolders(w);
            if (_matching && now >= _windowEnd && !_windowCounted) CountMissedHolders();
            PruneDeparted();
        }
        catch (KilnUnavailableException)
        {
            // A session with unavailable reads is not evidence that an absent holder was destroyed.
            foreach (var h in _holders.Where(h => h.Key.Kind == HolderKind.World && !h.IsBound)) h.FindUnavailable = true;
        }
    }

    private void ResolvePending(ulong step, IReadOnlyList<(EntityId Entity, CharacterKey Character, ulong Visit)> players)
    {
        foreach (var p in _pending.ToArray())
        {
            // The slot can already hold another player, or the same character in another visit.
            var inGame = p.Visit != 0 && players.Any(x => x.Character == p.Character && x.Entity == p.Player && x.Visit == p.Visit);
            if (inGame && step < p.Deadline) continue;
            _pending.Remove(p);
            if (!inGame && !p.InventoryAlive)
            {
                ParkLeft(p.Character, p.Item);
                continue;
            }
            Forgotten(p.Item.RecordId);
            Lost(p.Item.Values, p.Item.Fields.Item, p.Item.Ref, InstanceLossReason.Destroyed, inGame
                ? $"gone from the inventory of character {p.Character}, who stayed in game"
                : $"gone from the inventory of character {p.Character} while it was still in use, before the player left");
        }
    }

    private void ParkLeft(CharacterKey character, LiveItem item)
    {
        var entry = EntryOfCharacter(character, create: true)!;
        var (seen, slot, alt, blindCap) = Observe(item, entry);
        var r = new SavedRecord
        {
            Id = item.RecordId,
            Slot = slot,
            LastSlot = item.Place.FlatSlot,
            Fields = item.Fields,
            Seen = seen,
            Alt = alt,
            BlindCap = blindCap,
            Reason = seen == 0 && alt.All(a => a.Slot < 0)
                ? "the player left with it before any save or join read it in the inventory: it cannot be told from a look-alike"
                : "the player left with it",
            Since = _owner.Generation,
        };
        r.Values.Take(item.Values);
        entry.Records.Add(r);
        Parked(entry, r, InstanceParkReason.PlayerLeft);
    }

    private void CheckBound(IInstanceWorld w, IReadOnlyList<(EntityId Entity, CharacterKey Character, ulong Visit)> players)
    {
        foreach (var h in _holders.Where(h => h.IsBound).ToArray())
        {
            if (h.Key.Kind == HolderKind.Player)
            {
                if (!players.Any(p => p.Entity == h.Bound && p.Character == h.Key.Character && p.Visit == h.BoundVisit)) Unbind(h);
                continue;
            }
            HolderIdentity id;
            try
            {
                id = w.Holder(h.Bound);
            }
            catch (KilnUnavailableException)
            {
                continue;  // cannot tell now
            }
            if (id.Kind != HolderKind.World || id.Template != h.Key.Template) Unbind(h);  // destroyed, or the id is another entity now
        }
    }

    private void JoinPlayers(IInstanceWorld w, IReadOnlyList<(EntityId Entity, CharacterKey Character, ulong Visit)> players)
    {
        if (!TrackPlayerInventories) return;
        foreach (var (entity, character, visit) in players)
        {
            if (character.IsNone || character.IsAccountOnly || RetiredVisit(entity, visit)) continue;
            // every join is read, records or not: the inventory as it came is a state the client may bring back again
            var entry = EntryOfCharacter(character, create: true)!;
            if (entry.Bound == entity && entry.BoundVisit == visit && entry.Matched) continue;
            TryBindPlayer(w, entry, entity, visit);
        }
    }

    private ulong ResolveVisitFromItems(HolderEntry entry, EntityId player, IReadOnlyList<InstanceItem> items)
    {
        if (items.Count == 0) return 0;
        var fromLive = items.Select(i => LiveOf(i.Ref) is { Place.Holder: var ph } l && ph == player &&
            l.Holder.Kind == HolderKind.Player && l.Holder.Character == entry.Key.Character &&
            !RetiredVisit(player, l.Holder.Visit) ? l.Holder.Visit : 0).FirstOrDefault(v => v != 0);
        if (fromLive != 0) return fromLive;
        ulong latestVisit = 0;
        HashSet<uint>? ids = null;
        for (var i = entry.States.Count - 1; i >= 0; i--)
        {
            var st = entry.States[i];
            if (st.Visit == 0) continue;
            if (latestVisit == 0)
            {
                if (st.Entity != player || RetiredVisit(player, st.Visit)) return 0;
                latestVisit = st.Visit;
            }
            else if (st.Entity != player || st.Visit != latestVisit)
            {
                continue;
            }
            ids ??= items.Select(x => x.Ref.Entity.Id.Value).ToHashSet();
            if ((st.SlotOf is { } slots && ids.Overlaps(slots.Keys)) ||
                (st.Known is { } known && ids.Overlaps(known.Keys)))
                return latestVisit;
        }
        return 0;
    }

    private void SettlePendingForNewVisit(CharacterKey character, EntityId entity, ulong visit)
    {
        foreach (var p in _pending.Where(p => p.Character == character && (p.Player != entity || p.Visit != visit)).ToArray())
        {
            _pending.Remove(p);
            if (!p.InventoryAlive)
            {
                ParkLeft(p.Character, p.Item);
                continue;
            }
            Forgotten(p.Item.RecordId);
            Lost(p.Item.Values, p.Item.Fields.Item, p.Item.Ref, InstanceLossReason.Destroyed,
                $"gone from the inventory of character {p.Character} while it was still in use, before the player left");
        }
    }

    private bool TryBindPlayer(IInstanceWorld w, HolderEntry entry, EntityId entity, ulong visit)
    {
        if (RetiredVisit(entity, visit)) return false;
        Dictionary<int, EntityId>? storageHolders = null;
        var items = w is StorageInstanceWorld storage
            ? storage.ReadHolder(entity, out var initialized, out storageHolders)
            : w.ReadHolder(entity, out initialized);
        if (!initialized) return false;
        if (visit == 0)
        {
            visit = ResolveVisitFromItems(entry, entity, items);
            if (visit == 0 || RetiredVisit(entity, visit)) return false;
        }
        BeginPass();
        try
        {
            // Settle any pending leave items of an earlier visit before RunMatch and before dropping prior-visit states.
            SettlePendingForNewVisit(entry.Key.Character, entity, visit);
            if (entry.IsBound) Unbind(entry);
            if (_byEntity.TryGetValue(entity.Value, out var other)) Unbind(other);
            Bind(entry, entity, visit);
            var asMade = RunMatch(w, entry, items, storageHolders);
            // The join: the character file the client brought. A later file is this one or a later save's; earlier ones are
            // gone. Settled only when the items are as the loader made them (else the read may not be the file).
            var id = NextJoinId(entry, items, w.HighestLevel ?? int.MaxValue);
            entry.Witness[id] = new Witness(items.Select(i => new WitnessEntry(i.Place.FlatSlot, i.Fields)).ToList(), asMade, ++entry.WitnessOrder);
            entry.States.RemoveAll(st => st.Id == id || st.PreInit ||
                ((st.Entity != entity || st.Visit != visit) &&
                 !_live.Values.Any(l => l.Holder.Kind == HolderKind.Player && l.Holder.Character == entry.Key.Character &&
                                        l.Place.Holder == st.Entity && l.Holder.Visit == st.Visit)));
            entry.States.Add(new InventoryState(id, entity, items.ToDictionary(i => i.Ref.Entity.Id.Value, i => i.Place.FlatSlot), Visit: visit));
            Trim(entry);
            foreach (var i in items)
                if (LiveOf(i.Ref) is { } live)
                {
                    live.Seen = id;
                    live.SeenSlot = i.Place.FlatSlot;
                    live.SeenEntry = entry;
                    if (live.Holder.Kind == HolderKind.Player && live.Holder.Character == entry.Key.Character &&
                        live.Place.Holder == entity && live.Holder.Visit == 0)
                        live.Holder = live.Holder with { Visit = visit };
                }
        }
        finally
        {
            EndPass();
        }
        return true;
    }

    /// <summary>The witness id of a player's next join state: never one still kept (the counter in it has 16 bits).</summary>
    private static uint NextJoinId(HolderEntry entry, IReadOnlyList<InstanceItem> items, int highest)
    {
        var ordered = LoadOrder.HasOrderedLookAlikes(items, highest);
        while (true)
        {
            var count = ++entry.Joins & InstanceMatcher.JoinCountMask;
            var id = JoinIdBase | count | (ordered ? InstanceMatcher.OrderedJoinMark(count) : 0);
            if (!entry.Witness.ContainsKey(id)) return id;
        }
    }

    /// <summary>A visit leaves this record waiting: its item was not found, or the inventory could not be read. Not one
    /// whose item waits parked in the player's storage (its mod is off, or the copy is held): that comes back when its
    /// key does, and its metadata must come back with it.</summary>
    private void Waited(HolderEntry h, SavedRecord r, ulong visit)
    {
        if (h.Key.Kind == HolderKind.Player && _owner.Storage.HoldsParked(h.Key.Character, r.Slot, r.Fields.Item)) return;
        r.WaitedVisit = visit;
        if (r.MissSession == _session) return;
        r.MissSession = _session;
        r.Missed++;
    }

    /// <summary>A save that could not read the inventory of a character whose records are not matched yet in this visit:
    /// the client may get a file in which their items have moved.</summary>
    private void WaitedUnread(HolderEntry entry, EntityId entity, ulong visit)
    {
        if (entry.Bound == entity && entry.BoundVisit == visit && entry.Matched) return;
        foreach (var r in entry.Records)
            if (!r.Aside) Waited(entry, r, visit);
    }

    private static void Trim(HolderEntry e)
    {
        while (e.States.Count > PlayerStatesKept) e.States.RemoveAt(0);
    }

    /// <summary>A save read a player's inventory (or could not: <paramref name="items"/> null, with the items it did read
    /// there in <paramref name="known"/>; <paramref name="ownWhole"/> when that is the player's own inventory whole, only
    /// their extra storage missing): one more state the client may bring back.</summary>
    private static void AddState(HolderEntry e, uint id, EntityId entity, IReadOnlyList<InstanceItem>? items, IEnumerable<InstanceItem>? known = null, ulong visit = 0, bool preInit = false,
        bool ownWhole = false)
    {
        // the second staging of a save replaces the first; a blind second staging keeps a first that read, and a pre-init
        // second staging never downgrades a real blind first staging
        if (items is null && e.States.Any(st => st.Id == id && (st.SlotOf is not null || (preInit && !st.PreInit)))) return;
        e.States.RemoveAll(st => st.Id == id);
        e.States.Add(new InventoryState(id, entity, items?.ToDictionary(i => i.Ref.Entity.Id.Value, i => i.Place.FlatSlot),
            items is null ? known?.ToDictionary(i => i.Ref.Entity.Id.Value, i => (i.Place.FlatSlot, i.Fields.Stable)) : null, visit, items is null && preInit, items is null && ownWhole));
        Trim(e);
    }

    /// <summary>What a record of this item in this holder is written with: its newest observation in this holder (slot and
    /// seen from one read; none when no save read it here), and for a player its slot at every other state of the visit
    /// the client may bring back: -1 not there, <see cref="InstanceMatcher.NotReadSlot"/> not known (a save that read
    /// neither the inventory nor the item there; a Kiln before 0.2.0-dev.32.18 wrote <see cref="InstanceMatcher.LegacyNotReadSlot"/>).
    /// A state whose list was not read but which read the item there, and no look-alike, gives its slot, with no witness; one
    /// that read the player's own inventory whole and nothing like the item in it, <see cref="InstanceMatcher.NothingLikeItSlot"/>.</summary>
    private (uint Seen, int Slot, List<(uint Seen, int Slot)> Alt, int BlindCap) Observe(LiveItem live, HolderEntry e)
    {
        var seen = ReferenceEquals(live.SeenEntry, e) ? live.Seen : 0;
        var slot = seen != 0 ? live.SeenSlot : live.Place.FlatSlot;
        var alt = new List<(uint, int)>();
        var blindCap = 0;
        if (e.Key.Kind == HolderKind.Player)
            foreach (var st in e.States)
                if (st.Entity == live.Place.Holder &&
                    st.Visit == live.Holder.Visit &&
                    st.Id != seen)
                {
                    if (st.SlotOf is null && blindCap == 0) blindCap = _world?.HighestLevel ?? int.MaxValue;
                    alt.Add((st.Id, st.SlotFor(live.Ref.Entity.Id.Value, live.Fields.Stable, blindCap)));
                }
        return (seen, slot, alt, live.Fields.Level >= blindCap ? blindCap : 0);
    }

    private static bool CanRetryLegacyStatic(HolderEntry h) =>
        h.Key.Kind == HolderKind.World && !h.Key.Mobile &&
        ((h.Crowded && h.LegacyCrowded && (h.Aside is null || InstanceMatcher.IsLegacyStaticHolderReason(h.Aside))) ||
         (!h.Crowded && InstanceMatcher.IsLegacyStaticHolderReason(h.Aside)));

    /// <summary>Up to <see cref="ResolvePerTick"/> unbound world holders that are due, in turn, so a holder that streams in
    /// late is matched within a pass (200 unbound holders: 13 ticks) instead of when a mod happens to touch one of its
    /// items. Holders of one template share one world search per pass (<see cref="HolderSearch"/>); a holder that keeps
    /// finding nothing backs off (<see cref="ResolveBackoffPasses"/>).</summary>
    private void ResolveWorldHolders(IInstanceWorld w)
    {
        var pass = ++_resolvePass;
        var waiting = _holders.Where(h => h.Key.Kind == HolderKind.World && !h.IsBound && (h.Aside is null || CanRetryLegacyStatic(h)) && h.Records.Count > 0).ToArray();
        if (waiting.Length == 0) return;
        var due = waiting.Where(h => h.ResolveNext <= pass).ToArray();
        if (due.Length == 0) return;
        var n = Math.Min(ResolvePerTick, due.Length);
        var start = _resolveCursor % due.Length;
        var picked = new HolderEntry[n];
        for (var i = 0; i < n; i++) picked[i] = due[(start + i) % due.Length];
        _resolveCursor = (start + n) % due.Length;

        // One capture per template when two or more waiting holders can use it (the picked ones now, the others to see
        // whether they are worth looking for); a lone holder keeps kiln.spawn's own radius find. A crowded holder is set
        // aside without a search, as before (except legacy 0.5 m static holders getting their one-time check).
        var search = new HolderSearch(w);
        var sharing = waiting.Where(h => !h.Crowded || CanRetryLegacyStatic(h)).GroupBy(h => h.Key.Template).ToDictionary(g => g.Key, g => g.Count());
        foreach (var template in picked.Where(h => !h.Crowded || CanRetryLegacyStatic(h)).Select(h => h.Key.Template).Distinct())
            if (sharing[template] >= 2) search.Capture(template);
        foreach (var h in picked) TryResolve(w, h, search, pass);

        // The others of a captured template: a free entity within reach makes the holder due next pass; none counts as a
        // search that found nothing (it was one, and it keeps the template's holders on one schedule).
        var tried = new HashSet<HolderEntry>(picked, ReferenceEqualityComparer.Instance);
        foreach (var h in waiting)
        {
            if (tried.Contains(h) || h.IsBound || (h.Aside is not null && !CanRetryLegacyStatic(h)) || (h.Crowded && !CanRetryLegacyStatic(h))) continue;
            if (search.Peek(h.Key) is not { } found) continue;
            if (found.Any(e => !_byEntity.ContainsKey(e.Value))) h.ResolveNext = 0;
            else FoundNothing(h, pass);
        }
    }

    private static void FoundNothing(HolderEntry h, ulong pass)
    {
        h.ResolveMisses++;
        h.ResolveNext = pass + ResolveBackoffPasses(h.ResolveMisses);
    }

    /// <summary>One tick pass's world searches: at most one capture of each template, and radius queries answered from it
    /// with kiln.spawn's own rule (inclusive distance, nearest first, at most <see cref="InstanceGame.FindLimit"/>). A
    /// template with no capture (one holder, no bulk capture, a position it could not prove, or the capture refused) and
    /// a centre kiln.spawn would refuse are asked of <see cref="IInstanceWorld.FindHolders"/> itself, as before. Lives for
    /// one synchronous pass: no entity of a holder template is added, moved or destroyed inside it.</summary>
    private sealed class HolderSearch(IInstanceWorld w)
    {
        private readonly Dictionary<Guid, IReadOnlyList<(EntityId Entity, WorldPosition Position)>> _captured = new();

        public void Capture(Guid template)
        {
            try
            {
                if (w.CaptureHolders(template) is { } all) _captured[template] = all;
            }
            catch (KilnUnavailableException)
            {
                // each holder asks FindHolders, which answers (or refuses) for itself
            }
        }

        public IReadOnlyList<EntityId> Find(HolderKey key) => Find(key.Template, key.Position, key.Radius);

        public IReadOnlyList<EntityId> Find(Guid template, WorldPosition near, double radius) =>
            Peek(template, near, radius) ?? w.FindHolders(template, near, radius);

        /// <summary>The answer from this pass's capture; null when there is none for the query.</summary>
        public IReadOnlyList<EntityId>? Peek(HolderKey key) => Peek(key.Template, key.Position, key.Radius);

        private IReadOnlyList<EntityId>? Peek(Guid template, WorldPosition near, double radius) =>
            _captured.TryGetValue(template, out var all) && radius > 0 && Searchable(near)
                ? Nearest(all, near, radius, InstanceGame.FindLimit)
                : null;

        // kiln.spawn refuses a centre that is not finite or 1e6 m or more out (KILN_ERR_INVALID_ARGUMENT)
        private static bool Searchable(WorldPosition p) =>
            double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z) && Math.Abs(p.X) < 1e6 && Math.Abs(p.Y) < 1e6 && Math.Abs(p.Z) < 1e6;

        private static IReadOnlyList<EntityId> Nearest(IReadOnlyList<(EntityId Entity, WorldPosition Position)> all, WorldPosition near, double radius, int max)
        {
            List<(double D2, uint Id)>? hits = null;
            var r2 = radius * radius;
            foreach (var (entity, pos) in all)
            {
                var x = pos.X - near.X;
                var y = pos.Y - near.Y;
                var z = pos.Z - near.Z;
                var d2 = x * x + y * y + z * z;
                if (d2 <= r2) (hits ??= []).Add((d2, entity.Value));  // the native Find's inclusive squared-distance test
            }
            if (hits is null) return [];
            hits.Sort(static (a, b) => a.D2 != b.D2 ? a.D2.CompareTo(b.D2) : a.Id.CompareTo(b.Id));
            var result = new EntityId[Math.Min(hits.Count, max)];
            for (var i = 0; i < result.Length; i++) result[i] = new EntityId(hits[i].Id);
            return result;
        }
    }

    /// <summary>PLAN D6 rule 5: exactly one unclaimed entity of the template inside the radius, else the holder's records
    /// are set aside; none yet: it is looked for again (from the tick: later and later, <see cref="ResolveBackoffPasses"/>).</summary>
    private bool TryResolve(IInstanceWorld w, HolderEntry h, HolderSearch? search = null, ulong pass = 0)
    {
        var radiusText = h.Key.Radius.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var legacyRetry = CanRetryLegacyStatic(h);
        if (h.Crowded && !legacyRetry)
        {
            SetHolderAside(h, $"another entity of its template stood within {radiusText} m of it at the save");
            return false;
        }
        IReadOnlyList<EntityId> found;
        try
        {
            found = search is null ? w.FindHolders(h.Key.Template, h.Key.Position, h.Key.Radius) : search.Find(h.Key);
        }
        catch (KilnUnavailableException)
        {
            h.FindUnavailable = true;
            return false;
        }
        var free = found.Where(e => !_byEntity.ContainsKey(e.Value)).Distinct().ToArray();
        if (free.Length == 0)
        {
            if (search is not null && !h.IsBound) FoundNothing(h, pass);
            return false;
        }
        if (legacyRetry)
        {
            var foundCount = found.Distinct().Count();
            if (foundCount > 1 || free.Length > 1)
            {
                FailLegacyStatic(h, $"{Math.Max(foundCount, free.Length)} entities of its template within {radiusText} m: not certain which one it is");
                return false;
            }
            HolderIdentity candId;
            try
            {
                candId = HolderOf(w, free[0]);
            }
            catch (KilnUnavailableException)
            {
                h.FindUnavailable = true;
                return false;
            }
            if (candId.Kind != HolderKind.World || candId.Template != h.Key.Template || candId.Position.DistanceTo(h.Key.Position) >= 0.01)
            {
                FailLegacyStatic(h, $"the entity within {radiusText} m does not stand at the saved static position");
                return false;
            }
            if (h.Crowded)
            {
                // Confirm that another entity of the same template in (StaticRadius, LegacyStaticRadius] actually
                // explains the legacy 0.5 m crowded flag; otherwise two entities may have overlapped at the exact spot
                // and one been removed.
                IReadOnlyList<EntityId> legacyFound;
                try
                {
                    legacyFound = search is null
                        ? w.FindHolders(h.Key.Template, h.Key.Position, HolderKey.LegacyStaticRadius)
                        : search.Find(h.Key.Template, h.Key.Position, HolderKey.LegacyStaticRadius);
                }
                catch (KilnUnavailableException)
                {
                    h.FindUnavailable = true;
                    return false;
                }
                if (legacyFound.Distinct().Count() < 2)
                {
                    FailLegacyStatic(h, InstanceMatcher.LegacyStaticCrowdedReason + ", and no second entity remains within 0.5 m to explain it");
                    return false;
                }
            }
            var legacyItems = w.ReadHolder(free[0], out var legacyInit);
            if (!legacyInit) return false;
            var hadAside = h.Aside is not null;
            h.Crowded = false;
            h.LegacyCrowded = false;
            h.CrowdRadius = null;
            h.Aside = null;
            Bind(h, free[0]);
            h.Name ??= candId.Name;
            RunMatch(w, h, legacyItems, reEvaluated: true);
            if (hadAside)
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: static holder {h.Describe} re-evaluated under {radiusText} m radius and bound to entity {free[0]}");
            return true;
        }
        if (free.Length > 1)
        {
            SetHolderAside(h, $"{free.Length} entities of its template within {radiusText} m: not certain which one it is");
            return false;
        }
        var items = w.ReadHolder(free[0], out var initialized);
        if (!initialized) return false;
        Bind(h, free[0]);
        if (HolderOf(w, free[0]) is { Kind: HolderKind.World } id) h.Name ??= id.Name;
        RunMatch(w, h, items);
        return true;
    }

    private void FailLegacyStatic(HolderEntry h, string reason)
    {
        h.LegacyCrowded = false;
        if (h.Crowded) h.CrowdRadius ??= HolderKey.LegacyStaticRadius;
        if (h.Aside is null)
        {
            SetHolderAside(h, reason);
            return;
        }
        // Already set aside in an earlier session: stays aside, unannounced to mods, and not checked again. The log says it
        // (B2, 0.2.0-dev.33.16), so a support log shows the re-evaluation's outcome for this stand too.
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: static holder {h.Describe} re-evaluated under {HolderKey.StaticRadius.ToString(System.Globalization.CultureInfo.InvariantCulture)} m " +
                                        $"radius: still set aside ({reason}); {h.Records.Count} record(s) stay aside (/instances claim puts one on an item)");
        h.Aside = InstanceMatcher.RetriedStaticPrefix + reason;
        foreach (var r in h.Records)
        {
            if (!r.Aside)
            {
                r.Aside = true;
                r.Reason = "holder: " + reason;
                r.Since = _owner.Generation;
                Lost(r.Values, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Ambiguous, $"{h.Describe}: {reason}");
            }
            else if (InstanceMatcher.IsLegacyStaticRecordReason(r.Reason))
            {
                r.Reason = InstanceMatcher.RetriedStaticPrefix + reason;
            }
        }
    }

    /// <summary>A mod touches an item whose holder has saved records not matched yet: match that holder now.</summary>
    private void MatchHolderOf(IInstanceWorld w, in InstanceItem item)
    {
        var holder = item.Place.Holder;
        if (holder.IsNone || (_byEntity.TryGetValue(holder.Value, out var bound) && bound.Key.Kind == HolderKind.World)) return;
        var id = HolderOf(w, holder);
        if (id.Kind == HolderKind.World)
        {
            foreach (var h in _holders.Where(h => h.Key.Kind == HolderKind.World && !h.IsBound && (h.Aside is null || CanRetryLegacyStatic(h)) && h.Records.Count > 0 &&
                                                  h.Key.Template == id.Template && h.Key.Position.DistanceTo(id.Position) <= h.Key.Radius).ToArray())
                if (TryResolve(w, h) && _byEntity.ContainsKey(holder.Value)) return;
        }
        else if (id.Kind == HolderKind.Player && !id.Character.IsNone && !id.Character.IsAccountOnly &&
                 EntryOfCharacter(id.Character, create: false) is { } entry &&
                 (entry.Records.Count > 0 || _pending.Any(p => p.Character == id.Character && (p.Player != holder || p.Visit != id.Visit))) &&
                 !(entry.Bound == holder && entry.Matched && (id.Visit == 0 || entry.BoundVisit == id.Visit)))
        {
            TryBindPlayer(w, entry, holder, id.Visit);
        }
    }

    /// <summary>The end of the match window: a world holder not found yet counts one missed session (found later, that is
    /// undone), and its records keep waiting. Since 0.2.0-dev.33.16 no record is dropped for missed sessions: a holder in a
    /// base nobody visits for a while (a mannequin, a stand) keeps its items' data until it streams in again, a mod or an
    /// admin claims or discards the records, or the holder's cap pushes the oldest out.</summary>
    private void CountMissedHolders()
    {
        _windowCounted = true;
        foreach (var h in _holders.Where(h => h.Key.Kind == HolderKind.World && !h.IsBound && h.Aside is null && h.Records.Count > 0).ToArray())
        {
            if (h.MissCounted || h.FindUnavailable) continue;
            h.MissCounted = true;
            h.Missed++;
            foreach (var r in h.Records.Where(r => !r.Aside)) Parked(h, r, InstanceParkReason.HolderAway);
        }
        // A holder set aside (not certain which entity it is) is not looked for, so it is not "not found": told apart.
        var unbound = _holders.Where(h => h.Key.Kind == HolderKind.World && !h.IsBound && h.Records.Count > 0).ToArray();
        var waiting = unbound.Count(h => h.Aside is null);
        var aside = unbound.Length - waiting;
        var minutes = MatchWindow.TotalMinutes.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
        if (waiting > 0)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: instance data: {waiting} world holder(s) not found within {minutes} minutes of the load; " +
                                            "their records keep waiting for them (/instances lists them, /instances discard drops one)" +
                                            (aside > 0 ? $"; {aside} other holder(s) with records set aside" : ""));
        else if (aside > 0)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: instance data: every world holder with waiting records was found; {aside} holder(s) " +
                                            "with records set aside (/instances lists them)");
    }

    private void Bind(HolderEntry h, EntityId entity, ulong visit = 0)
    {
        h.Bound = entity;
        h.BoundVisit = visit;
        h.Matched = false;
        h.Missed = 0;  // found: its missed sessions start over
        h.ResolveMisses = 0;
        h.ResolveNext = 0;
        _byEntity[entity.Value] = h;
    }

    private void Unbind(HolderEntry h)
    {
        if (h.IsBound && _byEntity.TryGetValue(h.Bound.Value, out var b) && ReferenceEquals(b, h)) _byEntity.Remove(h.Bound.Value);
        h.Bound = EntityId.None;
        h.Matched = false;
    }

    /// <summary>A world holder set aside in an earlier session (not certain which entity it was) gets looked for again,
    /// because a live entity of its template stands at its spot or records wait in it (B1, 0.2.0-dev.33.16): only the
    /// holder's own aside goes. Its records set aside stay so, each by its own flag; a crowded holder is set aside again
    /// at its next match (<see cref="TryResolve"/>), so records saved while another entity stood beside it never attach.</summary>
    private void ReopenAside(HolderEntry h, string why)
    {
        if (h.Key.Kind != HolderKind.World || h.Aside is null) return;
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: instance data of holder {h.Describe} was set aside ({h.Aside}); {why}: it is " +
                                        $"looked for again ({h.Records.Count(r => r.Aside)} record(s) set aside stay so, " +
                                        $"{h.Records.Count(r => !r.Aside)} wait)");
        h.Aside = null;
        h.ResolveMisses = 0;
        h.ResolveNext = 0;
    }

    private void SetHolderAside(HolderEntry h, string reason)
    {
        h.Aside = reason;
        foreach (var r in h.Records.Where(r => !r.Aside))
        {
            r.Aside = true;
            r.Reason = "holder: " + reason;
            r.Since = _owner.Generation;
            Lost(r.Values, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Ambiguous, $"{h.Describe}: {reason}");
        }
        SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: instance data of holder {h.Describe} set aside: {reason}");
    }

    /// <summary>Runs the matcher over a holder that was just found and acts on its decisions.</summary>
    /// <param name="reEvaluated">A static holder set aside for the old 0.5 m radius, checked again under
    /// <see cref="HolderKey.StaticRadius"/> and bound now: its summary is logged at Info (B2, 0.2.0-dev.33.16), so a support
    /// log shows whether its records attached, waited or stayed aside.</param>
    private bool RunMatch(IInstanceWorld w, HolderEntry h, IReadOnlyList<InstanceItem> items, Dictionary<int, EntityId>? storageHolders = null,
        bool reEvaluated = false)
    {
        BeginPass();
        try
        {
            return RunMatchPass(w, h, items, storageHolders, reEvaluated);
        }
        finally
        {
            EndPass();
        }
    }

    // A load sets every item to at most the game's highest item level, so a saved level above it is compared as that level (the
    // same for an item that has not been through a load yet). On disk it stays as it was: a game update can raise the highest one.
    private static InstanceFields AtMost(in InstanceFields f, int highest) => f.Level > highest ? f with { Level = highest } : f;

    private static Dictionary<uint, Witness> AtMost(Dictionary<uint, Witness> seen, int highest) =>
        !seen.Values.Any(x => x.Entries.Any(e => e.Fields.Level > highest)) ? seen
            : seen.ToDictionary(x => x.Key, x => x.Value with { Entries = x.Value.Entries.Select(e => e with { Fields = AtMost(e.Fields, highest) }).ToList() });

    private bool RunMatchPass(IInstanceWorld w, HolderEntry h, IReadOnlyList<InstanceItem> items, Dictionary<int, EntityId>? storageHolders,
        bool reEvaluated)
    {
        h.Matched = true;
        var recs = h.Records.ToArray();
        var cap = w.HighestLevel;
        var highest = cap ?? int.MaxValue;
        var saved = AtMost(h.Witness, highest);
        foreach (var r in recs) r.SatOut |= r.WaitedVisit != 0 && r.WaitedVisit != h.BoundVisit;
        // A player's record set aside before 0.2.0-dev.32.18 only for a state that was not read, or a static world
        // holder's record set aside before 0.2.0-dev.33.11 only for the 0.5 m radius, is checked once more by rule 2.
        var input = recs.Select(r => new MatchRecord(r.Slot, AtMost(r.Fields, highest).Stable, r.Seen, r.Aside, r.OnlyTrusted, r.Alternatives(cap ?? 1, saved),
            Retry: r.Aside && ((h.Key.Kind == HolderKind.Player && r.Reason == InstanceMatcher.LegacyUnreadReason) ||
                               (h.Key.Kind == HolderKind.World && !h.Key.Mobile && InstanceMatcher.IsLegacyStaticRecordReason(r.Reason))),
            SatOut: r.SatOut)).ToArray();
        var now = items.Select(i => new MatchItem(i.Place.FlatSlot, AtMost(i.Fields, highest), LiveOf(i.Ref) is not null)).ToArray();
        uint? trusted = h.Key.Kind == HolderKind.World && _loadedMatch is DataMatch.Exact or DataMatch.Staged ? _loadedGeneration : null;
        // Rule 1 also needs the holder's items as the loader made them in this session (nothing swapped or brought in
        // between their load and now): the entity ids tell.
        // The loader's own slots are known when the world file is the generation and its witness is settled.
        var made = items.Count;
        IReadOnlyList<int>? loadSlots = null;
        if (trusted is { } g && h.Witness.TryGetValue(g, out var gw) && gw.Settled)
        {
            made = gw.Entries.Count;
            loadSlots = gw.Entries.Select(e => e.Slot).ToList();
        }
        var activeStorageGroups = storageHolders is null ? null : (IReadOnlySet<int>)storageHolders.Keys.ToHashSet();
        // A player's character loader does not make the items in flat-slot order (worn gear first): checked per link. Its
        // saved states say whether look-alikes with differing durability or fuel in two of the character's links could
        // make the inventory look like one of them after an unseen swap (0.2.0-dev.33.16).
        string order;
        IReadOnlySet<StableFingerprint>? crossGroupLookAlikes = null;
        var asMade = h.Key.Kind == HolderKind.Player
            ? LoadOrder.AsMadeByLinks(items.Select(i => (i.Place.FlatSlot, i.Ref.Entity.Id.Value, AtMost(i.Fields, highest))).ToList(), out order, out crossGroupLookAlikes, storageHolders,
                saved.Values.Select(x => x.Entries), byPart: recs.Any(r => r.PartOnly))
            : LoadOrder.AsMade(h.Bound, h.Key.Kind == HolderKind.World, items.Select(i => (i.Place.FlatSlot, i.Ref.Entity.Id.Value)).ToList(),
                made, loadSlots, out order);
        // A client's character file can be newer than a restored world, including an invisible swap of twins.
        // Only the newest loaded data can vouch for all the states the client may bring.
        var slotMatch = asMade && (h.Key.Kind == HolderKind.World || _playerGenerationTrusted);
        var outcomes = InstanceMatcher.Match(input, saved, now, trusted, slotMatch, world: h.Key.Kind == HolderKind.World,
            activeStorageGroups: activeStorageGroups, crossGroupLookAlikes: crossGroupLookAlikes);
        if (h.Key.Kind == HolderKind.Player && recs.Any(r => r.PartOnly))
            MatchRetainedPart(recs, input, saved, now, slotMatch, outcomes, activeStorageGroups, crossGroupLookAlikes);
        // With no table, an exact level alone cannot rule out a taller twin which the game lowered to it.
        // Include untagged items in every saved list. A partial list above must cover even the lowest possible cap.
        var tallest = cap is null ? input.Select(r => r.Stable)
            .Concat(saved.Values.SelectMany(witness => witness.Entries.Select(e => e.Fields.Stable)))
            .GroupBy(f => f with { Level = 0 }).ToDictionary(g => g.Key, g => g.Max(f => f.Level)) : null;
        int attached = 0, aside = 0, parked = 0, retried = 0;
        foreach (var proposal in outcomes)
        {
            var o = proposal;
            var r = recs[o.Record];
            if (o.Attached)
            {
                var item = items[o.Item];
                // A newly arrived 57 cannot be a saved 55 lowered on load. Check the actual level, since
                // normalising a low base plus perks can itself take the fingerprint above the cap.
                var reason = item.RawLevel > highest && item.Fields.Level != r.Fields.Level
                    ? "the item is still above the level cap at a different level"
                    : tallest is not null && r.Fields.Level > 0 && tallest[r.Fields.Stable with { Level = 0 }] > r.Fields.Level
                        ? "the game may have lowered a look-alike to this level while the cap was unknown" : null;
                if (reason is not null)
                    o = new MatchOutcome(o.Record, input[o.Record].Retry ? MatchKind.AlreadyAside : MatchKind.SetAside, -1, reason);
            }
            switch (o.Kind)
            {
                case MatchKind.AlreadyAside when input[o.Record].Retry:
                    r.Reason = o.Reason;  // checked once: it stays aside as before, unannounced
                    retried++;
                    break;
                case MatchKind.AttachExact:
                case MatchKind.AttachMoved:
                    h.Records.Remove(r);
                    Attach(w, h, r, items[o.Item], o.Kind == MatchKind.AttachExact ? InstanceMatch.Exact : InstanceMatch.Moved, o.Reason);
                    attached++;
                    break;
                case MatchKind.SetAside:
                    r.Aside = true;
                    r.Reason = o.Reason;
                    r.Since = _owner.Generation;
                    aside++;
                    Lost(r.Values, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Ambiguous, $"{h.Describe} slot {r.Slot}: {o.Reason}");
                    break;
                case MatchKind.Parked:
                    r.Reason = o.Reason;
                    Waited(h, r, h.Key.Kind == HolderKind.Player ? h.BoundVisit : 0);
                    // Counted and listed, never dropped for it (0.2.0-dev.33.16): it waits for its item until a mod or an
                    // admin claims or discards it, or the holder's cap pushes the oldest out.
                    if (r.Since == 0) r.Since = _owner.Generation;
                    parked++;
                    Parked(h, r, InstanceParkReason.NoCandidate);
                    break;
            }
        }
        // A player's join with records says how the loader made the items (the runs by link), so a real join shows it; so
        // does a world holder re-evaluated under the 0.05 m radius, or one with records checked once more (B2).
        var player = h.Key.Kind == HolderKind.Player;
        var rechecked = input.Count(i => i.Retry);
        SavesRuntime.Log(aside > 0 ? LogLevel.Warn : (player && recs.Length > 0) || reEvaluated || rechecked > 0 ? LogLevel.Info : LogLevel.Debug,
            $"Kiln.Saves: instance data of {h.Describe} (entity {h.Bound}): {attached} attached, {parked} waiting, {aside} set aside" +
            $"{(retried > 0 ? $", {retried} set aside earlier still aside after a check" : "")}" +
            $"{(reEvaluated ? $" (re-evaluated under the {HolderKey.StaticRadius.ToString(System.Globalization.CultureInfo.InvariantCulture)} m static radius)" : "")}" +
            $"{(rechecked > 0 ? $" ({rechecked} record(s) set aside by an earlier Kiln checked once more)" : "")}" +
            $"{(trusted is not null ? $" (generation {trusted} is the world file's own)" : "")}" +
            $"{(asMade ? player ? $"; as loaded: {order}" : "" : $"; not as loaded: {order}")}");
        return asMade;
    }

    private void Attach(IInstanceWorld w, HolderEntry h, SavedRecord r, in InstanceItem item, InstanceMatch match, string reason)
    {
        var holder = HolderOf(w, item.Place.Holder);
        if (h.Key.Kind == HolderKind.Player && holder.Kind == HolderKind.Player &&
            (holder.Character == h.Key.Character || holder.Character.IsNone) &&
            h.Bound == item.Place.Holder && h.BoundVisit != 0)
        {
            if (holder.Character.IsNone) holder = holder with { Character = h.Key.Character };
            if (holder.Visit == 0) holder = holder with { Visit = h.BoundVisit };
        }
        var live = new LiveItem
        {
            Ref = item.Ref,
            RecordId = r.Id,
            Place = item.Place,
            Fields = item.Fields,
            Holder = holder,
            Seen = r.Seen,
            SeenSlot = r.Slot,
        };
        if (r.Seen != 0) live.SeenEntry = _byEntity.GetValueOrDefault(item.Place.Holder.Value);
        live.Values.Take(r.Values);
        PaidChanges.OnAttached(live.Values, item.Ref);  // a paid change's intent or recovered mark (kiln#248)
        live.Follow = w.Follow(item.Ref);
        _live[item.Ref.Entity.Id.Value] = live;
        if (live.Values.ByMod.ContainsKey(VisualsOwner)) BumpVisualsVersion();
        Returned(r.Id, live.Values, item.Ref);  // an item its player carried away is back: the Gate follows it (InstanceStore.Gate.cs)
        AdoptUid(h, r, live, match, reason);    // its item id is this item's now (InstanceStore.Uid.cs)
        if (!Events.HasSubscribers<InstanceDataRestoredEvent>()) return;
        foreach (var (mod, keys) in live.Values.Parts.Where(p => Told(p.Mod)))
            foreach (var k in keys)
                Post(new InstanceDataRestoredEvent(item.Ref, mod, k, match, reason));
    }

    private void Parked(HolderEntry h, SavedRecord r, InstanceParkReason reason)
    {
        PostUidParked(h, r, reason);
        if (!Events.HasSubscribers<InstanceDataParkedEvent>()) return;
        foreach (var (mod, keys) in r.Values.Parts.Where(p => Told(p.Mod)))
            Post(new InstanceDataParkedEvent(h.Describe, h.Key.Kind == HolderKind.Player ? h.Key.Character : default, r.Slot, r.Fields.Item, mod, keys, reason, r.Reason));
    }

    private void Lost(InstanceValues values, ItemId item, ItemInstanceRef last, InstanceLossReason reason, string detail)
    {
        PaidChanges.OnLost(values, reason, detail);  // a paid change's intent or recovered mark goes with them (kiln#248)
        SavesRuntime.Log(reason == InstanceLossReason.Destroyed ? LogLevel.Debug : LogLevel.Info,
            $"Kiln.Saves: instance data of {item} ({string.Join(", ", values.Parts.Select(p => p.Mod))}) {reason}: {detail}");
        PostUidLost(values, item, last, reason, detail);
        if (!Events.HasSubscribers<InstanceDataLostEvent>()) return;
        foreach (var (mod, keys) in values.Parts.Where(p => Told(p.Mod)))
            Post(new InstanceDataLostEvent(item, last, mod, keys, reason, detail));
    }

    private void Note(string id, LogLevel level, string text)
    {
        if (_noted.Add(id)) SavesRuntime.Log(level, text);
    }

    private HolderEntry? EntryOfCharacter(CharacterKey c, bool create)
    {
        var key = HolderKey.OfCharacter(c);
        var h = _holders.FirstOrDefault(x => x.Key.Same(key));
        if (h is null && create)
        {
            h = new HolderEntry { Key = key };
            _holders.Add(h);
        }
        return h;
    }

    // ------------------------------------------------------------------------------------------------ load ----

    /// <summary>One bundle of a loaded generation: "instances/&lt;mod&gt;" or "character-instances/&lt;character&gt;/&lt;mod&gt;".</summary>
    public void Absorb(string scope, JsonObject doc)
    {
        string mod;
        CharacterKey character = default;
        if (scope.StartsWith(WorldPrefix, StringComparison.Ordinal)) mod = scope[WorldPrefix.Length..];
        else if (scope.StartsWith(CharacterPrefix, StringComparison.Ordinal))
        {
            if (!ActiveCharacterScope(scope, doc, out character, out mod)) return;
        }
        else return;
        if (mod == GateOwner) _ = GateKey;  // the Gate's marks (InstanceStore.Gate.cs): Kiln's owner is declared at this load
        if (mod == UidOwner) _ = UidKey;    // the items' ids (InstanceStore.Uid.cs), the same way
        if (doc["holders"] is not JsonArray holders) return;
        foreach (var n in holders)
        {
            try
            {
                if (n is JsonObject o) AbsorbHolder(o, mod, character);
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or ArgumentException)
            {
                SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: {scope}: a holder entry is unusable ({e.Message}); it is skipped");
            }
        }
        if (mod == VisualsOwner) BumpVisualsVersion();
    }

    // Only the wire structure is examined here. Character ownership and matching
    // depend on the live world and stay on the tick thread in Absorb.
    internal static void ValidateHolders(string scope, JsonObject doc)
    {
        var player = scope.StartsWith(CharacterPrefix, StringComparison.Ordinal);
        var server = scope.StartsWith(ServerPrefix, StringComparison.Ordinal);
        CharacterKey owner = default;
        if (player)
        {
            var rest = scope[(server ? ServerPrefix : CharacterPrefix).Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0 || slash == rest.Length - 1 || !CharacterKey.TryParse(rest[..slash], out owner) ||
                owner.IsNone || (!server && owner.IsAccountOnly))
                throw new InvalidDataException("invalid character scope");
            if (server && (!Guid.TryParse(doc["inventory"]?.GetValue<string>(), out _) ||
                           !Guid.TryParse(doc["equipment"]?.GetValue<string>(), out _)))
                throw new InvalidDataException("missing server item origins");
        }
        if (doc["holders"] is not JsonArray holders) throw new InvalidDataException("missing holders");
        foreach (var holder in holders)
        {
            if (holder is not JsonObject o || o["holder"] is not JsonObject h || o["records"] is not JsonArray records)
                throw new InvalidDataException("incomplete holder");
            var kind = h["kind"]?.GetValue<string>();
            if (player)
            {
                // Older per-character holders inherit their id from the scope. An account-only
                // scope always needs the particular character that supplied these items.
                var actual = owner;
                if (kind != "character" ||
                    (h["character"] is { } key && !CharacterKey.TryParse(key.GetValue<string>(), out actual)) ||
                    actual.Id == Guid.Empty || actual.Account != owner.Account || (!owner.IsAccountOnly && actual != owner))
                    throw new InvalidDataException("item holder does not belong to its character scope");
            }
            else if (kind is not (null or "world") || !Guid.TryParse(h["template"]?.GetValue<string>(), out _) ||
                     h["pos"] is not JsonArray { Count: 3 } pos || pos.Any(p => !double.IsFinite(p?.GetValue<double>() ?? double.NaN)))
                throw new InvalidDataException("invalid holder position or template");
            // AbsorbHolder skips the rest of this holder on a type error. Check its optional
            // fields here, before this generation can displace the complete one.
            _ = h["mobile"]?.GetValue<bool>();
            _ = h["name"]?.GetValue<string>();
            _ = o["missed"]?.GetValue<int>();
            _ = o["crowded"]?.GetValue<bool>();
            if (o["crowdRadius"] is { } crNode)
            {
                var cr = crNode.GetValue<double>();
                if (!double.IsFinite(cr) || cr <= 0) throw new InvalidDataException("invalid crowdRadius");
            }
            _ = o["aside"]?.GetValue<string>();
            _ = o["last"]?.GetValue<uint>();
            _ = o["joins"]?.GetValue<uint>();
            if (o["witness"] is not (null or JsonObject)) throw new InvalidDataException("invalid witness map");
            if (o["witness"] is JsonObject witnesses)
                foreach (var (obs, node) in witnesses)
                {
                    if (!uint.TryParse(obs, out _)) throw new InvalidDataException("invalid witness generation");
                    if (node is JsonObject witness)
                    {
                        _ = witness["settled"]?.GetValue<bool>();
                        if (witness["order"] is { } orderNode && orderNode.GetValue<ulong>() > long.MaxValue)
                            throw new InvalidDataException("invalid witness order");
                    }
                    var items = node as JsonArray ?? node?["items"] as JsonArray ?? throw new InvalidDataException("missing witness items");
                    foreach (var item in items)
                    {
                        if (item is not JsonArray fields || fields.Count == 0 || fields[0]?.GetValue<int>() == null)
                            throw new InvalidDataException("invalid witness");
                        _ = ReadFields(fields, 1);
                    }
                }
            foreach (var record in records)
            {
                if (record is not JsonObject r || r["slot"]?.GetValue<int>() == null ||
                    r["rec"] is not JsonArray fields || r["keys"] is not JsonObject keys)
                    throw new InvalidDataException("incomplete item record");
                _ = ReadFields(fields, 0);
                _ = ReadCarriedKeys(r, keys);
                _ = r["id"]?.GetValue<string>();
                _ = r["seen"]?.GetValue<uint>();
                _ = r["state"]?.GetValue<string>();
                _ = r["why"]?.GetValue<string>();
                _ = r["missed"]?.GetValue<int>();
                _ = r["since"]?.GetValue<uint>();
                _ = r["gone"]?.GetValue<bool>();
                _ = r["lastSlot"]?.GetValue<int>();
                _ = r["partOnly"]?.GetValue<bool>();
                if (r["alt"] is not (null or JsonArray)) throw new InvalidDataException("invalid item observations");
                if (r["alt"] is JsonArray alternatives)
                    foreach (var alt in alternatives)
                        if (alt is not JsonArray { Count: >= 2 } a || a[0]?.GetValue<uint>() == null || a[1]?.GetValue<int>() == null)
                            throw new InvalidDataException("incomplete item observation");
            }
        }
    }

    /// <summary>In front of a key's name, inside "keys": that key's value is Persist.Carried. It says what the record's "carried"
    /// list says once more, for a Kiln 33.x: that one drops the list, which it does not know, when it saves a world 1.0 wrote, and
    /// keeps every key. One mark per key, so where it puts two records' values together the marks add up. Never a value of the mod.</summary>
    internal const string CarriedMark = "kiln:carried:";

    private static bool IsCarriedMark(string key) => key.StartsWith(CarriedMark, StringComparison.Ordinal);

    // Absence of the list is the old World format, but for the keys marked in it. A damaged scope list must fail the same generation
    // check as the rest of the record, before any of the holder is absorbed.
    private static HashSet<string> ReadCarriedKeys(JsonObject record, JsonObject keys)
    {
        if (!record.TryGetPropertyValue("carried", out var node))
            return keys.Where(k => IsCarriedMark(k.Key)).Select(k => k.Key[CarriedMark.Length..]).ToHashSet(StringComparer.Ordinal);
        if (node is not JsonArray names) throw new InvalidDataException("invalid carried key list");
        var carried = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (name is not JsonValue value || !value.TryGetValue<string>(out var key) || string.IsNullOrEmpty(key) ||
                !keys.ContainsKey(key) || !carried.Add(key))
                throw new InvalidDataException("invalid carried key");
        return carried;
    }

    private void AbsorbHolder(JsonObject o, string mod, CharacterKey character)
    {
        HolderKey key;
        var ho = o["holder"] as JsonObject ?? throw new FormatException("no holder");
        if (ho["kind"]?.GetValue<string>() == "character")
            key = HolderKey.OfCharacter(CharacterKey.TryParse(ho["character"]?.GetValue<string>(), out var c) ? c : character);
        else
        {
            var p = ho["pos"] as JsonArray ?? throw new FormatException("no pos");
            key = new HolderKey(HolderKind.World, Guid.Parse(ho["template"]!.GetValue<string>()),
                new WorldPosition(p[0]!.GetValue<double>(), p[1]!.GetValue<double>(), p[2]!.GetValue<double>()), ho["mobile"]?.GetValue<bool>() ?? false, default);
        }
        if (key.Kind == HolderKind.Player && (key.Character.IsNone || key.Character.IsAccountOnly ||
            ServerCharacters.DataKey(key.Character) != character)) return;
        if (key.Kind == HolderKind.World && !character.IsNone) return;
        var crowded = o["crowded"]?.GetValue<bool>() ?? false;
        var crowdRadius = o["crowdRadius"]?.GetValue<double>();
        if (crowdRadius is { } crCheck && (!double.IsFinite(crCheck) || crCheck <= 0))
            throw new FormatException("invalid crowdRadius");
        List<(uint Gen, Witness Witness)>? parsedWitnesses = null;
        if (o["witness"] is JsonObject ws)
        {
            parsedWitnesses = [];
            foreach (var (obs, node) in ws)
            {
                if (!uint.TryParse(obs, out var g)) continue;
                var order = node is JsonObject woOrder ? woOrder["order"]?.GetValue<ulong>() ?? 0 : 0;
                if (order > long.MaxValue) throw new FormatException("invalid witness order");
                // { "settled": bool, "items": [...] }; a bare list (an earlier writer) counts as not settled
                var list = node as JsonArray ?? node?["items"] as JsonArray ?? throw new FormatException("witness without items");
                var settled = node is JsonObject wo && (wo["settled"]?.GetValue<bool>() ?? false);
                var entries = list.Select(e => e as JsonArray ?? throw new FormatException("witness entry"))
                    .Select(e => new WitnessEntry(e[0]!.GetValue<int>(), ReadFields(e, 1))).ToList();
                parsedWitnesses.Add((g, new Witness(entries, settled, order)));
            }
        }
        var aside = o["aside"]?.GetValue<string>();
        var h = _holders.FirstOrDefault(x => x.Key.Same(key));
        if (h is null) _holders.Add(h = new HolderEntry { Key = key });
        h.Name ??= ho["name"]?.GetValue<string>();
        h.Missed = Math.Max(h.Missed, o["missed"]?.GetValue<int>() ?? 0);
        // Two saved objects of one world holder key: the same holder in several mods' bundles (same flags), or, written by
        // Kiln before 0.2.0-dev.33.16, an entry set aside in an earlier session beside a second entry of the same spot that a
        // live entity was bound to (B1). The holder-level aside and crowding then come from the objects not set aside: the
        // set-aside one's records stay aside by their own state, and no longer take the newer ones' items with them.
        if (key.Kind == HolderKind.World && aside is null && !h.AbsorbedClean)
        {
            h.AbsorbedClean = true;
            h.Aside = null;
            h.Crowded = false;
            h.CrowdRadius = null;
            h.LegacyCrowded = false;
        }
        if (!h.AbsorbedClean || aside is null)
        {
            if (crowded)
            {
                h.Crowded = true;
                if (crowdRadius is { } cr)
                {
                    h.CrowdRadius = h.CrowdRadius is { } prev ? Math.Min(prev, cr) : cr;
                    h.LegacyCrowded = false;
                }
                else if (!key.Mobile && h.CrowdRadius is null)
                {
                    h.LegacyCrowded = true;
                }
            }
            h.Aside ??= aside;
        }
        h.LastWitness = Math.Max(h.LastWitness, o["last"]?.GetValue<uint>() ?? 0);
        h.Joins = Math.Max(h.Joins, o["joins"]?.GetValue<uint>() ?? 0);
        if (parsedWitnesses is not null)
            foreach (var (g, witness) in parsedWitnesses)
            {
                if (g >= JoinIdBase) h.Joins = Math.Max(h.Joins, g & InstanceMatcher.JoinCountMask);
                h.WitnessOrder = Math.Max(h.WitnessOrder, witness.Order);
                if (h.Witness.TryGetValue(g, out var existing))
                {
                    if (existing.Order == 0 && witness.Order != 0) h.Witness[g] = existing with { Order = witness.Order };
                    continue;
                }
                h.Witness[g] = witness;
            }
        if (o["records"] is not JsonArray records) return;
        foreach (var rn in records)
        {
            if (rn is not JsonObject ro) continue;
            if (ro["keys"] is JsonObject { Count: > 0 } left && left.All(k => IsCarriedMark(k.Key))) continue;  // its values were removed on an older Kiln
            var id = ro["id"]?.GetValue<string>() ?? NewRecordId();
            var slot = ro["slot"]!.GetValue<int>();
            var fields = ReadFields(ro["rec"] as JsonArray ?? throw new FormatException("no rec"), 0);
            var seen = ro["seen"]?.GetValue<uint>() ?? 0;
            var state = ro["state"]?.GetValue<string>() ?? "waiting";
            // the parts of one item in several mods' bundles: same record id, place, fields and observation
            var r = h.Records.FirstOrDefault(x => x.Id == id && x.Slot == slot && x.Fields == fields && x.Seen == seen);
            if (r is null)
            {
                r = new SavedRecord { Id = id, Slot = slot, Fields = fields, Seen = seen };
                h.Records.Add(r);
            }
            r.Aside |= state == "aside";
            if (r.Reason.Length == 0) r.Reason = ro["why"]?.GetValue<string>() ?? "";
            r.Missed = Math.Max(r.Missed, ro["missed"]?.GetValue<int>() ?? 0);
            r.SatOut = key.Kind == HolderKind.Player && r.Missed > 0;
            r.Since = Math.Max(r.Since, ro["since"]?.GetValue<uint>() ?? 0);
            r.OnlyTrusted |= ro["gone"]?.GetValue<bool>() ?? false;
            if (key.Kind == HolderKind.Player && ServerCharacters.Enabled)
            {
                r.LastSlot ??= ro["lastSlot"]?.GetValue<int>();
                r.PartOnly |= ro["partOnly"]?.GetValue<bool>() ?? false;
            }
            if (r.Alt.Count == 0 && ro["alt"] is JsonArray alts)
            {
                if (ro["blindCap"] is JsonValue value && value.TryGetValue<int>(out var cap) && cap is > 0 and <= Items.MaxGearLevel)
                    r.BlindCap = cap;
                r.Alt = alts.Select(a => a as JsonArray ?? throw new FormatException("alt entry"))
                    .Select(a => (a[0]!.GetValue<uint>(), a[1]!.GetValue<int>())).ToList();
            }
            if (ro["keys"] is JsonObject ks)
            {
                if (!r.Values.ByMod.TryGetValue(mod, out var keys))
                    r.Values.ByMod[mod] = keys = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
                // since 1.0.0: the keys of this record whose value is Persist.Carried; none (an older record): all World
                var carried = ReadCarriedKeys(ro, ks);
                foreach (var (k, v) in ks)
                    if (!IsCarriedMark(k)) keys[k] = new InstanceSlot { Json = v?.ToJsonString() ?? "null", Carried = carried.Contains(k) };
            }
        }
    }

    private static InstanceFields ReadFields(JsonArray a, int at)
    {
        if (a.Count < at + 12) throw new FormatException("truncated item fields");
        int I(int i) => a[at + i]?.GetValue<int>() ?? throw new FormatException("missing item field");
        uint U(int i) => a[at + i]?.GetValue<uint>() ?? throw new FormatException("missing item field");
        return new InstanceFields(new ItemId(U(0)), I(1), I(2), I(3), I(4), I(5), I(6), new ItemId(U(7)), I(8), I(9), new ItemId(U(10)), I(11));
    }

    private static JsonArray WriteFields(in InstanceFields f, int? slot = null)
    {
        var a = new JsonArray();
        if (slot is { } s) a.Add(s);
        a.Add(f.Item.Value);
        a.Add(f.Count);
        a.Add(f.Level);
        a.Add(f.Durability);
        a.Add(f.DurabilityMax);
        a.Add(f.Fuel);
        a.Add(f.FuelMax);
        a.Add(f.Dye.Value);
        a.Add(f.PerksAvailable);
        a.Add(f.PerksUnlocked);
        a.Add(f.Gem.Value);
        a.Add(f.GemLevel);
        return a;
    }

    /// <summary>The loaded generation and how it matched the world file (the trust of PLAN D6 rule 1 comes from it, for
    /// the whole session). Caps are applied to what was loaded.</summary>
    /// <param name="generation">The loaded generation (0: none).</param>
    /// <param name="match">How it matched the world file.</param>
    /// <param name="newerOnDisk">The store's folder holds a manifest of a newer revision (committed or pending), from the
    /// load's own listing of the folder.</param>
    public void OnLoaded(uint generation, DataMatch match, bool newerOnDisk)
    {
        _loadedGeneration = generation;
        _loadedMatch = match;
        _playerGenerationTrusted = match is DataMatch.Exact or DataMatch.Staged && _owner.Root is not null && !newerOnDisk;
        foreach (var h in _holders)
        {
            h.AbsorbedClean = false;
            // A record waiting in a holder set aside: an item that left the game with its holder was parked in the holder's
            // set-aside entry by Kiln before 0.2.0-dev.33.16, and was never looked for again (B1). The holder is looked for
            // again; its records set aside stay so.
            if (h.Key.Kind == HolderKind.World && h.Aside is not null && h.Records.Any(r => !r.Aside))
                ReopenAside(h, "records wait in it");
            ApplyCap(h, null);
        }
    }

    // ----------------------------------------------------------------------------------------------- stage ----

    private sealed record WriteRec(string Id, int Slot, InstanceFields Fields, uint Seen, string State, string Reason, int Missed, uint Since,
        bool OnlyTrusted, InstanceValues Values, IReadOnlyList<(uint Seen, int Slot)> Alt, int? LastSlot = null, bool PartOnly = false, int BlindCap = 0);

    /// <summary>Both stagings of generation <paramref name="gen"/>: the place and fingerprint of every item with data are
    /// read fresh, and every holder's records are written with the witness of this save (PLAN D6 rule 6, D7).</summary>
    /// <param name="gen">The generation.</param>
    /// <param name="json">The mods' serializer options.</param>
    /// <param name="settled">This staging is the snapshot staging, or a shutdown save's: no simulation step comes between
    /// this read and the game's snapshot, so the witness taken now can vouch for the holder (rule 1).</param>
    /// <param name="shutdown">This staging is a shutdown save's, asked for between two steps: a player's inventory read by
    /// an earlier save with no step since (a leave from a world that does not step any more) can vouch too.</param>
    /// <param name="betweenSteps">The game asked for this save itself, between two steps: a shutdown save with no step
    /// since may vouch for what it reads. False for a save read before a step's simulation (a mod's, a queued one).</param>
    public List<(string Scope, byte[] Data)> Stage(uint gen, Dictionary<string, JsonSerializerOptions> json, bool settled = false,
        bool shutdown = false, bool betweenSteps = false) => CaptureStage(gen, json, settled, shutdown, betweenSteps)();

    /// <summary>Reads game state and freezes mod values on the tick. The returned encoder owns its holder, record,
    /// witness and JSON-string copies: it may run later on the save writer, with no reference to mutable mod values.</summary>
    internal Func<List<(string Scope, byte[] Data)>> CaptureStage(uint gen, Dictionary<string, JsonSerializerOptions> json, bool settled = false,
        bool shutdown = false, bool betweenSteps = false, bool capturesDone = false)
    {
        // Item reads can synchronously announce moves back to this store. Share the same identity cache with them.
        _stagingHolders = new();
        BeginPass();
        try
        {
            return StageSnapshot(gen, json, settled, shutdown, betweenSteps, capturesDone);
        }
        finally
        {
            _stagingHolders = null;
            EndPass();  // what staging found out (an item gone) is told now, with the save's values already captured
        }
    }

    private Func<List<(string Scope, byte[] Data)>> StageSnapshot(uint gen, Dictionary<string, JsonSerializerOptions> json, bool settled,
        bool shutdown, bool betweenSteps, bool capturesDone)
    {
        var w = _world;
        // A world hosted offline does not step while its pause menu is up, and its leave and shutdown saves run like that,
        // the player entity gone by the second (a player's log, 2026-12-04: both at step 149740). No simulation ran since
        // the leave save read the inventory, so what it read is what it wrote: that list vouches (0.2.0-dev.33.25). With
        // no shutdown save (a crash), or a step in between, it stays as it was read. A mod's save has the step's number
        // too, but is read before its simulation: it is never among them (NoteRead).
        if (shutdown && w is not null)
            foreach (var h in _holders)
                if (h.ReadStep == w.Step)
                    foreach (var read in h.ReadAtStep)
                        if (h.Witness.TryGetValue(read, out var list) && !list.Settled)
                            h.Witness[read] = list with { Settled = true };
        var reads = false;
        if (w is not null)
        {
            try
            {
                w.Require();
                reads = true;
            }
            catch (KilnUnavailableException)
            {
                reads = false;
            }
        }
        var written = new Dictionary<HolderEntry, List<WriteRec>>(ReferenceEqualityComparer.Instance);
        List<WriteRec> Of(HolderEntry h) => written.TryGetValue(h, out var l) ? l : written[h] = [];

        // 1. Every item with data, read now in one native call.
        // A leaving player's unplaced items can outlive its entity slot. Never combine them with the next visit.
        var byHolder = new Dictionary<(uint Entity, CharacterKey Character, ulong Visit), List<LiveItem>>();
        foreach (var live in _live.Values) live.Fresh = false;
        foreach (var pending in _pending) pending.Item.Fresh = false;
        var persistent = _live.Values.Where(live => live.Values.HasPersistent).ToArray();
        IReadOnlyList<InstanceItem?>? current = null;
        if (reads && persistent.Length != 0)
        {
            try
            {
                current = w!.Read(persistent.Select(live => live.Ref).ToArray());
            }
            catch (KilnUnavailableException)
            {
                // Cannot tell now: written where last seen, with the old observation.
            }
        }
        for (var i = 0; i < persistent.Length; i++)
        {
            var live = persistent[i];
            if (current is not null)
            {
                var now = current[i];
                if (now is null)
                {
                    OnGone(live.Ref, live.Place, w!.Step);
                    continue;
                }
                // "exists, placed nowhere" (its holder's teardown): it keeps its last placed location and its old observation;
                // so does a player's item that the teardown left in a worn bag's own inventory
                if (now is { } n && !n.Place.Holder.IsNone)
                {
                    try
                    {
                        var identity = HolderOf(w!, n.Place.Holder);
                        if (!LeftByTeardown(w!, live, n.Place, identity))
                        {
                            var same = n.Place.Holder == live.Place.Holder;
                            live.Place = n.Place;
                            live.Fields = n.Fields;
                            live.Holder = Kept(live.Holder, same, identity);
                            live.Fresh = true;
                        }
                    }
                    catch (KilnUnavailableException)
                    {
                        // Keep its last observed holder and witness, never treat an unavailable identity as none.
                    }
                }
            }
            var group = (live.Place.Holder.Value,
                live.Holder.Kind == HolderKind.Player ? live.Holder.Character : default,
                live.Holder.Kind == HolderKind.Player ? live.Holder.Visit : 0);
            if (!byHolder.TryGetValue(group, out var list)) byHolder[group] = list = [];
            list.Add(live);
        }

        // Fetch live in-game players once so both Loop 2 (healing fresh Visit == 0 items of an in-game player)
        // and Loop 2b share a single snapshot.
        IReadOnlyList<(EntityId Entity, CharacterKey Character, ulong Visit)>? inGamePlayers = null;
        if (w is not null && (TrackPlayerInventories || byHolder.Keys.Any(k => !k.Character.IsNone && k.Visit == 0)))
        {
            try
            {
                inGamePlayers = w.PlayersInGame();
            }
            catch (KilnUnavailableException)
            {
                inGamePlayers = [];
            }
        }

        // Coalesce fresh Visit == 0 items into a live visit on the same (entity, character) known from PlayersInGame()
        // or a unique fresh sibling group so ReadHolder/Witness/blind-Known run once per visit without clobbering Known.
        foreach (var group in byHolder.Keys.Where(k => !k.Character.IsNone && !k.Character.IsAccountOnly && k.Visit == 0).ToArray())
        {
            var items = byHolder[group];
            var fresh = items.Where(i => i.Fresh).ToList();
            if (fresh.Count == 0) continue;
            var holder = new EntityId(group.Entity);
            ulong resolved = 0;
            if (inGamePlayers is not null)
                resolved = inGamePlayers.FirstOrDefault(p => p.Entity == holder && p.Character == group.Character &&
                    p.Visit != 0 && !RetiredVisit(holder, p.Visit)).Visit;
            if (resolved == 0)
            {
                var siblingVisits = byHolder
                    .Where(kv => kv.Key.Entity == group.Entity && kv.Key.Character == group.Character &&
                                 kv.Key.Visit != 0 && !RetiredVisit(holder, kv.Key.Visit) && kv.Value.Any(i => i.Fresh))
                    .Select(kv => kv.Key.Visit)
                    .Distinct()
                    .ToArray();
                if (siblingVisits.Length == 1) resolved = siblingVisits[0];
            }
            if (resolved == 0) continue;
            foreach (var live in fresh)
            {
                if (live.Holder.Kind == HolderKind.Player && live.Holder.Character == group.Character && live.Holder.Visit == 0)
                    live.Holder = live.Holder with { Visit = resolved };
                items.Remove(live);
            }
            if (items.Count == 0) byHolder.Remove(group);
            var target = (group.Entity, group.Character, resolved);
            if (!byHolder.TryGetValue(target, out var dest)) byHolder[target] = dest = [];
            dest.AddRange(fresh);
        }

        // 2. Per holder: its key, the witness of this save, and its live items as records.
        var playersRead = new HashSet<(uint Entity, CharacterKey Character, ulong Visit)>();
        var witnessed = new HashSet<HolderEntry>();
        var liveWrites = new List<(LiveItem Item, HolderEntry Entry, uint Observation)>();
        var crowding = new Dictionary<HolderEntry, (EntityId Holder, HolderKey Key)>();
        foreach (var (group, items) in byHolder.OrderBy(kv => kv.Key.Entity))
        {
            var holderId = group.Entity;
            var identity = items.FirstOrDefault(i => i.Fresh)?.Holder ?? items[0].Holder;
            var holder = new EntityId(holderId);
            if (identity.Kind == HolderKind.None ||
                (identity.Kind == HolderKind.Player && (identity.Character.IsNone || identity.Character.IsAccountOnly)))
            {
                Note($"nokey:{holderId}:{identity.Kind}", LogLevel.Warn, $"Kiln.Saves: instance data of {items.Count} item(s) in entity {holder}: " +
                     (identity.Kind == HolderKind.Player ? "the player's character has no id on this build" : "the holder has no persistent identity (not saved with a position)") +
                     "; kept for this session only");
                continue;
            }
            var key = HolderKey.Of(identity);
            var hasFresh = items.Any(i => i.Fresh);
            var visit = key.Kind == HolderKind.Player ? group.Visit : 0;
            var retiredPlayer = key.Kind == HolderKind.Player && RetiredVisit(holder, visit);
            // Stale items (and unresolved Visit == 0 items) keep their character's records,
            // but never reclaim a slot or clobber BoundVisit to 0.
            var entry = key.Kind == HolderKind.Player
                ? (hasFresh && visit != 0 && !retiredPlayer
                    ? EntryForWrite(holder, key, identity.Name, visit)
                    : EntryOfCharacter(key.Character, create: true)!)
                : EntryForWrite(holder, key, identity.Name, 0);
            uint obs = 0;
            var blind = !reads;  // the reads could not answer: this save may have sent a file Kiln could not read
            InstanceItem[]? known = null;
            if (reads && hasFresh && !retiredPlayer)
            {
                try
                {
                    var list = w!.ReadHolder(holder, out var initialized);
                    if (initialized)
                    {
                        if (key.Kind == HolderKind.Player && visit == 0)
                        {
                            visit = ResolveVisitFromItems(entry, holder, list);
                            if (visit != 0 && !RetiredVisit(holder, visit))
                            {
                                foreach (var live in items)
                                    if (live.Fresh && live.Holder.Kind == HolderKind.Player && live.Holder.Character == key.Character && live.Holder.Visit == 0)
                                        live.Holder = live.Holder with { Visit = visit };
                                EntryForWrite(holder, key, identity.Name, visit);
                            }
                        }
                        if (key.Kind != HolderKind.Player || (visit != 0 && !RetiredVisit(holder, visit)))
                        {
                            entry.Witness[gen] = new Witness(list.Select(i => new WitnessEntry(i.Place.FlatSlot, i.Fields)).ToList(), settled,
                                key.Kind == HolderKind.Player ? ++entry.WitnessOrder : 0);
                            witnessed.Add(entry);
                            obs = gen;
                            if (key.Kind == HolderKind.Player)
                            {
                                entry.LastWitness = gen;
                                if (betweenSteps) entry.NoteRead(gen, w!.Step);
                                AddState(entry, gen, holder, list, visit: visit);
                                playersRead.Add((holderId, key.Character, visit));
                            }
                        }
                    }
                    if (key.Kind == HolderKind.World) crowding[entry] = (holder, key);
                }
                catch (KilnUnavailableException)
                {
                    obs = 0;
                    blind = true;
                    // the list could not be read, but these items were read in this inventory now: that file holds them
                    known = items.Where(i => i.Fresh && i.Place.Holder == holder).Select(i => new InstanceItem(i.Ref, i.Place, i.Fields)).ToArray();
                }
            }
            if (key.Kind == HolderKind.Player && visit == 0 && obs == 0 && blind)
            {
                visit = ResolveVisitFromItems(entry, holder,
                    items.Where(i => i.Place.Holder == holder).Select(i => new InstanceItem(i.Ref, i.Place, i.Fields)).ToArray());
                if (visit != 0 && !RetiredVisit(holder, visit))
                {
                    foreach (var live in items)
                        if (live.Holder.Kind == HolderKind.Player && live.Holder.Character == key.Character && live.Holder.Visit == 0)
                            live.Holder = live.Holder with { Visit = visit };
                    if (hasFresh) EntryForWrite(holder, key, identity.Name, visit);
                }
            }
            // A player whose inventory could not be read: this save may send a file Kiln never saw. (Not when the entity
            // is gone: nothing is sent to a client whose player entity was destroyed.)
            if (key.Kind == HolderKind.Player && obs == 0 && blind && visit != 0 && !RetiredVisit(holder, visit))
            {
                AddState(entry, gen, holder, null, known, visit: visit);
                WaitedUnread(entry, holder, visit);
                playersRead.Add((holderId, key.Character, visit));
            }
            foreach (var live in items.OrderBy(i => i.Place.FlatSlot))
            {
                // A new observation only from a fresh, placed read in this save's list of this holder; otherwise the item keeps
                // its newest observation in this holder (slot and seen from that one read), or has none here.
                // Crowding is checked after all item reads, which may synchronously announce moves. Only then
                // can the captured scene be shared by every holder of a template without hiding a later read's changes.
                liveWrites.Add((live, entry, obs));
            }
        }

        // 2b. When instance data is in use, every player in game, with data or not: the inventory this save sends back
        // is a state the client may bring back. A key first declared mid-visit has no earlier state to rely on.
        if (w is not null && TrackPlayerInventories)
        {
            foreach (var (entity, character, rawVisit) in inGamePlayers ?? [])
            {
                var visit = rawVisit;
                if (character.IsNone || character.IsAccountOnly || RetiredVisit(entity, visit) || playersRead.Contains((entity.Value, character, visit))) continue;
                var entry = EntryOfCharacter(character, create: true)!;
                IReadOnlyList<InstanceItem>? list = null;
                IReadOnlyList<InstanceItem>? own = null;
                var preInit = false;
                if (reads)
                {
                    try
                    {
                        // not initialized yet: the file this save sends is the one the client joined with; the join read
                        // drops this blind state, as nothing can move before the inventory is there
                        list = w.ReadHolder(entity, out var initialized);
                        if (!initialized)
                        {
                            // No inventory at all: the entity is gone (its leave's teardown) while kiln.players' list, a
                            // step old, still shows the player. Nothing is sent to that client, so this save is no state it
                            // may come back as. A world hosted offline, paused at its menu, runs the leave save and the
                            // shutdown save in one step (a player's log, 2026-12-04: both at step 149740).
                            if (!w.HasInventory(entity)) continue;
                            list = null;
                            // Their own inventory can be there while their extra storage is not restored yet: a client's answer
                            // is waited for at a join, and a new character joins at its first world save. The list is not
                            // whole, but the items read in it now are in the file this save sends.
                            var ownInitialized = false;
                            if (w is StorageInstanceWorld stw)
                            {
                                own = stw.ReadPhysical(entity, out ownInitialized);
                                if (!ownInitialized) own = null;
                            }
                            var hadVisitState = (entry.IsBound && entry.Bound == entity && (visit == 0 || entry.BoundVisit == visit) && entry.Matched) ||
                                                entry.States.Any(st => st.Entity == entity && (visit == 0 || st.Visit == visit) && !st.PreInit);
                            preInit = !hadVisitState && !ownInitialized;
                        }
                    }
                    catch (KilnUnavailableException)
                    {
                        list = null;
                    }
                }
                if (visit == 0 && list is not null) visit = ResolveVisitFromItems(entry, entity, list);
                if (visit == 0 || RetiredVisit(entity, visit) || playersRead.Contains((entity.Value, character, visit))) continue;
                if (list is not null)
                {
                    entry.Witness[gen] = new Witness(list.Select(i => new WitnessEntry(i.Place.FlatSlot, i.Fields)).ToList(), settled, ++entry.WitnessOrder);
                    witnessed.Add(entry);
                    entry.LastWitness = gen;
                    if (betweenSteps) entry.NoteRead(gen, w.Step);
                }
                else if (!preInit) WaitedUnread(entry, entity, visit);
                AddState(entry, gen, entity, list, own, visit: visit, preInit: preInit, ownWhole: own is not null);
            }
        }

        // The only scene capture for each template in this staging. Radius checks use the copied positions, not
        // another whole-world search per chest. No item read (and therefore no synchronous move callback) follows it.
        var unobserved = new HashSet<HolderEntry>();
        foreach (var group in crowding.GroupBy(c => c.Value.Key.Template))
        {
            try
            {
                var candidates = w!.CaptureHolders(group.Key);
                foreach (var (entry, query) in group)
                {
                    try
                    {
                        entry.Crowded = candidates is null
                            ? w.FindHolders(query.Key.Template, query.Key.Position, query.Key.Radius).Any(e => e != query.Holder)
                            : candidates.Any(c => c.Entity != query.Holder && Near(c.Position, query.Key.Position, query.Key.Radius));
                        entry.CrowdRadius = entry.Crowded ? query.Key.Radius : null;
                        entry.LegacyCrowded = false;
                    }
                    catch (KilnUnavailableException) { unobserved.Add(entry); }
                }
            }
            catch (KilnUnavailableException)
            {
                foreach (var (entry, _) in group) unobserved.Add(entry);
            }
        }
        foreach (var (live, entry, obs) in liveWrites)
            if (obs != 0 && live.Fresh && !unobserved.Contains(entry))
            {
                live.Seen = obs;
                live.SeenSlot = live.Place.FlatSlot;
                live.SeenEntry = entry;
            }

        // A snapshot witness replaces the first staging's list. It cannot vouch for an observation from that first
        // read when this read did not place the item. Include players re-read only by 2b, and pending leave notices.
        foreach (var live in _live.Values.Concat(_pending.Select(p => p.Item)))
            if (!live.Fresh && live.Seen == gen && live.SeenEntry is { } entry && witnessed.Contains(entry))
                live.Seen = 0;
        foreach (var (live, entry, _) in liveWrites)
        {
            var (seen, slot, alt, blindCap) = Observe(live, entry);
            Of(entry).Add(new WriteRec(live.RecordId, slot, live.Fields, seen, "live",
                seen == 0 ? "no save has read it in this holder yet" : "", 0, 0, false, live.Values, alt, live.Place.FlatSlot, BlindCap: blindCap));
        }

        // 3. Items gone from a player's inventory in a way that may be the leave: the generation keeps them, waiting, but
        // they may only come back to an inventory that is as it was (never by rule 2).
        foreach (var p in _pending.Where(p => !p.InventoryAlive))
        {
            if (!p.Item.Values.HasPersistent) continue;
            var entry = EntryOfCharacter(p.Character, create: true)!;
            var (seen, slot, alt, blindCap) = Observe(p.Item, entry);
            Of(entry).Add(new WriteRec(p.Item.RecordId, slot, p.Item.Fields, seen, "waiting",
                "gone from the player's inventory at the save (the player leaving, or destroyed)", 0, gen, true, p.Item.Values, alt, p.Item.Place.FlatSlot, BlindCap: blindCap));
        }

        // 4. Waiting and set-aside records, wherever their holder is.
        foreach (var h in _holders)
        {
            ApplyCap(h, written.GetValueOrDefault(h));
            foreach (var r in h.Records)
                Of(h).Add(new WriteRec(r.Id, r.Slot, r.Fields, r.Seen, r.Aside ? "aside" : "waiting", r.Reason, r.Missed, r.Since,
                    r.OnlyTrusted, r.Values, r.Alt, r.LastSlot, r.PartOnly, r.BlindCap));
        }

        // 5. Witnesses no record needs any more go.
        foreach (var h in _holders)
        {
            var keep = new HashSet<uint>((written.GetValueOrDefault(h) ?? []).SelectMany(r => r.Alt.Select(a => a.Seen).Append(r.Seen))) { h.LastWitness };
            keep.UnionWith(h.States.Select(st => st.Id));
            foreach (var g in h.Witness.Keys.Where(g => !keep.Contains(g)).ToArray()) h.Witness.Remove(g);
        }
        _holders.RemoveAll(h => !h.IsBound && h.Records.Count == 0 && h.States.Count == 0 && !written.ContainsKey(h));

        // 6. One bundle per mod (world holders) and per character and mod.
        var bundles = new SortedDictionary<string, List<(HolderEntry h, List<(WriteRec r, SortedDictionary<string, InstanceSlot> keys)> recs)>>(StringComparer.Ordinal);
        foreach (var (h, recs) in written.OrderBy(kv => kv.Key.Key.Text, StringComparer.Ordinal))
        {
            var mods = new SortedDictionary<string, List<(WriteRec, SortedDictionary<string, InstanceSlot>)>>(StringComparer.Ordinal);
            foreach (var r in recs.OrderBy(r => r.Slot).ThenBy(r => r.Id, StringComparer.Ordinal))
                foreach (var (mod, keys) in r.Values.ByMod)
                    if (keys.Values.Any(s => !s.Session))
                    {
                        if (!mods.TryGetValue(mod, out var l)) mods[mod] = l = [];
                        l.Add((r, keys));
                    }
            foreach (var (mod, all) in mods)
            {
                var scope = h.Key.Kind == HolderKind.Player ? CharacterScope(h.Key.Character, mod) : WorldPrefix + mod;
                if (!bundles.TryGetValue(scope, out var b)) bundles[scope] = b = [];
                var list = all;
                if (list.Count > MaxRecordsPerHolderPerMod)
                {
                    // The bounded dispute archive must never evict ordinary World records or split a kept offer.
                    var kept = h.Records.Where(IsKeptOffer).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                    if (list.Count(r => !kept.Contains(r.Item1.Id)) > MaxRecordsPerHolderPerMod)
                    {
                        Note($"cap:{h.Key.Text}:{mod}", LogLevel.Warn, $"Kiln.Saves: instance data of {mod} in {h.Describe}: {list.Count} live records, " +
                                                                   $"over {MaxRecordsPerHolderPerMod}; the rest stays for this session only");
                        var remaining = MaxRecordsPerHolderPerMod;
                        list = list.Where(r => kept.Contains(r.Item1.Id) || remaining-- > 0).ToList();
                    }
                }
                b.Add((h, list));
            }
        }
        // Share the exact strings of this freeze. Calling a mod converter a second time can give a different answer.
        var carried = new Dictionary<InstanceSlot, string>(ReferenceEqualityComparer.Instance);
        var captured = new List<CapturedBundle>();
        foreach (var (scope, entries) in bundles)
        {
            var mod = scope[(scope.LastIndexOf('/') + 1)..];
            var opts = json.GetValueOrDefault(mod);
            var holders = new List<(HolderEntry, List<(WriteRec, SortedDictionary<string, InstanceSlot>)>)>();
            foreach (var (h, recs) in entries)
            {
                var holder = new HolderEntry
                {
                    Key = h.Key, Name = h.Name, Missed = h.Missed, Crowded = h.Crowded, CrowdRadius = h.CrowdRadius, LegacyCrowded = h.LegacyCrowded, Aside = h.Aside,
                    LastWitness = h.LastWitness, Joins = h.Joins, WitnessOrder = h.WitnessOrder,
                };
                foreach (var (generation, witness) in h.Witness)
                    holder.Witness[generation] = new Witness(witness.Entries.ToArray(), witness.Settled, witness.Order);
                var records = new List<(WriteRec, SortedDictionary<string, InstanceSlot>)>();
                foreach (var (r, keys) in recs)
                {
                    var frozen = new SortedDictionary<string, InstanceSlot>(StringComparer.Ordinal);
                    foreach (var (key, slot) in keys)
                    {
                        if (slot.Session) continue;
                        // Converters and arbitrary mod objects remain tick-affine. Only their immutable JSON leaves
                        // this thread; the worker must never enumerate the live value or its dictionaries later.
                        if (Serialize(slot, opts, mod, key, r.Id, force: true) is not { } text) continue;
                        frozen[key] = new InstanceSlot { Json = text, Carried = slot.Carried };
                        if (slot.Carried && slot.TooBig == 0 && !slot.SerializationFailed)
                            carried[slot] = text;
                    }
                    records.Add((r with { Values = new InstanceValues(), Alt = r.Alt.ToArray() }, frozen));
                }
                holders.Add((holder, records));
            }
            ItemOrigins? origins = scope.StartsWith(ServerPrefix, StringComparison.Ordinal)
                ? _origins.GetValueOrDefault(ServerCharacters.DataKey(entries[0].h.Key.Character)) : null;
            captured.Add(new CapturedBundle(scope, holders, origins));
        }
        _owner.Carried.Stage(gen, carried, capturesDone);
        var inactive = _inactiveCharacters.Select(p => (p.Key, p.Value)).ToArray();
        var carriedBundles = _owner.CaptureCarriedBundles();
        return () => [.. Encode(captured), .. inactive, .. carriedBundles()];
    }

    private sealed record CapturedBundle(string Scope,
        List<(HolderEntry Holder, List<(WriteRec Record, SortedDictionary<string, InstanceSlot> Keys)> Records)> Holders, ItemOrigins? Origins);

    private static List<(string Scope, byte[] Data)> Encode(List<CapturedBundle> captured)
    {
        var output = new List<(string Scope, byte[] Data)>();
        foreach (var bundle in captured)
        {
            EncodingHook?.Invoke();
            var doc = new JsonObject { ["format"] = Format, ["scope"] = bundle.Scope };
            if (bundle.Origins is { } origins)
            {
                doc["inventory"] = origins.Inventory.ToString("N");
                doc["equipment"] = origins.Equipment.ToString("N");
            }
            var arr = new JsonArray();
            foreach (var (holder, records) in bundle.Holders) arr.Add(WriteHolder(holder, records, bundle.Origins is not null));
            doc["holders"] = arr;
            output.Add((bundle.Scope, Encoding.UTF8.GetBytes(doc.ToJsonString())));
        }
        return output;
    }

    private static bool Near(WorldPosition a, WorldPosition b, double radius)
    {
        var x = a.X - b.X;
        var y = a.Y - b.Y;
        var z = a.Z - b.Z;
        return x * x + y * y + z * z <= radius * radius;  // the native Find's inclusive squared-distance test
    }

    private static JsonObject WriteHolder(HolderEntry h, List<(WriteRec r, SortedDictionary<string, InstanceSlot> keys)> recs, bool server)
    {
        var ho = h.Key.Kind == HolderKind.Player
            ? new JsonObject { ["kind"] = "character", ["character"] = h.Key.Character.Text }
            : new JsonObject
            {
                ["kind"] = "world",
                ["template"] = h.Key.Template.ToString(),
                ["pos"] = new JsonArray(JsonValue.Create(Math.Round(h.Key.Position.X, 3)), JsonValue.Create(Math.Round(h.Key.Position.Y, 3)),
                    JsonValue.Create(Math.Round(h.Key.Position.Z, 3))),
                ["mobile"] = h.Key.Mobile,
            };
        if (h.Name is not null) ho["name"] = h.Name;
        var o = new JsonObject { ["holder"] = ho };
        if (h.Missed > 0) o["missed"] = h.Missed;
        if (h.Crowded)
        {
            o["crowded"] = true;
            if (!h.LegacyCrowded) o["crowdRadius"] = h.CrowdRadius ?? h.Key.Radius;
        }
        if (h.Aside is not null) o["aside"] = h.Aside;
        if (h.LastWitness != 0) o["last"] = h.LastWitness;
        if (h.Joins != 0) o["joins"] = h.Joins;
        var ws = new JsonObject();
        foreach (var g in recs.SelectMany(x => x.r.Alt.Select(a => a.Seen).Append(x.r.Seen)).Append(h.LastWitness).Where(g => g != 0).Distinct().Order())
            if (h.Witness.TryGetValue(g, out var wit))
            {
                var wo = new JsonObject
                {
                    ["settled"] = wit.Settled,
                    ["items"] = new JsonArray(wit.Entries.OrderBy(e => e.Slot).Select(e => (JsonNode?)WriteFields(e.Fields, e.Slot)).ToArray()),
                };
                if (wit.Order != 0) wo["order"] = wit.Order;
                ws[g.ToString(System.Globalization.CultureInfo.InvariantCulture)] = wo;
            }
        if (ws.Count > 0) o["witness"] = ws;
        var ra = new JsonArray();
        foreach (var (r, keys) in recs)
        {
            var ko = new JsonObject();
            var carried = new JsonArray();
            foreach (var (k, s) in keys)
            {
                if (s.Session) continue;
                var text = s.Json;
                if (text is null) continue;
                ko[k] = JsonNode.Parse(text);
                if (s.Carried) carried.Add(k);
            }
            if (ko.Count == 0) continue;
            var ro = new JsonObject
            {
                ["id"] = r.Id,
                ["slot"] = r.Slot,
                ["rec"] = WriteFields(r.Fields),
                ["seen"] = r.Seen,
                ["state"] = r.State,
            };
            if (r.Reason.Length > 0) ro["why"] = r.Reason;
            if (r.Missed > 0) ro["missed"] = r.Missed;
            if (r.Since > 0) ro["since"] = r.Since;
            if (r.OnlyTrusted) ro["gone"] = true;
            if (server && r.LastSlot is { } last && last != r.Slot) ro["lastSlot"] = last;
            if (r.PartOnly) ro["partOnly"] = true;
            if (r.BlindCap > 0) ro["blindCap"] = r.BlindCap;
            if (r.Alt.Count > 0)
                ro["alt"] = new JsonArray(r.Alt.Select(a => (JsonNode?)new JsonArray(JsonValue.Create(a.Seen), JsonValue.Create(a.Slot))).ToArray());
            ro["keys"] = ko;
            if (carried.Count > 0)
            {
                ro["carried"] = carried;  // since 1.0.0; sorted, as the keys are
                foreach (var key in carried) ko[CarriedMark + key!.GetValue<string>()] = true;
            }
            ra.Add(ro);
        }
        o["records"] = ra;
        return o;
    }

    /// <summary>The bound entry of a holder entity, or an unbound one of its key, or a new one, bound to it. A bound entry
    /// whose key no longer fits (its id is another entity now) lets go first.</summary>
    private HolderEntry EntryForWrite(EntityId holder, HolderKey key, string? name, ulong visit)
    {
        if (_byEntity.TryGetValue(holder.Value, out var h))
        {
            var fits = key.Kind == h.Key.Kind && (key.Kind == HolderKind.Player
                ? key.Character == h.Key.Character && visit == h.BoundVisit : key.Template == h.Key.Template);
            if (fits)
            {
                h.Key = key;
                h.Name ??= name;
                return h;
            }
            Unbind(h);
        }
        if (key.Kind == HolderKind.Player && EntryOfCharacter(key.Character, create: false) is { } c)
        {
            if (c.IsBound) Unbind(c);
            Bind(c, holder, visit);
            return c;
        }
        // An unbound entry of this spot (not found yet, or set aside in an earlier session) is this entity's (B1,
        // 0.2.0-dev.33.16). A second entry of the same key split the holder's records in two, and the next load merged them
        // with the old entry's holder-level aside: items put on a stand with an old set-aside record never attached again.
        // Its records keep their own state: set-aside ones stay aside, waiting ones are matched at the next load (by rule 2:
        // this save did not read them). Whether another entity stands beside it is this staging's own crowding check.
        if (key.Kind == HolderKind.World &&
            _holders.Where(x => !x.IsBound && x.Key.Kind == HolderKind.World && x.Key.Same(key)).OrderBy(x => x.Aside is null ? 0 : 1).FirstOrDefault() is { } waiting)
        {
            ReopenAside(waiting, $"entity {holder} stands there now with items that carry data");
            waiting.Key = key;
            waiting.Name ??= name;
            Bind(waiting, holder, visit);
            return waiting;
        }
        h = new HolderEntry { Key = key, Name = name };
        _holders.Add(h);
        Bind(h, holder, visit);
        return h;
    }

    /// <summary>PLAN D7: at most 256 records per holder per mod; over that, the oldest waiting or set-aside parts go
    /// first, reported. A kept carried offer's records never go here: they may be the only copy of a player's values,
    /// and they are bounded where they are kept (CarriedStore.MaxParked offers per account, ParkCarried's check of this
    /// cap).</summary>
    private void ApplyCap(HolderEntry h, List<WriteRec>? live)
    {
        var mods = h.Records.SelectMany(r => r.Values.ByMod.Keys).Concat(live?.SelectMany(r => r.Values.ByMod.Keys) ?? []).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var mod in mods)
        {
            var count = (live?.Count(r => r.Values.ByMod.TryGetValue(mod, out var k) && k.Values.Any(s => !s.Session)) ?? 0) +
                        h.Records.Count(r => r.Values.ByMod.ContainsKey(mod) && !IsKeptOffer(r));
            var over = count - MaxRecordsPerHolderPerMod;
            if (over <= 0) continue;
            var going = h.Records.Where(r => r.Values.ByMod.ContainsKey(mod) && !IsKeptOffer(r))
                .OrderBy(r => r.Since).ThenByDescending(r => r.Missed).Take(over).ToArray();
            over = going.Length;
            if (over == 0) continue;
            foreach (var r in going)
            {
                var keys = r.Values.ByMod[mod];
                if (mod == UidOwner) PostUidLost(r.Values, r.Fields.Item, ItemInstanceRef.None, InstanceLossReason.Capped,
                    $"{h.Describe} has more than {MaxRecordsPerHolderPerMod} records of {mod}: the oldest waiting or set-aside ones go");
                r.Values.ByMod.Remove(mod);
                if (Told(mod) && Events.HasSubscribers<InstanceDataLostEvent>())
                    Post(new InstanceDataLostEvent(r.Fields.Item, ItemInstanceRef.None, mod, keys.Keys.ToList(), InstanceLossReason.Capped,
                        $"{h.Describe} has more than {MaxRecordsPerHolderPerMod} records of {mod}: the oldest waiting or set-aside ones go"));
                if (r.Values.IsEmpty) h.Records.Remove(r);
            }
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: instance data of {mod} in {h.Describe}: {over} oldest waiting or set-aside record(s) dropped (cap {MaxRecordsPerHolderPerMod})");
        }
    }

    // --------------------------------------------------------------------------------------------- listing ----

    /// <summary>The players' name of an item for the listing, or null when only a name made from its id is known. Tests set
    /// their own.</summary>
    internal static Func<ItemId, string?> ItemNameOf { get; set; } = KnownItemName;

    private static string? KnownItemName(ItemId item)
    {
        try
        {
            return ItemNames.Known(item.Value, null)?.Name;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException or
                                       TypeInitializationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;  // the id alone, as before
        }
    }

    /// <summary>An item in the listing: its id, and its name next to it when one is known ("0x9f5a3ad0 (Iron Boots)").</summary>
    internal static string ItemText(ItemId item) => ItemNameOf(item) is { Length: > 0 } name ? $"{item} ({name})" : item.ToString();

    /// <summary>What the admin command shows: per mod, what is attached, waiting and set aside, and values that did not fit.
    /// <paramref name="entity"/> (a holder or an item entity) and <paramref name="character"/> narrow it.</summary>
    internal IReadOnlyList<string> Listing(EntityId? entity = null, CharacterKey? character = null)
    {
        var lines = new List<string>
        {
            $"instance data: generation {_loadedGeneration} ({_loadedMatch}), {Summary}" + (_world is null ? "; kiln.items supplies no item instances here (items.instances off)" : ""),
        };
        bool Wanted(HolderKey key, EntityId bound, EntityId item) =>
            (entity is not { } e || e == bound || e == item) && (character is not { } c || (key.Kind == HolderKind.Player && key.Character == c));
        var mods = _live.Values.SelectMany(l => l.Values.ByMod.Keys).Concat(_holders.SelectMany(h => h.Records.SelectMany(r => r.Values.ByMod.Keys)))
            .Concat(_pending.SelectMany(p => p.Item.Values.ByMod.Keys)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var mod in mods)
        {
            var section = new List<string>();
            foreach (var l in _live.Values.OrderBy(l => l.Place.Holder.Value).ThenBy(l => l.Place.FlatSlot))
            {
                if (!l.Values.ByMod.TryGetValue(mod, out var keys) || keys.Count == 0) continue;
                if (!Wanted(HolderKey.Of(l.Holder), l.Place.Holder, l.Ref.Entity.Id)) continue;
                section.Add($"  attached  {l.Ref} in {(l.Holder.Kind == HolderKind.None ? "" : HolderKey.Of(l.Holder).Text + " ")}entity {l.Place.Holder} slot {l.Place.FlatSlot}: " +
                            KeysText(mod, keys, session: true));
                foreach (var (k, s) in keys.Where(k => k.Value.TooBig > 0))
                    section.Add($"  too big   {l.Ref} key {k}: {s.TooBig} bytes (cap {MaxValueBytes}); its last form that fit is saved");
            }
            foreach (var p in _pending)
                if (p.Item.Values.ByMod.TryGetValue(mod, out var keys) && keys.Count > 0 && Wanted(HolderKey.OfCharacter(p.Character), EntityId.None, p.Item.Ref.Entity.Id))
                    section.Add($"  deciding  {p.Item.Ref} of character {p.Character} slot {p.Item.Place.FlatSlot}: gone; destroyed or the player left (until step {p.Deadline})");
            foreach (var h in _holders.OrderBy(h => h.Key.Text, StringComparer.Ordinal))
                foreach (var r in h.Records.OrderBy(r => r.Slot))
                {
                    if (!r.Values.ByMod.TryGetValue(mod, out var keys) || keys.Count == 0) continue;
                    if (!Wanted(h.Key, h.Bound, EntityId.None)) continue;
                    section.Add($"  {(r.Aside ? "set aside" : "waiting  ")} record {r.Id} {h.Describe}{(h.IsBound ? $" (entity {h.Bound})" : "")} slot {r.Slot} item {ItemText(r.Fields.Item)}: " +
                                $"{(r.Reason.Length > 0 ? r.Reason : "not matched yet")}" +
                                $"{(h.Missed > 0 ? $"; holder missed {h.Missed} session(s)" : "")}{(r.Missed > 0 ? $"; missed {r.Missed} session(s)" : "")} [{KeysText(mod, keys, session: false)}]");
                }
            if (section.Count == 0) continue;
            lines.Add(mod + ":");
            lines.AddRange(section);
        }
        if (lines.Count == 1) lines.Add(entity is not null || character is not null ? "nothing for that holder" : "no instance data");
        return lines;
    }
}
