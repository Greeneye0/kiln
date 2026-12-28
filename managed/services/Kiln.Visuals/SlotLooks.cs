// SPDX-License-Identifier: MIT
// Extra equipment slots whose item is only looked at (1.0). A link says "what lies in this extra slot is shown in that visual
// slot"; from then on Kiln follows it. On the server tick it reads the linked slots of every player in game and keeps one
// entry per shown slot under Kiln's own owner, on the base layer (KILN_VISUAL_FLAG_BASE_LAYER) one step above the colours of
// the worn item (VisualsItemColors: base layer, priority 0). So any mod's Visuals.Set wins over the extra slot, the extra slot
// wins over the worn item, and a client's local try-on wins over all. The entries reach Kiln clients like every override.
// Reading the slot is what makes join, restore, change, leave and world end work alike: nothing is remembered of a player but
// what is applied now. SharedSlots.cs has Kiln's own slots, for a glider and a cloak.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>An extra equipment slot and where its item is shown (<see cref="Visuals.SetSlotLook"/>). Since 1.0.</summary>
/// <param name="Slot">The extra slot that holds the item.</param>
/// <param name="Shown">Where the item is shown.</param>
/// <param name="Flags">How it is shown.</param>
public sealed record SlotLook(ExtraEquipmentSlot Slot, VisualSlot Shown, VisualOverrideFlags Flags)
{
    /// <summary>The extra slot's name.</summary>
    public string DisplayName => Slot.DisplayName;
}

public static partial class Visuals
{
    /// <summary>Show whatever lies in an extra equipment slot (<see cref="Items.RegisterEquipmentSlot"/>) in
    /// <paramref name="shown"/>, on every player. Kiln follows the slot from then on: when a player joins, changes the item,
    /// empties the slot or leaves. The worn item keeps its stats. Call once, usually in OnLoad. Since 1.0.</summary>
    /// <remarks><para>Every look a mod sets with <see cref="Set(EntityId, VisualOverride)"/> wins over this one, and this one
    /// wins over the colours of the worn item. The shown item keeps its own dye and colours. When several extra slots show in
    /// the same place, the first one with an item wins, in the order of the character sheet.</para>
    /// <para>The place must hold something for the look to apply, unless <paramref name="flags"/> has
    /// <see cref="VisualOverrideFlags.ApplyWhenEmpty"/>. A glider is always needed to glide. <see cref="VisualSlot.MainHand"/>
    /// covers whatever is held, tools too. Let the slot accept only items that fit the place (its filter); in
    /// <see cref="VisualSlot.Glider"/> anything but a glider is left out, in <see cref="VisualSlot.Cloak"/> anything but a mod's
    /// cloak. A cloak needs nothing in its place.</para>
    /// <para>The link goes when your mod or the slot's mod unloads. Without <see cref="EquipmentCapability"/> (or
    /// <see cref="GliderCapability"/>) nothing is shown, which is logged once, and the slot works as before. On a joined client
    /// the call does nothing: the server decides.</para></remarks>
    /// <param name="slot">The extra slot, yours or another mod's.</param>
    /// <param name="shown">An armour slot, the shield, the main hand, the glider or the cloak.</param>
    /// <param name="flags">How the item is shown. <see cref="VisualOverrideFlags.ClearDye"/> has no effect here.</param>
    /// <exception cref="ArgumentException"><paramref name="shown"/> is a body slot or no slot, or the flags are unknown.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetSlotLook(ExtraEquipmentSlot slot, VisualSlot shown, VisualOverrideFlags flags = VisualOverrideFlags.None)
    {
        if (ModContext.TryCaller("Visuals.SetSlotLook", Assembly.GetCallingAssembly(), out var mod) && mod != null && !VisualsRuntime.JoinedClient)
            SlotLooksRuntime.Set(slot, shown, flags, mod);
    }

    /// <summary>Stop showing the extra slot's item: takes back this mod's <see cref="SetSlotLook"/>. The item stays in its slot.
    /// False on a joined client or when this mod had set none. Since 1.0.</summary>
    /// <param name="slot">The extra slot.</param>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ClearSlotLook(ExtraEquipmentSlot slot) =>
        ModContext.TryCaller("Visuals.ClearSlotLook", Assembly.GetCallingAssembly(), out var mod) && mod != null &&
        !VisualsRuntime.JoinedClient && SlotLooksRuntime.Clear(slot, mod);

    /// <summary>Where this extra slot's item is shown according to this game's local registrations, or null for no link.
    /// Joined clients receive the resulting looks only. Since 1.0.</summary>
    /// <param name="slot">The extra slot.</param>
    [AnyThread]
    public static SlotLook? SlotLookOf(ExtraEquipmentSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        return SlotLooksRuntime.Of(slot);
    }

    /// <summary>All local links in character sheet order. Joined clients receive the resulting looks only. Since 1.0.</summary>
    [AnyThread]
    public static IReadOnlyList<SlotLook> SlotLooks => SlotLooksRuntime.All();
}

internal static class SlotLooksRuntime
{
    private const string Api = "Visuals (extra slots)";
    internal const int SweepSteps = 15;
    // above the worn item's colours (base layer, priority 0); the base layer itself is below every mod's entry
    internal const int Priority = 1;

    private const VisualOverrideFlags KnownFlags =
        VisualOverrideFlags.ApplyWhenEmpty | VisualOverrideFlags.ClearDye | VisualOverrideFlags.PreserveAnimationSets;

    private sealed record Link(SlotLook Look, ModContext? Mod)
    {
        public bool Live => Mod is not { Alive: false } && Look.Slot.Storage.Mod is { Alive: true };
    }

    private static readonly object Gate = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<(uint Player, int Slot), VisualOverride> Applied = [];
    private static readonly HashSet<string> Told = [];
    private static volatile Link[] _links = [];  // in the order they were set; the newest link of a slot counts
    private static ulong _owner;
    private static uint _session;
    private static ulong _steps;
    private static bool _dirty;

    internal static void Reset()
    {
        lock (Gate)
        {
            Watched.Clear();
            Applied.Clear();
            Told.Clear();
            _links = [];
            _owner = 0;
            _session = 0;
            _steps = 0;
            _dirty = false;
        }
    }

    // ---- the links ----

    internal static void Set(ExtraEquipmentSlot slot, VisualSlot shown, VisualOverrideFlags flags, ModContext? mod)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (shown is not (>= VisualSlot.Head and <= VisualSlot.Glider or VisualSlot.Cloak))
            throw new ArgumentException($"Visuals.SetSlotLook: {shown} shows no equipment (use an armour slot, Shield, MainHand, Glider or Cloak)", nameof(shown));
        if ((flags & ~KnownFlags) != 0)
            throw new ArgumentException($"Visuals.SetSlotLook: unknown flags {flags & ~KnownFlags}", nameof(flags));
        if (mod is not null && slot.FullId is CosmeticGliderSlot.FullId or CloakSlot.FullId)
        {
            Tell($"own:{slot.FullId}:{mod.Info.Id}", $"{mod.Info.Id} tried to move Kiln's own slot {slot.FullId}, which all mods share. It stays as it is.");
            return;
        }
        VisualsRuntime.EnsureStarted();
        lock (Gate)
        {
            if (slot.Storage.Mod is not { } owner || !owner.TryWatchRetirement(Watched, Forget)) return;
            if (mod is not null && !mod.TryWatchRetirement(Watched, Forget)) return;
            _links = [.. _links.Where(l => !(l.Look.Slot == slot && l.Mod == mod)), new Link(new SlotLook(slot, shown, flags), mod)];
            _dirty = true;
        }
    }

    internal static bool Clear(ExtraEquipmentSlot slot, ModContext? mod)
    {
        ArgumentNullException.ThrowIfNull(slot);
        lock (Gate)
        {
            var left = _links.Where(l => !(l.Look.Slot == slot && l.Mod == mod)).ToArray();
            if (left.Length == _links.Length) return false;
            _links = left;
            _dirty = true;
            return true;
        }
    }

    private static void Forget(ModContext mod)
    {
        lock (Gate)
        {
            Watched.Remove(mod);
            _links = [.. _links.Where(l => l.Mod != mod && l.Look.Slot.Storage.Mod != mod)];
            _dirty = true;
        }
    }

    internal static SlotLook? Of(ExtraEquipmentSlot slot) =>
        _links.LastOrDefault(l => l.Look.Slot == slot && l.Live)?.Look;

    internal static IReadOnlyList<SlotLook> All()
    {
        if (_links.Length == 0) return [];
        // the sheet's order decides which slot wins, and a slot the storage service has not taken is on no sheet
        return [.. PlayerStorageRuntime.EquipmentSlots().Select(Of).OfType<SlotLook>()];
    }

    // ---- the server tick ----

    /// <summary>Forgets what is applied on entities whose entries were purged (a player left, despawned, the world reset).</summary>
    internal static void Forget(IReadOnlyCollection<uint> entityIds)
    {
        lock (Gate)
            foreach (var key in Applied.Keys.Where(k => entityIds.Contains(k.Player)).ToList())
                Applied.Remove(key);
    }

    /// <summary>On the server tick: at once after a link changed, else every <see cref="SweepSteps"/> steps. Without a link
    /// and with nothing applied it costs two reads.</summary>
    internal static void Pump(uint serverSession)
    {
        lock (Gate)
        {
            if (serverSession != _session)
            {
                Applied.Clear();  // VisualsRuntime purged every entry with the old world
                _session = serverSession;
                _dirty = true;
            }
            if (serverSession == 0 || (_links.Length == 0 && Applied.Count == 0)) return;
            if (!_dirty && ++_steps % SweepSteps != 0) return;
            _dirty = false;
            if (Array.Exists(_links, l => !l.Live)) _links = [.. _links.Where(l => l.Live)];
        }
        Reconcile();
    }

    private static void Reconcile()
    {
        var wanted = new Dictionary<(uint Player, int Slot), VisualOverride>();
        var looks = All();
        if (looks.Count != 0 && Players.Available)
            foreach (var p in Players.All)
                if (p.InGame && !p.Entity.IsNone)
                    foreach (var look in looks)
                    {
                        try { Want(p.Entity, look, wanted); }
                        catch (Exception e) { Failed("read", e); }
                    }

        List<(uint Player, int Slot)> gone;
        lock (Gate) gone = [.. Applied.Keys.Where(k => !wanted.ContainsKey(k))];
        foreach (var key in gone)
            Try(() =>
            {
                VisualsRuntime.ClearOwned(_owner, new EntityId(key.Player), (VisualSlot)key.Slot, Api);
                lock (Gate) Applied.Remove(key);
            });
        foreach (var (key, entry) in wanted)
        {
            lock (Gate)
                if (Applied.TryGetValue(key, out var now) && now == entry) continue;
            Try(() =>
            {
                if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.slots");
                if (_owner == 0) throw new InvalidOperationException("no owner for the slot looks");
                VisualsRuntime.SetOwned(_owner, new EntityId(key.Player), entry, VisualsNative.FlagBaseLayer, Api);
                lock (Gate) Applied[key] = entry;
            });
        }
    }

    private static void Want(EntityId player, SlotLook look, Dictionary<(uint, int), VisualOverride> wanted)
    {
        var key = (player.Value, (int)look.Shown);
        if (wanted.ContainsKey(key)) return;
        var glider = look.Shown == VisualSlot.Glider;
        var cloak = look.Shown == VisualSlot.Cloak;
        if (!cloak && (glider ? !VisualsRuntime.IsGliderAvailable() : !VisualsRuntime.IsEquipmentAvailable()))
        {
            var capability = glider ? Visuals.GliderCapability : Visuals.EquipmentCapability;
            Tell("cap:" + capability, $"the look of an extra slot ({look.Slot.FullId}) can't be shown: {capability} is not available here. The item stays in its slot.");
            return;
        }
        // An entity id alone is no reason to keep a previous player's look during restore.
        if (look.Slot.Equipped(player) is not { } cell) return;
        // A missing definition can leave a registered cloak or an item with the glider type.
        // Keep the stored item. A later sweep will show it again when its definition returns.
        if ((glider || cloak) && StandInItems.Has(cell.Item.Value)) return;
        if (glider && !GliderSlots.IsGlider(cell.Item))
        {
            Tell($"glider:{look.Slot.FullId}:{cell.Item.Value}", $"{cell.DisplayName} in {look.Slot.FullId} is no glider, or its mod is gone: it is not shown.");
            return;
        }
        if (cloak && !CloakSlots.IsCloak(cell.Item))
        {
            Tell($"cloak:{look.Slot.FullId}:{cell.Item.Value}", $"{cell.DisplayName} in {look.Slot.FullId} is no cloak, or its mod is gone: it is not shown.");
            return;
        }
        var flags = look.Flags & ~VisualOverrideFlags.ClearDye;
        // a glider has neither dye nor colours; any other piece is drawn with its own, as in the game's cosmetic slots
        var (dye, colors) = glider ? (ItemId.None, null) : Paint(cell.Ref, cloak);
        if (!glider && dye.IsNone) flags |= VisualOverrideFlags.ClearDye;
        wanted[key] = VisualOverride.Show(look.Shown, cell.Item, dye.IsNone ? null : dye, flags, Priority) with { Colors = colors };
    }

    private static (ItemId Dye, VisualColors? Colors) Paint(ItemInstanceRef item, bool cloak)
    {
        if (item.IsNone || !Capabilities.Is("items.instances")) return default;
        try
        {
            var dye = ItemInstances.Read(item)?.Record.Dye ?? ItemId.None;
            var host = LiveItemColorHost.Instance;
            return (dye, host.Available && (cloak || VisualsRuntime.IsColorsAvailable()) && host.TryGet(item, out var c) ? c : null);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException) { return default; }
    }

    private static void Try(Action write)
    {
        try { write(); }
        catch (Exception e) { Failed("write", e); }
    }

    // Keep the failure local to this row. A failed write never advances Applied, so the next sweep retries it.
    private static void Failed(string operation, Exception error) =>
        Tell(operation + ":" + error.GetType().Name, $"could not {operation} an extra slot's look: {error.Message}");

    private static void Tell(string key, string text)
    {
        lock (Gate)
            if (!Told.Add(key)) return;
        Backend.Current.Log(0, LogLevel.Warn, "visuals: " + text);
    }
}
