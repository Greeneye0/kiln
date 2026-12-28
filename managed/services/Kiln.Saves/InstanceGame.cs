// SPDX-License-Identifier: MIT
// IInstanceWorld over the real game: items through Kiln.Items' internal face (ItemInstances: kiln.items v4 stamps,
// locations, save-record fields, the tracker), holders through kiln.spawn (SpawnLink) and kiln.players (Players,
// CharacterStore), the step through the service tick. Set at Kiln.Saves' start; whether item instances are on is asked at
// every call (Require), so InstanceData is off, naming items.instances, while kiln.items has no v4 or the feature is off.
namespace Kiln;

internal sealed class InstanceGame : IInstanceWorld
{
    private Action<ItemInstanceRef, InstancePlace, InstancePlace>? _moved;
    private Action<ItemInstanceRef, InstancePlace, ulong>? _gone;
    private bool _subscribed;

    public void Require()
    {
        ItemInstances.Require();
        SpawnLink.RequireIdentity();
    }

    public ulong Step => ServiceTick.Step;

    public int HighestLevel => ReadHighestLevel();

    public InstanceItem? Read(ItemInstanceRef item) => ItemInstances.Read(item) is { } info ? Map(info) : null;

    public IReadOnlyList<InstanceItem?> Read(IReadOnlyList<ItemInstanceRef> items) =>
        ItemInstances.Read(items).Select(info => info is { } value ? (InstanceItem?)Map(value) : null).ToArray();

    public IReadOnlyList<InstanceItem> ReadHolder(EntityId holder, out bool initialized) =>
        ItemInstances.ReadHolder(holder, out initialized).Where(i => i.Location.IsPlaced && i.Location.Holder == holder).Select(i => Map(i)).ToList();

    public bool HasInventory(EntityId holder) => ItemInstances.HasInventory(holder);

    public IDisposable Follow(ItemInstanceRef item) => ItemInstances.Follow(item);

    public event Action<ItemInstanceRef, InstancePlace, InstancePlace>? Moved
    {
        add
        {
            _moved += value;
            Subscribe();
        }
        remove => _moved -= value;
    }

    public event Action<ItemInstanceRef, InstancePlace, ulong>? Gone
    {
        add
        {
            _gone += value;
            Subscribe();
        }
        remove => _gone -= value;
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        ItemInstances.Moved += (item, from, to, _) => _moved?.Invoke(item, PlaceOf(from), PlaceOf(to));
        ItemInstances.Gone += (item, last, step) => _gone?.Invoke(item, PlaceOf(last), step);
    }

    public HolderIdentity Holder(EntityId holder)
    {
        var identity = IdentityOf(holder, CharacterStore.KeyOf);
        return identity.Kind == HolderKind.Player && Players.Available && Players.Find(holder) is { } player
            ? identity with { Visit = ((PlayerRef)player).Entity.Serial }
            : identity;
    }

    /// <summary>The most entities one holder search returns, nearest first.</summary>
    internal const int FindLimit = 16;

    public IReadOnlyList<EntityId> FindHolders(Guid template, WorldPosition near, double radius) => SpawnLink.Find(template, near, radius, FindLimit, required: true);

    public IReadOnlyList<(EntityId Entity, WorldPosition Position)>? CaptureHolders(Guid template) => SpawnLink.CaptureHolders(template);

    public IReadOnlyList<(EntityId Entity, CharacterKey Character, ulong Visit)> PlayersInGame() =>
        Players.Available
            ? Players.All.Where(p => p.InGame && !p.Entity.IsNone).Select(p => (p.Entity, CharacterStore.KeyOf(p), ((PlayerRef)p).Entity.Serial)).ToList()
            : [];

    // ---- the mapping (pure, unit-tested) ----

    /// <summary>Kiln.Items' item entity as the store sees it. An item in no holder's slot has no place (holder none): the
    /// store keeps its data for the session only.</summary>
    internal static InstanceItem Map(in ItemInstanceInfo info) => new(info.Item, PlaceOf(info.Location), FieldsOf(in info, ListedLevels, Items.LevelRangeNow));

    /// <summary>The flat slot is kept as Kiln.Items numbers it, an opaque number unique in the holder: 0-255 are the
    /// game's own save slots (Generic links), 256 and up the other links (equipment, currency, customization, nested).</summary>
    internal static InstancePlace PlaceOf(in ItemLocation location) =>
        location.IsPlaced ? new InstancePlace(location.Holder, location.FlatSlot) : new InstancePlace(EntityId.None, -1);

    /// <summary>The fields of one item entity. Its type's level range comes from Kiln's item list, and until that is there
    /// from the game's own registry through <paramref name="now"/>: the holders of a world that just loaded are matched about
    /// three seconds before the list is built. "No list yet" is never "a type without a range": the record of an item whose
    /// saved level a load changes would then not find it, although it lies in its slot (up to 0.2.0-dev.33.40).</summary>
    /// <param name="info">The item, its place and its save record.</param>
    /// <param name="listed">The type's range from the item list, and whether there is a list.</param>
    /// <param name="now">The range from the game's registry; asked only without a list, and only for an item with a level.</param>
    internal static InstanceFields FieldsOf(in ItemInstanceInfo info, Func<ItemId, (bool List, (int Min, int Max)? Range)> listed,
        Func<ItemInstanceRef, (int Min, int Max)?> now)
    {
        var (list, range) = listed(info.Record.Item);
        if (!list && info.Record.Level > 0) range = now(info.Item);
        return FieldsOf(info.Record, range);
    }

    /// <summary>The fields in the form a save load does not change: the level as <see cref="LevelAsLoaded"/> has it, so that
    /// a level the load moves (Items.SetLevel with AnyLevel, gear given with unlocked enhancements) has the same fingerprint
    /// at the save and after the load, before Kiln writes the level again. Inside the type's range nothing changes.</summary>
    internal static InstanceFields FieldsOf(in ItemRecord r, (int Min, int Max)? levels) =>
        new(r.Item, r.Count, LevelAsLoaded(r.Level, r.PerksUnlocked, levels), r.Durability, r.DurabilityMax, r.Fuel, r.FuelMax, r.Dye,
            r.PerksAvailable, r.PerksUnlocked, r.Gem, r.GemLevel);

    /// <summary>One number for a saved <paramref name="level"/> and everything a load makes of it (pure): its base (the level
    /// without the unlocked enhancements) clamped into <paramref name="range"/>, the unlocked enhancements added again. The load
    /// does not always get that far: a level below the range goes up by at most the enhancements still locked, so 11 with three
    /// of three unlocked of a type with level 11 stays 11 and is 14 here (docs/re/items.md section 10). A load also sets every
    /// item to at most <see cref="HighestLevel"/>; that is for the comparison, not in here, because a game update can raise it
    /// between the save and the load. Unchanged without a level, without a range, or for a range the game does not use (min 0,
    /// max below min).</summary>
    internal static int LevelAsLoaded(int level, int unlocked, (int Min, int Max)? range)
    {
        if (level <= 0 || range is not { } rg || rg.Min <= 0 || rg.Max < rg.Min) return level;
        var u = Math.Max(unlocked, 0);
        return Math.Clamp(level - u, rg.Min, rg.Max) + u;
    }

    /// <summary>The highest item level in the game's table (server 27410843), for as long as the table cannot be read.</summary>
    private const int KnownHighestLevel = 55;

    private static int _highestLevel;
    private static long _highestLevelNext;

    /// <summary>The balancing table's itemLevelCap: the game's item_level_check sets every new item entity's level down to it. Read
    /// once, the game has it from its start on; asked at most once a second until then, and not again after an error.</summary>
    private static int ReadHighestLevel()
    {
        if (_highestLevel > 0) return _highestLevel;
        var now = Environment.TickCount64;
        if (now < _highestLevelNext) return KnownHighestLevel;
        _highestLevelNext = now + 1000;
        try
        {
            if (ReflectedResources.All("keen::BalancingTable").FirstOrDefault()?.Get<int>("itemLevelCap") is { } cap and > 0) return _highestLevel = cap;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException or InvalidDataException
            or FormatException or InvalidCastException or OverflowException or NotSupportedException)
        {
            _highestLevelNext = long.MaxValue;
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: the game's highest item level cannot be read ({e.Message}); item data takes it as {KnownHighestLevel}");
        }
        return KnownHighestLevel;
    }

    /// <summary>The item type's level range from the server world's item list, and whether that list is there: it is empty for
    /// about three seconds after a world has loaded.</summary>
    internal static (bool List, (int Min, int Max)? Range) ListedLevels(ItemId id)
    {
        try
        {
            return Items.Get(id) is { } i ? (true, (i.LevelMin, i.LevelMax)) : (Items.All.Count > 0, null);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return (false, null);
        }
    }

    /// <summary>Who a holder is: a player by its character; a world entity by kiln.spawn's template and position, when that
    /// template is known, saved and has a position (else none: data there is for the session only).</summary>
    /// <exception cref="KilnUnavailableException">kiln.spawn cannot tell right now (never "none" for that).</exception>
    internal static HolderIdentity IdentityOf(EntityId holder, Func<EntityId, CharacterKey> characterOf)
    {
        if (holder.IsNone) return HolderIdentity.None;
        if (holder.IsPlayer) return HolderIdentity.OfPlayer(characterOf(holder), $"player {holder}");
        SpawnLink.RequireIdentity();
        SpawnLink.Ent? ent;
        try
        {
            ent = SpawnLink.Inspect(holder);
        }
        catch (InvalidOperationException e)
        {
            throw new KilnUnavailableException("kiln.spawn", e.Message, e);
        }
        if (ent?.Template is not { } template) return HolderIdentity.None;
        var meta = SpawnLink.Template(template, required: true);
        if (!meta.known) throw new KilnUnavailableException("kiln.spawn", "holder template flags are not ready");
        if (!meta.canPersist) return HolderIdentity.None;
        return HolderIdentity.OfWorld(template, ent.Position, meta.kind is 1 or 4, ent.Name);
    }
}
