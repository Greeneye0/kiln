// SPDX-License-Identifier: MIT
// kiln#409: Ui.OpenServerWindow(modId, windowId) and Ui.SelectedServerWindow (UiMenuSections.cs, PageServer.cs).
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiOpenServerWindowTests;

// The test assembly's namespace Kiln.Ui hides the class Kiln.Ui here: its public members through reflection.
internal static class UiApi
{
    private static readonly Type UiType = typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!;

    private static object? Invoke(Func<object?> call)
    {
        try { return call(); }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public static bool OpenServerWindow(string modId, string windowId) =>
        (bool)Invoke(() => UiType.GetMethod("OpenServerWindow")!.Invoke(null, [modId, windowId]))!;

    public static (string ModId, string WindowId)? SelectedServerWindow =>
        ((string ModId, string WindowId)?)Invoke(() => UiType.GetProperty("SelectedServerWindow")!.GetValue(null));
}

[Collection(UiSerial.Name)]
public sealed class OpenServerWindowTests : IDisposable
{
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
    private readonly Func<ServerWindowsState>? _previousState = ServerSection.State;
    private readonly Action<UiDraw, string?>? _previousPick = ServerSection.Pick;
    private readonly FakeUiTable.Backend _backend = new();

    private IReadOnlyList<(string Key, string Title)> _offered = [];
    private string? _blocked;
    private readonly List<string> _picked = [];

    public OpenServerWindowTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        ModsBackend.Current = null;
        UiNative.ResetForTests();
        KilnShell.ResetForTests();
        ServerSection.State = () => new ServerWindowsState(
            AllOn: _blocked != "server_windows.off_all",
            HereKnown: true,
            HereOn: _blocked != "server_windows.off_here",
            Blocked: _blocked ?? (_offered.Count > 0 ? null : "server_windows.none_offered"),
            Windows: _blocked is null ? _offered : [],
            Picked: null);
        ServerSection.Pick = (_, key) => { if (key is not null) _picked.Add(key); };
    }

    public void Dispose()
    {
        ServerSection.State = _previousState;
        ServerSection.Pick = _previousPick;
        KilnShell.ResetForTests();
        ModsBackend.Current = _previousMods;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [Fact]
    public void Opens_server_page_with_offered_window_chosen_without_opening_the_dialog_and_reads_selection()
    {
        _offered = [("alpha/main", "Alpha Main"), ("beta/shop", "Beta Shop")];
        Assert.Null(UiApi.SelectedServerWindow);
        Assert.False(FakeUiTable.MenuOpen);

        Assert.True(UiApi.OpenServerWindow("beta", "shop"));
        Assert.True(FakeUiTable.MenuOpen);
        Assert.Equal(ShellSection.Server, KilnShell.PendingForTests?.Section);
        Assert.Equal("window:beta/shop", KilnShell.PendingForTests?.Target);
        // Readable immediately before the render thread consumes the request.
        Assert.Equal(("beta", "shop"), UiApi.SelectedServerWindow);
        // The dialog is never opened automatically: the player still presses Open.
        Assert.Empty(_picked);

        // Once the render thread takes the request, the shell navigates to Server and PageServer stores the choice.
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(ShellSection.Server, KilnShell.Nav.Section);
        Assert.Equal("beta/shop", Assert.IsType<PageServer>(KilnShell.Provided(ShellSection.Server)).ChoiceForTests);
        Assert.Equal(("beta", "shop"), UiApi.SelectedServerWindow);
        Assert.Empty(_picked);

        // Switching to another offered window updates both the target and the readback.
        Assert.True(UiApi.OpenServerWindow("alpha", "main"));
        Assert.Equal(("alpha", "main"), UiApi.SelectedServerWindow);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(("alpha", "main"), UiApi.SelectedServerWindow);
        Assert.Empty(_picked);
    }

    [Fact]
    public void Refuses_unoffered_blocked_invalid_or_unavailable_calls_without_opening_menu()
    {
        _offered = [("alpha/main", "Alpha Main")];

        Assert.Throws<ArgumentNullException>(() => UiApi.OpenServerWindow(null!, "main"));
        Assert.Throws<ArgumentException>(() => UiApi.OpenServerWindow(" ", "main"));
        Assert.Throws<ArgumentNullException>(() => UiApi.OpenServerWindow("alpha", null!));
        Assert.Throws<ArgumentException>(() => UiApi.OpenServerWindow("alpha", "\t"));

        Assert.False(UiApi.OpenServerWindow("alpha/extra", "main"));
        Assert.False(UiApi.OpenServerWindow("alpha", "main/extra"));
        Assert.False(UiApi.OpenServerWindow("alpha", "missing"));
        Assert.False(UiApi.OpenServerWindow("other", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);

        // Select a valid window first, then check that permissions/switches and withdrawal hide it.
        Assert.True(UiApi.OpenServerWindow("alpha", "main"));
        KilnShell.SetForTests(open: true, section: ShellSection.Server);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(("alpha", "main"), UiApi.SelectedServerWindow);

        // Player turns off server windows for this server or globally: OpenServerWindow refuses and readback is null.
        FakeUiTable.MenuOpen = false;
        _blocked = "server_windows.off_here";
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);

        _blocked = "server_windows.off_all";
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);

        // Window withdrawn by the server: readback returns null, OpenServerWindow refuses.
        _blocked = null;
        _offered = [("beta/other", "Beta Other")];
        Assert.Null(UiApi.SelectedServerWindow);
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);

        // No provider installed at all.
        ServerSection.State = null;
        Assert.False(UiApi.OpenServerWindow("beta", "other"));
        Assert.Null(UiApi.SelectedServerWindow);
    }

    [Fact]
    public void Unavailable_on_server_or_without_overlay()
    {
        _offered = [("alpha/main", "Alpha Main")];
        Assert.True(UiApi.OpenServerWindow("alpha", "main"));
        Assert.Equal(("alpha", "main"), UiApi.SelectedServerWindow);

        ModsBackend.Current = new ServerModsBackend();
        FakeUiTable.MenuOpen = false;
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);
        ModsBackend.Current = null;

        Backend.Current = new NoUiBackend();
        UiNative.ResetForTests();
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);
    }

    [Fact]
    public void Handles_null_windows_list_and_resets_choice_on_session_reset()
    {
        // A default ServerWindowsState has Blocked == null and Windows == null: must never throw NRE.
        ServerSection.State = static () => default;
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);

        // Restoring normal state and applying a choice, then resetting session clears PageServer._choice.
        _offered = [("alpha/main", "Alpha Main")];
        ServerSection.State = () => new ServerWindowsState(
            AllOn: true, HereKnown: true, HereOn: true, Blocked: _blocked, Windows: _offered, Picked: null);
        Assert.True(UiApi.OpenServerWindow("alpha", "main"));
        KilnShell.SetForTests(open: true, section: ShellSection.Server);
        KilnShell.TakeRequestsForTests();
        Assert.Equal(("alpha", "main"), UiApi.SelectedServerWindow);

        KilnShell.ResetSession();
        Assert.Null(UiApi.SelectedServerWindow);
        Assert.Null(Assert.IsType<PageServer>(KilnShell.Provided(ShellSection.Server)).ChoiceForTests);
    }

    [Fact]
    public void Respects_drawing_off_disabled_shell_disconnect_before_list_and_concurrent_handoff()
    {
        // Before the server's window list arrives (not connected yet).
        _blocked = "server_windows.none_server";
        _offered = [];
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);

        // Once connected and offered, overlay drawing off and disabled shell still block.
        _blocked = null;
        _offered = [("alpha/main", "Alpha Main"), ("beta/shop", "Beta Shop")];
        FakeUiTable.StatusError = "the overlay's drawing is off: NVIDIA Streamline is installed";
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);
        FakeUiTable.StatusError = "";

        KilnShell.TurnOff(new InvalidOperationException("test fault"));
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(UiApi.SelectedServerWindow);
        KilnShell.ResetForTests();

        // Cross-thread request and concurrent SelectedServerWindow read across TakeRequests never flickers null.
        Assert.True(UiApi.OpenServerWindow("alpha", "main"));
        KilnShell.SetForTests(open: true, section: ShellSection.Server);
        KilnShell.TakeRequestsForTests();
        using var stop = new ManualResetEventSlim(false);
        var sawNull = 0;
        var reader = new Thread(() =>
        {
            while (!stop.IsSet)
            {
                if (UiApi.SelectedServerWindow is null) Interlocked.Exchange(ref sawNull, 1);
            }
        });
        var writer = new Thread(() =>
        {
            for (var i = 0; i < 400; i++)
                Assert.True(UiApi.OpenServerWindow(i % 2 == 0 ? "beta" : "alpha", i % 2 == 0 ? "shop" : "main"));
        });
        reader.Start();
        writer.Start();
        for (var i = 0; i < 400; i++) KilnShell.TakeRequestsForTests();
        writer.Join();
        stop.Set();
        reader.Join();
        Assert.Equal(0, sawNull);

        // Disconnect clears visibility of the selection and prevents reopening.
        _blocked = "server_windows.none_server";
        _offered = [];
        FakeUiTable.MenuOpen = false;
        Assert.Null(UiApi.SelectedServerWindow);
        Assert.False(UiApi.OpenServerWindow("alpha", "main"));
        Assert.False(FakeUiTable.MenuOpen);
    }

    [Fact]
    public void Public_members_carry_client_only_and_any_thread_and_are_stable_api()
    {
        var uiType = typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!;
        var open = uiType.GetMethod("OpenServerWindow")!;
        Assert.NotNull(open.GetCustomAttribute<ClientOnlyAttribute>());
        Assert.NotNull(open.GetCustomAttribute<AnyThreadAttribute>());
        Assert.Null(open.GetCustomAttribute<ExperimentalAttribute>());

        var selected = uiType.GetProperty("SelectedServerWindow")!;
        Assert.NotNull(selected.GetCustomAttribute<ClientOnlyAttribute>());
        Assert.NotNull(selected.GetCustomAttribute<AnyThreadAttribute>());
        Assert.Null(selected.GetCustomAttribute<ExperimentalAttribute>());
    }
}
