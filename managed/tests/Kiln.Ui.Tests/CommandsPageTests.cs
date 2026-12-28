// SPDX-License-Identifier: MIT
// The command browser (PR #169, kiln#44) as a section of the Kiln shell (0.2.0-dev.32.2's redesign, 32.3's rail): Commands
// sits after Server among Kiln's own sections and is on the rail only while the game is in a world (the main menu's rail
// stays the approved six), the shell, not the old page's tab, says when the browser is shown (so a hidden old page never
// asks the server), the "kiln.commands" key opens the shell there, the page's view (the mod picker by name and count, the
// rows, the argument facts) shows no id, Use closes the shell, and how the browser reads the server link (an older Kiln
// server or a vanilla one: "doesn't share its command list", no request ever; a hosted world: the local path). No game.
using Kiln.FakeUi;
using Xunit;


namespace Kiln.CommandsPageTests;

[Collection(UiSerial.Name)]
public sealed class ShellPlaceTests : IDisposable
{
    private readonly Func<bool> _listed = PageCommands.Listed;

    public ShellPlaceTests() => KilnShell.ResetForTests();

    public void Dispose()
    {
        PageCommands.Listed = _listed;
        KilnShell.ResetForTests();
        ModManagerHost.Page.Section = ModManagerSection.Mods;
        ModManagerHost.Page.CancelRequest();
    }

    private static ShellSection[] Rail() => [.. KilnShell.Nav.Order.Where(KilnShell.Nav.IsListed)];

    [Fact]
    public void CommandsIsOneOfKilnsOwnSectionsAfterServerAndOnlyOnTheRailInAWorld()
    {
        Assert.False(ShellNav.IsMod(ShellSection.Commands));
        PageCommands.Listed = () => false;  // the main menu
        KilnShell.SyncListed();
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Server, ShellSection.Conflicts, ShellSection.Tools],
            Rail());
        PageCommands.Listed = () => true;  // hosting or joined
        KilnShell.SyncListed();
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Server, ShellSection.Commands, ShellSection.Conflicts,
            ShellSection.Tools], Rail());
        Assert.Equal("Commands", KilnShell.SectionName(ShellSection.Commands));
    }

    [Fact]
    public void LeavingTheWorldWhileCommandsShowsShowsMods()
    {
        PageCommands.Listed = () => true;
        KilnShell.SyncListed();
        KilnShell.SetForTests(open: true, section: ShellSection.Commands);
        Assert.Equal(ShellSection.Commands, KilnShell.Nav.Section);
        PageCommands.Listed = () => false;
        KilnShell.SyncListed();
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
    }

    [Fact]
    public void TheShellNotTheOldPagesTabSaysWhenTheBrowserIsShown()
    {
        PageCommands.Listed = () => true;
        KilnShell.SyncListed();
        // the old page's section stays Commands after the key opened the menu on a kiln.ui with the shell: no request from it
        ModManagerHost.Page.Section = ModManagerSection.Commands;
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        Assert.False(CommandBrowser.Shown(shell: true, menuOpen: true, pageShown: false));
        KilnShell.SetForTests(open: true, section: ShellSection.Commands);
        Assert.True(CommandBrowser.Shown(shell: true, menuOpen: true, pageShown: false));
        KilnShell.SetForTests(open: false);
        Assert.False(CommandBrowser.Shown(shell: true, menuOpen: false, pageShown: false));
        // an older kiln.ui without the shell: the old page's tab, while its menu is open
        Assert.True(CommandBrowser.Shown(shell: false, menuOpen: true, pageShown: false));
        Assert.True(CommandBrowser.Shown(shell: false, menuOpen: false, pageShown: true));
        Assert.False(CommandBrowser.Shown(shell: false, menuOpen: false, pageShown: false));
        ModManagerHost.Page.Section = ModManagerSection.Server;
        Assert.False(CommandBrowser.Shown(shell: false, menuOpen: true, pageShown: false));
    }

    [Fact]
    public void ANativeCloseStopsTheRetryBeforeTheShellProcessesThatFrame()
    {
        PageCommands.Listed = () => true;
        KilnShell.SyncListed();
        KilnShell.SetForTests(open: true, section: ShellSection.Commands);
        var model = new CommandBrowserModel();
        var peer = new object();
        uint asked = 0;
        uint Ask() => ++asked;
        model.Update(peer, 1, CommandIndexLink.Available,
            CommandBrowser.Shown(shell: true, menuOpen: true, pageShown: false), 0, Ask);
        Assert.Equal(1u, asked);
        // UiEngine updates the browser before KilnShell.Frame: native already closed the menu, Nav still says open.
        model.Update(peer, 1, CommandIndexLink.Available,
            CommandBrowser.Shown(shell: true, menuOpen: false, pageShown: false), 5000, Ask);
        Assert.Equal(1u, asked);
    }

    [Fact]
    public void TheLegacyDrawingCannotReopenTheRequestLifecycleDuringAClosingFrame()
    {
        var backend = Backend.Current;
        var link = CommandBrowser.LinkForTests;
        var ask = CommandBrowser.Ask;
        var take = CommandBrowser.TakeReply;
        var asked = 0;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            CommandBrowser.LinkForTests = () => CommandIndexLink.NoWorld;
            CommandBrowser.Update(false);
            CommandBrowser.LinkForTests = () => CommandIndexLink.Available;
            CommandBrowser.Ask = () => { asked++; return (uint)asked; };
            CommandBrowser.TakeReply = () => null;
            CommandBrowser.Update(false);  // UiEngine's closed-menu gate, before the shell draws its closing motion
            ShellLegacyPages.For(ShellSection.Commands).Draw(new UiDraw(), new ShellPageContext(new ShellNav()));
            Assert.Equal(0, asked);
        }
        finally
        {
            CommandBrowser.LinkForTests = () => CommandIndexLink.NoWorld;
            CommandBrowser.Update(false);
            CommandBrowser.LinkForTests = link;
            CommandBrowser.Ask = ask;
            CommandBrowser.TakeReply = take;
            UiNative.ResetForTests();
            FakeUiTable.Free();
            Backend.Current = backend;
        }
    }

    [Fact]
    public void TheKeyOpensTheShellOnCommandsAndTheOldPageOnItsTab()
    {
        CommandBrowser.OpenMenu();
        Assert.Equal((ShellSection.Commands, (string?)null), KilnShell.PendingForTests);
        Assert.Equal(ModManagerSection.Commands, ModManagerHost.Page.Section);
        // in a world the request lands on Commands; in the main menu (not on the rail) the menu stays where it was
        PageCommands.Listed = () => true;
        KilnShell.SyncListed();
        KilnShell.SetForTests(open: true, section: ShellSection.Keys);
        CommandBrowser.OpenMenu();
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Commands, KilnShell.Nav.Section);
        PageCommands.Listed = () => false;
        KilnShell.SyncListed();
        CommandBrowser.OpenMenu();
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
    }

    [Fact]
    public void TheRedesignsPageDrawsTheSectionAndTodaysBrowserIsItsFallback()
    {
        Assert.IsType<PageCommands>(KilnShell.Provided(ShellSection.Commands));
        Assert.Equal(ShellSection.Commands, KilnShell.PageFor(ShellSection.Commands).Section);
        var legacy = ShellLegacyPages.For(ShellSection.Commands);
        Assert.Equal(ShellSection.Commands, legacy.Section);
        var page = new PageCommands();
        var ctx = new ShellPageContext(new ShellNav());
        Assert.Equal(0, page.Badge);
        Assert.False(page.Open("anything", ctx));
        Assert.False(page.Back(ctx));  // nothing of its own to unwind: the shell goes on
    }

    [Fact]
    public void UseHoldsTheLiteralWordsAndClosesTheShellWithoutOpeningChat()
    {
        try
        {
            var nav = new ShellNav();
            var ctx = new ShellPageContext(nav);
            ctx.BeginFrame(ShellEntry.None);
            Assert.False(PageCommands.Use(ctx, "/", "zone create <name>", completion: false));  // completion off: nothing held
            Assert.False(ctx.CloseRequested);
            Assert.False(CommandBrowser.Pending.Active);
            Assert.False(PageCommands.Use(ctx, "/", "<name>", completion: true));  // nothing literal to hold
            Assert.False(ctx.CloseRequested);
            Assert.True(PageCommands.Use(ctx, "/", "zone create <name>", completion: true));
            Assert.True(ctx.CloseRequested);
            Assert.True(CommandBrowser.Pending.Active);
            Assert.Equal("/zone create ", CommandBrowser.Pending.Take(Environment.TickCount64, true, true, false, ""));
        }
        finally { CommandBrowser.Pending.Clear(); }
    }
}

public sealed class ViewTests
{
    private static readonly CommandIndexEntry Zone = new("zone", ["area"], "Create a region", "garden.internal.id", "Garden Tools",
        ["zone create <name>", "zone delete <name>"],
        [new("name", "word", "The region's name", 0, "", []), new("shape", "one of", "", 1, "sphere", ["sphere", "box"])]);
    private static readonly CommandIndexEntry Heal = new("heal", [], "Heal a player", "health.internal.id", "Health Tools", ["heal [amount]"],
        [new("amount", "whole number 1..1000", "", 1, "10", [])]);
    private static readonly CommandIndexEntry Help = new("help", [], "Lists commands", "kiln", "Kiln", ["help [command]"], []);
    private static CommandIndexReply Reply() => new(3, false, "/", [Heal, Help, Zone]);

    [Fact]
    public void TheModPickerNamesModsAndCountsAndNeverAnId()
    {
        var v = new CommandsView();
        Assert.True(v.Update(Reply(), null, ""));
        Assert.Equal(["All (3)", "Garden Tools (1)", "Health Tools (1)", "Kiln (1)"], v.Choices);
        Assert.Equal(["heal", "help", "zone"], v.Rows.Select(r => r.Name));
        Assert.Equal(0, v.ModIndex(null));
        Assert.Equal(2, v.ModIndex("health.internal.id"));
        Assert.Equal("garden.internal.id", v.ModAt(1));
        Assert.Null(v.ModAt(0));
        Assert.Null(v.ModAt(9));
        Assert.Equal(0, v.ModIndex("a.mod.that.left"));
        foreach (var text in v.Choices.Concat(v.Rows.Select(r => CommandsView.RowTitle(r, "/") + " " + r.Description)))
            Assert.DoesNotContain("internal.id", text);
    }

    [Fact]
    public void RowsFollowThePickerAndTheSearchAndTheViewIsMadeOnlyWhenTheyChange()
    {
        var v = new CommandsView();
        var reply = Reply();
        v.Update(reply, "garden.internal.id", "");
        Assert.Equal(["zone"], v.Rows.Select(r => r.Name));
        Assert.False(v.Update(reply, "garden.internal.id", ""));  // nothing changed: no new arrays this frame
        v.Update(reply, null, "player");
        Assert.Equal(["heal"], v.Rows.Select(r => r.Name));
        v.Update(reply, null, "area");  // an alias
        Assert.Equal(["zone"], v.Rows.Select(r => r.Name));
        Assert.Equal(0, v.IndexOf("zone"));
        Assert.Equal(-1, v.IndexOf("heal"));
        v.Update(null, null, "");
        Assert.Empty(v.Rows);
        Assert.Equal(["All (0)"], v.Choices);
        Assert.Equal("/zone", CommandsView.RowTitle(Zone, "/"));
    }

    [Fact]
    public void PicksFollowTheAnswerAndWaitWhileARefreshIsOut()
    {
        var v = new CommandsView();
        string? mod = "garden.internal.id", selected = null;
        v.Pick(Reply(), ref mod, "", ref selected);
        Assert.Equal(("garden.internal.id", "zone"), (mod, selected));  // the mod's first command
        selected = "zone";
        // Refresh asked again: no list until the answer, the picks wait for it
        v.Pick(null, ref mod, "", ref selected);
        Assert.Equal(("garden.internal.id", "zone"), (mod, selected));
        Assert.Empty(v.Rows);
        v.Pick(Reply(), ref mod, "", ref selected);
        Assert.Equal(("garden.internal.id", "zone"), (mod, selected));
        // an answer without that mod (it unloaded on the server): All, and the first row
        var without = new CommandIndexReply(4, false, "/", [Heal, Help]);
        v.Pick(without, ref mod, "", ref selected);
        Assert.Equal(((string?)null, "heal"), (mod, selected));
    }

    [Fact]
    public void ArgumentsReadAsFactsWithTheirChoicesApart()
    {
        Assert.Equal("<name> word", CommandsView.Facts(Zone.Arguments[0]));
        // a choice: its values are chips, never a sentence; optional and its default
        Assert.Equal("<shape> Choice · Optional · Default: sphere", CommandsView.Facts(Zone.Arguments[1]));
        Assert.Equal("<amount> whole number 1..1000 · Optional · Default: 10", CommandsView.Facts(Heal.Arguments[0]));
        var greedy = new CommandIndexArgument("text", "text to the end of the line", "", 2, "", []);
        Assert.Equal("<text> text to the end of the line", CommandsView.Facts(greedy));  // said once, whatever its case
    }
}

public sealed class LinkTests
{
    [Fact]
    public void NoWorldHostedAndJoinedServersAreReadFromTheLinkAlone()
    {
        Assert.Equal(CommandIndexLink.NoWorld, CommandBrowser.LinkOf(false, false, false, null, false));
        // a hosted world: the local path (answered on the server tick for the local player), no channel needed
        Assert.Equal(CommandIndexLink.Available, CommandBrowser.LinkOf(true, true, true, null, false));
        Assert.Equal(CommandIndexLink.Connecting, CommandBrowser.LinkOf(true, true, false, null, false));
        // a Kiln server with the channel
        Assert.Equal(CommandIndexLink.Available, CommandBrowser.LinkOf(true, false, false, NetPeerState.Ready, true));
        Assert.Equal(CommandIndexLink.Connecting, CommandBrowser.LinkOf(true, false, false, NetPeerState.Connecting, false));
        // an older Kiln (no kiln:commands), a vanilla server, a refused handshake, no Kiln link at all: unsupported
        Assert.Equal(CommandIndexLink.Unsupported, CommandBrowser.LinkOf(true, false, false, NetPeerState.Ready, false));
        Assert.Equal(CommandIndexLink.Unsupported, CommandBrowser.LinkOf(true, false, false, NetPeerState.Vanilla, false));
        Assert.Equal(CommandIndexLink.Unsupported, CommandBrowser.LinkOf(true, false, false, NetPeerState.Rejected, false));
        Assert.Equal(CommandIndexLink.Unsupported, CommandBrowser.LinkOf(true, false, false, null, false));
    }

    [Fact]
    public void AServerWithoutTheListIsSaidAtOnceAndNeverAsked()
    {
        var model = new CommandBrowserModel();
        var peer = new object();
        var asked = 0;
        uint Ask() { asked++; return (uint)asked; }
        // ten minutes of frames on an older or vanilla server, opening and closing the section, Refresh pressed
        for (long now = 0; now < 600_000; now += 16)
        {
            model.Update(peer, 1, CommandIndexLink.Unsupported, open: now / 5000 % 2 == 0, now, Ask);
            model.Refresh(now, Ask);
            Assert.False(model.CanRefresh(now));
        }
        Assert.Equal(0, asked);
        Assert.Equal(CommandIndexStatus.Unsupported, model.Status);
        Assert.Equal(0u, model.Waiting);
        Assert.Equal("This server doesn't share its command list; /help still works", KilnText.T(CommandBrowserModel.EmptyKey(model.Status)));
    }

    [Fact]
    public void AJoinThatEndsOnAServerWithoutTheListStopsWaitingAndSendsNothing()
    {
        var model = new CommandBrowserModel();
        var peer = new object();
        var asked = 0;
        uint Ask() { asked++; return 1; }
        model.Update(peer, 1, CommandIndexLink.Connecting, true, 0, Ask);
        Assert.Equal(CommandIndexStatus.Waiting, model.Status);
        model.Update(peer, 1, CommandIndexLink.Connecting, true, 20_000, Ask);  // a slow handshake: still nothing asked
        model.Update(peer, 1, CommandIndexLink.Unsupported, true, 20_016, Ask);
        Assert.Equal(CommandIndexStatus.Unsupported, model.Status);
        model.Update(peer, 1, CommandIndexLink.Unsupported, true, 60_000, Ask);
        Assert.Equal(0, asked);
    }
}
