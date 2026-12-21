// SPDX-License-Identifier: MIT
// The read-back of Ui.Values' providers (Kiln 1.0, contract section 5; lane do-get L9): Ui.Values.Providers and ProvidersOf
// say which providers replace what the game draws (ItemBar, InstanceItemBar, SlotBar, HeldBar, Hud, TooltipLines), for which
// kind and item, and whose each is: never the provider. Another mod reads them too; the owner reads Mine; a disposed or
// refused one and an unloaded mod's are not there; a late call reads nothing; a mod's own thread reads its own.
using System.Reflection;
using Kiln;
using Kiln.FakeUi;
using Kiln.TestKit;
using Xunit;

namespace UiValuesTestSuite;

[Collection(UiSerial.Name)]
public sealed class UiValueProvidersTests : IDisposable
{
    private static readonly string[] AllRows =
        ["ui.values.detail", "ui.values.slot", "ui.values.held", "ui.values.hud", "ui.values.tooltip_lines", "ui.slots.inspect", "ui.gemforge.inspect"];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("l9-ada", "Ada's Bars", 9721);
    private readonly ModContext _bo = NewLoad("l9-bo", "", 9722);

    public UiValueProvidersTests()
    {
        FakeUiValues.Install();
        Backend.Current = new FakeUiValues.Backend(new HashSet<string>(AllRows));
        UiValuesNative.ResetForTests();
        UiValueBridge.ResetForTests();
        UiValueEvents.ResetForTests();
        UiTooltipBridge.ResetForTests();
        UiTooltipBridge.Viewport = () => (1920, 1080, 1);
    }

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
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

    private static UiProviderDecision Pass(in UiValueContext c, in UiItemView v, UiBarValue a) => UiProviderDecision.Pass;
    private static UiTooltipDecision NoLines(in UiValueContext c, in UiItemView v) => UiTooltipDecision.None;

    [Fact]
    public void EachProviderReadsBackWithItsKindItemAndWhoseItIsAndNoCode()
    {
        var bar = As(_ada, () => Ui.Values.ItemBar(new ItemId(7), Pass));
        As(_bo, () => Ui.Values.TooltipLines(new ItemId(7), NoLines));
        As(_bo, () => Ui.Values.InstanceItemBar(new ItemId(8), Pass));
        As(_bo, () => Ui.Values.SlotBar(default, Pass));
        As(_ada, () => Ui.Values.HeldBar(Pass));
        As(_ada, () => Ui.Values.Hud(HudValue.Health, Pass));
        As(null, () => Ui.Values.Hud(HudValue.Mana, Pass));                       // Kiln's own: no mod

        var all = As(_ada, () => Ui.Values.Providers);
        Assert.Equal(7, all.Count);
        Assert.Equal(all.OrderBy(p => p.Kind).ThenBy(p => p.Item.Value).ThenBy(p => p.Handle), all);  // kind, item, handle
        var own = Assert.Single(all, p => p.Kind == UiValueKind.Detail && p.Item == new ItemId(7) && !p.TooltipLines);
        // an item's provider names the item as players see it (the Items.DisplayName chain), never by its id
        var seven = ItemNames.Of(new ItemId(7)).Name;
        Assert.Equal(("l9-ada", true, false, bar.Handle, "Ada's Bars: item detail bar of " + seven),
            (own.Mod, own.Mine, own.Instance, own.Handle, own.DisplayName));
        Assert.All(all, p => Assert.DoesNotContain(" of item ", p.DisplayName, StringComparison.Ordinal));
        var lines = Assert.Single(all, p => p.TooltipLines);
        Assert.Equal(("l9-bo", false, UiValueKind.Detail, "l9-bo: item details lines of " + seven), (lines.Mod, lines.Mine, lines.Kind, lines.DisplayName));
        Assert.Equal("l9-bo: item detail bar of the exact item of " + ItemNames.Of(new ItemId(8)).Name, Assert.Single(all, p => p.Instance).DisplayName);
        Assert.Equal("l9-bo: inventory slot bar", Assert.Single(all, p => p.Kind == UiValueKind.Slot).DisplayName);
        Assert.Equal("Ada's Bars: held item indicator", Assert.Single(all, p => p.Kind == UiValueKind.Held).DisplayName);
        Assert.Equal("Ada's Bars: health on the HUD", Assert.Single(all, p => p.Kind == UiValueKind.Health).DisplayName);
        var kiln = Assert.Single(all, p => p.Kind == UiValueKind.Mana);
        Assert.Equal(((string?)null, false, "Kiln: mana on the HUD"), (kiln.Mod, kiln.Mine, kiln.DisplayName));

        Assert.True(Assert.Single(As(_bo, () => Ui.Values.Providers), p => p.TooltipLines).Mine);  // the owner reads Mine
        Assert.Equal(2, As(_bo, () => Ui.Values.ProvidersOf(UiValueKind.Detail, new ItemId(7))).Count);  // the bar and the lines
        Assert.Single(As(_bo, () => Ui.Values.ProvidersOf(UiValueKind.Health)));
        Assert.Empty(As(_bo, () => Ui.Values.ProvidersOf(UiValueKind.Slot, new ItemId(9))));        // that item has none
        Assert.Empty(As(_bo, () => Ui.Values.ProvidersOf(UiValueKind.Stamina)));
    }

    [Fact]
    public void ADisposedRefusedOrUnloadedModsProviderIsNotThere()
    {
        var bar = As(_ada, () => Ui.Values.ItemBar(new ItemId(7), Pass));
        As(_ada, () => Ui.Values.TooltipLines(new ItemId(7), NoLines));
        As(_bo, () => Ui.Values.SlotBar(new ItemId(7), Pass));
        FakeUiValues.SubscribeOk = 0;                                              // the game refused it: no provider
        Assert.False(As(_bo, () => Ui.Values.ItemBar(new ItemId(9), Pass)).Ok);
        FakeUiValues.SubscribeOk = 1;
        Assert.Equal(3, As(_bo, () => Ui.Values.Providers).Count);

        bar.Dispose();
        Assert.DoesNotContain(As(_bo, () => Ui.Values.Providers), p => p.Kind == UiValueKind.Detail && !p.TooltipLines);
        _ada.Retire();
        Assert.DoesNotContain(As(_bo, () => Ui.Values.Providers), p => p.Mod == "l9-ada");
        Assert.Equal("l9-bo", Assert.Single(As(_bo, () => Ui.Values.Providers)).Mod);
    }

    [Fact]
    public void ALateCallReadsNothing()
    {
        As(_bo, () => Ui.Values.ItemBar(new ItemId(7), Pass));
        As(_bo, () => Ui.Values.TooltipLines(new ItemId(7), NoLines));
        var counts = new List<int>();
        LateCalls.LateCall(_ada, () =>
        {
            lock (counts)
            {
                counts.Add(Ui.Values.Providers.Count);
                counts.Add(Ui.Values.ProvidersOf(UiValueKind.Detail, new ItemId(7)).Count);
            }
        }, () => As(_bo, () => Ui.Values.Providers.Count));

        Assert.Equal(new int[3 * 2], counts);                                // on the tick, on a worker, under its flow: none
        Assert.Equal(2, As(_bo, () => Ui.Values.Providers).Count);
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its providers Mine.
    [Fact]
    public void AModsOwnThreadReadsItsOwnProvidersMine()
    {
        As(_ada, () => Ui.Values.HeldBar(Pass));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("ui-value-provider-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(UiValueProviderBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(UiValueProviderBareThreadReads).FullName!)!.GetMethod(nameof(UiValueProviderBareThreadReads.Held))!;

            Assert.True(Assert.Single((IReadOnlyList<UiValueProviderInfo>)read.Invoke(null, null)!).Mine);
            Assert.False(Assert.Single(UiValueProviderBareThreadReads.Held()).Mine);  // the same code in no mod's load context

            _ada.Retire();                                                         // its thread outlives it: a late call
            As(_bo, () => Ui.Values.HeldBar(Pass));
            Assert.Empty((IReadOnlyList<UiValueProviderInfo>)read.Invoke(null, null)!);
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void TheRecordHoldsNoCodeAndTheReadsAreNotInlined()
    {
        Assert.All(typeof(UiValueProviderInfo).GetProperties(), p =>
            Assert.False(typeof(Delegate).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(ModContext) || p.PropertyType == typeof(UiValueRegistration), p.Name));
        Assert.Equal("Kiln", new UiValueProviderInfo().DisplayName);
        Assert.Equal("Kiln", new UiValueProviderInfo { DisplayName = "" }.DisplayName);
        Assert.Equal("Kiln", new UiValueProviderInfo { DisplayName = null! }.DisplayName);
        foreach (var name in new[] { "get_Providers", "ProvidersOf" })
            Assert.True(typeof(Ui.Values).GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining), name);
    }
}

/// <summary>Ui.Values' read on a thread of its own with nothing flowed to it. <see cref="UiValueProvidersTests"/> also loads this
/// assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class UiValueProviderBareThreadReads
{
    public static IReadOnlyList<UiValueProviderInfo> Held()
    {
        IReadOnlyList<UiValueProviderInfo> seen = [];
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Ui.Values.ProvidersOf(UiValueKind.Held));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
