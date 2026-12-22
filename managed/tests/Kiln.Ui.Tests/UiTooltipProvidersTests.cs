// SPDX-License-Identifier: MIT
// The read-back of Ui.Tooltip's providers (Kiln 1.0, contract section 5; lane do-get L10): Ui.Tooltip.Providers and
// ProvidersOf say which providers add lines to the game's item detail view or scale its numbers (AddLines, AddInstanceLines,
// AddValues, AddInstanceValues), for which item and place, and whose each is: never the provider. Another mod reads them
// too; the owner reads Mine; a disposed one and an unloaded mod's are not there; Kiln's internal perk rows are not listed; a
// late call reads nothing on any thread; a mod's own thread reads its own; DisplayName names the item as players see it.
using System.Reflection;
using Kiln;
using Kiln.FakeUi;
using Kiln.TestKit;
using Xunit;

namespace UiValuesTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class UiTooltipProvidersTests : IDisposable
{
    private static readonly string[] Rows =
        ["ui.values.detail", "ui.values.tooltip_lines", "ui.tooltip.lines", "ui.tooltip.values", "ui.tooltip.perks", "ui.slots.inspect"];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("l10-ada", "Ada's Tips", 10721);
    private readonly ModContext _bo = NewLoad("l10-bo", "", 10722);

    public UiTooltipProvidersTests()
    {
        FakeUiValues.Install();
        FakeUiValues.Table->Header.Size = (uint)sizeof(UiValuesNative.PerksTable);  // every tooltip slot, Kiln's perk rows too
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(Rows));
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiTooltipNative.ResetForTests();
    }

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        UiTooltipNative.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        Backend.Current = _previous;
        UiValuesNative.ResetForTests();
        FakeUiValues.Free();
    }

    private static ModContext NewLoad(string id, string name, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static UiTooltipLines Lines(in UiValueContext c, in UiItemView v) => UiTooltipLines.None;
    private static UiTooltipScale Scale(in UiValueContext c, in UiItemView v) => UiTooltipScale.None;
    private static bool Perks(in UiItemView item, ref uint mask, Span<uint> perks) => false;

    [Fact]
    public void EachProviderReadsBackWithItsItemPlaceAndWhoseItIsAndNoCode()
    {
        var lines = As(_ada, () => Ui.Tooltip.AddLines(new ItemId(7), Lines, TooltipPlace.AfterStats));
        As(_ada, () => Ui.Tooltip.AddValues(new ItemId(7), Scale));
        As(_bo, () => Ui.Tooltip.AddInstanceLines(Lines));
        As(_bo, () => Ui.Tooltip.AddInstanceValues(new ItemId(8), Scale));
        As(null, () => Ui.Tooltip.AddLines(new ItemId(9), Lines));                      // Kiln's own: no mod
        As(null, () => UiTooltipNative.RegisterPerks(Perks));                            // Kiln-internal rows: not a provider of Ui.Tooltip

        var all = As(_ada, () => Ui.Tooltip.Providers);
        Assert.Equal(5, all.Count);
        Assert.Equal(all.OrderBy(p => p.Item.Value).ThenBy(p => p.Handle), all);       // item, handle
        var seven = ItemNames.Of(new ItemId(7)).Name;
        var own = Assert.Single(all, p => p.Item == new ItemId(7) && p.Kind == UiTooltipProviderKind.Lines);
        // the item's provider names the item as players see it (the Items.DisplayName chain), never by its id
        Assert.Equal(("l10-ada", true, false, TooltipPlace.AfterStats, lines.Handle, "Ada's Tips: item detail lines of " + seven + ", after the stats"),
            (own.Mod, own.Mine, own.Instance, own.Place, own.Handle, own.DisplayName));
        var factor = Assert.Single(all, p => p.Item == new ItemId(7) && p.Kind == UiTooltipProviderKind.Values);
        Assert.Equal((TooltipPlace.End, "Ada's Tips: item detail stat factor of " + seven), (factor.Place, factor.DisplayName));
        var every = Assert.Single(all, p => p.Item.Value == 0);
        Assert.Equal(("l10-bo", false, true, UiTooltipProviderKind.Lines, "l10-bo: item detail lines, for the exact item"),
            (every.Mod, every.Mine, every.Instance, every.Kind, every.DisplayName));  // no name: the id
        Assert.Equal("l10-bo: item detail stat factor of " + ItemNames.Of(new ItemId(8)).Name + ", for the exact item",
            Assert.Single(all, p => p.Item == new ItemId(8)).DisplayName);
        var kiln = Assert.Single(all, p => p.Item == new ItemId(9));
        Assert.Equal(((string?)null, false, "Kiln: item detail lines of " + ItemNames.Of(new ItemId(9)).Name), (kiln.Mod, kiln.Mine, kiln.DisplayName));
        Assert.All(all, p => Assert.DoesNotContain(" of item ", p.DisplayName, StringComparison.Ordinal));

        Assert.True(Assert.Single(As(_bo, () => Ui.Tooltip.Providers), p => p.Item.Value == 0).Mine);  // the owner reads Mine
        Assert.Equal(2, As(_bo, () => Ui.Tooltip.ProvidersOf(new ItemId(7))).Count);                // the lines and the factor
        Assert.Single(As(_bo, () => Ui.Tooltip.ProvidersOf(default)));                               // the every-item one
        Assert.Empty(As(_bo, () => Ui.Tooltip.ProvidersOf(new ItemId(10))));                         // that item has none
        Assert.Empty(As(_bo, () => Ui.Values.Providers));                                            // Ui.Values' own list is apart
    }

    [Fact]
    public void ADisposedOrUnloadedModsProviderIsNotThere()
    {
        var lines = As(_ada, () => Ui.Tooltip.AddLines(new ItemId(7), Lines));
        As(_ada, () => Ui.Tooltip.AddValues(Scale));
        As(_bo, () => Ui.Tooltip.AddValues(new ItemId(7), Scale));
        Assert.Equal(3, As(_bo, () => Ui.Tooltip.Providers).Count);

        lines.Dispose();
        Assert.DoesNotContain(As(_bo, () => Ui.Tooltip.Providers), p => p.Kind == UiTooltipProviderKind.Lines);
        _ada.Retire();
        Assert.DoesNotContain(As(_bo, () => Ui.Tooltip.Providers), p => p.Mod == "l10-ada");
        Assert.Equal("l10-bo", Assert.Single(As(_bo, () => Ui.Tooltip.Providers)).Mod);
    }

    [Fact]
    public void ALateCallReadsNothing()
    {
        As(_bo, () => Ui.Tooltip.AddLines(new ItemId(7), Lines));
        As(_bo, () => Ui.Tooltip.AddValues(new ItemId(7), Scale));
        var counts = new List<int>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (counts)
            {
                counts.Add(Ui.Tooltip.Providers.Count);
                counts.Add(Ui.Tooltip.ProvidersOf(new ItemId(7)).Count);
            }
        }, () => As(_bo, () => Ui.Tooltip.Providers.Count), refused: static _ => false);

        Assert.Equal(new int[3 * 2], counts);                                // on the tick, on a worker, under its flow: none
        Assert.Equal(2, As(_bo, () => Ui.Tooltip.Providers).Count);
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its providers Mine.
    [Fact]
    public void AModsOwnThreadReadsItsOwnProvidersMine()
    {
        As(_ada, () => Ui.Tooltip.AddValues(new ItemId(7), Scale));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("ui-tooltip-provider-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(UiTooltipProviderBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(UiTooltipProviderBareThreadReads).FullName!)!.GetMethod(nameof(UiTooltipProviderBareThreadReads.Of))!;

            Assert.True(Assert.Single((IReadOnlyList<UiTooltipProviderInfo>)read.Invoke(null, [7u])!).Mine);
            Assert.False(Assert.Single(UiTooltipProviderBareThreadReads.Of(7)).Mine);  // the same code in no mod's load context

            _ada.Retire();                                                         // its thread outlives it: a late call
            As(_bo, () => Ui.Tooltip.AddValues(new ItemId(7), Scale));
            Assert.Empty((IReadOnlyList<UiTooltipProviderInfo>)read.Invoke(null, [7u])!);
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void TheRecordHoldsNoCodeAndTheReadsAreNotInlined()
    {
        Assert.All(typeof(UiTooltipProviderInfo).GetProperties(), p =>
            Assert.False(typeof(Delegate).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(ModContext) || p.PropertyType == typeof(UiValueRegistration), p.Name));
        Assert.Equal("Kiln", new UiTooltipProviderInfo().DisplayName);
        Assert.Equal("Kiln", new UiTooltipProviderInfo { DisplayName = "" }.DisplayName);
        Assert.Equal("Kiln", new UiTooltipProviderInfo { DisplayName = null! }.DisplayName);
        foreach (var name in new[] { "get_Providers", "ProvidersOf" })
            Assert.True(typeof(Ui.Tooltip).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
    }
}

/// <summary>Ui.Tooltip's read on a thread of its own with nothing flowed to it. <see cref="UiTooltipProvidersTests"/> also
/// loads this assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class UiTooltipProviderBareThreadReads
{
    public static IReadOnlyList<UiTooltipProviderInfo> Of(uint item)
    {
        IReadOnlyList<UiTooltipProviderInfo> seen = [];
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Ui.Tooltip.ProvidersOf(new ItemId(item)));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
