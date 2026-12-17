// SPDX-License-Identifier: MIT
// Ui.OpenSettings (UiMenuSections.cs): the request to the menu's Settings section — the directory with no mod named, a mod's
// settings form with one — the refusal of a mod without settings, collision ids ("kiln", "graphics"), all settings sources,
// unload races, and the render thread's navigation.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the experimental surface under test (OpenSettings, AddSettingsActions)

namespace Kiln.UiOpenSettingsTests;

// The test assembly's namespace Kiln.Ui hides the class Kiln.Ui here: its public methods through reflection.
internal static class UiApi
{
    private static readonly Type UiType = typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!;

    private static object? Call(string name, object?[] args)
    {
        try { return UiType.GetMethod(name)!.Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public static bool OpenSettings(string? modId = null) => (bool)Call("OpenSettings", [modId])!;

    public static IDisposable AddSettingsActions(string modId, UiSettingsActions actions) =>
        (IDisposable)Call("AddSettingsActions", [modId, actions])!;

    public static IDisposable AddConfigPage(string modId, Action<UiDraw> draw) =>
        (IDisposable)Call("AddConfigPage", [modId, draw])!;
}

[Collection(UiSerial.Name)]
public sealed class OpenSettingsTests : IDisposable
{
    private sealed class SampleConfig
    {
        public bool Enabled { get; set; } = true;
    }

    private static readonly MethodInfo OpenNowMethod =
        typeof(KilnShell).GetMethod("OpenNow", BindingFlags.NonPublic | BindingFlags.Static)!;

    private sealed class NoUiBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private sealed class ServerModsBackend : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly IModsBackend? _previousMods = ModsBackend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-opensettings-" + Guid.NewGuid().ToString("N"));

    public OpenSettingsTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        ModsBackend.Current = null;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Config.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingsActions.ResetForTests();
        EmfSettingsStore.ResetForTests();
        KilnShell.ResetForTests();
    }

    public void Dispose()
    {
        KilnShell.ResetForTests();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingsActions.ResetForTests();
        EmfSettingsStore.ResetForTests();
        Config.Reset();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        ModsBackend.Current = _previousMods;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static void OpenNowAndTakeRequests(double nowMs = 100.0)
    {
        OpenNowMethod.Invoke(null, [nowMs, MenuHost.Standalone]);
        KilnShell.TakeRequestsForTests();
    }

    private static UiSettingsActions OneAction() => new() { Buttons = [new("Apply", () => { })] };

    private static string EmfSchema(string id) => $$"""
        {
          "format": 1, "source": "emf", "file": "emf/{{id}}.ini", "valueFormat": "ini", "id": "{{id}}", "mod": "{{id}}",
          "modVersion": "1.0.0", "kind": "common", "name": "{{id}}",
          "entries": [
            { "path": "{{id}}.enabled", "type": "bool", "default": true, "requiresRestart": true, "emfType": "bool" },
            { "path": "{{id}}.show", "type": "bool", "requiresRestart": false, "emfType": "bool", "label": "Show", "default": true }
          ]
        }
        """;

    [Fact]
    public void OpenSettingsWithoutAModIdRequestsTheSettingsDirectoryAndPopsAnyOpenForm()
    {
        using var row = UiApi.AddSettingsActions("open-settings-mod", OneAction());

        foreach (var blank in new string?[] { null, "", " ", "\t\r\n" })
        {
            FakeUiTable.MenuOpen = false;
            Assert.True(UiApi.OpenSettings(blank));
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
            Assert.Equal(PageSettings.DirectoryTarget, KilnShell.PendingForTests?.Target);
        }

        // Open on a mod's settings form: OpenSettings() returns to the directory, not the form.
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("open-settings-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("owner:open-settings-mod", KilnShell.Nav.Route);

        Assert.True(UiApi.OpenSettings());
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);

        // Open on Mods while Settings remembers a mod's form: OpenSettings(" ") lands on the directory.
        Assert.True(UiApi.OpenSettings("open-settings-mod"));
        KilnShell.TakeRequestsForTests();
        KilnShell.Nav.Go(ShellSection.Mods);
        Assert.Equal("owner:open-settings-mod", KilnShell.Nav.RouteOf(ShellSection.Settings));

        Assert.True(UiApi.OpenSettings(" "));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
    }

    [Fact]
    public void OpenSettingsRefusesAModWithoutSettingsOrMismatchedIdAndQueuesNothing()
    {
        Assert.False(UiApi.OpenSettings("unknown-mod"));
        Assert.Null(KilnShell.PendingForTests);
        Assert.False(FakeUiTable.MenuOpen);

        Assert.False(UiApi.OpenSettings("open-settings-mod"));  // nothing registered for it yet
        Assert.Null(KilnShell.PendingForTests);
        Assert.False(FakeUiTable.MenuOpen);

        using var row = UiApi.AddSettingsActions("open-settings-mod", OneAction());
        using var modPrefix = UiApi.AddSettingsActions("mod:foo", OneAction());
        using var dirNamed = UiApi.AddSettingsActions("directory", OneAction());
        // Exact ordinal match only: surrounding spaces, wrong case, internal "mod:" prefix, and unknown non-ASCII are refused.
        foreach (var bad in new[] { " open-settings-mod ", "OPEN-SETTINGS-MOD", "mod:open-settings-mod", "mod:foo", "設定-mod" })
        {
            Assert.False(UiApi.OpenSettings(bad));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);
        }

        // A mod literally named "directory" opens via "owner:directory", never conflicting with PageSettings.DirectoryTarget.
        Assert.True(UiApi.OpenSettings("directory"));
        Assert.Equal("owner:directory", KilnShell.PendingForTests?.Target);
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("owner:directory", KilnShell.Nav.Route);
    }

    [Fact]
    public void OpenSettingsRequestsTheModsFormAndTheRenderThreadOpensIt()
    {
        using var first = UiApi.AddSettingsActions("open-settings-mod", OneAction());
        using var second = UiApi.AddSettingsActions("second-mod", OneAction());
        using var nonAscii = UiApi.AddSettingsActions("設定-mod", OneAction());

        Assert.True(UiApi.OpenSettings("open-settings-mod"));
        Assert.True(FakeUiTable.MenuOpen);
        Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
        Assert.Equal("owner:open-settings-mod", KilnShell.PendingForTests?.Target);

        // The menu open on Mods: the request takes the shell to the owner's form and remembers its directory row for Back.
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("owner:open-settings-mod", KilnShell.Nav.Route);
        Assert.Equal("owner:open-settings-mod", KilnShell.Nav.Remembered(ShellSection.Settings, ""));

        // Already open on Settings: switches directly to another mod's form at depth 1.
        Assert.True(UiApi.OpenSettings("second-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal(1, KilnShell.Nav.Depth);
        Assert.Equal("owner:second-mod", KilnShell.Nav.Route);
        Assert.Equal("owner:second-mod", KilnShell.Nav.Remembered(ShellSection.Settings, ""));

        // Non-ASCII mod id registered with settings opens cleanly.
        Assert.True(UiApi.OpenSettings("設定-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal("owner:設定-mod", KilnShell.Nav.Route);
    }

    [Fact]
    public void CollisionIdsNeverMatchKilnsBuiltInOwnersAndGraphicsModUsesModPrefix()
    {
        // "kiln" is Kiln's own built-in Settings owner (reserved id; SettingsOwners.Source("mod:kiln") is always null):
        // never treated as a mod with a settings form, even if an action row or config page is registered under "kiln".
        Assert.False(UiApi.OpenSettings("kiln"));
        Assert.Null(KilnShell.PendingForTests);
        Assert.False(FakeUiTable.MenuOpen);

        using (UiApi.AddSettingsActions("kiln", OneAction()))
        using (UiApi.AddConfigPage("kiln", _ => { }))
        {
            Assert.False(UiApi.OpenSettings("kiln"));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);
        }

        // "graphics" with no mod of that id is refused even when Kiln's own Graphics owner is listed.
        SettingsOwners.GraphicsListed = true;
        Assert.False(UiApi.OpenSettings("graphics"));
        Assert.Null(KilnShell.PendingForTests);
        Assert.False(FakeUiTable.MenuOpen);

        // A mod whose id collides with Kiln's "graphics" owner resolves via "mod:graphics" on the render thread;
        // passing the internal "mod:graphics" owner id directly is still refused.
        using (UiApi.AddSettingsActions("graphics", OneAction()))
        {
            Assert.False(UiApi.OpenSettings("mod:graphics"));
            Assert.Null(KilnShell.PendingForTests);

            Assert.True(UiApi.OpenSettings("graphics"));
            Assert.Equal(ShellSection.Settings, KilnShell.PendingForTests?.Section);
            Assert.Equal("owner:mod:graphics", KilnShell.PendingForTests?.Target);
            KilnShell.SetForTests(open: true, section: ShellSection.Mods);
            KilnShell.TakeRequestsForTests();
            Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
            Assert.Equal("owner:mod:graphics", KilnShell.Nav.Route);
            Assert.Equal("owner:mod:graphics", KilnShell.Nav.Remembered(ShellSection.Settings, ""));
        }

        // Same collision prefix works for a "graphics" mod backed only by AddConfigPage or by typed Config.
        using (UiApi.AddConfigPage("graphics", _ => { }))
        {
            Assert.True(UiApi.OpenSettings("graphics"));
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:mod:graphics", KilnShell.Nav.Route);
        }
        var graphicsCfgMod = HostAccess.CreateContext(new ModInfo("graphics", "Graphics Mod", "1.0.0", _root), 0, _root);
        var prevMod = HostAccess.Current;
        HostAccess.Current = graphicsCfgMod;
        try { Config.Register<SampleConfig>(); }
        finally { HostAccess.Current = prevMod; }
        try
        {
            Assert.True(UiApi.OpenSettings("graphics"));
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:mod:graphics", KilnShell.Nav.Route);
        }
        finally
        {
            graphicsCfgMod.Retire();
        }

        // Mixed-case Kiln mod ids (including mixed-case variants of "graphics" and "kiln") match exact ordinal
        // without colliding with Kiln's lowercase built-in owners.
        using (UiApi.AddSettingsActions("MyMixedMod", OneAction()))
        using (UiApi.AddSettingsActions("Graphics", OneAction()))
        using (UiApi.AddSettingsActions("KILN", OneAction()))
        {
            Assert.False(UiApi.OpenSettings("mymixedmod"));
            Assert.False(UiApi.OpenSettings("graphics"));
            Assert.False(UiApi.OpenSettings("kiln"));
            Assert.Null(KilnShell.PendingForTests);

            Assert.True(UiApi.OpenSettings("MyMixedMod"));
            Assert.Contains("MyMixedMod", SettingsOwners.Ids());
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:MyMixedMod", KilnShell.Nav.Route);

            Assert.True(UiApi.OpenSettings("Graphics"));
            Assert.Contains("Graphics", SettingsOwners.Ids());
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:Graphics", KilnShell.Nav.Route);

            Assert.True(UiApi.OpenSettings("KILN"));
            Assert.Contains("KILN", SettingsOwners.Ids());
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:KILN", KilnShell.Nav.Route);
        }
    }

    [Fact]
    public void OpenSettingsSupportsTypedConfigCustomPageAndEmfSettingsAndRespectsUnload()
    {
        // 1. Typed config only (and unloading the mod removes it from Settings).
        var mod = HostAccess.CreateContext(new ModInfo("typed-cfg-mod", "Typed Config Mod", "1.0.0", _root), 0, _root);
        var prevMod = HostAccess.Current;
        HostAccess.Current = mod;
        try { Config.Register<SampleConfig>(); }
        finally { HostAccess.Current = prevMod; }
        try
        {
            Assert.True(UiApi.OpenSettings("typed-cfg-mod"));
            KilnShell.SetForTests(open: true, section: ShellSection.Mods);
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:typed-cfg-mod", KilnShell.Nav.Route);
        }
        finally
        {
            mod.Retire();
        }
        FakeUiTable.MenuOpen = false;
        Assert.False(UiApi.OpenSettings("typed-cfg-mod"));
        Assert.Null(KilnShell.PendingForTests);

        // 2. Custom config page only (Ui.AddConfigPage).
        using (UiApi.AddConfigPage("custom-page-mod", _ => { }))
        {
            Assert.True(UiApi.OpenSettings("custom-page-mod"));
            KilnShell.TakeRequestsForTests();
            Assert.Equal("owner:custom-page-mod", KilnShell.Nav.Route);
        }
        Assert.False(UiApi.OpenSettings("custom-page-mod"));

        // 3. EMF mod settings only (valid EMF ids are lowercase per EmfIni.ValidId; ordinal match rejects mixed/upper case,
        // "graphics" gets the "mod:" collision prefix, and "kiln" is excluded).
        var emfConfig = Path.Combine(_root, "emf-config");
        var schemaDir = Path.Combine(emfConfig, ".schema", "emf");
        Directory.CreateDirectory(schemaDir);
        var killCounter = new EmfSettingsStore.ModRef("kill_counter", "Kill Counter", emfConfig);
        var invalidUpper = new EmfSettingsStore.ModRef("MyEmfMod", "My EMF Mod", emfConfig);
        var emfGraphics = new EmfSettingsStore.ModRef("graphics", "Graphics EMF", emfConfig);
        var emfKiln = new EmfSettingsStore.ModRef("kiln", "Kiln EMF", emfConfig);
        File.WriteAllText(Path.Combine(schemaDir, "kill_counter.json"), EmfSchema("kill_counter"));
        File.WriteAllText(Path.Combine(schemaDir, "MyEmfMod.json"), EmfSchema("MyEmfMod"));
        File.WriteAllText(Path.Combine(schemaDir, "graphics.json"), EmfSchema("graphics"));
        File.WriteAllText(Path.Combine(schemaDir, "kiln.json"), EmfSchema("kiln"));
        EmfSettingsStore.Mods = () => [killCounter, invalidUpper, emfGraphics, emfKiln];
        EmfSettingsStore.Background = _ => { };
        EmfSettingsStore.Service = () => null;
        EmfSettingsStore.Read(killCounter);
        EmfSettingsStore.Read(invalidUpper);
        EmfSettingsStore.Read(emfGraphics);
        EmfSettingsStore.Read(emfKiln);

        Assert.False(UiApi.OpenSettings("Kill_Counter"));  // exact ordinal id required despite EmfSettingsStore's case-insensitive lookup
        Assert.False(UiApi.OpenSettings("KILL_COUNTER"));
        Assert.False(UiApi.OpenSettings("MyEmfMod"));      // EmfIni.ValidId rejects uppercase EMF ids
        Assert.False(UiApi.OpenSettings("kiln"));          // "kiln" is excluded from mod owners
        Assert.False(UiApi.OpenSettings("KILN"));
        Assert.Null(KilnShell.PendingForTests);

        Assert.True(UiApi.OpenSettings("kill_counter"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal("owner:kill_counter", KilnShell.Nav.Route);

        Assert.True(UiApi.OpenSettings("graphics"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal("owner:mod:graphics", KilnShell.Nav.Route);
    }

    [Fact]
    public void OpenSettingsFromAnotherThreadAndUnloadBeforeRenderThreadAreSafe()
    {
        using var staying = UiApi.AddSettingsActions("staying-mod", OneAction());
        var leaving = UiApi.AddSettingsActions("leaving-mod", OneAction());

        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("staying-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal("owner:staying-mod", KilnShell.Nav.Route);

        // Request from a background thread, then unload the target mod before the render thread takes it.
        var ok = false;
        var worker = new Thread(() => ok = UiApi.OpenSettings("leaving-mod"));
        worker.Start();
        worker.Join();
        Assert.True(ok);
        Assert.Equal("owner:leaving-mod", KilnShell.PendingForTests?.Target);

        leaving.Dispose();
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);  // gone owner falls back to the directory, not a stale form
    }

    [Fact]
    public void ResetForTestsClearsQueuedOpenSettingsRequest()
    {
        Assert.True(UiApi.OpenSettings());
        Assert.NotNull(KilnShell.PendingForTests);
        KilnShell.ResetForTests();
        Assert.Null(KilnShell.PendingForTests);
    }

    [Fact]
    public void DirectoryTargetNavigationAndBackHistoryWorkAcrossClosedAndOpenStates()
    {
        using var row = UiApi.AddSettingsActions("nav-mod", OneAction());

        // (a) Menu closed, never opened Settings before.
        Assert.True(UiApi.OpenSettings());
        OpenNowAndTakeRequests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.Equal(1, KilnShell.Nav.HistoryCount);
        Assert.False(KilnShell.Nav.HistoryBack());
        Assert.Equal(ShellBackStep.Close, KilnShell.Nav.Back(false, false));

        // (b) Menu closed after visiting an owner form on Settings, then switching to Mods and closing directly:
        // hasTarget keeps OpenNow from recording a bogus owner form visit before DirectoryTarget pops to the directory.
        KilnShell.ResetForTests();
        KilnShell.Nav.Open(ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("nav-mod"));
        KilnShell.TakeRequestsForTests();
        KilnShell.Nav.Go(ShellSection.Mods);
        Assert.Equal("owner:nav-mod", KilnShell.Nav.RouteOf(ShellSection.Settings));
        KilnShell.Nav.Close(fromBack: false);

        Assert.True(UiApi.OpenSettings());
        OpenNowAndTakeRequests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.Equal(ShellBackStep.Close, KilnShell.Nav.Back(false, false));
        Assert.True(KilnShell.Nav.HistoryBack());
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);  // Mouse4 returns directly to Mods, not owner:nav-mod

        // (b2) Menu closed via Esc unwind from owner form (which sets _reopenLocation): OpenSettings() still lands on directory.
        KilnShell.ResetForTests();
        KilnShell.Nav.Open(ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("nav-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellBackStep.Popped, KilnShell.Nav.Back(false, false));
        Assert.Equal(ShellBackStep.Close, KilnShell.Nav.Back(false, false));
        KilnShell.Nav.Close(fromBack: true);

        Assert.True(UiApi.OpenSettings());
        OpenNowAndTakeRequests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);

        // (c) Menu open on Mods while Settings remembers an owner form -> OpenSettings() lands cleanly on directory,
        // and Mouse4 history Back returns straight to Mods.
        KilnShell.ResetForTests();
        KilnShell.Nav.Open(ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("nav-mod"));
        KilnShell.TakeRequestsForTests();
        KilnShell.Nav.Go(ShellSection.Mods);
        Assert.Equal("owner:nav-mod", KilnShell.Nav.RouteOf(ShellSection.Settings));

        Assert.True(UiApi.OpenSettings());
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.True(KilnShell.Nav.HistoryBack());
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);

        // (d) Menu open on Settings directory already: no duplicate history entry, and clears any pending Esc-unwind
        // so closing with Esc and reopening stays on the directory instead of bouncing back into the owner form.
        KilnShell.ResetForTests();
        KilnShell.Nav.Open(ShellSection.Mods);
        Assert.True(UiApi.OpenSettings("nav-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellBackStep.Popped, KilnShell.Nav.Back(false, false));  // now on directory with _pendingUnwind set
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.True(UiApi.OpenSettings());
        KilnShell.TakeRequestsForTests();
        var countAtDir = KilnShell.Nav.HistoryCount;
        Assert.True(UiApi.OpenSettings());
        KilnShell.TakeRequestsForTests();
        Assert.Equal(countAtDir, KilnShell.Nav.HistoryCount);  // idempotent when already at directory
        Assert.Equal(ShellBackStep.Close, KilnShell.Nav.Back(false, false));
        KilnShell.Nav.Close(fromBack: true);
        KilnShell.Nav.Open();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);  // did not bounce back into owner:nav-mod

        // (e) Menu open on Settings owner form -> OpenSettings() pops cleanly to directory, Back closes without
        // bouncing back into the owner form on reopen.
        KilnShell.ResetForTests();
        KilnShell.Nav.Open(ShellSection.Settings);
        Assert.True(UiApi.OpenSettings("nav-mod"));
        KilnShell.TakeRequestsForTests();
        Assert.Equal("owner:nav-mod", KilnShell.Nav.Route);

        Assert.True(UiApi.OpenSettings());
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.Equal(ShellBackStep.Close, KilnShell.Nav.Back(false, false));
        KilnShell.Nav.Close(fromBack: true);
        KilnShell.Nav.Open();
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
    }

    [Fact]
    public void OpenSettingsReturnsFalseWithoutQueuingOnServerWithoutOverlayWithDrawingOffOrDisabledShell()
    {
        var mod = HostAccess.CreateContext(new ModInfo("server-cfg-mod", "Server Config Mod", "1.0.0", _root), 0, _root);
        var prevMod = HostAccess.Current;
        HostAccess.Current = mod;
        try { Config.Register<SampleConfig>(); }
        finally { HostAccess.Current = prevMod; }
        try
        {
            // 1. Dedicated server / before kiln.ui is available: Backend returns 0 for kiln.ui.
            Backend.Current = new NoUiBackend();
            UiNative.ResetForTests();
            Assert.False(UiApi.OpenSettings());
            Assert.False(UiApi.OpenSettings("server-cfg-mod"));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);

            // Restore kiln.ui table for the remaining checks.
            Backend.Current = _backend;
            UiNative.ResetForTests();

            // 2. Server-side runtime (ModSide.Server): never opens UI even if a table exists.
            ModsBackend.Current = new ServerModsBackend();
            Assert.False(UiApi.OpenSettings());
            Assert.False(UiApi.OpenSettings("server-cfg-mod"));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);
            ModsBackend.Current = null;

            // 3. Overlay drawing disabled (e.g. Streamline / ui.overlay = "off"): never flips MenuOpen or queues.
            FakeUiTable.StatusError = "the overlay's drawing is off: NVIDIA Streamline is installed";
            Assert.False(UiApi.OpenSettings());
            Assert.False(UiApi.OpenSettings("server-cfg-mod"));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);
            FakeUiTable.StatusError = "";

            // 4. Shell turned itself off after a fault: never queues into a dead shell.
            KilnShell.TurnOff(new InvalidOperationException("test fault"));
            Assert.False(UiApi.OpenSettings());
            Assert.False(UiApi.OpenSettings("server-cfg-mod"));
            Assert.Null(KilnShell.PendingForTests);
            Assert.False(FakeUiTable.MenuOpen);
        }
        finally
        {
            mod.Retire();
        }
    }

    [Fact]
    public void OpenSettingsCarriesClientOnlyAnyThreadAndExperimentalAttributes()
    {
        var method = typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!.GetMethod("OpenSettings")!;
        Assert.NotNull(method.GetCustomAttribute<ClientOnlyAttribute>());
        Assert.NotNull(method.GetCustomAttribute<AnyThreadAttribute>());
        var exp = method.GetCustomAttribute<ExperimentalAttribute>();
        Assert.NotNull(exp);
        Assert.Equal("KILNX033", exp.DiagnosticId);
    }
}
