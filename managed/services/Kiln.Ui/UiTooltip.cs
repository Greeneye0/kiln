// SPDX-License-Identifier: MIT
// Ui.Tooltip: lines and stat numbers inside the game's own item detail view (equipment wave, P8b; capabilities
// ui.tooltip.lines and ui.tooltip.values; kiln_ui_values.h tooltip_lines_native and tooltip_values; the wave's
// TOOLTIPS.md). The lines are drawn as the last children of the detail's scrolled content (or between its stats and its
// description), wrapped at the panel's width as the game wraps its description, in the game's own rarity colours. They
// are also in Kiln's "Item details" window, which is where they stay wherever the game's view cannot take them (another
// detail screen, a game build Kiln has not measured, a fault while drawing): a tooltip is never left half drawn. Client
// checks equip.c5..equip.c9 remain unplayed. AddInstanceLines / AddInstanceValues (kiln#249) are the same providers told
// which exact item the view shows (UiItemView.ServerEntity) at the cost of the slot capture; AddLines / AddValues are
// told none and pay nothing. Kiln-internal, not a mod API: RegisterPerks / PerksShown (ui.tooltip.perks, tooltip_perks) let
// Kiln.Blocks show a copy's own perks (Items.SetPerk) in the game's enhancement rows, its lines only where they did not.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Where a tooltip line goes in the game's item detail view.</summary>
public enum TooltipPlace
{
    /// <summary>After the last line the game draws (its type lines and notes).</summary>
    End = 0,
    /// <summary>Between the stats block and the description. Where the game's view has no such place, after the last
    /// line.</summary>
    AfterStats = 1,
}

/// <summary>A tooltip line's colour: the game's own palette (the rarity colours of the detail's header), a positive and a
/// negative colour, and a muted one. <see cref="Default"/> is the detail text's own colour.</summary>
public enum TooltipColor
{
    /// <summary>The detail text's own colour.</summary>
    Default = 0,
    /// <summary>A gain (the game's Uncommon colour until the guided client check equip.c7 confirms a better match).</summary>
    Positive = 1,
    /// <summary>A loss (the detail text's own colour until the guided client check equip.c7 confirms a red).</summary>
    Negative = 2,
    /// <summary>The Common rarity colour.</summary>
    Common = 3,
    /// <summary>The Uncommon rarity colour.</summary>
    Uncommon = 4,
    /// <summary>The Rare rarity colour.</summary>
    Rare = 5,
    /// <summary>The Epic rarity colour.</summary>
    Epic = 6,
    /// <summary>The Legendary rarity colour.</summary>
    Legendary = 7,
    /// <summary>The colour the game gives unique items.</summary>
    Unique = 8,
    /// <summary>The colour of an item without a rarity.</summary>
    Muted = 9,
}

/// <summary>One line in the game's item detail view: its text, colour, and whether it uses the game's smaller detail text
/// size.</summary>
/// <param name="Text">The line's text.</param>
/// <param name="Color">The line's colour. Default <see cref="TooltipColor.Default"/>.</param>
/// <param name="Small">True to use the game's smaller detail text size. Default false.</param>
public readonly record struct TooltipLine(UiText Text, TooltipColor Color = TooltipColor.Default, bool Small = false);

/// <summary>A tooltip-lines provider's answer: Ok with the lines to add (at most 16 per detail view, all providers of
/// Ui.Tooltip and Ui.Values.TooltipLines together; a provider whose lines do not fit adds none), or not Ok (adds none;
/// the reason is logged once). Lines are interned for the process: keep them stable, do not make a new text every
/// frame.</summary>
/// <param name="Ok">True to add <paramref name="Lines"/>; false to add none.</param>
/// <param name="Reason">Why it refused; null when <see cref="Ok"/>.</param>
/// <param name="Lines">The lines to add.</param>
public sealed record UiTooltipLines(bool Ok, string? Reason, IReadOnlyList<TooltipLine> Lines) : IKilnResult
{
    /// <summary>No lines.</summary>
    public static readonly UiTooltipLines None = new(true, null, []);

    /// <summary>These lines.</summary>
    public static UiTooltipLines With(params TooltipLine[] lines) => new(true, null, lines ?? throw new ArgumentNullException(nameof(lines)));

    /// <summary>Refuse, saying why (for the log).</summary>
    public static UiTooltipLines Refuse(string reason) => new(false, reason, []);
}

/// <summary>A provider of lines for the game's item detail view. Runs on the game client's main thread while the game
/// draws an item's detail view: read values cached on a tick (synced item data, affixes), never wait, never call
/// server-world APIs, never keep the arguments. Five exceptions in a row remove it. <see cref="UiItemView.ServerEntity"/>
/// is <see cref="EntityId.None"/> unless the provider was added with
/// <see cref="Ui.Tooltip.AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/> (or its any-item shape).</summary>
[ClientMainThread]
public delegate UiTooltipLines UiTooltipLinesProvider(in UiValueContext context, in UiItemView item);

/// <summary>A tooltip-values provider's answer: Ok with a factor the detail's stat numbers are multiplied by (finite, 0 to
/// 1000; providers multiply in order), or not Ok (the numbers stay as the earlier providers left them).</summary>
/// <param name="Ok">True to apply <paramref name="Factor"/>; false to leave the numbers.</param>
/// <param name="Reason">Why it refused; null when <see cref="Ok"/>.</param>
/// <param name="Factor">What the stat numbers are multiplied by: finite, 0 to 1000.</param>
public sealed record UiTooltipScale(bool Ok, string? Reason, float Factor) : IKilnResult
{
    /// <summary>No change (factor 1).</summary>
    public static readonly UiTooltipScale None = new(true, null, 1f);

    /// <summary>Multiply the numbers by <paramref name="factor"/>.</summary>
    public static UiTooltipScale By(float factor) => new(true, null, factor);

    /// <summary>Refuse, saying why (for the log).</summary>
    public static UiTooltipScale Refuse(string reason) => new(false, reason, 1f);
}

/// <summary>A provider of a factor for the power and armour numbers of the game's item detail view (see
/// <see cref="Ui.Tooltip.AddValues(ItemId, UiTooltipValuesProvider)"/>), on this client only. Same rules as
/// <see cref="UiTooltipLinesProvider"/>, including <see cref="UiItemView.ServerEntity"/>: only a provider added with
/// <see cref="Ui.Tooltip.AddInstanceValues(ItemId, UiTooltipValuesProvider)"/> is given it.</summary>
[ClientMainThread]
public delegate UiTooltipScale UiTooltipValuesProvider(in UiValueContext context, in UiItemView item);

/// <summary>Kiln-internal (ui.tooltip.perks; Kiln.Blocks shows a copy's own perks, Items.SetPerk, in the game's item detail
/// rows): the perk slots of one item detail occurrence, called at its entry. Bit i of <paramref name="mask"/> set = slot i
/// shows <paramref name="perks"/>[i] (a perk id; 0 = no perk, the game leaves the row out) in place of the item type's perk;
/// both hold the earlier providers' slots on entry. False keeps the slots as they were (a refusal); a bit past the fifth slot
/// is a fault.</summary>
internal delegate bool UiTooltipPerksProvider(in UiItemView item, ref uint mask, Span<uint> perks);

internal delegate int UiTooltipStatsProvider(in UiItemView item, Span<UiValuesNative.StatRow> rows);

public static partial class Ui
{
    /// <summary>Lines and stat numbers inside the game's own item detail view, on this client.</summary>
    public static partial class Tooltip
    {
        /// <summary>The row of drawing lines into the game's item detail view. Without it,
        /// <see cref="AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/> still works: the lines show in Kiln's
        /// "Item details" window only.</summary>
        public const string LinesCapability = "ui.tooltip.lines";

        /// <summary>The row of <see cref="AddValues(ItemId, UiTooltipValuesProvider)"/>.</summary>
        public const string ValuesCapability = "ui.tooltip.values";

        /// <summary>Adds lines for <paramref name="item"/> (default: every item) to the game's item detail view, at
        /// <paramref name="place"/>, and to Kiln's "Item details" window. Where the game's view cannot take them (row
        /// <see cref="LinesCapability"/> off, another detail screen, a fault) they are in that window only. Needs
        /// <see cref="Ui.Values.TooltipCapability"/>. The provider knows the item's type, not which exact item it is:
        /// <see cref="UiItemView.ServerEntity"/> is always <see cref="EntityId.None"/> here. A provider that reads the
        /// item's own synced values (<c>InstanceData.Synced</c>, <c>Affixes.Synced</c>) is added with
        /// <see cref="AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Ui.Values.TooltipCapability)]
        public static UiValueRegistration AddLines(ItemId item, UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) =>
            UiTooltipNative.RegisterLines(item, provider, place);

        /// <summary>Adds lines for every item. See <see cref="AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Ui.Values.TooltipCapability)]
        public static UiValueRegistration AddLines(UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) =>
            UiTooltipNative.RegisterLines(default, provider, place);

        /// <summary>Multiplies the power and armour of <paramref name="item"/> (default: every item) by the provider's factor
        /// where the game's item detail view computes them, on this client only (a picture: the server's values are not
        /// changed). That is the main damage or armour number (one number, in the game's own style), its breakdown by
        /// damage type and the damage and armour shares of the perk and enhancement rows, in the full view and in the
        /// small popup of a chest or other container alike. Block, parry, critical chance and flat stat numbers stay the
        /// game's. The one factor scales both the power and the armour. The provider knows the item's type, not which
        /// exact item it is: <see cref="UiItemView.ServerEntity"/> is always <see cref="EntityId.None"/> here (see
        /// <see cref="AddInstanceValues(ItemId, UiTooltipValuesProvider)"/>).</summary>
        [ClientOnly, AnyThread, RequiresCapability(ValuesCapability)]
        public static UiValueRegistration AddValues(ItemId item, UiTooltipValuesProvider provider) =>
            UiTooltipNative.RegisterValues(item, provider);

        /// <summary>Multiplies the stat numbers of every item. See <see cref="AddValues(ItemId, UiTooltipValuesProvider)"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(ValuesCapability)]
        public static UiValueRegistration AddValues(UiTooltipValuesProvider provider) => UiTooltipNative.RegisterValues(default, provider);

        /// <summary>Adds lines as <see cref="AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/> does, to a provider that
        /// reads the exact item it is drawn for: <see cref="UiItemView.ServerEntity"/> is that item's server entity
        /// (flag 2 of <see cref="UiItemView.Flags"/>) when the item sits in the local player's inventory or in the open
        /// container (a chest, the chest-style transfer screen, a factory station) and the last UI frame drew it there, so
        /// <c>InstanceData.Synced(item.ServerEntity)</c> or <c>Affixes.Synced(item.ServerEntity)</c> is that item's copy. It
        /// is <see cref="EntityId.None"/> for any other item (another player's gear, a vendor's or loot screen's stock,
        /// a recipe, the first frame of a new screen): pass then, and never guess an instance from the item's type. The
        /// price: registering it brings in Kiln's slot capture (row <c>ui.slots.inspect</c>: a little work in every UI
        /// frame from then on, whether or not an item is hovered), which a type-only provider
        /// (<see cref="AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>) does not need. Register it when the item
        /// data exists (a mod whose server keeps no such data can wait), not at every start. Without the row, or on a Kiln
        /// older than this call, the provider works and <c>ServerEntity</c> stays None. Needs
        /// <see cref="Ui.Values.TooltipCapability"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Ui.Values.TooltipCapability)]
        public static UiValueRegistration AddInstanceLines(ItemId item, UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) =>
            UiTooltipNative.RegisterLines(item, provider, place, instance: true);

        /// <summary>Adds lines for every item to a provider that reads the exact item. See
        /// <see cref="AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(Ui.Values.TooltipCapability)]
        public static UiValueRegistration AddInstanceLines(UiTooltipLinesProvider provider, TooltipPlace place = TooltipPlace.End) =>
            UiTooltipNative.RegisterLines(default, provider, place, instance: true);

        /// <summary>Multiplies the stat numbers as <see cref="AddValues(ItemId, UiTooltipValuesProvider)"/> does, for a provider
        /// that reads the exact item it is drawn for: <see cref="UiItemView.ServerEntity"/> is that item's server entity
        /// where <see cref="AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/> describes (the local player's
        /// and the open container's items), else <see cref="EntityId.None"/>, and the registration brings in the same slot
        /// capture. Needs <see cref="ValuesCapability"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(ValuesCapability)]
        public static UiValueRegistration AddInstanceValues(ItemId item, UiTooltipValuesProvider provider) =>
            UiTooltipNative.RegisterValues(item, provider, instance: true);

        /// <summary>Multiplies the stat numbers of every item for a provider that reads the exact item. See
        /// <see cref="AddInstanceValues(ItemId, UiTooltipValuesProvider)"/>.</summary>
        [ClientOnly, AnyThread, RequiresCapability(ValuesCapability)]
        public static UiValueRegistration AddInstanceValues(UiTooltipValuesProvider provider) =>
            UiTooltipNative.RegisterValues(default, provider, instance: true);

        /// <summary>True while lines are drawn into the game's item detail view (false: they show in Kiln's "Item details"
        /// window only, or no provider asked yet).</summary>
        [ClientOnly, AnyThread]
        public static bool InGame => UiTooltipNative.LinesOn();
    }
}

internal static unsafe class UiTooltipNative
{
    // The internal copy-stat provider can group fallback text to fit the remaining writer space.
    // Public providers retain the all-or-nothing writer contract.
    [ThreadStatic] private static int? _lineCapacity;
    internal static int LineCapacity => _lineCapacity ?? 16;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, UiValueBridge.Reg> Regs = new();
    private static long _next;

    internal static uint FlagsOf(in TooltipLine line, TooltipPlace place) =>
        ((uint)line.Color & 0x0fu) | (line.Small ? UiValuesNative.LineSmall : 0) |
        (place == TooltipPlace.AfterStats ? UiValuesNative.LineAfterStats : 0);

    internal static bool LinesOn()
    {
        var t = UiValuesNative.TooltipT;
        if (t == null) return false;
        UiValuesNative.TooltipNativeState s = default;
        s.Size = (uint)sizeof(UiValuesNative.TooltipNativeState);
        return t->TooltipNativeState(&s) == UiValuesNative.Ok && s.LinesOn != 0;
    }

    internal static UiValueRegistration RegisterLines(ItemId item, UiTooltipLinesProvider provider, TooltipPlace place, bool instance = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (place is not (TooltipPlace.End or TooltipPlace.AfterStats)) throw new ArgumentOutOfRangeException(nameof(place));
        // a late call: a refused registration, never one filed as Kiln's own
        if (!UiModCalls.TryCaller("Ui.Tooltip.AddLines", provider, out var mod)) return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);
        var row = Ui.Values.TooltipCapability;
        UiValueBridge.RequireCapability(row);
        var t = UiValuesNative.TooltipT;
        if (t == null)
        {
            // an older native service: the lines go to the details window through tooltip_lines, without their styles
            if (UiValuesNative.T == null) throw new KilnUnavailableException(row, Capabilities.Why(UiValuesNative.Service));
            return UiTooltipBridge.Register(item, (in UiValueContext c, in UiItemView v) =>
            {
                var d = provider(in c, in v);
                if (d is null || d.Lines is null) return null!;
                return d.Ok ? new UiTooltipDecision(true, null, d.Lines.Select(l => l.Text).ToArray()) : UiTooltipDecision.Refuse(d.Reason ?? "refused");
            }, instance);
        }
        // a core without tooltip_values_flags (an older one) takes no such flag: the provider works and is given no entity
        var flags = UiValuesNative.LinesInGameTooltip | (instance && UiValuesNative.TooltipFlagsT != null ? UiValuesNative.LinesServerEntity : 0);
        return Register(row, item, (reg, r) => t->TooltipLinesNative(UiValueBridge.OwnerOf(reg.Mod), item.Value,
            flags, &OnLines, (void*)reg.Id, r), reg =>
        {
            reg.NativeLines = provider;
            reg.Place = place;
            reg.Instance = instance;
        }, mod);
    }

    internal static UiValueRegistration RegisterValues(ItemId item, UiTooltipValuesProvider provider, bool instance = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!UiModCalls.TryCaller("Ui.Tooltip.AddValues", provider, out var mod)) return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);  // a late call
        var row = Ui.Tooltip.ValuesCapability;
        UiValueBridge.RequireCapability(row);
        var t = UiValuesNative.TooltipT;
        if (t == null) throw new KilnUnavailableException(row, "kiln.ui.values has no tooltip_values (an older Kiln core)");
        // a core without tooltip_values_flags (an older one): the provider works through tooltip_values and is given no entity
        var flagged = instance ? UiValuesNative.TooltipFlagsT : null;
        return Register(row, item, (reg, r) => flagged != null
            ? flagged->TooltipValuesFlags(UiValueBridge.OwnerOf(reg.Mod), item.Value, UiValuesNative.ValuesServerEntity, &OnScale, (void*)reg.Id, r)
            : t->TooltipValues(UiValueBridge.OwnerOf(reg.Mod), item.Value, &OnScale, (void*)reg.Id, r), reg =>
        {
            reg.Values = provider;
            reg.Instance = instance;
        }, mod);
    }

    /// <summary>The row of the game's perk rows that read a copy's perks (Kiln-internal: no public capability constant).</summary>
    internal const string PerksCapability = "ui.tooltip.perks";

    /// <summary>Kiln-internal: a perks provider for every item detail occurrence, told the shown item's server entity
    /// (kiln#249). Throws <see cref="KilnUnavailableException"/> while the row is off (a server, a client build whose perk
    /// walks are not measured, a core older than 0.2.0-dev.33.3): the game's rows then stay the item type's.</summary>
    internal static UiValueRegistration RegisterPerks(UiTooltipPerksProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!UiModCalls.TryCaller("Ui.Tooltip.Perks", provider, out var mod)) return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);  // a late call
        var row = PerksCapability;
        UiValueBridge.RequireCapability(row);
        var t = UiValuesNative.PerksT;
        if (t == null) throw new KilnUnavailableException(row, "kiln.ui.values has no tooltip_perks (an older Kiln core)");
        return Register(row, default, (reg, r) => t->TooltipPerks(UiValueBridge.OwnerOf(reg.Mod), 0,
            UiValuesNative.PerksServerEntity, &OnPerks, (void*)reg.Id, r), reg =>
        {
            reg.Perks = provider;
            reg.Instance = true;
        }, mod);
    }

    /// <summary>Inside a lines provider of the item detail occurrence on this thread: the slots whose rows the game read from
    /// that occurrence's perks (bit i = slot i). 0 outside an occurrence, on a core without tooltip_perks, or when the rows
    /// were the item type's.</summary>
    internal static uint PerksShown()
    {
        var t = UiValuesNative.PerksT;
        if (t == null) return 0;
        uint mask = 0;
        return t->TooltipPerksShown(&mask) == UiValuesNative.Ok ? mask & UiValuesNative.PerkSlotMask : 0;
    }

    internal static UiValueRegistration RegisterStats(UiTooltipStatsProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!UiModCalls.TryCaller("Ui.Tooltip.Stats", provider, out var mod)) return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);  // a late call
        const string row = "ui.tooltip.stats";
        UiValueBridge.RequireCapability(row);
        var t = UiValuesNative.StatsT;
        if (t == null) throw new KilnUnavailableException(row, "kiln.ui.values has no tooltip_stats");
        return Register(row, default, (reg, r) => t->TooltipStats(UiValueBridge.OwnerOf(reg.Mod), &OnStats,
            (void*)reg.Id, r), reg =>
        {
            reg.Stats = provider;
            reg.Instance = true;
        }, mod);
    }

    internal static bool StatShown(uint label, int value)
    {
        var t = UiValuesNative.StatsT;
        return t != null && t->TooltipStatShown(label, value) == UiValuesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int OnStats(UiValuesNative.ItemView* v, UiValuesNative.StatRows* rows, void* user)
    {
        try
        {
            if (v == null || rows == null || rows->Size != sizeof(UiValuesNative.StatRows) || rows->Count != 0)
                return UiValuesNative.Unavailable;
            if (!Regs.TryGetValue((long)user, out var reg) || reg.Mod is { Alive: false } || reg.Stats is null)
                return UiValuesNative.Ok;
            var view = UiValueBridge.ViewOf(v);
            var prevMod = ModAttribution.Capture();
            prevMod.SwitchTo(reg.Mod);
            try
            {
                int count = reg.Stats(in view, new Span<UiValuesNative.StatRow>(rows->Data, UiValuesNative.StatCapacity));
                if ((uint)count > UiValuesNative.StatCapacity) throw new InvalidOperationException("Invalid stat count.");
                rows->Count = (uint)count;
                reg.Faults = 0;
                return UiValuesNative.Ok;
            }
            catch (Exception e)
            {
                UiValueBridge.FaultOf(reg, $"stat provider failed: {e.Message}", e, Drop);
                return UiValuesNative.Internal;
            }
            finally { prevMod.Restore(); }
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"ui.tooltip: stats bridge: {e}");
            return UiValuesNative.Internal;
        }
    }

    private delegate int Native(UiValueBridge.Reg reg, UiValuesNative.Registration* r);

    // mod: the caller (UiModCalls.TryCaller with the provider), resolved before the capability checks
    private static UiValueRegistration Register(string row, ItemId item, Native call, Action<UiValueBridge.Reg> fill, ModContext? mod)
    {
        UiModCalls.RequireAlive(mod);
        var reg = new UiValueBridge.Reg
        {
            Id = Interlocked.Increment(ref _next), Kind = UiValueKind.Detail, Item = item, Mod = mod,
            ModName = mod?.Info.Id ?? "kiln",
        };
        fill(reg);
        Regs[reg.Id] = reg;
        UiValuesNative.Registration r = default;
        r.Size = (uint)sizeof(UiValuesNative.Registration);
        var rc = call(reg, &r);
        if (rc != UiValuesNative.Ok || r.Ok == 0) Regs.TryRemove(reg.Id, out _);
        switch (rc)
        {
            case UiValuesNative.Ok when r.Ok != 0:
                break;
            case UiValuesNative.Ok:
                return new UiValueRegistration(false, UiValueBridge.ReasonText(r.Reason), 0, null);
            case UiValuesNative.Unavailable:
                throw new KilnUnavailableException(row, Capabilities.Is(row) ? "kiln.ui.values could not hook the item detail view (see kiln.log)" : Capabilities.Why(row));
            case UiValuesNative.Revoked:
                UiModCalls.Refuse(mod);
                return new UiValueRegistration(false, UiModCalls.Unloaded, 0, null);
            default:
                throw new ArgumentException($"kiln.ui.values refused the tooltip registration ({rc})");
        }
        reg.Handle = r.Handle;
        var id = reg.Id;
        var handle = r.Handle;
        reg.Public = new UiValueRegistration(true, null, handle, _ =>
        {
            if (!Regs.TryRemove(id, out var gone)) return;
            var table = UiValuesNative.T;
            if (table != null) table->Unsubscribe(handle);
            UiValueEvents.ProviderChanged(gone, UiValueProviderChange.Removed);
        });
        UiValueEvents.ProviderChanged(reg, UiValueProviderChange.Added);
        UiGateRemoval.EnsureBound();  // localUi.provider: Kiln.Ui's disposer, bound once per process
        if (mod is not null && !mod.TryOnRetiring(() => reg.Public.Dispose())) reg.Public.Dispose();  // it unloaded meanwhile
        return reg.Public;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int OnLines(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.LineWriter* w, void* user)
    {
        try
        {
            return CallLines(c, v, w, (long)user);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"ui.tooltip: lines bridge: {e}");
            return UiValuesNative.Internal;
        }
    }

    internal static int CallLines(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.LineWriter* w, long id)
    {
        if (!Regs.TryGetValue(id, out var reg) || reg.Mod is { Alive: false } || reg.NativeLines is null) return UiValuesNative.Ok;
        var ctx = new UiValueContext(UiValueKind.Detail, c->Session, c->Frame, c->ClientStep);
        var view = UiValueBridge.ViewOf(v);
        if (!reg.Instance) view = UiValueBridge.WithoutServerEntity(in view);  // kiln#249: only AddInstance* providers are given it
        UiTooltipLines? d;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return UiValuesNative.Ok;
        var prevMod = ModAttribution.Capture();
        var previousCapacity = _lineCapacity;
        prevMod.SwitchTo(reg.Mod);
        try
        {
            _lineCapacity = (int)Math.Min(w->Capacity, 16u);
            d = reg.NativeLines(in ctx, in view);
        }
        catch (Exception e)
        {
            UiValueBridge.FaultOf(reg, $"threw {e.GetType().Name}: {e.Message}", e, Drop);
            return UiValuesNative.Internal;
        }
        finally
        {
            _lineCapacity = previousCapacity;
            prevMod.Restore();
        }
        if (d is null || d.Lines is null)
        {
            UiValueBridge.FaultOf(reg, "returned no decision", null, Drop);
            return UiValuesNative.Internal;
        }
        if (!d.Ok)
        {
            UiValueBridge.RefusedOf(reg, ctx.Frame, d.Reason ?? "refused");
            return UiValuesNative.Unavailable;
        }
        var styled = w->Size >= sizeof(UiValuesNative.LineWriter) && w->AppendLine != null;
        foreach (var line in d.Lines)
        {
            if (line.Text is null || (uint)line.Color > (uint)TooltipColor.Muted)
            {
                UiValueBridge.FaultOf(reg, "returned a line without text or with an unknown colour", null, Drop);
                return UiValuesNative.Internal;
            }
            var rc = UiValuesNative.Intern(c, line.Text.ToString(), out var tid);
            if (rc == UiValuesNative.BufferTooSmall)
            {
                UiValueBridge.RefusedOf(reg, ctx.Frame, "text budget");
                return UiValuesNative.Unavailable;
            }
            if (rc != UiValuesNative.Ok)
            {
                UiValueBridge.FaultOf(reg, "returned a line that is not valid UTF-8 text", null, Drop);
                return UiValuesNative.Internal;
            }
            var appended = styled ? w->AppendLine(w, tid, FlagsOf(in line, reg.Place)) : w->Append(w, tid);
            if (appended != UiValuesNative.Ok)
            {
                UiValueBridge.RefusedOf(reg, ctx.Frame, "more than 16 lines in the detail view");
                return UiValuesNative.Unavailable;  // the native writer refuses this provider's lines as a whole
            }
        }
        reg.Faults = 0;
        reg.LastRefusal = null;
        return UiValuesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int OnScale(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, float* scale, void* user)
    {
        try
        {
            return CallScale(c, v, scale, (long)user);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"ui.tooltip: values bridge: {e}");
            return UiValuesNative.Internal;
        }
    }

    internal static int CallScale(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, float* scale, long id)
    {
        if (!Regs.TryGetValue(id, out var reg) || reg.Mod is { Alive: false } || reg.Values is null) return UiValuesNative.Ok;
        var ctx = new UiValueContext(UiValueKind.Detail, c->Session, c->Frame, c->ClientStep);
        var view = UiValueBridge.ViewOf(v);
        if (!reg.Instance) view = UiValueBridge.WithoutServerEntity(in view);  // kiln#249: only AddInstance* providers are given it
        UiTooltipScale? d;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return UiValuesNative.Ok;
        var prevMod = ModAttribution.Capture();
        prevMod.SwitchTo(reg.Mod);
        try
        {
            d = reg.Values(in ctx, in view);
        }
        catch (Exception e)
        {
            UiValueBridge.FaultOf(reg, $"threw {e.GetType().Name}: {e.Message}", e, Drop);
            return UiValuesNative.Internal;
        }
        finally
        {
            prevMod.Restore();
        }
        if (d is null)
        {
            UiValueBridge.FaultOf(reg, "returned no decision", null, Drop);
            return UiValuesNative.Internal;
        }
        if (!d.Ok)
        {
            UiValueBridge.RefusedOf(reg, ctx.Frame, d.Reason ?? "refused");
            return UiValuesNative.Unavailable;
        }
        var next = *scale * d.Factor;
        if (!float.IsFinite(d.Factor) || d.Factor < 0 || !float.IsFinite(next) || next > 1000f)
        {
            UiValueBridge.FaultOf(reg, $"returned the factor {d.Factor} (finite, 0 to 1000 in all)", null, Drop);
            return UiValuesNative.Internal;
        }
        *scale = next;
        reg.Faults = 0;
        reg.LastRefusal = null;
        return UiValuesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int OnPerks(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.PerkSlots* s, void* user)
    {
        try
        {
            return CallPerks(c, v, s, (long)user);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"ui.tooltip: perks bridge: {e}");
            return UiValuesNative.Internal;
        }
    }

    internal static int CallPerks(UiValuesNative.ProviderContext* c, UiValuesNative.ItemView* v, UiValuesNative.PerkSlots* s, long id)
    {
        if (!Regs.TryGetValue(id, out var reg) || reg.Mod is { Alive: false } || reg.Perks is null) return UiValuesNative.Ok;
        if (s->Size != sizeof(UiValuesNative.PerkSlots)) return UiValuesNative.Ok;  // not the slots this bridge knows: unchanged
        var ctx = new UiValueContext(UiValueKind.Detail, c->Session, c->Frame, c->ClientStep);
        var view = UiValueBridge.ViewOf(v);
        var mask = s->Mask;
        bool ok;
        using var admission = ModAttribution.Admit(reg.Mod);
        if (admission.Refused) return UiValuesNative.Ok;
        var prevMod = ModAttribution.Capture();
        prevMod.SwitchTo(reg.Mod);
        try
        {
            ok = reg.Perks(in view, ref mask, new Span<uint>(s->Perks, UiValuesNative.PerkSlotCount));
        }
        catch (Exception e)
        {
            UiValueBridge.FaultOf(reg, $"threw {e.GetType().Name}: {e.Message}", e, Drop);
            return UiValuesNative.Internal;
        }
        finally
        {
            prevMod.Restore();
        }
        if (!ok)
        {
            UiValueBridge.RefusedOf(reg, ctx.Frame, "refused");
            return UiValuesNative.Unavailable;  // native keeps the slots before it
        }
        if ((mask & ~UiValuesNative.PerkSlotMask) != 0)
        {
            UiValueBridge.FaultOf(reg, $"set a perk slot past the fifth (mask 0x{mask:x})", null, Drop);
            return UiValuesNative.Internal;
        }
        s->Mask = mask;
        reg.Faults = 0;
        reg.LastRefusal = null;
        return UiValuesNative.Ok;
    }

    private static void Drop(long id)
    {
        if (!Regs.TryRemove(id, out var reg)) return;
        var t = UiValuesNative.T;
        if (t != null && reg.Handle != 0) t->Unsubscribe(reg.Handle);
        UiValueEvents.ProviderChanged(reg, UiValueProviderChange.Faulted);
    }

    internal static UiValueBridge.Reg? GateFind(ulong handle) => UiGateRemoval.Find(Regs, handle);

    /// <summary>Every registration of the table (lines, values, and Kiln's internal perk and stat rows), for the read-back
    /// (Ui.Tooltip.Providers, UiTooltipProviders.cs; since 1.0).</summary>
    internal static IEnumerable<UiValueBridge.Reg> Registered => Regs.Values;

    internal static void ResetForTests() => Regs.Clear();
}
