// SPDX-License-Identifier: MIT
// Ui.Values: values in the game's own UI (chapter 05a of the dev.28 dossier; native kiln.ui.values,
// native/core/abi/services/kiln_ui_values.h). A provider replaces what the game draws for an item's bar or number, the
// held item's indicator or a HUD pair. Picture only: the server keeps the real values.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Which value of the game's UI a provider replaces. The numbers are the native kinds.</summary>
public enum UiValueKind
{
    /// <summary>The number and bar in the item detail view. Current/Max: what the game prints (water: charges).</summary>
    Detail = 0,
    /// <summary>The bar on an inventory slot. Current/Max: raw fuel units; the picture is the fraction.</summary>
    Slot = 1,
    /// <summary>The held item's indicator. Current/Max: raw fuel units.</summary>
    Held = 2,
    /// <summary>The local player's health pair on the HUD (health units).</summary>
    Health = 3,
    /// <summary>The local player's stamina pair (stamina units; its bar on screen is not identified yet).</summary>
    Stamina = 4,
    /// <summary>The local player's mana pair (mana units).</summary>
    Mana = 5,
}

/// <summary>The HUD pairs a provider can replace.</summary>
public enum HudValue
{
    /// <summary>The local player's health pair (<see cref="UiValueKind.Health"/>).</summary>
    Health = 3,
    /// <summary>The local player's stamina pair (<see cref="UiValueKind.Stamina"/>).</summary>
    Stamina = 4,
    /// <summary>The local player's mana pair (<see cref="UiValueKind.Mana"/>).</summary>
    Mana = 5,
}

/// <summary>The part of the game screen a presentation identity names: no frame number, language or thread.</summary>
/// <param name="State">The game's top-level UI state.</param>
/// <param name="Hud">The open game screen (see <see cref="GameScreen.Hud"/>).</param>
/// <param name="Crafting">The game's crafting state byte of the screen; 0 when no crafting menu is open.</param>
/// <param name="Station">The <c>keen::WorkshopId</c> of the crafting menu's station; 0 for the player's own crafting.</param>
public readonly record struct UiScreenKey(GameUiState State, HudScreen Hud, byte Crafting, uint Station);

/// <summary>A presentation identity (what <see cref="UiValueChangedEvent"/> keys on). HUD values: kind, session and local
/// player only; the held item adds its entity and item; a detail or slot value has the screen key, page, slot, entity and
/// item (also for a stack without a pide); a synthetic detail (built for an item id alone) is grouped by kind, session,
/// screen and item with <see cref="SyntheticGroup"/> set and the rest empty. Not an item's lifetime handle: never use it
/// for accounting.</summary>
/// <param name="Kind">Which value of the game's UI it is.</param>
/// <param name="Session">The session the identity was published in: it changes when every value is forgotten (<see cref="UiValuesResetEvent"/>).</param>
/// <param name="LocalPlayer">The local player's entity.</param>
/// <param name="Screen">The part of the game screen it was shown on.</param>
/// <param name="InventoryPage">The inventory page entity of the slot; none for a HUD value.</param>
/// <param name="SlotIndex">The slot's index on its page.</param>
/// <param name="ClientEntity">The item's entity in the client's world; none when there is none.</param>
/// <param name="Item">The item's id; 0 for a HUD value.</param>
/// <param name="SyntheticGroup">True for a synthetic detail (built for an item id alone); its page, slot and entity are empty.</param>
public readonly record struct UiValueIdentity(UiValueKind Kind, ulong Session, EntityId LocalPlayer, UiScreenKey Screen,
    EntityId InventoryPage, byte SlotIndex, EntityId ClientEntity, ItemId Item, bool SyntheticGroup);

/// <summary>What a provider does with the label of the detail bar.</summary>
public enum UiLabelMode
{
    /// <summary>Leave the label as the earlier providers left it.</summary>
    Keep,
    /// <summary>Show <see cref="UiLabelEdit.Text"/>.</summary>
    Set,
    /// <summary>Show no label.</summary>
    Clear,
    /// <summary>Show the game's own label again, also after another provider replaced it.</summary>
    Game,
}

/// <summary>A label edit: <see cref="UiLabelMode.Set"/> needs a <paramref name="Text"/>, the other modes take none.
/// Label edits are for <see cref="UiValueKind.Detail"/> only. A label is interned for the process (it is never freed):
/// use the numbers for what changes, keep the label text stable.</summary>
/// <param name="Mode">What to do with the label.</param>
/// <param name="Text">The text for <see cref="UiLabelMode.Set"/>; null for the other modes.</param>
public sealed record UiLabelEdit(UiLabelMode Mode, UiText? Text = null);

/// <summary>A value as the game would draw it after the earlier providers. <paramref name="LabelOverride"/>: null while the
/// game's own label shows; an empty text when a provider cleared it.</summary>
/// <param name="Fraction">How full the bar is, 0 to 1.</param>
/// <param name="Current">The current number, in the units of the kind (<see cref="UiValueKind"/>).</param>
/// <param name="Max">The maximum number, in the units of the kind.</param>
/// <param name="LabelOverride">The label.</param>
public sealed record UiBarValue(float Fraction, uint Current, uint Max, UiText? LabelOverride);

/// <summary>What a provider changes; a null field keeps the value. Fraction (0 to 1) only for detail and slot; for the
/// held item and HUD pairs the picture follows Current/Max and Max must be above 0. Detail numbers are at most
/// 2,147,483,647. Units are the kind's (<see cref="UiValueKind"/>).</summary>
/// <param name="Fraction">The bar's fill, 0 to 1; null keeps it.</param>
/// <param name="Current">The current number; null keeps it.</param>
/// <param name="Max">The maximum number; null keeps it.</param>
/// <param name="Label">What to do with the label (detail bars only); null keeps it.</param>
public sealed record UiBarEdit(float? Fraction = null, uint? Current = null, uint? Max = null, UiLabelEdit? Label = null)
{
    /// <summary>Changes nothing.</summary>
    public static readonly UiBarEdit None = new();
}

/// <summary>A provider's answer. Ok with an edit commits exactly its non-null fields; Ok with <see cref="UiBarEdit.None"/>
/// passes the value on; not Ok refuses (the earlier providers' value stays; the reason is logged once and posted as
/// <see cref="UiValueProviderRefusedEvent"/>, never shown to the player).</summary>
/// <param name="Ok">True to commit the edit (or pass the value on with <see cref="UiBarEdit.None"/>); false to refuse.</param>
/// <param name="Reason">Why it refused; null when <see cref="Ok"/>.</param>
/// <param name="Edit">What to change; <see cref="UiBarEdit.None"/> changes nothing.</param>
public sealed record UiProviderDecision(bool Ok, string? Reason, UiBarEdit Edit) : IKilnResult
{
    /// <summary>Change nothing.</summary>
    public static readonly UiProviderDecision Pass = new(true, null, UiBarEdit.None);

    /// <summary>Commit <paramref name="edit"/>.</summary>
    public static UiProviderDecision Replace(UiBarEdit edit) => new(true, null, edit ?? throw new ArgumentNullException(nameof(edit)));

    /// <summary>Refuse, saying why (for the log and the event).</summary>
    public static UiProviderDecision Refuse(string reason) => new(false, reason, UiBarEdit.None);
}

/// <summary>What the game drew the value for, copied for the callback. Flags: 1 a client entity, 2 a proven server entity,
/// 4 a real inventory slot, 8 the item detail view's own copy, 16 a synthetic detail (an item id with no slot, count or
/// entity: type-only providers may answer it, instance providers pass). <see cref="ServerEntity"/> is the item entity again,
/// proven to be the server's (flag 2), for the detail view of an item that sits in a slot of the local player or of the open
/// container (a chest, the chest-style transfer screen, a factory station) which the last completed UI frame drew; read that
/// item's synced values with <c>InstanceData.Synced</c>. Only a detail-view provider that asked for it is given it: one added
/// with <see cref="Ui.Tooltip.AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>,
/// <see cref="Ui.Tooltip.AddInstanceValues(ItemId, UiTooltipValuesProvider)"/> or
/// <see cref="Ui.Values.InstanceItemBar(ItemId, UiBarProvider)"/> (it brings in the slot capture, a little work in every UI
/// frame, which a type-only provider does not need). Every other provider (<c>Ui.Tooltip.AddLines</c> and <c>AddValues</c>,
/// <see cref="Ui.Values.TooltipLines"/>, <see cref="Ui.Values.ItemBar(ItemId, UiBarProvider)"/> and the other bar providers)
/// sees <see cref="EntityId.None"/> and flag 2 off.
/// It is <see cref="EntityId.None"/> (flag 2 off) too for any other holder's item, an item that frame did not draw, a plain
/// stack, a synthetic detail, and for slot, held and HUD values: a client id is never matched to server data by number.
/// Fuel/FuelMax are always raw fuel units;
/// <see cref="UnitsPerCharge"/> is the detail view's divisor (at least 1). Durability fields are the raw values.</summary>
/// <param name="Flags">What the game drew the value for, as bit flags: 1 a client entity, 2 a proven server entity, 4 a real inventory slot, 8 the item detail view's own copy, 16 a synthetic detail.</param>
/// <param name="LocalPlayer">The local player's entity.</param>
/// <param name="ClientEntity">The item's entity in the client's world (flag 1); none for a plain stack and a synthetic detail.</param>
/// <param name="ServerEntity">The item's server entity (flag 2) in a detail view of the local player's or the open container's items, for a provider added with <c>Ui.Tooltip.AddInstanceLines</c>, <c>Ui.Tooltip.AddInstanceValues</c> or <c>Ui.Values.InstanceItemBar</c>. <see cref="EntityId.None"/> otherwise.</param>
/// <param name="Item">The item's id.</param>
/// <param name="InventoryPage">The inventory page entity of the slot (flag 4: a real slot).</param>
/// <param name="SlotIndex">The slot's index on its page (flag 4: a real slot).</param>
/// <param name="Fuel">The item's fuel in raw fuel units (for water: the water held).</param>
/// <param name="FuelMax">The most fuel the item holds, in raw fuel units.</param>
/// <param name="UnitsPerCharge">Raw fuel units per charge: the detail view's divisor, at least 1.</param>
/// <param name="Durability">The raw durability.</param>
/// <param name="DurabilityMax">The raw maximum durability.</param>
/// <param name="Count">How many items are in the stack.</param>
/// <param name="Level">The item's level.</param>
/// <param name="Rarity">The item's rarity.</param>
/// <param name="Screen">The game screen the value was drawn on.</param>
public readonly record struct UiItemView(uint Flags, EntityId LocalPlayer, EntityId ClientEntity, EntityId ServerEntity,
    ItemId Item, EntityId InventoryPage, byte SlotIndex, uint Fuel, uint FuelMax, uint UnitsPerCharge, uint Durability,
    uint DurabilityMax, uint Count, uint Level, ItemRarity Rarity, GameScreen Screen);

/// <summary>Where a provider call happens. Detail and slot: <see cref="Frame"/> is the game UI frame being drawn. Held and
/// HUD: the last completed frame, and <see cref="ClientStep"/> the client world's step.</summary>
/// <param name="Kind">Which value of the game's UI is asked for.</param>
/// <param name="Session">The session of the call (see <see cref="UiValueIdentity.Session"/>).</param>
/// <param name="Frame">The game UI frame (see above for what it is by kind).</param>
/// <param name="ClientStep">The client world's step.</param>
public readonly record struct UiValueContext(UiValueKind Kind, ulong Session, ulong Frame, ulong ClientStep);

/// <summary>A value provider. Runs on the game client's main thread inside the game's UI frame (detail, slot) or right
/// after its player-UI update (held, HUD): read values cached on a tick, never wait, never call server-world APIs, never
/// keep the arguments. Five exceptions or invalid edits in a row remove it.</summary>
[ClientMainThread]
public delegate UiProviderDecision UiBarProvider(in UiValueContext context, in UiItemView item, UiBarValue accumulated);

/// <summary>A registration of <see cref="Ui.Values"/>. Ok false with a <see cref="Reason"/> when it was refused (the mod
/// holds 128 registrations; a late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload),
/// since 1.0). Dispose removes it; so does the mod's unload.</summary>
public sealed class UiValueRegistration : IDisposable, IKilnResult
{
    internal UiValueRegistration(bool ok, string? reason, ulong handle, Action<UiValueRegistration>? remove)
    {
        Ok = ok;
        Reason = reason;
        Handle = handle;
        _remove = remove;
    }

    private Action<UiValueRegistration>? _remove;

    /// <summary>True when the registration was accepted.</summary>
    public bool Ok { get; }

    /// <summary>Why it was refused; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The native handle (0 when refused).</summary>
    public ulong Handle { get; }

    /// <summary>Removes the registration. Idempotent; any thread.</summary>
    [AnyThread]
    public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke(this);
}

public static partial class Ui
{
    /// <summary>Values in the game's own UI: replace what the game draws for an item's detail number and bar, a slot's
    /// bar, the held item's indicator and the local player's HUD pairs. Picture only: the server keeps the real values,
    /// a player without the mod and every vanilla client see the game unchanged. Each kind has its capability row
    /// (<c>ui.values.detail</c>, <c>.slot</c>, <c>.held</c>, <c>.hud</c>), off on a server and when its signatures or hooks are unavailable. Bad arguments throw <see cref="ArgumentException"/>; a capability that is off throws
    /// <see cref="KilnUnavailableException"/> naming it; a refused registration comes back with Ok false.</summary>
    [ClientOnly]
    public static partial class Values
    {
        /// <summary>The capability rows.</summary>
        public const string DetailCapability = "ui.values.detail", SlotCapability = "ui.values.slot",
            HeldCapability = "ui.values.held", HudCapability = "ui.values.hud";

        /// <summary>Replaces the number and bar of <paramref name="item"/>'s detail view (<see cref="ItemId"/> 0: every
        /// item). Current/Max are what the game prints (water: charges, numbers up to 2,147,483,647); the fraction is
        /// the bar. A label edit replaces the bar's label. The provider knows the item's type, not which exact item it is:
        /// <see cref="UiItemView.ServerEntity"/> is always <see cref="EntityId.None"/> here (see
        /// <see cref="InstanceItemBar(ItemId, UiBarProvider)"/>).</summary>
        /// <seealso cref="Providers"/>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread, RequiresCapability(DetailCapability)]
        public static UiValueRegistration ItemBar(ItemId item, UiBarProvider provider) =>
            UiValueBridge.Register(UiValueKind.Detail, item, provider);

        /// <summary>Replaces the number and bar of <paramref name="item"/>'s detail view as
        /// <see cref="ItemBar(ItemId, UiBarProvider)"/> does, for a provider that reads the exact item it is drawn for:
        /// <see cref="UiItemView.ServerEntity"/> is that item's server entity (flag 2) when the item sits in the local
        /// player's inventory or in the open container and the last UI frame drew it there, so a value synced for that item
        /// (<c>InstanceData.Synced(item.ServerEntity)</c>, a replicated extension's <c>TryGet(item.ServerEntity, ...)</c>) is
        /// that item's; it is <see cref="EntityId.None"/> for any other item: pass then. As with
        /// <see cref="Ui.Tooltip.AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>, registering it brings in
        /// Kiln's slot capture (row <c>ui.slots.inspect</c>: a little work in every UI frame from then on), and without that
        /// row, or on a Kiln older than this call, the provider works and <c>ServerEntity</c> stays None. A slot bar
        /// (<see cref="SlotBar(ItemId, UiBarProvider)"/>) is never given the entity. New in the next release.</summary>
        /// <seealso cref="Providers"/>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread, RequiresCapability(DetailCapability)]
        public static UiValueRegistration InstanceItemBar(ItemId item, UiBarProvider provider) =>
            UiValueBridge.Register(UiValueKind.Detail, item, provider, instance: true);

        /// <summary>Replaces the bar on <paramref name="item"/>'s inventory slots (0: every item). Only the fraction is
        /// drawn; Current/Max are raw fuel units. A slot whose water is 0/0 is drawn full by the game and stays full
        /// when the providers pass. The provider knows the item's type only (<see cref="UiItemView.ServerEntity"/> is
        /// always <see cref="EntityId.None"/>).</summary>
        /// <seealso cref="Providers"/>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread, RequiresCapability(SlotCapability)]
        public static UiValueRegistration SlotBar(ItemId item, UiBarProvider provider) =>
            UiValueBridge.Register(UiValueKind.Slot, item, provider);

        /// <summary>Replaces the held item's indicator pair (raw fuel units; Max above 0). Not called while nothing with
        /// fuel is held or the game's maximum is 0.</summary>
        /// <seealso cref="Providers"/>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread, RequiresCapability(HeldCapability)]
        public static UiValueRegistration HeldBar(UiBarProvider provider) =>
            UiValueBridge.Register(UiValueKind.Held, default, provider);

        /// <summary>Replaces one of the local player's HUD pairs (Current/Max in the vital's units; Max above 0). The
        /// stamina pair's bar on screen is not identified yet.</summary>
        /// <seealso cref="Providers"/>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread, RequiresCapability(HudCapability)]
        public static UiValueRegistration Hud(HudValue vital, UiBarProvider provider)
        {
            if (vital is not (HudValue.Health or HudValue.Stamina or HudValue.Mana))
                throw new ArgumentOutOfRangeException(nameof(vital), vital, "Health, Stamina or Mana");
            return UiValueBridge.Register((UiValueKind)vital, default, provider);
        }
    }
}

/// <summary>Native callbacks into managed providers, the registration records and their events.</summary>
internal static unsafe class UiValueBridge
{
    internal const int FaultLimit = 5;

    internal sealed class Reg
    {
        public long Id;
        public UiValueKind Kind;
        public ItemId Item;
        public UiBarProvider Provider = null!;
        public UiTooltipProvider? Lines;
        public UiTooltipLinesProvider? NativeLines;  // Ui.Tooltip.AddLines
        public TooltipPlace Place;
        public UiTooltipValuesProvider? Values;  // Ui.Tooltip.AddValues
        public bool Instance;  // Ui.Tooltip.AddInstanceLines / AddInstanceValues, Ui.Values.InstanceItemBar: told the item's server entity (kiln#249)
        public UiTooltipStatsProvider? Stats;
        public UiTooltipPerksProvider? Perks;  // Kiln-internal: Kiln.Blocks' copy perks in the game's rows (ui.tooltip.perks)
        public ModContext? Mod;
        public string ModName = "kiln";
        public ulong Handle;
        public int Faults;
        public string? LastRefusal;
        // The callback entry precedes native registration. Publish its accepted handle to the Gate only afterwards.
        public volatile UiValueRegistration? Public;
    }

    private static readonly ConcurrentDictionary<long, Reg> Regs = new();
    private static long _nextId;
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static ulong _ownOwner;

    internal static string RowOf(UiValueKind kind) => kind switch
    {
        UiValueKind.Detail => Ui.Values.DetailCapability,
        UiValueKind.Slot => Ui.Values.SlotCapability,
        UiValueKind.Held => Ui.Values.HeldCapability,
        _ => Ui.Values.HudCapability,
    };

    /// <summary>The owner a registration is made with: the calling mod's, else Kiln.Ui's own.</summary>
    internal static ulong OwnerOf(ModContext? mod)
    {
        if (mod is { Owner: not 0 }) return mod.Owner;
        if (_ownOwner == 0) _ownOwner = Backend.Current.OwnerCreate("kiln.ui.values");
        return _ownOwner;
    }

    /// <summary>Throws for a row that is off now. A row Kiln.Ui lowered because the table was missing is decided again
    /// when the table is here now (it would read on if reported again), never refused on an old report.</summary>
    internal static void RequireCapability(string row)
    {
        UiCaps.Rows.Ensure();
        if (!Capabilities.Is(row))
        {
            ServiceCaps.LookAgain();  // withdraw stale missing-service reports under this same registry
            UiCaps.Rows.Refresh();  // composed rows decide again before refusing
        }
        if (!Capabilities.Is(row)) throw new KilnUnavailableException(row, Capabilities.Why(row));
    }

    /// <summary>Registers a bar provider; <paramref name="instance"/> (a detail bar only, Ui.Values.InstanceItemBar) asks
    /// for the item's server entity through subscribe_flags, or through subscribe on an older core (given none).</summary>
    internal static UiValueRegistration Register(UiValueKind kind, ItemId item, UiBarProvider provider, bool instance = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        // a late call: a refused registration, never one filed as Kiln's own
        var api = kind switch
        {
            UiValueKind.Detail => instance ? "Ui.Values.InstanceItemBar" : "Ui.Values.ItemBar",
            UiValueKind.Slot => "Ui.Values.SlotBar",
            UiValueKind.Held => "Ui.Values.HeldBar",
            _ => "Ui.Values.Hud",
        };
        if (!UiModCalls.TryCaller(api, provider, out var mod)) return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);
        var row = RowOf(kind);
        RequireCapability(row);
        var t = UiValuesNative.T;
        if (t == null) throw new KilnUnavailableException(row, Capabilities.Why(UiValuesNative.Service));
        UiModCalls.RequireAlive(mod);
        var reg = new Reg
        {
            Id = Interlocked.Increment(ref _nextId), Kind = kind, Item = item, Provider = provider, Mod = mod,
            ModName = mod?.Info.Id ?? "kiln", Instance = instance,
        };
        Regs[reg.Id] = reg;
        UiValuesNative.Registration r = default;
        r.Size = (uint)sizeof(UiValuesNative.Registration);
        var flagged = instance ? UiValuesNative.BarFlagsT : null;
        var rc = flagged != null
            ? flagged->SubscribeFlags(OwnerOf(mod), (uint)kind, item.Value, UiValuesNative.BarServerEntity, &OnValue, (void*)reg.Id, &r)
            : t->Subscribe(OwnerOf(mod), (uint)kind, item.Value, &OnValue, (void*)reg.Id, &r);
        if (rc != UiValuesNative.Ok || r.Ok == 0) Regs.TryRemove(reg.Id, out _);
        switch (rc)
        {
            case UiValuesNative.Ok when r.Ok != 0:
                break;
            case UiValuesNative.Ok:
                return new UiValueRegistration(false, ReasonText(r.Reason), 0, null);
            case UiValuesNative.InvalidArgument:
                throw new ArgumentException($"kiln.ui.values refused the arguments of a {kind} provider");
            case UiValuesNative.Revoked:
                UiModCalls.Refuse(mod);
                return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);
            case UiValuesNative.Unavailable:
                throw new KilnUnavailableException(row, Capabilities.Is(row)
                    ? "kiln.ui.values could not hook the game for it (see kiln.log)"
                    : Capabilities.Why(row));
            default:
                throw new InvalidOperationException($"kiln.ui.values: subscribe failed ({rc})");
        }
        reg.Handle = r.Handle;
        reg.Public = new UiValueRegistration(true, null, r.Handle, Remove);
        UiValueEvents.ProviderChanged(reg, UiValueProviderChange.Added);
        UiGateRemoval.EnsureBound();  // localUi.provider: Kiln.Ui's disposer, bound once per process
        Watch(mod);
        return reg.Public;
    }

    internal static string ReasonText(uint reason) => reason switch
    {
        UiValuesNative.ReasonRegistrationBudget => "registration budget: a mod holds at most 128 ui.values registrations",
        UiValuesNative.ReasonTextBudget => "text budget",
        UiValuesNative.ReasonInvalidEdit => "invalid edit",
        _ => $"refused ({reason})",
    };

    private static void Remove(UiValueRegistration pub)
    {
        foreach (var (id, reg) in Regs)
            if (ReferenceEquals(reg.Public, pub))
            {
                Drop(id, UiValueProviderChange.Removed);
                return;
            }
    }

    // Takes a registration out (natively too) and says so.
    private static void Drop(long id, UiValueProviderChange why)
    {
        if (!Regs.TryRemove(id, out var reg)) return;
        var t = UiValuesNative.T;
        if (t != null && reg.Handle != 0) t->Unsubscribe(reg.Handle);  // NOT_FOUND after a fault removal: fine
        UiValueEvents.ProviderChanged(reg, why);
    }

    private static void Watch(ModContext? mod)
    {
        if (mod is null) return;
        bool gone;
        lock (Watched) gone = Watched.Add(mod) && !mod.TryOnRetiring(() => Retire(mod));
        if (gone || !mod.Alive) Retire(mod);  // its retirement may have run before the handler was attached
    }

    private static void Retire(ModContext mod)
    {
        lock (Watched) Watched.Remove(mod);
        foreach (var (id, reg) in Regs)
            if (ReferenceEquals(reg.Mod, mod)) Drop(id, UiValueProviderChange.Removed);
    }

    internal static int Count => Regs.Count;

    /// <summary>The registrations held now (Ui.Values.Providers reads them; a live view of the concurrent table).</summary>
    internal static IEnumerable<Reg> Registered => Regs.Values;

    internal static Reg? GateFind(ulong handle) => UiGateRemoval.Find(Regs, handle);

    internal static void ResetForTests()
    {
        Regs.Clear();
        lock (Watched) Watched.Clear();
        _ownOwner = 0;
    }

    // ---- the callback ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int OnValue(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.BarValue* input,
        UiValuesNative.BarEdit* edit, void* user)
    {
        try
        {
            return Call(c, v, input, edit, (long)user);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"ui.values: provider bridge: {e}");
            return UiValuesNative.Internal;
        }
    }

    internal static int Call(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.BarValue* input,
        UiValuesNative.BarEdit* edit, long id)
    {
        if (!Regs.TryGetValue(id, out var reg) || reg.Mod is { Alive: false }) return UiValuesNative.Ok;  // pass
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return UiValuesNative.Ok;  // pass
        var ctx = new UiValueContext((UiValueKind)c->Kind, c->Session, c->Frame, c->ClientStep);
        var view = ViewOf(v);
        if (!reg.Instance) view = WithoutServerEntity(in view);  // kiln#249: only Ui.Values.InstanceItemBar is given it
        var acc = new UiBarValue(input->Fraction, input->Current, input->Maximum,
            input->LabelIsOverride != 0 ? new UiText(UiValuesNative.Resolve(c, input->LabelId) ?? "") : null);
        UiProviderDecision? d;
        var prevMod = ModAttribution.Capture();
        prevMod.SwitchToScheduled(reg.Mod);
        try
        {
            d = reg.Provider(in ctx, in view, acc);
        }
        catch (Exception e)
        {
            FaultOf(reg, $"threw {e.GetType().Name}: {e.Message}", e, DropFaulted);
            return UiValuesNative.Internal;
        }
        finally
        {
            prevMod.Restore();
        }
        if (d is null)
        {
            FaultOf(reg, "returned no decision", null, DropFaulted);
            return UiValuesNative.Internal;
        }
        if (!d.Ok)
        {
            edit->Reason = UiValuesNative.ReasonRejected;
            RefusedOf(reg, ctx.Frame, d.Reason ?? "refused");
            return UiValuesNative.Unavailable;  // a refusal, not a fault
        }
        var invalid = Fill(reg.Kind, d.Edit ?? UiBarEdit.None, c, edit, out var budget);
        if (budget)
        {
            RefusedOf(reg, ctx.Frame, "text budget");
            edit->Flags = 0;
            edit->Reason = UiValuesNative.ReasonTextBudget;
            return UiValuesNative.Unavailable;
        }
        if (invalid is not null)
        {
            edit->Flags = 0;
            FaultOf(reg, "made an invalid edit: " + invalid, null, DropFaulted);
            return UiValuesNative.Internal;
        }
        reg.Faults = 0;
        reg.LastRefusal = null;
        return UiValuesNative.Ok;
    }

    /// <summary>The view as a provider that did not ask for the item's server entity sees it: the entity and flag 2 cleared.
    /// Native withholds them from such a provider already; this holds for a core or a test table that fills them for all.</summary>
    internal static UiItemView WithoutServerEntity(in UiItemView v) =>
        v.ServerEntity.IsNone && (v.Flags & UiValuesNative.ViewServerEntity) == 0
            ? v
            : v with { ServerEntity = EntityId.None, Flags = v.Flags & ~UiValuesNative.ViewServerEntity };

    internal static UiItemView ViewOf(UiValuesNative.ItemView* v) => new(v->Flags, new EntityId(v->LocalPlayer),
        new EntityId(v->ClientEntity), new EntityId(v->ServerEntity), new ItemId(v->Item), new EntityId(v->InventoryPage),
        (byte)v->SlotIndex, v->Fuel, v->FuelMax, v->UnitsPerCharge, v->Durability, v->DurabilityMax, v->Count, v->Level,
        (ItemRarity)v->Rarity, v->Screen.Size != 0 ? GameScreen.From(v->Screen) : GameScreen.None);

    /// <summary>The edit for native, validated by the kind's rules (chapter 05a §5.1); the text of what is invalid, or
    /// null. <paramref name="budget"/>: the label's text did not fit the text store.</summary>
    internal static string? Fill(UiValueKind kind, UiBarEdit e, UiValuesNative.ProviderContext* c, UiValuesNative.BarEdit* edit,
        out bool budget)
    {
        budget = false;
        uint flags = 0;
        var pair = kind is UiValueKind.Held or UiValueKind.Health or UiValueKind.Stamina or UiValueKind.Mana;
        if (e.Fraction is { } f)
        {
            if (pair) return "a fraction for a held or HUD value (its picture follows Current/Max)";
            if (!float.IsFinite(f) || f < 0 || f > 1) return $"fraction {f} is not between 0 and 1";
            flags |= UiValuesNative.EditFraction;
            edit->Fraction = f;
        }
        if (e.Current is { } cur)
        {
            if (kind == UiValueKind.Detail && cur > int.MaxValue) return $"detail number {cur} above 2147483647";
            flags |= UiValuesNative.EditCurrent;
            edit->Current = cur;
        }
        if (e.Max is { } max)
        {
            if (kind == UiValueKind.Detail && max > int.MaxValue) return $"detail number {max} above 2147483647";
            if (pair && max == 0) return "a held or HUD maximum of 0";
            flags |= UiValuesNative.EditMaximum;
            edit->Maximum = max;
        }
        if (e.Label is { } label && label.Mode != UiLabelMode.Keep)
        {
            if (kind != UiValueKind.Detail) return "a label edit for a value without a label";
            switch (label.Mode)
            {
                case UiLabelMode.Set when label.Text is null:
                    return "Set without a text";
                case UiLabelMode.Set:
                    var rc = UiValuesNative.Intern(c, label.Text.ToString(), out var tid);
                    if (rc == UiValuesNative.BufferTooSmall)
                    {
                        budget = true;
                        return null;
                    }
                    if (rc != UiValuesNative.Ok) return "the label is not valid UTF-8 text (or holds a NUL)";
                    flags |= UiValuesNative.EditLabel;
                    edit->LabelId = tid;
                    break;
                case UiLabelMode.Clear when label.Text is not null:
                case UiLabelMode.Game when label.Text is not null:
                    return $"{label.Mode} with a text";
                case UiLabelMode.Clear:
                    flags |= UiValuesNative.EditLabel;
                    edit->LabelId = 0;
                    break;
                case UiLabelMode.Game:
                    flags |= UiValuesNative.EditGameLabel;
                    break;
                default:
                    return $"label mode {label.Mode}";
            }
        }
        edit->Flags = flags;
        return null;
    }

    private static void DropFaulted(long id) => Drop(id, UiValueProviderChange.Faulted);

    /// <summary>A fault of a provider (an exception, no decision, an invalid edit): the fifth in a row drops it, as native
    /// removes it at the same count.</summary>
    internal static void FaultOf(Reg reg, string what, Exception? e, Action<long> drop)
    {
        reg.Faults++;
        if (reg.Faults == 1)
        {
            if (reg.Mod is not null && e is not null) reg.Mod.Log.Error(e, $"ui.values {reg.Kind} provider {what}");
            else if (reg.Mod is not null) reg.Mod.Log.Error($"ui.values {reg.Kind} provider {what}");
            else UiEngine.Log(LogLevel.Error, $"ui.values {reg.Kind} provider {what}");
        }
        if (reg.Faults >= FaultLimit) drop(reg.Id);
    }

    internal static void RefusedOf(Reg reg, ulong frame, string reason)
    {
        if (reason.Length > 256) reason = reason[..256];
        if (reg.LastRefusal == reason) return;  // deduplicated until the reason changes
        reg.LastRefusal = reason;
        if (reg.Mod is not null) reg.Mod.Log.Info($"ui.values {reg.Kind} provider refused: {reason}");
        UiValueEvents.ProviderRefused(reg, frame, reason);
    }
}
