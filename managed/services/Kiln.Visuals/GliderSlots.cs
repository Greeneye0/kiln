// SPDX-License-Identifier: MIT
// Kiln's own extra equipment slot for a glider that is only looked at (1.0): one for all mods. It is there while at least one
// loaded mod asks for it (Visuals.AddGliderSlot, or a cosmetic glider of its own), and its item is shown as the player's glider
// through an ordinary link (SlotLooks.cs). The slot is a storage of Kiln's own context "kiln", so no mod's unload can take it
// from the others. When the last asker is gone it stays a moment (a mod that reloads asks again), then its registration ends
// like that of an unloaded mod, and kiln.items.storage tries to return eligible gliders to backpacks.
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
    /// on. After the last requester unloads Kiln waits 1,800 server steps for a reload, then tries to return eligible
    /// items to the backpack. If the backpack is full the record waits for space.</remarks>
    /// <returns>The slot, or null while this game can't keep one (logged once with the reason; Kiln keeps trying). After your
    /// mod unloaded or on a client joined to another server, the call does nothing and returns null.</returns>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ExtraEquipmentSlot? AddGliderSlot()
    {
        if (!ModContext.TryCaller("Visuals.AddGliderSlot", Assembly.GetCallingAssembly(), out var mod) || mod is null || VisualsRuntime.JoinedClient) return null;
        GliderSlots.Ask(mod);
        return GliderSlots.Slot;
    }

    /// <summary>The local registration for a cosmetic glider, including during the reload grace period, or null
    /// if absent (<see cref="AddGliderSlot"/>). Read <c>Equipped</c> on the server for the glider a player chose.
    /// On a joined client read <see cref="Items.LocalExtraEquipment"/> for the player's own sheet. Since 1.0.</summary>
    [AnyThread]
    public static ExtraEquipmentSlot? GliderSlot => GliderSlots.Slot;
}

internal static class GliderSlots
{
    // the game's first glider: the picture of the empty slot, and what tells which equipment slot type a glider has
    internal const string GameGlider = "Tool_Glider_T1";
    internal const int GraceSteps = 1800;    // a mod that reloads keeps its players' gliders where they are
    private const int RetrySteps = 30, TellAfter = 20;
    private const int RefreshRetrySteps = 60;
    private static volatile byte _gliderType;

    private static readonly object Gate = new();
    private static readonly HashSet<object> Askers = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    // Items that are a glider's look and nothing else, with the asker that made them. Replaced whole: the slot's filter reads it
    // inside the storage service's lock, so it must not take this one.
    private static volatile ImmutableDictionary<uint, object> _looks = ImmutableDictionary<uint, object>.Empty;

    private static ExtraEquipmentSlot? _slot;  // one object for the process, even across a close and later request
    private static bool _open;
    // Reserve one transition under Gate. Never wait for storage, the owner service or the visual link
    // while holding it. A mod's own storage predicate can read GliderSlot under storage's lock.
    private static bool _changing;
    private static ModContext? _context;
    private static int _alone;                 // steps without an asker
    private static ulong _steps;
    private static int _refused;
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
            _open = _changing = false;
            _context = null;
            _alone = 0;
            _steps = 0;
            _refused = 0;
            _catalog = _catalogLooks = null;
            _gliderType = 0;
        }
    }

    // ---- who asks ----

    internal static void Ask(ModContext mod)
    {
        VisualsRuntime.EnsureStarted();
        lock (Gate)
        {
            if (!mod.TryWatchRetirement(Watched, Forget)) return;
            Askers.Add(mod);
            _alone = 0;
            if (_open || _changing || _refused != 0) return;
            _changing = true;
        }
        Open();
    }

    /// <summary>A mod's cosmetic glider (Kiln.Blocks): the item fits the slot, and the slot is there while
    /// <paramref name="asker"/> is (until <see cref="Forget"/>).</summary>
    internal static void AskFor(object asker, ItemId look)
    {
        lock (Gate)
        {
            _looks = _looks.SetItem(look.Value, asker);
            Askers.Add(asker);
            _alone = 0;
        }
    }

    internal static void Forget(object asker)
    {
        lock (Gate)
        {
            Askers.Remove(asker);
            if (asker is ModContext mod) Watched.Remove(mod);
            foreach (var (item, of) in _looks)
                if (ReferenceEquals(of, asker)) _looks = _looks.Remove(item);
        }
    }

    // ---- what fits ----

    internal static bool IsGlider(ItemId item) => Items.Get(item) is { } info ? IsGlider(info) : _looks.ContainsKey(item.Value);

    // The type by the game's own glider, never by a number: an update may renumber the types.
    private static bool IsGlider(ItemInfo item)
    {
        if (_looks.ContainsKey(item.Id.Value)) return true;
        if (item.EquipSlot == 0) return false;
        // The equipment type is fixed for this build. Avoid a registry lookup per equippable item
        // while storage compiles the predicate. A missing starter is retried once the catalog loads.
        if (_gliderType == 0 && Items.Lookup(GameGlider) is { } game) _gliderType = game.EquipSlot;
        return item.EquipSlot == _gliderType;
    }

    // ---- the slot ----

    private static readonly Lazy<ItemId> Icon = new(() =>
        new ItemId(ItemCatalog.ShippedDebugNames().FirstOrDefault(i => i.Debug == GameGlider).Id));

    private static ModContext NewContext()
    {
        var owner = Backend.Current.OwnerCreate("kiln.visuals.glider_slot");
        if (owner == 0) throw new InvalidOperationException("no owner for the glider slot");
        try
        {
            return HostAccess.CreateContext(new ModInfo(CosmeticGliderSlot.Owner, "Kiln", "1", AppContext.BaseDirectory),
                owner, AppContext.BaseDirectory);
        }
        catch
        {
            Backend.Current.OwnerRevoke(owner);
            throw;
        }
    }

    private static void Open()
    {
        try
        {
            // Reuse the owner on transient failures. Creating and revoking one on each retry would keep
            // growing native services' retired-owner sets for as long as the storage budget is full.
            _context ??= NewContext();
            ExtraEquipmentSlot made;
            var outer = ModAttribution.Capture();
            try
            {
                outer.SwitchTo(_context);
                made = Items.RegisterEquipmentSlot(CosmeticGliderSlot.Id, CosmeticGliderSlot.Name, Icon.Value,
                    StorageFilter.Where(IsGlider), CosmeticGliderSlot.Group, order: 0);
            }
            finally { outer.Restore(); }

            var slot = _slot ?? made;
            if (slot != made)
            {
                slot.Renew(made.Storage);
                made.Storage.Equipment = slot;
            }
            SlotLooksRuntime.Set(slot, VisualSlot.Glider, VisualOverrideFlags.None, null);
            lock (Gate)
            {
                _slot = slot;
                _open = true;
                _refused = 0;
                _catalog = _catalogLooks = null;
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            if (++_refused == TellAfter)
                Backend.Current.Log(0, LogLevel.Warn, $"visuals: the slot for a cosmetic glider can't be added now: {e.Message}");
        }
        finally { lock (Gate) _changing = false; }
    }

    /// <summary>On the server tick. Close only after the last requester has been gone for a full grace
    /// period. A request arriving during retirement is picked up on the next tick.</summary>
    internal static void Pump()
    {
        ModContext? retire = null;
        PlayerStorage? refresh = null;
        lock (Gate)
        {
            if (_changing) return;
            if (Askers.Count == 0)
            {
                if (_context == null && _refused == 0) return;
                if (_open && ++_alone < GraceSteps) return;
                retire = _context;
                _context = null;
                _open = false;
                _refused = _alone = 0;
                if (retire == null) return;
            }
            else
            {
                _steps++;
                if (_open)
                {
                    // Check the catalog identity at the first tick after a change. Waiting for a periodic
                    // sweep can send a joining player's newly defined glider back to the backpack.
                    if (_refused != 0 && _steps % RefreshRetrySteps != 0) return;
                    refresh = _slot!.Storage;
                }
                else if (_refused != 0 && _steps % (ulong)(_refused < TellAfter ? RetrySteps : RetrySteps * TellAfter) != 0) return;
            }
            _changing = true;
        }
        if (retire == null && refresh == null)
        {
            Open();
            return;
        }
        try
        {
            if (retire != null)
            {
                try { retire.Retire(); }
                finally { Backend.Current.OwnerRevoke(retire.Owner); }
            }
            else Refresh(refresh!);
        }
        finally { lock (Gate) _changing = false; }
    }

    private static void Refresh(PlayerStorage storage)
    {
        if (storage.CompiledItems is null && storage.Refusal is null) return;  // still waits for the item list
        try
        {
            var items = Items.All;
            var looks = _looks;
            if (items.Count == 0 || (ReferenceEquals(items, _catalog) && ReferenceEquals(looks, _catalogLooks))) return;
            PlayerStorageRuntime.RefreshGliders(storage);
            (_catalog, _catalogLooks) = (items, looks);
            _refused = 0;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            if (++_refused == 1)
                Backend.Current.Log(0, LogLevel.Warn, $"visuals: cannot update the cosmetic glider list yet: {e.Message}");
        }
    }
}
