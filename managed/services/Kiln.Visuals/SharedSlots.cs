// SPDX-License-Identifier: MIT
// An extra equipment slot of Kiln's own that all mods share (1.0): the cosmetic glider's (GliderSlots.cs) and the cloak's
// (CloakSlots.cs). It is there while at least one loaded mod asks for it, and its item is shown through an ordinary link
// (SlotLooks.cs). The slot is a storage of Kiln's own context "kiln", so no mod's unload can take it from the others. When the
// last asker is gone it stays a moment (a mod that reloads asks again), then its registration ends like that of an unloaded
// mod, and kiln.items.storage tries to return eligible items to backpacks.
using System.Collections.Immutable;

namespace Kiln;

/// <summary>One shared slot. Without an asker a step costs a lock and two reads, and nothing is registered.</summary>
/// <param name="what">What it is for, in a log line ("cloak").</param>
/// <param name="ownerName">Kiln's owner of it, after <c>kiln.visuals.</c>.</param>
/// <param name="id">The slot's id in Kiln's own context.</param>
/// <param name="name">Its English name (the shown one comes from the language files).</param>
/// <param name="group">Its group on the character sheet.</param>
/// <param name="order">Its place in the group.</param>
/// <param name="icon">The game item whose picture the empty box shows.</param>
/// <param name="shown">Where its item is shown.</param>
/// <param name="fits">What goes in. It runs under the storage service's lock.</param>
/// <param name="needsItem">Only a mod's own items fit, so the slot waits for the first one: before that nothing could go in,
/// and a storage takes no filter that nothing passes.</param>
/// <param name="unwanted">Called when the last asker is gone, before the grace period.</param>
internal sealed class SharedSlot(string what, string ownerName, string id, string name, string group, int order, string icon,
    VisualSlot shown, Func<ItemInfo, bool> fits, bool needsItem = false, Action? unwanted = null)
{
    internal const int GraceSteps = 1800;    // a mod that reloads keeps its players' items where they are
    private const int RetrySteps = 30, TellAfter = 20;
    private const int RefreshRetrySteps = 60;

    private readonly object _gate = new();
    private readonly HashSet<object> _askers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ModContext> _watched = new(ReferenceEqualityComparer.Instance);
    // The items mods made for this slot, with the asker that made them. Replaced whole: the slot's filter reads it
    // inside the storage service's lock, so it must not take this one.
    private volatile ImmutableDictionary<uint, object> _looks = ImmutableDictionary<uint, object>.Empty;

    // The picture of the empty slot: a game item's, by its name.
    private readonly Lazy<ItemId> _icon = new(() =>
        new ItemId(ItemCatalog.ShippedDebugNames().FirstOrDefault(i => i.Debug == icon).Id));

    private ExtraEquipmentSlot? _slot;  // one object for the process, even across a close and later request
    private bool _open;
    // Reserve one transition under _gate. Never wait for storage, the owner service or the visual link
    // while holding it. A mod's own storage predicate can read Visuals.GliderSlot under storage's lock.
    private bool _changing;
    private ModContext? _context;
    private int _alone;                 // steps without an asker
    private ulong _steps;
    private int _refused;
    private object? _catalog, _catalogLooks;

    internal ExtraEquipmentSlot? Slot
    {
        get { lock (_gate) return _open ? _slot : null; }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _askers.Clear();
            _watched.Clear();
            _looks = ImmutableDictionary<uint, object>.Empty;
            _slot = null;
            _open = _changing = false;
            _context = null;
            _alone = 0;
            _steps = 0;
            _refused = 0;
            _catalog = _catalogLooks = null;
        }
    }

    // ---- who asks ----

    /// <summary>A mod asks. False: it is gone already (a late call), and nothing changed.</summary>
    internal bool Ask(ModContext mod)
    {
        VisualsRuntime.EnsureStarted();
        lock (_gate)
        {
            if (!mod.TryWatchRetirement(_watched, Forget)) return false;
            _askers.Add(mod);
            _alone = 0;
            if (_open || _changing || _refused != 0 || Waits) return true;
            _changing = true;
        }
        Open();
        return true;
    }

    /// <summary>A mod's own item for the slot (Kiln.Blocks): it fits, and the slot is there while <paramref name="asker"/> is
    /// (until <see cref="Forget"/>).</summary>
    internal void AskFor(object asker, ItemId look)
    {
        lock (_gate)
        {
            _looks = _looks.SetItem(look.Value, asker);
            _askers.Add(asker);
            _alone = 0;
        }
    }

    internal void Forget(object asker)
    {
        lock (_gate)
        {
            _askers.Remove(asker);
            if (asker is ModContext mod) _watched.Remove(mod);
            foreach (var (item, of) in _looks)
                if (ReferenceEquals(of, asker)) _looks = _looks.Remove(item);
            if (_askers.Count != 0) return;
        }
        unwanted?.Invoke();
    }

    /// <summary>Whether a loaded mod made this item for the slot. Any thread, without a lock.</summary>
    internal bool Has(ItemId item) => _looks.ContainsKey(item.Value);

    private bool Waits => needsItem && _looks.IsEmpty;

    // ---- the slot ----

    private ModContext NewContext()
    {
        var owner = Backend.Current.OwnerCreate("kiln.visuals." + ownerName);
        if (owner == 0) throw new InvalidOperationException($"no owner for the {what} slot");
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

    private void Open()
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
                made = Items.RegisterEquipmentSlot(id, name, _icon.Value, StorageFilter.Where(fits), group, order);
            }
            finally { outer.Restore(); }

            var slot = _slot ?? made;
            if (slot != made)
            {
                slot.Renew(made.Storage);
                made.Storage.Equipment = slot;
            }
            SlotLooksRuntime.Set(slot, shown, VisualOverrideFlags.None, null);
            lock (_gate)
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
                Backend.Current.Log(0, LogLevel.Warn, $"visuals: the {what} slot can't be added now: {e.Message}");
        }
        finally { lock (_gate) _changing = false; }
    }

    /// <summary>On the server tick. Close only after the last requester has been gone for a full grace
    /// period. A request arriving during retirement is picked up on the next tick.</summary>
    internal void Pump()
    {
        ModContext? retire = null;
        PlayerStorage? refresh = null;
        lock (_gate)
        {
            if (_changing) return;
            if (_askers.Count == 0 && (!_open || ++_alone >= GraceSteps))
            {
                if (_context == null && _refused == 0) return;
                retire = _context;
                _context = null;
                _open = false;
                _refused = _alone = 0;
                if (retire == null) return;
            }
            else
            {
                // During the grace period keep the contents, but close admission when the last cloak goes.
                if (_askers.Count == 0 && (!needsItem || ReferenceEquals(_looks, _catalogLooks))) return;
                _steps++;
                if (_open)
                {
                    // Check the catalog identity at the first tick after a change. Waiting for a periodic
                    // sweep can send a joining player's newly defined item back to the backpack.
                    if (_refused != 0 && _steps % RefreshRetrySteps != 0) return;
                    refresh = _slot!.Storage;
                }
                else if (Waits) return;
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
        finally { lock (_gate) _changing = false; }
    }

    private void Refresh(PlayerStorage storage)
    {
        if (storage.CompiledItems is null && storage.Refusal is null) return;  // still waits for the item list
        try
        {
            var items = Items.All;
            var looks = _looks;
            if (items.Count == 0 || (ReferenceEquals(items, _catalog) && ReferenceEquals(looks, _catalogLooks))) return;
            PlayerStorageRuntime.RefreshShared(storage);
            (_catalog, _catalogLooks) = (items, looks);
            _refused = 0;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            if (++_refused == 1)
                Backend.Current.Log(0, LogLevel.Warn, $"visuals: cannot update the {what} slot's list of items yet: {e.Message}");
        }
    }
}
