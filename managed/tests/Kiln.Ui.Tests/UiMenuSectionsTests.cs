// SPDX-License-Identifier: MIT
// A mod's own sections in the Kiln menu's rail (UiMenuSections.cs, 0.2.0-dev.32.3): adding, the per-mod and total caps and the
// refusal's reason, the rail order (after Conflicts, before Tools), Dispose and the mod unloading (the shell back on Mods, the
// page told Hidden), a throwing Draw removing only its section (logged once), Back / Badge / Hints / Open through the page,
// Ui.OpenMenuSection's request, section stepping through the mods' sections. With no section the rail is the six.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the experimental surface under test

namespace Kiln.UiMenuSectionsTests;

// The test assembly's namespace Kiln.Ui hides the class Kiln.Ui here: its public methods through reflection.
internal static class UiApi
{
    private static readonly Type UiType = typeof(UiMenuSection).Assembly.GetType("Kiln.Ui")!;

    private static object? Call(string name, object?[] args)
    {
        try { return UiType.GetMethod(name)!.Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public static UiMenuSectionHandle AddMenuSection(string modId, UiMenuSection section) =>
        (UiMenuSectionHandle)Call("AddMenuSection", [modId, section])!;

    public static bool OpenMenuSection(string modId, string? sectionId = null, string? target = null) =>
        (bool)Call("OpenMenuSection", [modId, sectionId, target])!;
}

[Collection(UiSerial.Name)]
public sealed class MenuSectionTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-menusections-" + Guid.NewGuid().ToString("N"));
    private readonly ModContext _mod;
    private readonly UiDraw _ui = new();

    public MenuSectionTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(_root);
        KilnShell.ResetForTests();
        _mod = HostAccess.CreateContext(new ModInfo("lantern-keeper", "Lantern Keeper", "1.0.0", _root), 0, _root);
    }

    public void Dispose()
    {
        KilnShell.ResetForTests();
        _mod.Retire();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static UiMenuSection Section(string title, string? id = null, int order = 0, Action<UiDraw, UiMenuPageContext>? draw = null) =>
        new() { Id = id, Title = title, Order = order, Draw = draw ?? ((_, _) => { }) };

    // Added as the mod (the tick thread's caller).
    private UiMenuSectionHandle AddAsMod(string modId, UiMenuSection section)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { return UiApi.AddMenuSection(modId, section); }
        finally { HostAccess.Current = previous; }
    }

    private int Logged(string what)
    {
        lock (_backend.Logs) return _backend.Logs.Count(l => l.Contains(what, StringComparison.Ordinal));
    }

    private static ShellSection SlotOf(string modId, string? id = null) => MenuSections.Find(modId, id) ?? throw new InvalidOperationException("no section");

    [Fact]
    public void WithNoSectionTheRailIsTheSix()
    {
        KilnShell.SyncMenuSections();
        // Commands (after Server) is on the rail only in a world (PageCommands.Listed): not in the main menu
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Commands, ShellSection.Conflicts,
            ShellSection.Tools], KilnShell.Nav.Order);
        Assert.False(KilnShell.Nav.IsListed(ShellSection.Commands));
        for (var i = ShellNav.Count; i < ShellNav.Capacity; i++) Assert.False(KilnShell.Nav.IsListed((ShellSection)i));
    }

    [Fact]
    public void AModsTwoSectionsGoBetweenConflictsAndToolsAndAThirdIsRefusedWithItsReason()
    {
        using var overview = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns", "overview"));
        using var map = UiApi.AddMenuSection("lantern-keeper", Section("Lantern map", "map"));
        var third = UiApi.AddMenuSection("lantern-keeper", Section("Lantern log", "log"));
        Assert.True(overview.Added && map.Added);
        Assert.Null(overview.RefusedReason);
        Assert.False(third.Added);
        Assert.Contains("already has 2 sections", third.RefusedReason);
        Assert.Contains("'Lantern log' was not added", third.RefusedReason);
        Assert.Equal(1, Logged("'Lantern log' was not added"));  // kiln.log says it too
        third.Dispose();                                           // a refused section's handle does nothing
        Assert.Equal(2, MenuSections.Of("lantern-keeper").Count);
        KilnShell.SyncMenuSections();
        // (Commands keeps its place after Server, on the rail in a world only)
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Commands, ShellSection.Conflicts,
            SlotOf("lantern-keeper", "overview"), SlotOf("lantern-keeper", "map"), ShellSection.Tools], KilnShell.Nav.Order);
        Assert.Equal("Lantern map", KilnShell.SectionName(SlotOf("lantern-keeper", "map")));
    }

    [Fact]
    public void TheRefusalGoesToTheModsOwnLog()
    {
        using var a = AddAsMod("lantern-keeper", Section("One", "a"));
        using var b = AddAsMod("lantern-keeper", Section("Two", "b"));
        var c = AddAsMod("lantern-keeper", Section("Three", "c"));
        Assert.False(c.Added);
        Assert.Equal(1, Logged("'Three' was not added"));
    }

    [Fact]
    public void OneIdTwiceIsRefusedAndASectionWithoutIdIsMain()
    {
        using var first = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns"));
        var again = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns again"));
        Assert.False(again.Added);
        Assert.Contains("id 'main'", again.RefusedReason);
        Assert.Equal("main", Assert.Single(MenuSections.Of("lantern-keeper")).Id);
        Assert.Throws<ArgumentException>(() => UiApi.AddMenuSection("lantern-keeper", Section(" ", "x")));
        Assert.Throws<ArgumentException>(() => UiApi.AddMenuSection("lantern-keeper", new UiMenuSection { Id = "x", Title = "No page" }));
        Assert.Throws<ArgumentException>(() => UiApi.AddMenuSection(" ", Section("Blank mod")));
    }

    [Fact]
    public void TheRailHoldsSixteenSectionsOfModsAtMost()
    {
        var handles = new List<UiMenuSectionHandle>();
        for (var m = 0; m < MenuSections.Total / MenuSections.PerMod; m++)
            for (var k = 0; k < MenuSections.PerMod; k++)
                handles.Add(UiApi.AddMenuSection($"mod-{m}", Section($"Page {k}", $"p{k}")));
        Assert.All(handles, h => Assert.True(h.Added));
        var full = UiApi.AddMenuSection("one-more", Section("Late"));
        Assert.False(full.Added);
        Assert.Contains("already holds 16 sections", full.RefusedReason);
        handles[3].Dispose();
        Assert.True(UiApi.AddMenuSection("one-more", Section("Late")).Added);  // a freed slot is taken again
        KilnShell.SyncMenuSections();
        Assert.Equal(ShellNav.Count + MenuSections.Total, KilnShell.Nav.Order.Count);
    }

    [Fact]
    public void OrderComesFirstThenTheOrderAdded()
    {
        using var a = UiApi.AddMenuSection("mod-a", Section("A"));
        using var b = UiApi.AddMenuSection("mod-b", Section("B", order: -5));
        using var c = UiApi.AddMenuSection("mod-c", Section("C"));
        Assert.Equal(["B", "A", "C"], MenuSections.All.Select(e => e.Title));
        KilnShell.SyncMenuSections();
        Assert.Equal(SlotOf("mod-b"), KilnShell.Nav.Order[7]);  // after Kiln's own up to Conflicts (HUD and Commands included)
    }

    [Fact]
    public void LbRbAndQeStepThroughTheModsSections()
    {
        using var a = UiApi.AddMenuSection("mod-a", Section("A"));
        using var b = UiApi.AddMenuSection("mod-b", Section("B"));
        KilnShell.SyncMenuSections();
        var nav = KilnShell.Nav;
        nav.Open(ShellSection.Conflicts);
        Assert.True(nav.Step(1));
        Assert.Equal(SlotOf("mod-a"), nav.Section);
        Assert.True(nav.Step(1));
        Assert.Equal(SlotOf("mod-b"), nav.Section);
        Assert.True(nav.Step(1));
        Assert.Equal(ShellSection.Tools, nav.Section);
        Assert.True(nav.Step(1));
        Assert.Equal(ShellSection.Mods, nav.Section);
        Assert.True(nav.Step(-2));
        Assert.Equal(SlotOf("mod-b"), nav.Section);
        // Q / E reach the model through the window thread's queue as before
        KilnShell.SetForTests(open: true);
        Assert.True(KilnShell.Key(0x45, KeyMods.None, true, false, false));
        Assert.Equal(1, KilnShell.TakeQueuedForTests().Steps);
    }

    [Fact]
    public void DisposeAndUnloadTakeTheSectionAwayAndTheShellShowsModsTellingThePageHidden()
    {
        var hidden = 0;
        var h = AddAsMod("lantern-keeper", new UiMenuSection { Title = "Lanterns", Draw = (_, _) => { }, Hidden = () => hidden++ });
        KilnShell.SyncMenuSections();
        var slot = SlotOf("lantern-keeper");
        KilnShell.Nav.Open(slot);
        KilnShell.Nav.Push("lantern/3");
        var page = KilnShell.PageFor(slot);
        Assert.IsType<ModMenuPage>(page);
        KilnShell.Showing(page);
        h.Dispose();
        KilnShell.SyncMenuSections();
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
        Assert.False(KilnShell.Nav.IsListed(slot));
        KilnShell.Showing(KilnShell.PageFor(ShellSection.Mods));  // the next frame draws Mods: the section's page is told
        Assert.Equal(1, hidden);
        // the slot taken again starts at its root, with nothing remembered
        using var again = AddAsMod("lantern-keeper", Section("Lanterns"));
        KilnShell.SyncMenuSections();
        Assert.Equal(slot, SlotOf("lantern-keeper"));
        Assert.Equal("", KilnShell.Nav.RouteOf(slot));
        // the mod unloading takes its sections
        _mod.Retire();
        Assert.Empty(MenuSections.Of("lantern-keeper"));
        KilnShell.SyncMenuSections();
        Assert.False(KilnShell.Nav.IsListed(slot));
        // a mod that is already gone is refused; from its own thread (no mod on it) nothing throws, and nothing stays
        MenuSections.Add("lantern-keeper", Section("Late"), _mod);
        Assert.Empty(MenuSections.Of("lantern-keeper"));
        ModContext.CurrentMod = _mod;
        try { Assert.Throws<InvalidOperationException>(() => MenuSections.Add("lantern-keeper", Section("Late"), _mod)); }
        finally { ModContext.CurrentMod = null; }
    }

    [Fact]
    public void ASectionAddedOffTheTickThreadStillGoesWithItsMod()
    {
        // the test's lambdas are no mod's code: the owner is not known, the section stays until disposed
        var section = Section("Lanterns");
        Assert.Null(MenuSections.OwnerOf(section));
        using (UiApi.AddMenuSection("lantern-keeper", section)) Assert.Null(Assert.Single(MenuSections.Of("lantern-keeper")).Owner);
        Assert.Empty(MenuSections.Of("lantern-keeper"));
    }

    [Fact]
    public void AThrowingDrawRemovesOnlyItsSectionAndIsLoggedOnce()
    {
        var calls = 0;
        using var bad = AddAsMod("lantern-keeper", Section("Broken", "bad", draw: (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("lantern page broke");
        }));
        var good = 0;
        using var ok = AddAsMod("lantern-keeper", Section("Fine", "ok", draw: (_, _) => good++));
        KilnShell.SyncMenuSections();
        var badPage = KilnShell.PageFor(SlotOf("lantern-keeper", "bad"));
        var okPage = KilnShell.PageFor(SlotOf("lantern-keeper", "ok"));
        var nav = new ShellNav();
        var ctx = new ShellPageContext(nav);
        for (var frame = 0; frame < 5; frame++)
        {
            badPage.Draw(_ui, ctx);
            okPage.Draw(_ui, ctx);
        }
        Assert.Equal(1, calls);                                      // removed after the first throw: never called again
        Assert.Equal(5, good);
        Assert.Equal(1, Logged("lantern page broke"));
        Assert.Equal(["ok"], MenuSections.Of("lantern-keeper").Select(e => e.Id));
    }

    [Fact]
    public void TheModsBackIsAskedBeforeTheShellsOwnSteps()
    {
        var take = true;
        UiMenuPageContext? seen = null;
        using var h = UiApi.AddMenuSection("lantern-keeper", new UiMenuSection
        {
            Title = "Lanterns", Draw = (_, _) => { }, Back = p => { seen = p; return take; },
        });
        KilnShell.SyncMenuSections();
        var slot = SlotOf("lantern-keeper");
        var nav = KilnShell.Nav;
        nav.Open(slot);
        nav.Push("lantern/3");
        var ctx = new ShellPageContext(nav);
        var page = KilnShell.PageFor(slot);
        Assert.True(page.Back(ctx));
        Assert.Equal(ShellBackStep.Page, nav.Back(false, page.Back(ctx)));
        Assert.Equal("lantern/3", seen!.Route);
        take = false;                                                  // the page lets it pass: the shell pops its route
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, page.Back(ctx)));
        Assert.Equal("", seen.Route);
        Assert.Equal(ShellBackStep.Close, nav.Back(false, page.Back(ctx)));  // nothing open: the menu closes
    }

    [Fact]
    public void TheBadgeShowsAndAThrowingOneIsAskedOnce()
    {
        var n = 3;
        using var a = UiApi.AddMenuSection("mod-a", new UiMenuSection { Title = "A", Draw = (_, _) => { }, Badge = () => n });
        var asked = 0;
        using var b = UiApi.AddMenuSection("mod-b", new UiMenuSection
        {
            Title = "B", Draw = (_, _) => { }, Badge = () => { asked++; throw new InvalidOperationException("badge broke"); },
        });
        KilnShell.SyncMenuSections();
        Assert.Equal(3, KilnShell.PageFor(SlotOf("mod-a")).Badge);
        n = -2;
        Assert.Equal(0, KilnShell.PageFor(SlotOf("mod-a")).Badge);
        for (var i = 0; i < 4; i++) Assert.Equal(0, KilnShell.PageFor(SlotOf("mod-b")).Badge);
        Assert.Equal(1, asked);
        Assert.Equal(1, Logged("badge broke"));
        Assert.Equal(2, MenuSections.All.Count);                      // a throwing Badge does not remove the section
    }

    [Fact]
    public void TheModsHintsJoinTheBarWithoutTheSectionKeys()
    {
        using var h = UiApi.AddMenuSection("lantern-keeper", new UiMenuSection
        {
            Title = "Lanterns", Draw = (_, _) => { },
            Hints = () => [new(UiHintAction.Search, "Find"), new(UiHintAction.Next, "Next lantern"), new(UiHintAction.Alt, "Relight", "R")],
        });
        KilnShell.SyncMenuSections();
        var list = new ShellHintList();
        KilnShell.PageFor(SlotOf("lantern-keeper")).Hints(list, new ShellPageContext(KilnShell.Nav));
        var bar = ShellHints.Compose(ShellDevice.Keyboard, list, new ShellHintWords("Sections", "Move", "Choose", "Back"));
        Assert.Equal(["Sections", "Find", "Relight", "Choose", "Back"], bar.Select(x => x.Label));
        Assert.Equal("R", bar[2].Key);
    }

    [Fact]
    public void OpenMenuSectionRequestsTheSectionAndHandsTheTargetToItsPage()
    {
        string? opened = null;
        using var a = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns", "overview"));
        using var b = UiApi.AddMenuSection("lantern-keeper", new UiMenuSection
        {
            Id = "map", Title = "Lantern map", Draw = (_, _) => { }, Open = t => { opened = t; return true; },
        });
        Assert.False(UiApi.OpenMenuSection("lantern-keeper", "nothing"));
        Assert.False(UiApi.OpenMenuSection("unknown-mod"));
        Assert.Null(KilnShell.PendingForTests);
        Assert.True(UiApi.OpenMenuSection("lantern-keeper", "map", "lantern:12"));
        Assert.Equal(SlotOf("lantern-keeper", "map"), KilnShell.PendingForTests?.Section);
        Assert.Equal("lantern:12", KilnShell.PendingForTests?.Target);
        KilnShell.Nav.Open(ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(SlotOf("lantern-keeper", "map"), KilnShell.Nav.Section);
        Assert.Equal("lantern:12", opened);
        // no section named (or a blank id): the mod's first on the rail
        Assert.True(UiApi.OpenMenuSection("lantern-keeper", " "));
        Assert.True(UiApi.OpenMenuSection("lantern-keeper"));
        Assert.Equal(SlotOf("lantern-keeper", "overview"), KilnShell.PendingForTests?.Section);
        Assert.Null(KilnShell.PendingForTests?.Target);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(SlotOf("lantern-keeper", "overview"), KilnShell.Nav.Section);
    }

    [Fact]
    public void OpenMenuSectionFindsItsSectionWhenTheRenderThreadTakesTheRequest()
    {
        // added after the frame's sync, then asked for at once (a mod's load on the tick thread): on the rail by then
        string? opened = null;
        using var a = UiApi.AddMenuSection("mod-a", new UiMenuSection { Title = "A", Draw = (_, _) => { }, Open = t => { opened = t; return true; } });
        Assert.True(UiApi.OpenMenuSection("mod-a", target: "place:1"));
        KilnShell.Nav.Open(ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(SlotOf("mod-a"), KilnShell.Nav.Section);
        Assert.Equal("place:1", opened);
        // removed before the request is taken, its slot another mod's now: that mod's section neither opens nor gets the target
        KilnShell.Nav.Go(ShellSection.Mods);
        var b = UiApi.AddMenuSection("mod-b", Section("B"));
        KilnShell.SyncMenuSections();
        var slot = SlotOf("mod-b");
        string? stranger = null;
        Assert.True(UiApi.OpenMenuSection("mod-b", target: "place:2"));
        b.Dispose();
        using var c = UiApi.AddMenuSection("mod-c", new UiMenuSection { Title = "C", Draw = (_, _) => { }, Open = t => { stranger = t; return true; } });
        Assert.Equal(slot, SlotOf("mod-c"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
        Assert.Null(stranger);
    }

    [Fact]
    public void ARemovedSectionIsLetGoAtOnceAlsoWhileTheMenuDrawsNoFrames()
    {
        var held = AddedThenDisposed(out var slot);
        // no frame since (kiln.ui draws none without demand): the shell keeps the slot listed, but not the section's page
        Assert.True(KilnShell.Nav.IsListed(slot));
        Assert.Null(KilnShell.Provided(slot));
        Assert.IsType<VacatedMenuPage>(KilnShell.PageFor(slot));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(held.IsAlive);  // nothing of the section's code is referenced: an unloaded mod's load context can go
        KilnShell.SyncMenuSections();
        Assert.False(KilnShell.Nav.IsListed(slot));
    }

    // A section whose Draw holds an object, on the rail (synced), then disposed; the object's weak reference.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference AddedThenDisposed(out ShellSection slot)
    {
        var state = new object();
        var h = UiApi.AddMenuSection("lantern-keeper", new UiMenuSection { Title = "Lanterns", Draw = (_, _) => GC.KeepAlive(state) });
        KilnShell.SyncMenuSections();
        slot = SlotOf("lantern-keeper");
        Assert.IsType<ModMenuPage>(KilnShell.Provided(slot));
        h.Dispose();
        return new WeakReference(state);
    }

    [Fact]
    public void DisposeTakesTheSectionsUnloadStepOffItsMod()
    {
        static int Steps(ModContext m) =>
            (typeof(ModContext).GetField("Retiring", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(m) as Delegate)?.GetInvocationList().Length ?? 0;
        var before = Steps(_mod);
        for (var i = 0; i < 5; i++) AddAsMod("lantern-keeper", Section("Lanterns " + i)).Dispose();  // added anew to change it
        Assert.Equal(before, Steps(_mod));
        using var kept = AddAsMod("lantern-keeper", Section("Lanterns"));
        Assert.Equal(before + 1, Steps(_mod));
        _mod.Retire();
        Assert.Empty(MenuSections.Of("lantern-keeper"));
    }

    [Fact]
    public void ATitleIsShownOnOneLine()
    {
        using var a = UiApi.AddMenuSection("lantern-keeper", Section("  Lantern\n\tmap  "));
        KilnShell.SyncMenuSections();
        Assert.Equal("Lantern map", KilnShell.SectionName(SlotOf("lantern-keeper")));
    }

    [Fact]
    public void ThePageContextActsOnlyWhileItsSectionShows()
    {
        UiMenuPageContext? page = null;
        using var a = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns", draw: (_, p) => page = p));
        KilnShell.SyncMenuSections();
        var slot = SlotOf("lantern-keeper");
        var nav = KilnShell.Nav;
        nav.Open(slot);
        var ctx = new ShellPageContext(nav) { Scale = 1.5f };
        ctx.BeginFrame(nav.TakeEntry());
        KilnShell.PageFor(slot).Draw(_ui, ctx);
        Assert.NotNull(page);
        Assert.True(page!.FirstShown);
        Assert.Equal(("lantern-keeper", "main"), (page.ModId, page.SectionId));
        Assert.Equal(15f, page.U(10), 3);
        page.Push("lantern/1");
        Assert.Equal("lantern/1", page.Route);
        page.Focused("row:1");
        nav.Go(ShellSection.Settings);
        page.Push("lantern/2");                                        // not shown: nothing
        page.HoldKeys();
        Assert.False(ctx.HoldsKeys);
        Assert.Equal("lantern/1", page.Route);
        nav.Go(slot);                                                  // back: the remembered focus is asked for
        Assert.True(page.WantsFocus("row:1"));
    }

    [Fact]
    public void ThePageContextDoesNothingFromAnotherThreadNorAfterItsSectionWent()
    {
        UiMenuPageContext? page = null;
        var h = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns", draw: (_, p) => page = p));
        KilnShell.SyncMenuSections();
        var slot = SlotOf("lantern-keeper");
        var nav = KilnShell.Nav;
        nav.Open(slot);
        var ctx = new ShellPageContext(nav);
        ctx.BeginFrame(nav.TakeEntry());
        KilnShell.PageFor(slot).Draw(_ui, ctx);
        // an await's continuation on the mod's scheduler (the tick thread): the shell's routes are the render thread's (a thread
        // of its own: Task.Wait may run a task inline on the waiting thread)
        var tick = new Thread(() =>
        {
            page!.Push("lantern/1");
            page.Focused("row:1");
            page.Close();
        });
        tick.Start();
        tick.Join();
        Assert.Equal("", nav.Route);
        Assert.False(ctx.CloseRequested);
        Assert.Null(nav.Remembered(slot, ""));
        page!.Push("lantern/2");                                       // the render thread, shown: it acts
        Assert.Equal("lantern/2", nav.Route);
        // disposed, its slot taken by another mod's section and shown: the old context does not reach the new page
        h.Dispose();
        using var other = UiApi.AddMenuSection("mod-b", Section("B"));
        KilnShell.SyncMenuSections();
        Assert.Equal(slot, SlotOf("mod-b"));
        Assert.True(nav.Go(slot));
        page.Push("lantern/3");
        Assert.Equal("", nav.Route);
    }

    [Fact]
    public void ChoosingTheSectionAgainGoesBackToItsRoot()
    {
        using var a = UiApi.AddMenuSection("lantern-keeper", Section("Lanterns"));
        KilnShell.SyncMenuSections();
        var slot = SlotOf("lantern-keeper");
        var nav = KilnShell.Nav;
        nav.Open(slot);
        nav.Push("lantern/1");
        Assert.False(nav.Go(slot));                                    // the rail's row chosen again
        var ctx = new ShellPageContext(nav);
        ctx.BeginFrame(nav.TakeEntry());
        KilnShell.PageFor(slot).Draw(_ui, ctx);
        Assert.Equal("", nav.Route);
    }
}

public sealed class RailFitTests
{
    // Kiln's own rows on the main menu's rail (plate 01); in a world Commands makes them seven
    private const int Six = 6;

    [Fact]
    public void WithoutModsSectionsTheRailFitsAsBefore()
    {
        Assert.Equal(ShellLayout.RailFit(804, Six, true), ShellLayout.RailFit(804, Six, true, mods: false));
        Assert.Equal((1f, true), ShellLayout.RailFit(804, Six, true));
        Assert.Equal((1f, true), ShellLayout.RailFit(804, Six + 1, true));  // in a world, with Commands
        Assert.False(ShellLayout.RailScrolls(444, Six, true, mods: false));  // the six squeeze, never scroll
    }

    [Fact]
    public void TheModsCaptionAndRowsFitThenSqueezeThenScroll()
    {
        // 1080p: the six + the Mods caption + two rows fit at full height (the profile gives way)
        Assert.Equal((1f, false), ShellLayout.RailFit(804, Six + 2, true, mods: true));
        Assert.Equal((1f, true), ShellLayout.RailFit(804, Six + 1, true, mods: true));
        // five rows: squeezed a little
        var (k, _) = ShellLayout.RailFit(804, Six + 5, true, mods: true);
        Assert.InRange(k, ShellLayout.RailMinFit, 0.99f);
        Assert.False(ShellLayout.RailScrolls(804, Six + 5, true, mods: true));
        // sixteen: the rows stop at RailMinFit and the rail scrolls
        Assert.Equal(ShellLayout.RailMinFit, ShellLayout.RailFit(804, Six + 16, true, mods: true).Rows);
        Assert.True(ShellLayout.RailScrolls(804, Six + 16, true, mods: true));
    }
}
