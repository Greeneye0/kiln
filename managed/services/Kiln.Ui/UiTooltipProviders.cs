// SPDX-License-Identifier: MIT
// Ui.Tooltip read back (since 1.0; the contract's "every do gets a get"): which providers add lines to the game's item detail
// view or scale its stat numbers now (AddLines, AddInstanceLines, AddValues, AddInstanceValues), for which item and place,
// and whose each is. Read from the registration table Kiln.Ui keeps (UiTooltipNative); never a provider: another mod's code
// is never handed out, and the record holds no delegate, registration or context. Ui.Values' own providers (its bars and its
// TooltipLines for Kiln's "Item details" window) read back through Ui.Values.Providers (UiValueProviders.cs).
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What a provider of <see cref="Ui.Tooltip"/> gives (<see cref="UiTooltipProviderInfo.Kind"/>). Since 1.0.</summary>
public enum UiTooltipProviderKind
{
    /// <summary>Lines of the detail view (<see cref="Ui.Tooltip.AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>,
    /// <see cref="Ui.Tooltip.AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>).</summary>
    Lines = 0,

    /// <summary>A factor for the detail's power and armour numbers
    /// (<see cref="Ui.Tooltip.AddValues(ItemId, UiTooltipValuesProvider)"/>,
    /// <see cref="Ui.Tooltip.AddInstanceValues(ItemId, UiTooltipValuesProvider)"/>).</summary>
    Values = 1,
}

/// <summary>One provider of <see cref="Ui.Tooltip"/> as Kiln.Ui holds it now (<see cref="Ui.Tooltip.Providers"/>,
/// <see cref="Ui.Tooltip.ProvidersOf"/>): lines or a stat factor, for which item and where, and whose it is, never the
/// provider. A snapshot: read again for a newer one. Since 1.0.</summary>
public sealed record UiTooltipProviderInfo
{
    /// <summary>The item it was registered for; <see cref="ItemId"/> 0 for every item.</summary>
    public ItemId Item { get; init; }

    /// <summary>What it gives: lines, or a factor for the detail's power and armour numbers.</summary>
    public UiTooltipProviderKind Kind { get; init; }

    /// <summary>Added with AddInstanceLines or AddInstanceValues: told the exact item's server entity.</summary>
    public bool Instance { get; init; }

    /// <summary>Where its lines go, as added; <see cref="TooltipPlace.End"/> for a stat factor.</summary>
    public TooltipPlace Place { get; init; }

    /// <summary>The registration's native handle, as <see cref="UiValueRegistration.Handle"/>: a mod tells its own
    /// registrations apart by it.</summary>
    public ulong Handle { get; init; }

    /// <summary>The id of the loaded mod that added it; null for Kiln's own.</summary>
    public string? Mod { get; init; }

    /// <summary>The mod whose code reads added it (the same mod load). False for another mod's, for Kiln's, and outside mod
    /// code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "Kiln";

    /// <summary>Whose and what it adds, for a player or an admin: "&lt;holder&gt;: &lt;what&gt;", the holder being the
    /// mod's name (its id when the name is empty), else "Kiln", and a provider for one item names that item as players see
    /// it, never by its id ("Ada's Tips: item detail lines of Water Bucket, after the stats"). Never null or empty: an empty
    /// value reads "Kiln".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Kiln" : value;
    }

    internal static UiTooltipProviderInfo Of(UiValueBridge.Reg reg, ulong handle, ModContext? reader)
    {
        var values = reg.Values is not null;
        var what = values ? "item detail stat factor" : "item detail lines";
        if (reg.Item.Value != 0) what += $" of {ItemNames.Of(reg.Item).Name}";  // the item's name for players, never its id
        if (!values && reg.Place == TooltipPlace.AfterStats) what += ", after the stats";
        if (reg.Instance) what += ", for the exact item";
        return new UiTooltipProviderInfo
        {
            Item = reg.Item,
            Kind = values ? UiTooltipProviderKind.Values : UiTooltipProviderKind.Lines,
            Instance = reg.Instance,
            Place = values ? TooltipPlace.End : reg.Place,
            Handle = handle,
            Mod = reg.Mod?.Info.Id,
            Mine = reader is not null && ReferenceEquals(reg.Mod, reader),
            DisplayName = $"{NamedCodeInfo.Holder(reg.Mod)}: {what}",
        };
    }
}

public static partial class Ui
{
    public static partial class Tooltip
    {
        /// <summary>Every provider <see cref="Ui.Tooltip"/> holds now, every mod's and Kiln's: the lines
        /// (<see cref="AddLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>,
        /// <see cref="AddInstanceLines(ItemId, UiTooltipLinesProvider, TooltipPlace)"/>) and the stat factors
        /// (<see cref="AddValues(ItemId, UiTooltipValuesProvider)"/>, <see cref="AddInstanceValues(ItemId, UiTooltipValuesProvider)"/>),
        /// by item and handle. Whose each is and what it adds, never the provider; <see cref="UiTooltipProviderInfo.Mine"/>
        /// marks the calling mod's. A refused registration (Ok false) is not held; a disposed one, one removed after five
        /// faults in a row and an unloaded mod's (they go at its unload) are gone. Whether a provider adds anything to a
        /// view is its own answer then, not part of it. Empty on a server and for a late call (code of a mod that already
        /// unloaded: its thread, a timer, an await), which never throws. Any thread. Since 1.0.</summary>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<UiTooltipProviderInfo> Providers
        {
            [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine, and a late call from the mod's own thread
            get => ModContext.TryReader("Ui.Tooltip.Providers", Assembly.GetCallingAssembly(), out var reader) ? UiTooltipReads.All(reader, null) : [];
        }

        /// <summary>The providers <see cref="Ui.Tooltip"/> holds now for <paramref name="item"/> as they were added
        /// (<see cref="ItemId"/> 0: the every-item ones), lines and stat factors, as <see cref="Providers"/> lists them: who
        /// added something for exactly this key. An item's detail also gets the every-item providers, which
        /// <c>ProvidersOf(default)</c> lists. Every mod's and Kiln's, by handle. Empty when none does, on a server, and for a
        /// late call. Any thread. Since 1.0.</summary>
        /// <param name="item">The item they were added for (0: every item; an item's own list leaves those out).</param>
        /// <seealso cref="Providers"/>
        [ClientOnly, AnyThread]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine, and a late call from the mod's own thread
        public static IReadOnlyList<UiTooltipProviderInfo> ProvidersOf(ItemId item) =>
            ModContext.TryReader("Ui.Tooltip.ProvidersOf", Assembly.GetCallingAssembly(), out var reader) ? UiTooltipReads.All(reader, item) : [];
    }
}

internal static class UiTooltipReads
{
    /// <summary>The accepted lines and values registrations of Ui.Tooltip's table (not Kiln's internal perk and stat rows),
    /// optionally of one item, for <paramref name="reader"/>. A registration is listed once accepted (its public registration
    /// is set after the native subscribe) and until it is removed; one whose mod is already gone is never listed.</summary>
    internal static IReadOnlyList<UiTooltipProviderInfo> All(ModContext? reader, ItemId? only)
    {
        var list = new List<UiTooltipProviderInfo>();
        foreach (var reg in UiTooltipNative.Registered)
        {
            if (reg.NativeLines is null && reg.Values is null) continue;  // Kiln-internal rows (perks, stats)
            if (reg.Public is not { Ok: true } pub || reg.Mod is { Gone: true }) continue;
            if (only is { } o && reg.Item.Value != o.Value) continue;
            list.Add(UiTooltipProviderInfo.Of(reg, pub.Handle, reader));
        }
        list.Sort((a, b) => a.Item.Value != b.Item.Value ? a.Item.Value.CompareTo(b.Item.Value) : a.Handle.CompareTo(b.Handle));
        return list;
    }
}
