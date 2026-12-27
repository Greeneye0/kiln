// SPDX-License-Identifier: MIT
// Kiln's own extra equipment slot for a glider that is only looked at (1.0): one for all mods. It is there while at least one
// loaded mod asks for it (Visuals.AddGliderSlot, or a cosmetic glider of its own), and its item is shown as the player's glider
// through an ordinary link (SlotLooks.cs). The slot is a storage of Kiln's own context "kiln", so no mod's unload can take it
// from the others. When the last asker is gone it stays a moment (a mod that reloads asks again), then its registration ends
// like that of an unloaded mod, and kiln.items.storage puts the gliders back in the backpacks.
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Visuals
{
    /// <summary>Give players a slot for a glider that is only looked at: the wing they see is this one, while flight, stamina
    /// and stats stay those of the glider they wear. There is one slot for all mods, so call it without checking whether
    /// another mod did. Call in OnLoad on the server. Since 1.0.</summary>
    /// <remarks>It takes any glider: the game's, a mod's, or a <c>CosmeticBlock</c> for <c>CosmeticSlot.Glider</c> (a mod with
    /// one of those gets the slot without this call). A glider must be worn to glide, and a change counts from the next glide
    /// on. The slot stays while at least one mod that asked is loaded; after that the item goes back to the backpack.</remarks>
    /// <returns>The slot, or null while this game can't keep one (logged once with the reason; Kiln keeps trying). After your
    /// mod unloaded, null.</returns>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ExtraEquipmentSlot? AddGliderSlot()
    {
        if (!ModContext.TryCaller("Visuals.AddGliderSlot", Assembly.GetCallingAssembly(), out var mod) || mod is null) return null;
        GliderSlots.Ask(mod);
        return GliderSlots.Slot;
    }

    /// <summary>The slot for a glider that is only looked at, or null when no loaded mod asked for it
    /// (<see cref="AddGliderSlot"/>). Read <c>Equipped</c> on it for the glider a player chose. Since 1.0.</summary>
    [AnyThread]
    public static ExtraEquipmentSlot? GliderSlot => GliderSlots.Slot;
}

internal static class GliderSlots
{
    // the game's first glider: the picture of the empty slot, and what tells which equipment slot type a glider has
    internal const string GameGlider = "Tool_Glider_T1";
    internal const int GraceSteps = 1800;    // a mod that reloads keeps its players' gliders where they are
    private const int RetrySteps = 300;
    private const int CatalogSteps = 60;

    private static readonly object Gate = new();
    private static readonly HashSet<object> Askers = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    // Items that are a glider's look and nothing else, with the asker that made them. Replaced whole: the slot's filter reads it
    // inside the storage service's lock, so it must not take this one.
    private static volatile ImmutableDictionary<uint, object> _looks = ImmutableDictionary<uint, object>.Empty;

    private static ExtraEquipmentSlot? _slot;  // one object for the process; its storage is renewed
    private static bool _open;
    private static ModContext? _context;
    private static int _alone;                 // steps without an asker
    private static ulong _steps;
    private static bool _told;
    private static object? _catalog, _catalogLooks;

    internal static ExtraEquipmentSlot? Slot
    {
        get { lock (Gate) return _open ? _slot : null; }
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            Askers.Clear();
            Watched.Clear();
            _looks = ImmutableDictionary<uint, object>.Empty;
            _slot = null;
            _open = false;
            _context = null;
            _alone = 0;
            _steps = 0;
            _told = false;
            _catalog = _catalogLooks = null;
        }
    }

    // ---- who asks ----

    internal static void Ask(ModContext mod)
    {
        VisualsRuntime.EnsureStarted();
        lock (Gate)
            if (mod.TryWatchRetirement(Watched, m => { lock (Gate) Watched.Remove(m); Forget(m); }))
                Add(mod);
    }

    /// <summary>A mod's cosmetic glider (Kiln.Blocks): the item fits the slot, and the slot is there while
    /// <paramref name="asker"/> is (until <see cref="Forget"/>).</summary>
    internal static void AskFor(object asker, ItemId look)
    {
        VisualsRuntime.EnsureStarted();
        lock (Gate)
        {
            _looks = _looks.SetItem(look.Value, asker);
            Add(asker);
        }
    }

    internal static void Forget(object asker)
    {
        lock (Gate)
        {
            Askers.Remove(asker);
            foreach (var (item, of) in _looks)
                if (ReferenceEquals(of, asker)) _looks = _looks.Remove(item);
        }
    }

    private static void Add(object asker)
    {
        Askers.Add(asker);
        _alone = 0;
        if (!_open) Open(quiet: true);  // a refusal is told by the tick's next try, when the services are up
    }

    // ---- what fits ----

    internal static bool IsGlider(ItemId item) => Items.Get(item) is { } info ? IsGlider(info) : _looks.ContainsKey(item.Value);

    // The type by the game's own glider, never by a number: an update may renumber the types.
    private static bool IsGlider(ItemInfo item) =>
        _looks.ContainsKey(item.Id.Value) ||
        (item.EquipSlot != 0 && Items.Lookup(GameGlider) is { } game && game.EquipSlot == item.EquipSlot);

    // ---- the slot ----

    private static bool Open(bool quiet)
    {
        ItemId icon = default;
        foreach (var (id, name) in ItemCatalog.ShippedDebugNames())
            if (name == GameGlider) icon = new ItemId(id);
        var owner = Backend.Current.OwnerCreate("kiln.visuals.glider_slot");
        var context = HostAccess.CreateContext(new ModInfo(CosmeticGliderSlot.Owner, "Kiln", "1", AppContext.BaseDirectory), owner, AppContext.BaseDirectory);
        var outer = ModAttribution.Capture();
        outer.SwitchTo(context);
        try
        {
            var made = Items.RegisterEquipmentSlot(CosmeticGliderSlot.Id, CosmeticGliderSlot.Name, icon,
                StorageFilter.Where(IsGlider), CosmeticGliderSlot.Group, order: 0);
            if (_slot is null) _slot = made;
            else
            {
                _slot.Renew(made.Storage);
                made.Storage.Equipment = _slot;
            }
            _context = context;
            _open = true;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            End(context);
            if (!quiet && !_told)
            {
                _told = true;
                Backend.Current.Log(0, LogLevel.Warn, $"visuals: the slot for a cosmetic glider can't be added now: {e.Message}");
            }
            return false;
        }
        finally { outer.Restore(); }
        SlotLooksRuntime.Set(_slot, VisualSlot.Glider, VisualOverrideFlags.None, null);
        return true;
    }

    private static void End(ModContext context)
    {
        context.Retire();
        Backend.Current.OwnerRevoke(context.Owner);
    }

    private static void Close()
    {
        _open = false;
        if (_context is { } context) End(context);
        _context = null;
    }

    /// <summary>On the service tick, on either side of a world: opens the slot when it could not be opened before, ends it
    /// when nobody has asked for a while, and renews it when the item list has a glider its filter does not know (the filter
    /// is compiled once per registration). A renewal is one step: the service parks the players' gliders under the key and the
    /// new registration takes them.</summary>
    internal static void Pump()
    {
        lock (Gate)
        {
            if (Askers.Count == 0 && !_open) return;
            _steps++;
            if (Askers.Count == 0)
            {
                if (++_alone >= GraceSteps) Close();
                return;
            }
            if (!_open)
            {
                if (_steps % RetrySteps == 0) Open(quiet: false);
                return;
            }
            if (_steps % CatalogSteps != 0) return;
            var items = Items.All;
            var looks = _looks;
            if (items.Count == 0 || (ReferenceEquals(items, _catalog) && ReferenceEquals(looks, _catalogLooks))) return;
            (_catalog, _catalogLooks) = (items, looks);
            var storage = _slot!.Storage;
            if (storage.CompiledItems is null && storage.Refusal is null)  // still waits for the item list
            {
                _catalog = null;
                return;
            }
            var fits = storage.CompiledItems ?? [];
            if (!items.Any(i => IsGlider(i) && Array.BinarySearch(fits, i.Id.Value) < 0)) return;
            Close();
            Open(quiet: false);
        }
    }
}
