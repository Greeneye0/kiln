// SPDX-License-Identifier: MIT
// The player's bars in the HUD layout file, without a game: the "bars" section of _hud-layout.json (BarsJson, HudLayouts: round
// trip, a file without it, a file with a section nobody knows, a bad value dropping only its field), the edits (BarsOps) and the
// call's arguments (BarsNativePlan).
using System.Text.Json;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudBarsTests;

public sealed class BarsLayoutTests
{
    private static BarsLayout Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return BarsJson.Read(doc.RootElement);
    }

    private static string Write(BarsLayout l)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            BarsJson.Write(w, l);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static readonly BarsLayout Full = new(
        new BarEdit(12, -30.5f, true, 0xAA0000FF, 0x110000, null, 0x00FF0000, 0x00FF00AA),
        new BarEdit(Fill: 0x2060C000),
        new BarEdit(Dx: 0, Dy: 4, Hidden: false),
        new BarOrder(HudBar.Stamina, HudBar.Health, HudBar.Mana), 0x10203040, true);

    [Fact]
    public void ALayoutWritesAndReadsBackAsItWas()
    {
        var json = Write(Full);
        Assert.Contains("\"bars\"", json);
        Assert.Equal(Full, Read(JsonDocument.Parse(json).RootElement.GetProperty("bars").GetRawText()));
    }

    [Fact]
    public void OnlyWhatIsSetIsWrittenAndNothingWhenNothingIs()
    {
        Assert.Equal("{}", Write(BarsLayout.None));
        var json = Write(BarsLayout.None with { Health = new BarEdit(Hidden: true) });
        Assert.Equal("""{"bars":{"health":{"hidden":true}}}""", json);
        var colours = Write(BarsLayout.None with { Mana = new BarEdit(Fill: 0x336699_00, Heal: 0x33669980), Panel = 0x0A0B0C00 });
        Assert.Equal("""{"bars":{"mana":{"fill":"#336699","heal":"#33669980"},"panel":"#0a0b0c"}}""", colours);
    }

    [Fact]
    public void ABadValueDropsThatFieldAndKeepsTheRest()
    {
        var l = Read("""
            {"health":{"dx":"far","dy":4001,"hidden":"yes","fill":"red","empty":"#12345","fillEnd":"#a1b2c3","damage":"#ABCDEF99","heal":7,"x":1},
             "mana":[1,2],"stamina":{"dx":-4000,"dy":NaN2},"order":["mana","mana","health"],"panel":5,"statusUp":"up","extra":{"a":1}}
            """.Replace("NaN2", "1e999"));
        Assert.Equal(new BarEdit(FillEnd: 0xA1B2C300, Damage: 0xABCDEF99), l.Health);
        Assert.Equal(BarEdit.None, l.Mana);
        Assert.Equal(new BarEdit(Dx: -4000), l.Stamina);
        Assert.Null(l.Order);
        Assert.Null(l.Panel);
        Assert.Null(l.StatusUp);
    }

    [Fact]
    public void AnOrderNeedsTheThreeBarsOnceEach()
    {
        Assert.Equal(new BarOrder(HudBar.Mana, HudBar.Stamina, HudBar.Health), Read("""{"order":["mana","stamina","health"]}""").Order);
        Assert.Null(Read("""{"order":["mana","stamina"]}""").Order);
        Assert.Null(Read("""{"order":["mana","stamina","focus"]}""").Order);
        Assert.Null(Read("""{"order":"health"}""").Order);
    }

    [Fact]
    public void ASectionThatIsNotAnObjectIsNoBars()
    {
        Assert.True(Read("[]").IsEmpty);
        Assert.True(Read("5").IsEmpty);
        Assert.True(Read("null").IsEmpty);
    }

    [Fact]
    public void AnInvalidUnicodeEscapeInOneBarsFieldDropsOnlyThatFieldAndKeepsSubsequentFields()
    {
        var l = Read("""{"panel":"\uD800","order":["mana","\uD800","health"],"health":{"dx":14},"statusUp":true}""");
        Assert.Null(l.Panel);
        Assert.Null(l.Order);
        Assert.Equal(new BarEdit(Dx: 14), l.Health);
        Assert.True(l.StatusUp);
    }

    [Fact]
    public void NegativeZeroOffsetsNormalizeToPositiveZero()
    {
        var fromJson = Read("""{"health":{"dx":-0.0,"dy":5}}""");
        Assert.False(float.IsNegative(fromJson.Health.Dx!.Value));
        var fromOps = BarsOps.Move(BarsLayout.None, HudBar.Health, -0.1f, 5);
        Assert.False(float.IsNegative(fromOps.Health.Dx!.Value));
        Assert.DoesNotContain("-0", Write(fromOps));
    }

    [Theory]
    [InlineData("#ff8000", 0xFF800000u)]
    [InlineData("#FF8000", 0xFF800000u)]
    [InlineData("#ff8000cc", 0xFF8000CCu)]
    [InlineData("#00000000", 0u)]
    public void ColoursParseWithOrWithoutAlpha(string text, uint rgba) => Assert.Equal(rgba, BarColors.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ff8000")]
    [InlineData("#ff80")]
    [InlineData("#ff80000")]
    [InlineData("#gg8000")]
    [InlineData("#ff8000cc00")]
    [InlineData("#+f8000")]
    [InlineData("#ff 000")]
    public void AnythingElseIsNotAColour(string? text) => Assert.Null(BarColors.Parse(text));

    [Fact]
    public void ColoursFormatInLowerCaseWithoutAlphaWhenItIsTheGames()
    {
        Assert.Equal("#ff8000", BarColors.Format(0xFF800000));
        Assert.Equal("#ff8000cc", BarColors.Format(0xFF8000CC));
        Assert.Equal("#000001", BarColors.Format(0x00000100));
    }

    [Fact]
    public void ThePickerKeepsTheAlphaTheColourHadAndFullAlphaIsNeverWritten()
    {
        var c = BarColors.ToColor(0x11223380);
        Assert.Equal((17, 34, 51, 255), (c.R, c.G, c.B, c.A));
        Assert.Equal(0x44556680u, BarColors.From(new Color(0x44, 0x55, 0x66, 255), 0x11223380));
        Assert.Equal(0x44556600u, BarColors.From(new Color(0x44, 0x55, 0x66, 255), null));
    }
}

public sealed class BarsOpsTests
{
    private static readonly BarsLayout L0 = BarsLayout.None;

    [Fact]
    public void MovingSetsBothOffsetsAndZeroZeroUnsetsThem()
    {
        var l = BarsOps.Move(L0, HudBar.Mana, 12.4f, -7);
        Assert.Equal(new BarEdit(Dx: 12, Dy: -7), l.Mana);
        Assert.Equal(BarEdit.None, BarsOps.Move(l, HudBar.Mana, 0, 0).Mana);
        Assert.Equal(new BarEdit(Hidden: true), BarsOps.Move(BarsOps.SetHidden(l, HudBar.Mana, true), HudBar.Mana, 0, 0).Mana);
    }

    [Fact]
    public void AnOffsetStaysWithinWhatTheGameTakes()
    {
        Assert.Equal(4000, BarsOps.Move(L0, HudBar.Health, 9999, 0).Health.X);
        Assert.Equal(-4000, BarsOps.Move(L0, HudBar.Health, 0, -9999).Health.Y);
        Assert.Equal(BarEdit.None, BarsOps.Move(L0, HudBar.Health, float.NaN, float.PositiveInfinity).Health);
    }

    [Fact]
    public void HidingAndShowingLeavesNoFalseBehind()
    {
        var l = BarsOps.SetHidden(L0, HudBar.Health, true);
        Assert.True(l.Health.Hidden);
        Assert.True(BarsOps.SetHidden(l, HudBar.Health, false).IsEmpty);
    }

    [Fact]
    public void ColoursAreSetAndClearedBySlot()
    {
        var l = BarsOps.SetColor(L0, HudBar.Stamina, BarColorSlot.FillEnd, 0x01020300);
        Assert.Equal(0x01020300u, l.Stamina.FillEnd);
        Assert.Equal(1, l.Stamina.ColorCount);
        Assert.True(BarsOps.SetColor(l, HudBar.Stamina, BarColorSlot.FillEnd, null).IsEmpty);
    }

    [Fact]
    public void TheOrderMovesOnePlaceAndTheGamesOrderIsNotStored()
    {
        var l = BarsOps.MoveInOrder(L0, HudBar.Stamina, -1);
        Assert.Equal(new BarOrder(HudBar.Health, HudBar.Stamina, HudBar.Mana), l.Order);
        Assert.Equal(1, l.EffectiveOrder.PlaceOf(HudBar.Stamina));
        Assert.True(BarsOps.IsReordered(l, HudBar.Stamina));
        Assert.True(BarsOps.IsReordered(l, HudBar.Mana));
        Assert.False(BarsOps.IsReordered(l, HudBar.Health));
        Assert.Null(BarsOps.MoveInOrder(l, HudBar.Mana, -1).Order);  // back to 0, 1, 2
        Assert.Null(BarsOps.MoveInOrder(L0, HudBar.Health, -1).Order);  // already on top
        Assert.Null(BarsOps.MoveInOrder(L0, HudBar.Stamina, 1).Order);  // already at the bottom
    }

    [Fact]
    public void TheStatusListIsEitherUpwardOrTheGames()
    {
        Assert.True(BarsOps.SetStatusUp(L0, true).StatusUp);
        Assert.Null(BarsOps.SetStatusUp(BarsOps.SetStatusUp(L0, true), false).StatusUp);
    }

    [Fact]
    public void ResetsLeaveTheOtherBarsAndTheOrderAlone()
    {
        var l = BarsOps.MoveInOrder(BarsOps.Move(BarsOps.Move(L0, HudBar.Health, 3, 4), HudBar.Mana, 1, 1), HudBar.Mana, -1);
        var r = BarsOps.ResetBar(l, HudBar.Health);
        Assert.Equal(BarEdit.None, r.Health);
        Assert.Equal(l.Mana, r.Mana);
        Assert.Equal(l.Order, r.Order);
        Assert.True(BarsOps.ResetAll(l).IsEmpty);
        Assert.False(BarsOps.IsEdited(r, HudBar.Health));
        Assert.True(BarsOps.IsEdited(r, HudBar.Mana));
    }
}

public sealed class BarsNativePlanTests
{
    [Fact]
    public void NothingSetIsTheCallThatDropsKilnsSet()
    {
        var p = BarsNativePlan.Of(BarsLayout.None);
        Assert.True(p.IsEmpty);
        Assert.Empty(p.Edits);
        Assert.Null(p.Layout);
    }

    [Fact]
    public void ARowCarriesOnlyTheFlagsOfWhatIsSet()
    {
        var l = BarsLayout.None with
        {
            Health = new BarEdit(5, -6, true, Fill: 0x11223344, Heal: 0x55667700),
            Stamina = new BarEdit(Empty: 0xAABBCC00, FillEnd: 0x01020304, Damage: 0x0A0B0C0D),
        };
        var p = BarsNativePlan.Of(l);
        Assert.Equal(2, p.Edits.Length);
        var h = p.Edits[0];
        Assert.Equal(0u, h.Bar);
        Assert.Equal(BarsNativePlan.PlaceSet | BarsNativePlan.Hidden | BarsNativePlan.FillSet | BarsNativePlan.HealSet, h.Flags);
        Assert.Equal((5f, -6f), (h.Dx, h.Dy));
        Assert.Equal((0x11223344u, 0x55667700u, 0u), (h.Fill, h.Heal, h.Empty));
        var s = p.Edits[1];
        Assert.Equal(2u, s.Bar);
        Assert.Equal(BarsNativePlan.EmptySet | BarsNativePlan.FillEndSet | BarsNativePlan.DamageSet, s.Flags);
        Assert.Equal((0f, 0f), (s.Dx, s.Dy));  // no place word: 0 and clear, as the call wants
        Assert.Null(p.Layout);
    }

    [Fact]
    public void AHiddenFalseIsStillTheOwnersWordForThePlace()
    {
        var p = BarsNativePlan.Of(BarsLayout.None with { Mana = new BarEdit(Hidden: false) });
        Assert.Equal(BarsNativePlan.PlaceSet, p.Edits[0].Flags);
        var move = BarsNativePlan.Of(BarsLayout.None with { Mana = new BarEdit(Dx: 3) });
        Assert.Equal((BarsNativePlan.PlaceSet, 3f, 0f), (move.Edits[0].Flags, move.Edits[0].Dx, move.Edits[0].Dy));
    }

    [Fact]
    public void TheLayoutSaysOrderPanelAndStatusEachWithItsOwnFlag()
    {
        var order = BarsNativePlan.Of(BarsLayout.None with { Order = new BarOrder(HudBar.Mana, HudBar.Stamina, HudBar.Health) });
        Assert.Empty(order.Edits);
        var lo = order.Layout!.Value;
        Assert.Equal(((byte)1, (byte)2, (byte)0, (byte)BarsNativePlan.OrderSet), (lo.Order0, lo.Order1, lo.Order2, lo.Flags));

        var panel = BarsNativePlan.Of(BarsLayout.None with { Panel = 0x10203040 }).Layout!.Value;
        Assert.Equal(((byte)0, (byte)0, (byte)0, (byte)BarsNativePlan.PanelColorSet, 0x10203040u), (panel.Order0, panel.Order1, panel.Order2, panel.Flags, panel.Panel));

        var up = BarsNativePlan.Of(BarsLayout.None with { StatusUp = true }).Layout!.Value;
        Assert.Equal((byte)(BarsNativePlan.StatusSet | BarsNativePlan.StatusUp), up.Flags);
        var down = BarsNativePlan.Of(BarsLayout.None with { StatusUp = false }).Layout!.Value;
        Assert.Equal((byte)BarsNativePlan.StatusSet, down.Flags);  // the game's own direction, said
    }

    [Fact]
    public void TheStructsAreTheSizesTheHeaderAssertsAndTheEditsFlagsAreItsBits()
    {
        Assert.Equal(36, System.Runtime.InteropServices.Marshal.SizeOf<NativeBarEdit>());
        Assert.Equal(8, System.Runtime.InteropServices.Marshal.SizeOf<NativeBarsLayout>());
        Assert.Equal(3, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NativeBarsLayout>(nameof(NativeBarsLayout.Flags)));
        Assert.Equal(8, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NativeBarEdit>(nameof(NativeBarEdit.Dx)));
        Assert.Equal(16, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NativeBarEdit>(nameof(NativeBarEdit.Fill)));
        Assert.Equal(32, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NativeBarEdit>(nameof(NativeBarEdit.Heal)));
        Assert.Equal(new uint[] { 1, 2, 4, 8, 16, 32, 64 }, new uint[]
        {
            BarsNativePlan.Hidden, BarsNativePlan.FillSet, BarsNativePlan.EmptySet, BarsNativePlan.FillEndSet, BarsNativePlan.DamageSet,
            BarsNativePlan.HealSet, BarsNativePlan.PlaceSet,
        });
        Assert.Equal(new uint[] { 1, 2, 4, 8 }, new uint[] { BarsNativePlan.PanelColorSet, BarsNativePlan.StatusUp, BarsNativePlan.OrderSet, BarsNativePlan.StatusSet });
    }
}

[Collection(UiSerial.Name)]
public sealed class BarsFileTests : IDisposable
{
    private readonly string _previous = KilnPaths.Config;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-bars-").FullName;
    private static readonly HudPanelKey A = new("mod", "panel");
    private static readonly HudPanelLayout Panel = new(HudAnchor.BottomRight, -48, -72.25f, 1.75f, true);
    private string FilePath => Path.Combine(_root, HudLayouts.FileName);

    private static readonly BarsLayout Bars = new(new BarEdit(10, 20, true, Fill: 0xFF000000), BarEdit.None, new BarEdit(Heal: 0x00FF0080),
        new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina), 0x20202000, true);

    public BarsFileTests()
    {
        Backend.Current = new FakeUiTable.Backend();
        KilnPaths.Config = _root;
        Restart();
    }

    private static void Restart()
    {
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
    }

    public void Dispose()
    {
        HudLayouts.ResetForTests();
        KilnPaths.Config = _previous == Path.Combine(KilnPaths.Root, "config") ? null! : _previous;
        Backend.Current = _backend;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void BarsSurviveARestartNextToThePanels()
    {
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Panel });
        HudLayouts.WriteBars(Bars);
        HudLayouts.Flush();
        Assert.Contains("\"bars\"", File.ReadAllText(FilePath));
        Restart();
        Assert.Equal(Bars, HudLayouts.ReadBars());
        Assert.Equal(Panel, HudLayouts.Read(A));
    }

    [Fact]
    public void AFileWithoutTheSectionLoadsAndHasNoBars()
    {
        File.WriteAllText(FilePath, """{"version":1,"mods":{"mod":{"panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}}}}""");
        Restart();
        Assert.True(HudLayouts.ReadBars().IsEmpty);
        Assert.Equal(Panel, HudLayouts.Read(A));
    }

    [Fact]
    public void AFileWithASectionNobodyKnowsLoadsAndItsPanelsAndBarsAreRead()
    {
        File.WriteAllText(FilePath, """
            {"version":1,"future":{"x":[1,2,3]},"mods":{"mod":{"panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}}},
             "bars":{"mana":{"dy":9},"newThing":true},"another":"yes"}
            """);
        Restart();
        Assert.Equal(Panel, HudLayouts.Read(A));
        Assert.Equal(BarsLayout.None with { Mana = new BarEdit(Dy: 9) }, HudLayouts.ReadBars());
    }

    [Fact]
    public void ABadBarsValueNeverCostsThePanels()
    {
        File.WriteAllText(FilePath, """
            {"version":1,"mods":{"mod":{"panel":{"anchor":"BottomRight","offsetX":-48,"offsetY":-72.25,"scale":1.75,"hidden":true}}},"bars":"nonsense"}
            """);
        Restart();
        Assert.True(HudLayouts.ReadBars().IsEmpty);
        Assert.Equal(Panel, HudLayouts.Read(A));
        File.WriteAllText(FilePath, """{"version":1,"mods":{},"bars":{"health":{"dx":{"a":1},"fill":"#zzzzzz","hidden":true}}}""");
        Restart();
        Assert.Equal(BarsLayout.None with { Health = new BarEdit(Hidden: true) }, HudLayouts.ReadBars());
    }

    [Fact]
    public void ResettingTheBarsLeavesNoSectionAndKeepsThePanels()
    {
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Panel });
        HudLayouts.WriteBars(Bars);
        HudLayouts.Flush();
        HudLayouts.WriteBars(BarsLayout.None);
        HudLayouts.Flush();
        Assert.DoesNotContain("bars", File.ReadAllText(FilePath));
        Restart();
        Assert.True(HudLayouts.ReadBars().IsEmpty);
        Assert.Equal(Panel, HudLayouts.Read(A));
    }

    [Fact]
    public void AnEditOfPanelsLeavesTheSavedBarsAndAnEditOfBarsLeavesThePanels()
    {
        File.WriteAllText(FilePath, """{"version":1,"mods":{},"bars":{"health":{"dx":5}}}""");
        Restart();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [A] = Panel });
        HudLayouts.Flush();
        Restart();
        Assert.Equal(new BarEdit(Dx: 5), HudLayouts.ReadBars().Health);
        HudLayouts.WriteBars(BarsLayout.None with { Stamina = new BarEdit(Dy: 1) });
        HudLayouts.Flush();
        Restart();
        Assert.Equal(Panel, HudLayouts.Read(A));
        Assert.Equal(new BarEdit(Dy: 1), HudLayouts.ReadBars().Stamina);
    }

    [Fact]
    public void ABarsEditIsInMemoryAtOnceAndOnDiskAfterTheDebounce()
    {
        HudLayouts.WriteBars(Bars);
        Assert.Equal(Bars, HudLayouts.ReadBars());
        Assert.False(File.Exists(FilePath));
        var before = HudLayouts.Revision;
        HudLayouts.WriteBars(Bars with { StatusUp = null });
        Assert.NotEqual(before, HudLayouts.Revision);
        HudLayouts.WriteBars(Bars with { StatusUp = null });  // the same: nothing changes
        Assert.Equal(before + 1, HudLayouts.Revision);
    }

    [Fact]
    public void AProfileSwitchWithUnsavedBarsKeepsThemApartFromTheOtherProfile()
    {
        HudLayouts.WriteBars(Bars);
        var other = Directory.CreateTempSubdirectory("kiln-bars-other-").FullName;
        try
        {
            KilnPaths.Config = other;
            HudLayouts.Load();
            Assert.True(HudLayouts.ReadBars().IsEmpty);
            KilnPaths.Config = _root;
            HudLayouts.Load();
            Assert.Equal(Bars, HudLayouts.ReadBars());
        }
        finally
        {
            KilnPaths.Config = _root;
            HudLayouts.ResetForTests();
            Directory.Delete(other, true);
        }
    }

    [Fact]
    public void ACurrentFileIsWrittenOnlyWithVersionModsAndBarsSoAnOlderKilnReadsItAsItDoesAnyFile()
    {
        HudLayouts.WriteBars(Bars);
        HudLayouts.Flush();
        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Equal(["version", "mods", "bars"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void WriteBarsRejectsNonFiniteOutOfRangeOrNonPermutationLayouts()
    {
        Assert.Throws<ArgumentException>(() => HudLayouts.WriteBars(BarsLayout.None with { Health = new BarEdit(Dx: float.NaN) }));
        Assert.Throws<ArgumentException>(() => HudLayouts.WriteBars(BarsLayout.None with { Health = new BarEdit(Dy: BarsOps.MoveMax + 1) }));
        Assert.Throws<ArgumentException>(() => HudLayouts.WriteBars(BarsLayout.None with { Order = new BarOrder(HudBar.Health, HudBar.Health, HudBar.Mana) }));
    }
}
