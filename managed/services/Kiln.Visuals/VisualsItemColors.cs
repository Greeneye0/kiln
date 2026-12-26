// SPDX-License-Identifier: MIT
// Per-item tint colours (since 0.2.0-dev.32.35): colours kept on one item with InstanceData, under Kiln's own owner
// kiln:visuals (key "colors"; a synthetic context like the Gate's kiln:gate, InstanceStore.Gate.cs), so they follow the item
// through moves, saves and restarts and go with it when it is destroyed. On the server tick Kiln finds what each player's
// visual slots draw (the vanity piece, else the armour piece; the shield; the held item) and gives the slots whose item has
// colours a KEEP + COLORS entry of its own owner on the base layer (KILN_VISUAL_FLAG_BASE_LAYER), so any mod's override of
// the slot wins over the item's colours and a client's local try-on wins over both. Server side only; the entries reach
// Kiln clients like every override (kiln:visuals2).
namespace Kiln;

/// <summary>The game and the store behind per-item colours (live: <see cref="LiveItemColorHost"/>; tests: a fake).</summary>
internal interface IItemColorHost
{
    /// <summary>Per-item colours can be read here now (kiln.saves' instance data and kiln.items' instances).</summary>
    bool Available { get; }

    /// <summary>The players in game now.</summary>
    IReadOnlyList<EntityId> Players { get; }

    /// <summary>The item a player's visual slot draws: the vanity piece, else the armour piece; the shield; the held item.
    /// <see cref="ItemInstanceRef.None"/> when there is none or it cannot be read.</summary>
    ItemInstanceRef Rendered(EntityId player, VisualSlot slot);

    /// <summary>Whether any item in this session has colours (the sweep skips the players' slots when none has).</summary>
    bool AnyColored();

    /// <summary>Whether any saved/parked item in this session has colours waiting for its holder to bind.</summary>
    bool AnyParkedColored() => false;

    /// <summary>Monotonic revision bumped whenever item colours change in the store (set, remove, world/character load,
    /// late attach, claim, Build journal restore, paid change, or store clear).</summary>
    long DataVersion => 0;

    bool TryGet(ItemInstanceRef item, out VisualColors colors);
    void Set(ItemInstanceRef item, VisualColors colors);
    bool Remove(ItemInstanceRef item);

    /// <summary>A Kiln owner for the colour entries.</summary>
    ulong CreateOwner();

    void Log(LogLevel level, string text);
}

/// <summary>The saved value: the three colours as <see cref="Color.Rgba"/> (0xRRGGBBAA).</summary>
internal sealed record ItemColorsValue
{
    public uint Color0 { get; set; }
    public uint Color1 { get; set; }
    public uint Color2 { get; set; }
    // Absent in older saves. Such a row still has the three original colours.
    public bool TintOnly { get; set; }
    public uint? Tint { get; set; }
    public string? TintMod { get; set; }
    public string? DyeMod { get; set; }

    internal bool DyesActive => !TintOnly && (DyeMod == null || Mods.IsLoaded(DyeMod));
    internal uint? ActiveTint => TintMod == null || Mods.IsLoaded(TintMod) ? Tint : null;

    internal ItemColorsValue WithDyes(VisualColors colors, string? owner) => this with
    {
        Color0 = colors.Color0.Rgba, Color1 = colors.Color1.Rgba, Color2 = colors.Color2.Rgba, TintOnly = false, DyeMod = owner,
    };

    public VisualColors ToColors() => new(Color.FromRgba(Color0), Color.FromRgba(Color1), Color.FromRgba(Color2));

    public static ItemColorsValue From(VisualColors c) => new() { Color0 = c.Color0.Rgba, Color1 = c.Color1.Rgba, Color2 = c.Color2.Rgba };
}

internal sealed class LiveItemColorHost : IItemColorHost
{
    public static readonly LiveItemColorHost Instance = new();

    internal const string Owner = "kiln:visuals";
    internal const string KeyName = "colors";
    private const string InstanceCapability = "saves.instance_data";

    private static ModContext? _context;

    /// <summary>Kiln's owner of the values (no mod id has a ':').</summary>
    private static ModContext Context => _context ??= HostAccess.CreateContext(
        new ModInfo(Owner, "Kiln Visuals", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);

    /// <summary>The key, declared again whenever kiln.saves started another session (the same name returns the same key).</summary>
    internal static InstanceKey<ItemColorsValue> Key()
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(Context);
        try
        {
            return InstanceData.Key<ItemColorsValue>(KeyName);
        }
        finally
        {
            outer.Restore();
        }
    }

    public bool Available => Capabilities.Is(InstanceCapability) && Capabilities.Is("items.instances");

    public IReadOnlyList<EntityId> Players
    {
        get
        {
            if (!Kiln.Players.Available) return [];
            var all = Kiln.Players.All;
            var list = new List<EntityId>(all.Count);
            foreach (var p in all)
                if (!p.Entity.IsNone) list.Add(p.Entity);
            return list;
        }
    }

    public ItemInstanceRef Rendered(EntityId player, VisualSlot slot)
    {
        try
        {
            return slot switch
            {
                VisualSlot.Head => Worn(player, EquipmentSlot.VanityHead, EquipmentSlot.ArmourHead),
                VisualSlot.UpperBody => Worn(player, EquipmentSlot.VanityUpperBody, EquipmentSlot.ArmourUpperBody),
                VisualSlot.Arms => Worn(player, EquipmentSlot.VanityArms, EquipmentSlot.ArmourArms),
                VisualSlot.LowerBody => Worn(player, EquipmentSlot.VanityLowerBody, EquipmentSlot.ArmourLowerBody),
                VisualSlot.Feet => Worn(player, EquipmentSlot.VanityFeet, EquipmentSlot.ArmourFeet),
                VisualSlot.Shield => Items.Equipped(player, EquipmentSlot.Shield),
                VisualSlot.MainHand => Items.Held(player),
                _ => ItemInstanceRef.None,
            };
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
        {
            return ItemInstanceRef.None;
        }
    }

    /// <summary>The visual slot draws the vanity piece when there is one, else the armour piece (docs/re/building.md 3.1).</summary>
    private static ItemInstanceRef Worn(EntityId player, EquipmentSlot vanity, EquipmentSlot armour)
    {
        var v = Items.Equipped(player, vanity);
        return v.IsNone ? Items.Equipped(player, armour) : v;
    }

    public bool AnyColored()
    {
        var key = Key();
        return InstanceData.Use("Visuals.ItemColors", key).HasLive(key.Info);
    }

    public bool AnyParkedColored()
    {
        var key = Key();
        return InstanceData.Use("Visuals.ItemColors", key).HasParked(key.Info);
    }

    public long DataVersion => SavesRuntime.Store.Instances.VisualsVersion;

    public bool TryGet(ItemInstanceRef item, out VisualColors colors)
    {
        if (item.TryGet(Key(), out var v) && v.DyesActive)
        {
            colors = v.ToColors();
            return true;
        }
        colors = default;
        return false;
    }

    public void Set(ItemInstanceRef item, VisualColors colors) => SetDyes(item, colors, null);

    internal static void SetDyes(ItemInstanceRef item, VisualColors colors, string? mod)
    {
        var key = Key();
        item.Set(key, (item.TryGet(key, out var v) ? v : new ItemColorsValue()).WithDyes(colors, mod));
    }

    public bool Remove(ItemInstanceRef item)
    {
        var key = Key();
        if (!item.TryGet(key, out var v) || v.TintOnly) return false;
        if (v.Tint == null) return item.Remove(key);
        item.Set(key, v with { TintOnly = true, DyeMod = null });
        return true;
    }

    public ulong CreateOwner() => Backend.Current.OwnerCreate("kiln.visuals.items");

    public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "visuals: " + text);
}

internal static class VisualsItemColors
{
    private const string Api = "Visuals (item colours)";
    internal const int SweepSteps = 30;
    internal const int JoinProbeSweeps = 6;

    private static readonly object Gate = new();
    private static IItemColorHost _host = LiveItemColorHost.Instance;
    private static readonly Dictionary<(uint Player, int Slot), VisualColors> Applied = new();
    private static ulong _owner;
    private static bool _dirty;
    private static bool _hasColored;
    private static int _probeRemaining;
    private static long _seenDataVersion;
    private static ulong _steps;
    private static uint _session;
    private static bool _faultLogged;

    internal static ulong Owner => _owner;

    internal static void Reset(IItemColorHost? host = null)
    {
        var nextHost = host ?? LiveItemColorHost.Instance;
        var dataVersion = nextHost.DataVersion;
        lock (Gate)
        {
            Applied.Clear();
            _owner = 0;
            _dirty = false;
            _hasColored = false;
            _probeRemaining = 0;
            _seenDataVersion = dataVersion;
            _steps = 0;
            _session = 0;
            _faultLogged = false;
            _host = nextHost;
        }
    }

    /// <summary>Re-arms a short probe window when a player joins so saved character-instance item colours are picked up
    /// without polling <see cref="IItemColorHost.AnyColored"/> in steady state when no items are coloured.</summary>
    internal static void NotifyPlayerJoined()
    {
        lock (Gate)
        {
            if (_probeRemaining < JoinProbeSweeps) _probeRemaining = JoinProbeSweeps;
        }
    }

    // ---- the public calls (Visuals.SetItemColors / ClearItemColors / ItemColors) ----

    internal static bool Tint(ItemInstanceRef item, Color? tint, string? mod)
    {
        string api = tint.HasValue ? "Visuals.SetItemTint" : "Visuals.ClearItemTint";
        VisualsRuntime.RequireServerTick(api);
        RequireItem(item, api);
        VisualsRuntime.EnsureStarted();
        var key = LiveItemColorHost.Key();
        var before = item.TryGet(key, out var row) ? row : new ItemColorsValue { TintOnly = true };
        if (tint == null && before.Tint == null) return false;
        if (tint == null && before.TintOnly) item.Remove(key);
        else item.Set(key, before with { Tint = tint?.Rgba, TintMod = mod });
        lock (Gate) _dirty = true;
        return true;
    }

    internal static Color? ReadTint(ItemInstanceRef item)
    {
        const string api = "Visuals.ItemTint";
        VisualsRuntime.RequireServerTick(api);
        RequireItem(item, api);
        return item.TryGet(LiveItemColorHost.Key(), out var row) && row.Tint is { } tint ? Color.FromRgba(tint) : null;
    }

    internal static void Set(ItemInstanceRef item, VisualColors colors, string? mod = null)
    {
        const string api = "Visuals.SetItemColors";
        VisualsRuntime.RequireServerTick(api);
        RequireItem(item, api);
        VisualsCaps.Require(VisualsCaps.Colors);
        VisualsRuntime.EnsureStarted();
        if (_host is LiveItemColorHost) LiveItemColorHost.SetDyes(item, colors, mod);
        else _host.Set(item, colors);
        lock (Gate)
        {
            _hasColored = true;
            _dirty = true;
        }
    }

    internal static bool Clear(ItemInstanceRef item)
    {
        const string api = "Visuals.ClearItemColors";
        VisualsRuntime.RequireServerTick(api);
        RequireItem(item, api);
        var removed = _host.Remove(item);
        if (removed)
            lock (Gate) _dirty = true;
        return removed;
    }

    internal static VisualColors? Get(ItemInstanceRef item)
    {
        const string api = "Visuals.ItemColors";
        VisualsRuntime.RequireServerTick(api);
        RequireItem(item, api);
        return _host.TryGet(item, out var c) ? c : null;
    }

    private static void RequireItem(ItemInstanceRef item, string api)
    {
        if (item.IsNone) throw new ArgumentException($"{api}: no item (ItemInstanceRef.None)", nameof(item));
    }

    // ---- the server tick ----

    /// <summary>Forgets what Kiln applied on entities whose entries were purged (a player left, despawned, the world reset).</summary>
    internal static void Forget(IReadOnlyCollection<uint> entityIds)
    {
        lock (Gate)
        {
            if (Applied.Count == 0) return;
            List<(uint, int)>? gone = null;
            foreach (var key in Applied.Keys)
            {
                if (!entityIds.Contains(key.Player)) continue;
                gone ??= [];
                gone.Add(key);
            }
            if (gone is null) return;
            foreach (var key in gone) Applied.Remove(key);
        }
    }

    /// <summary>On the server tick (VisualsRuntime's service tick): reconciles after a change, and every
    /// <see cref="SweepSteps"/> steps while coloured items or a join/world-load probe are active. Immediate zero-work
    /// early-out when steady state has 0 coloured items (never scans InstanceStore._live.Values).</summary>
    internal static void Pump(uint serverSession)
    {
        bool run;
        lock (Gate)
        {
            var dataVersion = _host.DataVersion;
            if (serverSession != _session)
            {
                Applied.Clear();  // VisualsRuntime purged every entry with the old world
                _session = serverSession;
                _hasColored = false;
                if (_probeRemaining < 1) _probeRemaining = 1;
                _seenDataVersion = dataVersion;
                _dirty = true;
            }
            else if (dataVersion != _seenDataVersion)
            {
                _seenDataVersion = dataVersion;
                _hasColored = true;
                _dirty = true;
            }
            if (!_dirty && !_hasColored && _probeRemaining == 0 && Applied.Count == 0)
                return;
            _steps++;
            run = _dirty || _steps % SweepSteps == 0;
        }
        if (run || HeldTints.Tracked != 0) Reconcile(heldOnly: !run);
    }

    /// <summary>Gives every player's visual slots the colours of the items they draw, and takes them away where the item
    /// changed or lost its colours.</summary>
    internal static void Reconcile(bool heldOnly = false)
    {
        if (!heldOnly) lock (Gate) _dirty = false;
        try
        {
            if (heldOnly)
            {
                HeldTints.Refresh();
                return;
            }
            if (!_host.Available || !VisualsRuntime.IsColorsAvailable() || !VisualsRuntime.IsEquipmentAvailable())
            {
                DropAll();
                return;
            }

            if (!_host.AnyColored())
            {
                DropAll();
                var hasParked = _host.AnyParkedColored();
                lock (Gate)
                {
                    if (hasParked)
                    {
                        _hasColored = true;
                        _probeRemaining = 0;
                    }
                    else if (!_dirty)
                    {
                        _hasColored = false;
                        if (_probeRemaining > 0) _probeRemaining--;
                    }
                }
                return;
            }
            lock (Gate)
            {
                _hasColored = true;
                _probeRemaining = 0;
            }

            var desired = new Dictionary<(uint Player, int Slot), VisualColors>();
            var players = _host.Players;
            if (_host is LiveItemColorHost) HeldTints.Refresh(players);
            foreach (var player in players)
            {
                for (var s = 0; s <= (int)VisualSlot.MainHand; s++)
                {
                    var item = _host.Rendered(player, (VisualSlot)s);
                    if (item.IsNone) continue;
                    if (_host.TryGet(item, out var c))
                        desired[(player.Value, s)] = c;
                }
            }

            List<((uint Player, int Slot) Key, VisualColors Colors)>? sets = null;
            List<(uint Player, int Slot)>? clears = null;
            lock (Gate)
            {
                foreach (var (key, c) in desired)
                {
                    if (Applied.TryGetValue(key, out var was) && was == c) continue;
                    sets ??= [];
                    sets.Add((key, c));
                }
                foreach (var key in Applied.Keys)
                {
                    if (desired.ContainsKey(key)) continue;
                    clears ??= [];
                    clears.Add(key);
                }
            }
            if (sets is null && clears is null) return;

            var owner = EnsureOwner();
            if (owner == 0) return;
            if (clears is not null)
            {
                foreach (var key in clears)
                {
                    VisualsRuntime.ClearOwned(owner, new EntityId(key.Player), (VisualSlot)key.Slot, Api);
                    lock (Gate) Applied.Remove(key);
                }
            }
            if (sets is not null)
            {
                foreach (var (key, c) in sets)
                {
                    VisualsRuntime.SetOwned(owner, new EntityId(key.Player), VisualOverride.Recolor((VisualSlot)key.Slot, c),
                        VisualsNative.FlagBaseLayer, Api);
                    lock (Gate) Applied[key] = c;
                }
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            HeldTints.Publish([]);
            if (!_faultLogged)
            {
                _faultLogged = true;
                _host.Log(LogLevel.Warn, $"item colours: {e.Message}");
            }
        }
    }

    private static void DropAll()
    {
        HeldTints.Publish([]);
        List<(uint Player, int Slot)> keys;
        ulong owner;
        lock (Gate)
        {
            if (Applied.Count == 0) return;
            keys = [.. Applied.Keys];
            Applied.Clear();
            owner = _owner;
        }
        if (owner == 0) return;
        foreach (var key in keys)
            VisualsRuntime.ClearOwned(owner, new EntityId(key.Player), (VisualSlot)key.Slot, Api);
    }

    private static ulong EnsureOwner()
    {
        lock (Gate)
        {
            if (_owner == 0) _owner = _host.CreateOwner();
            return _owner;
        }
    }
}
