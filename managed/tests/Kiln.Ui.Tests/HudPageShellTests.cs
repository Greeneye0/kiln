// SPDX-License-Identifier: MIT
// The HUD page as a section of the Kiln shell (PageHud.cs, ShellNav.cs, KilnShell.cs): after Keys on the rail, listed only while the
// game is in a world, a page of its own with today's note as its fallback, mods' sections after it, and the key binding the arrange
// mode registers. No game.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudPageShellTests;

[Collection(UiSerial.Name)]
public sealed class ShellPlaceTests : IDisposable
{
    private readonly Func<bool> _listed = PageHud.Listed, _commands = PageCommands.Listed;

    public ShellPlaceTests() => KilnShell.ResetForTests();

    public void Dispose()
    {
        (PageHud.Listed, PageCommands.Listed) = (_listed, _commands);
        KilnShell.ResetForTests();
    }

    private static ShellSection[] Rail() => [.. KilnShell.Nav.Order.Where(KilnShell.Nav.IsListed)];

    [Fact]
    public void HudIsOneOfKilnsOwnSectionsAfterKeysAndOnlyOnTheRailInAWorld()
    {
        Assert.False(ShellNav.IsMod(ShellSection.Hud));
        Assert.Equal(8, ShellNav.Count);
        PageHud.Listed = () => false;  // the main menu
        PageCommands.Listed = () => false;
        KilnShell.SyncListed();
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Server, ShellSection.Conflicts, ShellSection.Tools], Rail());
        PageHud.Listed = () => true;  // in a world
        KilnShell.SyncListed();
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Conflicts,
            ShellSection.Tools], Rail());
        PageCommands.Listed = () => true;
        KilnShell.SyncListed();
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Commands,
            ShellSection.Conflicts, ShellSection.Tools], Rail());
        Assert.Equal("HUD", KilnShell.SectionName(ShellSection.Hud));
    }

    [Fact]
    public void LeavingTheWorldWhileTheHudPageShowsShowsMods()
    {
        PageHud.Listed = () => true;
        KilnShell.SyncListed();
        KilnShell.SetForTests(open: true, section: ShellSection.Hud);
        Assert.Equal(ShellSection.Hud, KilnShell.Nav.Section);
        PageHud.Listed = () => false;
        KilnShell.SyncListed();
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
    }

    [Fact]
    public void ALocalOpenCannotLandOnTheHudPageOutsideAWorld()
    {
        var n = new ShellNav();
        n.Open(ShellSection.Hud);
        Assert.Equal(ShellSection.Mods, n.Section);  // not listed: the open stays where it was
        n.SetListed(ShellSection.Hud, true);
        Assert.True(n.Go(ShellSection.Hud));
        Assert.True(n.Step(1));
        Assert.Equal(ShellSection.Server, n.Section);
        Assert.True(n.Step(-1));
        Assert.Equal(ShellSection.Hud, n.Section);
    }

    [Fact]
    public void TheHudPageIsKilnsOwnWithTodaysNoteAsItsFallbackAndTheModsSlotsStartAfterIt()
    {
        Assert.IsType<PageHud>(KilnShell.Provided(ShellSection.Hud));
        Assert.Equal(ShellSection.Hud, KilnShell.PageFor(ShellSection.Hud).Section);
        var legacy = ShellLegacyPages.For(ShellSection.Hud);
        Assert.Equal(ShellSection.Hud, legacy.Section);
        Assert.IsType<ShellLegacyPage>(legacy);
        Assert.Equal((ShellSection)8, (ShellSection)ShellNav.Count);
        Assert.True(ShellNav.IsMod((ShellSection)8));
        Assert.Equal(0, KilnShell.Provided(ShellSection.Hud)!.Badge);
    }

    [Fact]
    public void KilnsSettingsHaveAButtonThatOpensTheHudPageOnlyWhereItIsListed()
    {
        // outside a world: disabled with the reason, and a click navigates nowhere
        var outside = PageSettings.HudButton(listed: false);
        Assert.False(outside.Enabled);
        Assert.Equal("Start or join a world to arrange the HUD.", outside.Why);
        var ctx = new ShellPageContext(new ShellNav());
        Assert.False(ctx.Nav.IsListed(ShellSection.Hud));
        Assert.False(PageSettings.OpenHud(ctx));
        Assert.Null(ctx.Requested);
        // in a world: enabled, no reason, and the click asks the shell for the HUD section
        var inside = PageSettings.HudButton(listed: true);
        Assert.True(inside.Enabled);
        Assert.Null(inside.Why);
        ctx.Nav.SetListed(ShellSection.Hud, true);
        Assert.True(PageSettings.OpenHud(ctx));
        Assert.Equal(ShellSection.Hud, ctx.Requested!.Value.Section);
        Assert.Equal("Arrange the HUD", KilnText.T("settingspage.hud.button"));
    }

    [Fact]
    public void ItsHintsOfferHideAndArrangeWithTheirLetters()
    {
        var page = new PageHud();
        var ctx = new ShellPageContext(new ShellNav());
        var hints = new ShellHintList();
        page.Hints(hints, ctx);
        // without kiln.ui.widgets (a test) the fallback page gives the hints; with them the page's own
        if (UiWidgets.Available)
        {
            Assert.Contains(hints.Items, h => h.Action == ShellHintAction.Alt && h.Key == "H");
            Assert.Contains(hints.Items, h => h.Action == ShellHintAction.Search && h.Key == "A");
        }
        Assert.False(page.Back(ctx));
        Assert.False(page.Open("anything", ctx));
    }
}

[Collection(UiSerial.Name)]
public sealed class KeyTests
{
    [Fact]
    public void TheArrangeKeyIsKilnsOwnBindingAndUnboundUntilThePlayerSetsOne()
    {
        Assert.Equal("kiln.hud", HudArrange.KeyId);
        Assert.Equal("Arrange the HUD", KilnText.T("hudarrange.key"));
        // the binding exists once Kiln.Ui started (UiEngine.EnsureStarted); in a test the name is empty without it
        if (KeyBindings.Find(HudArrange.KeyId) is { } b)
        {
            Assert.True(b.Default.IsNone);
            Assert.Equal("Arrange the HUD", b.Description);
        }
        else Assert.Equal("", HudArrange.KeyName());
    }

    [Fact]
    public void TheArrangeKeyFormatsForTheActiveDeviceWithoutRawPadPrefixes()
    {
        Assert.Equal("", HudArrange.FormatKey(KeySlots.None, gamepad: false));
        Assert.Equal("", HudArrange.FormatKey(KeySlots.None, gamepad: true));
        var kb = KeyChord.Parse("F8");
        var pad = KeyChord.Parse("Pad:LB+Y");
        var both = new KeySlots(kb, pad);
        Assert.Equal(KeyLayout.Show(kb), HudArrange.FormatKey(both, gamepad: false));
        Assert.Equal(KeysModel.PadWords(pad), HudArrange.FormatKey(both, gamepad: true));
        Assert.DoesNotContain("Pad:", HudArrange.FormatKey(KeySlots.Of(pad), gamepad: false), StringComparison.Ordinal);
        Assert.Equal(KeysModel.PadWords(pad), HudArrange.FormatKey(KeySlots.Of(pad), gamepad: false));
    }
}
