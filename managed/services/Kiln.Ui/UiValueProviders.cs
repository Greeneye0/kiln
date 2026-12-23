// SPDX-License-Identifier: MIT
// Ui.Values read back (since 1.0; the contract's "every do gets a get"): which providers replace what the game draws now
// (ItemBar, InstanceItemBar, SlotBar, HeldBar, Hud, TooltipLines), by the kind and item each was registered for, and whose
// each is. Read from the registration tables Kiln.Ui keeps (UiValueBridge, UiTooltipBridge); never a provider: another
// mod's code is never handed out, and the record holds no delegate, registration or context.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>One value provider of <see cref="Ui.Values"/> as Kiln.Ui holds it now (<see cref="Ui.Values.Providers"/>,
/// <see cref="Ui.Values.ProvidersOf"/>): what it replaces, for which item, and whose it is, never the provider. A
/// snapshot: read again for a newer one. Since 1.0.</summary>
public sealed record UiValueProviderInfo
{
    /// <summary>Which value it replaces: <see cref="UiValueKind.Detail"/> (<see cref="Ui.Values.ItemBar"/>,
    /// <see cref="Ui.Values.InstanceItemBar"/>, <see cref="Ui.Values.TooltipLines"/>), <see cref="UiValueKind.Slot"/>
    /// (<see cref="Ui.Values.SlotBar"/>), <see cref="UiValueKind.Held"/> (<see cref="Ui.Values.HeldBar"/>), or a HUD pair
    /// (<see cref="Ui.Values.Hud"/>).</summary>
    public UiValueKind Kind { get; init; }

    /// <summary>The item it was registered for; <see cref="ItemId"/> 0 for every item (and for the held and HUD kinds,
    /// which take no item).</summary>
    public ItemId Item { get; init; }

    /// <summary>An <see cref="Ui.Values.InstanceItemBar"/>: told the exact item's server entity.</summary>
    public bool Instance { get; init; }

    /// <summary>A <see cref="Ui.Values.TooltipLines"/> provider (lines for Kiln's "Item details" window) rather than a
    /// bar.</summary>
    public bool TooltipLines { get; init; }

    /// <summary>The registration's native handle, as <see cref="UiValueRegistration.Handle"/>: a mod tells its own
    /// registrations apart by it.</summary>
    public ulong Handle { get; init; }

    /// <summary>The id of the loaded mod that registered it; null for Kiln's own.</summary>
    public string? Mod { get; init; }

    /// <summary>The mod whose code reads registered it (the same mod load). False for another mod's, for Kiln's, and
    /// outside mod code.</summary>
    public bool Mine { get; init; }

    private readonly string _displayName = "Kiln";

    /// <summary>Whose and what it replaces, for a player or an admin: "&lt;holder&gt;: &lt;what&gt;", the holder being the
    /// mod's name (its id when the name is empty), else "Kiln", and a provider for one item names that item as players see
    /// it, never by its id ("Water Bars: inventory slot bar of Water Bucket"). Never null or empty: an empty value reads
    /// "Kiln".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Kiln" : value;
    }

    internal static UiValueProviderInfo Of(UiValueBridge.Reg reg, ulong handle, bool lines, ModContext? reader)
    {
        var what = (reg.Kind, lines, reg.Instance) switch
        {
            (UiValueKind.Detail, true, _) => "item details lines",
            (UiValueKind.Detail, _, true) => "item detail bar of the exact item",
            (UiValueKind.Detail, _, _) => "item detail bar",
            (UiValueKind.Slot, _, _) => "inventory slot bar",
            (UiValueKind.Held, _, _) => "held item indicator",
            (UiValueKind.Health, _, _) => "health on the HUD",
            (UiValueKind.Stamina, _, _) => "stamina on the HUD",
            (UiValueKind.Mana, _, _) => "mana on the HUD",
            _ => $"value {(int)reg.Kind}",
        };
        if (reg.Item.Value != 0) what += $" of {ItemNames.Of(reg.Item).Name}";  // the item's name for players, never its id
        return new UiValueProviderInfo
        {
            Kind = reg.Kind,
            Item = reg.Item,
            Instance = reg.Instance,
            TooltipLines = lines,
            Handle = handle,
            Mod = reg.Mod?.Info.Id,
            Mine = reader is not null && ReferenceEquals(reg.Mod, reader),
            DisplayName = $"{NamedCodeInfo.Holder(reg.Mod)}: {what}",
        };
    }
}

public static partial class Ui
{
    public static partial class Values
    {
        /// <summary>Every value provider held now, every mod's and Kiln's: the bars (<see cref="ItemBar"/>,
        /// <see cref="InstanceItemBar"/>, <see cref="SlotBar"/>, <see cref="HeldBar"/>, <see cref="Hud"/>) and the
        /// <see cref="TooltipLines"/> providers, by kind, item and handle. Whose each is and what it replaces, never the
        /// provider; <see cref="UiValueProviderInfo.Mine"/> marks the calling mod's. A refused registration (Ok false) is not
        /// held; a disposed one, one removed after five faults in a row and an unloaded mod's (they go at its unload) are
        /// gone. Whether a provider changes what is drawn in a frame is its own answer then, not part of it. Empty on a
        /// server and for a late call (code of a mod that already unloaded). Any thread. Since 1.0.</summary>
        /// <seealso cref="ProvidersOf"/>
        [ClientOnly, AnyThread]
        public static IReadOnlyList<UiValueProviderInfo> Providers
        {
            [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
            get => ModContext.TryReader("Ui.Values.Providers", Assembly.GetCallingAssembly(), out var reader) ? UiValueReads.All(reader, null) : [];
        }

        /// <summary>The value providers held now for <paramref name="kind"/> and <paramref name="item"/> as they were
        /// registered (<see cref="ItemId"/> 0: the every-item ones; the held and HUD kinds take no item, so 0), as
        /// <see cref="Providers"/> lists them: "is the HUD's health replaced, and by whom". Every mod's and Kiln's, by handle.
        /// Empty when none is, on a server, and for a late call. Any thread. Since 1.0.</summary>
        /// <param name="kind">The value replaced.</param>
        /// <param name="item">The item it was registered for (0: every item).</param>
        /// <seealso cref="Providers"/>
        [ClientOnly, AnyThread]
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: Mine
        public static IReadOnlyList<UiValueProviderInfo> ProvidersOf(UiValueKind kind, ItemId item = default) =>
            ModContext.TryReader("Ui.Values.ProvidersOf", Assembly.GetCallingAssembly(), out var reader)
                ? UiValueReads.All(reader, (kind, item))
                : [];
    }
}

internal static class UiValueReads
{
    /// <summary>The accepted registrations of both tables, optionally of one kind and item, for <paramref name="reader"/>.
    /// A registration is listed once accepted (its public registration is set after the native subscribe) and until it is
    /// removed; one whose mod is already gone is never listed.</summary>
    internal static IReadOnlyList<UiValueProviderInfo> All(ModContext? reader, (UiValueKind Kind, ItemId Item)? only)
    {
        var list = new List<UiValueProviderInfo>();
        Add(list, UiValueBridge.Registered, false, reader, only);
        Add(list, UiTooltipBridge.Registered, true, reader, only);
        list.Sort((a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind)
            : a.Item.Value != b.Item.Value ? a.Item.Value.CompareTo(b.Item.Value)
            : a.Handle.CompareTo(b.Handle));
        return list;
    }

    private static void Add(List<UiValueProviderInfo> list, IEnumerable<UiValueBridge.Reg> regs, bool lines, ModContext? reader,
        (UiValueKind Kind, ItemId Item)? only)
    {
        foreach (var reg in regs)
        {
            if (reg.Public is not { Ok: true } pub || reg.Mod is { Gone: true }) continue;
            if (only is { } o && (reg.Kind != o.Kind || reg.Item.Value != o.Item.Value)) continue;
            list.Add(UiValueProviderInfo.Of(reg, pub.Handle, lines, reader));
        }
    }
}
