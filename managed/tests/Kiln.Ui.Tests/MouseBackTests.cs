// SPDX-License-Identifier: MIT
// Mouse4 (XBUTTON1, VK_XBUTTON1 = 0x05) as Back across Kiln's in-game UI:
//  - KilnShell navigation & unwinding (modal -> Mod Settings sub-screen -> list -> close shell, GamePage, !claimed fallback)
//  - ConfirmPanel (over KilnShell and over UiScreen), PageServer dialog, UrlPromptDialog, UiPanelFocus, UiLetterBoard, UiScreen
//  - Key rebind capture immunity (PageKeys keyboard/controller capture + fast-click before Tick, ShroudForgeUi capture box,
//    KeyBindingsWindow _remapping) and UiWidgets.HeldBack / pageHolds / pageHeld suppression
//  - Modifier chord rejection (Shift/Ctrl/Alt + Mouse4 never triggers Back)
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033

namespace Kiln.MouseBackTests;

[Collection(UiSerial.Name)]
public sealed unsafe class MouseBackTests : IDisposable
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Type Crafting = typeof(CraftingScreen).Assembly.GetType("Kiln.Ui+Crafting", throwOnError: true)!;
    private static readonly FieldInfo Remapping = typeof(UiEngine).GetField("_remapping", PrivateStatic)!;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string? _previousConfig = (string?)typeof(KilnPaths).GetField("_config", PrivateStatic)?.GetValue(null);
    private readonly object? _savedBindings = typeof(KeyBindings).GetField("_saved", PrivateStatic)!.GetValue(null);
    private readonly object? _savedPadKeys = typeof(KeyBindings).GetField("_savedPad", PrivateStatic)!.GetValue(null);
    private readonly object? _loadedBindings = typeof(KeyBindings).GetField("_loaded", PrivateStatic)!.GetValue(null);
    private readonly object? _loadedPath = typeof(KeyBindings).GetField("_loadedPath", PrivateStatic)?.GetValue(null);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-mouseback-" + Guid.NewGuid().ToString("N"));
    private readonly UiDraw _ui = new();
    private readonly List<KeyBinding> _bindings = [];
    private WidgetsNative.Table* _widgets;

    private static uint _widgetAnswer;
    private static int _claimValue = 1;
    private static bool _textActive;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClaimBackStub() => _claimValue;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WidgetGetInput(WidgetsNative.Input* input)
    {
        if (input == null) return 1;
        *input = new WidgetsNative.Input
        {
            Size = (uint)sizeof(WidgetsNative.Input),
            Glyphs = WidgetsNative.PadGlyphsXbox,
            Flags = WidgetsNative.InputLive | (_textActive ? WidgetsNative.InputTextActive : 0u),
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetDropdown(NativeStr id, NativeStr label, int* index, NativeStr* choices, uint count, uint flags, NativeStr error) =>
        _widgetAnswer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetTextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) =>
        _widgetAnswer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WidgetHintBar(WidgetsNative.Hint* hints, uint count) => -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint WidgetZero() => 0;

    public MouseBackTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUi.HudReflectionBackend(new FakeUiTable.Backend(), FakeUi.FakeHudTypes.Default);
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        UiLetterBoard.ResetForTests();
        ConfirmPanel.ResetForTests();
        KilnShell.ResetForTests();
        UiEngine.ResetCaptureForTests();
        _widgets = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table2));
        _widgets->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table2), Version = 1 };
        var widgetSlots = (nint*)((byte*)_widgets + sizeof(ServiceHeader));
        for (var i = 0; i < (sizeof(WidgetsNative.Table2) - sizeof(ServiceHeader)) / sizeof(nint); i++)
            widgetSlots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&WidgetZero;
        _widgets->Dropdown = &WidgetDropdown;
        _widgets->TextField = &WidgetTextField;
        _widgets->HintBar = &WidgetHintBar;
        _widgets->GetInput = null;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        UiNative.ClaimBackOverride = &ClaimBackStub;
        _claimValue = 1;
        _widgetAnswer = 0;
        _textActive = false;

        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        typeof(KeyBindings).GetField("_loaded", PrivateStatic)!.SetValue(null, false);
        typeof(KeyBindings).GetField("_saved", PrivateStatic)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));

        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
        _ui.Frame.DpiScale = 1;
        _ui.Frame.Number = 2000;
    }

    public void Dispose()
    {
        Remapping.SetValue(null, null);
        UiEngine.EndMenuFrame();
        UiEngine.ResetCaptureForTests();
        foreach (var screen in UiEngine.OpenScreens()) screen.Close();
        foreach (var b in _bindings) b.Dispose();
        Crafting.GetMethod("ScreenChanged", AnyStatic)!.Invoke(null, [GameScreen.None, GameScreen.None]);
        Crafting.GetMethod("ResetFocusForTests", AnyStatic)!.Invoke(null, null);
        ResetUrlPromptForTests();
        UiLetterBoard.ResetForTests();
        ConfirmPanel.ResetForTests();
        KilnShell.ResetForTests();
        UiNative.ScreenTargetOverride = null;
        UiNative.ClaimBackOverride = null;
        Backend.Current = _previous;
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = _previousConfig!;
        typeof(KeyBindings).GetField("_loaded", PrivateStatic)!.SetValue(null, _loadedBindings);
        typeof(KeyBindings).GetField("_saved", PrivateStatic)!.SetValue(null, _savedBindings);
        typeof(KeyBindings).GetField("_savedPad", PrivateStatic)!.SetValue(null, _savedPadKeys);
        typeof(KeyBindings).GetField("_loadedPath", PrivateStatic)?.SetValue(null, _loadedPath);
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        if (_widgets != null) NativeMemory.Free(_widgets);
        _widgets = null;
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private KeyBinding Register(string id, string key = "F2", Action? onPress = null)
    {
        var b = KeyBindings.Register(id + "." + Guid.NewGuid().ToString("N"), key, onPress, id, "Tests");
        _bindings.Add(b);
        return b;
    }

    private static object? CallShell(string name, params object?[] args)
    {
        try { return typeof(KilnShell).GetMethod(name, PrivateStatic)!.Invoke(null, args); }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    private static bool SendKey(uint vk, KeyMods mods = KeyMods.None, bool down = true, bool captured = true, bool textInput = false) =>
        UiEngine.Key(new UiNative.Key
        {
            Size = 24,
            Vk = vk,
            Mods = (uint)mods,
            Down = down ? (byte)1 : (byte)0,
            Captured = captured ? (byte)1 : (byte)0,
            TextInput = textInput ? (byte)1 : (byte)0,
        });

    [Fact]
    public void Mouse4_unwinds_confirm_modal_then_walks_back_to_history_root_and_stays_open()
    {
        FakeUiTable.MenuOpen = true;
        CallShell("OpenNow", 10.0, MenuHost.Standalone);
        typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, true);
        KilnShell.Nav.Go(ShellSection.Mods);
        KilnShell.Nav.Push("owner:lantern-keeper");  // mod Settings / detail route under Mods
        KilnShell.Nav.Focused("row:lantern-keeper");
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        var answers = new List<bool>();
        var req = ConfirmPanel.Ask(new ConfirmQuestion("Reset mod?", "Reset?", "Keep", "Reset", ConfirmTone.Destructive), a => answers.Add(a));
        Assert.NotNull(req);

        // 1. Modifier chords (Shift/Ctrl/Alt + Mouse4) do nothing at all
        FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
        foreach (var mod in new[] { KeyMods.Shift, KeyMods.Ctrl, KeyMods.Alt })
        {
            FakeUiTable.Mods = mod;
            _ui.Frame.Number++;
            CallShell("Input", _ui, 20.0, true, false, false);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.Equal("owner:lantern-keeper", KilnShell.Nav.Route);
            Assert.Empty(answers);
            Assert.True(FakeUiTable.MenuOpen);
        }

        // 2. Plain Mouse4 closes confirmation modal safely first (shell & route stay open)
        FakeUiTable.Mods = KeyMods.None;
        _ui.Frame.Number++;
        CallShell("Input", _ui, 30.0, true, false, false);
        Assert.Equal([false], answers);
        Assert.Null(ConfirmPanel.Current);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.Equal("owner:lantern-keeper", KilnShell.Nav.Route);

        // 3. Second Mouse4 walks history back to Mods list (route cleared)
        _ui.Frame.Number++;
        CallShell("Input", _ui, 40.0, false, false, false);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.True(FakeUiTable.MenuOpen);

        // 4. Third Mouse4 at start of history does nothing and keeps the shell open (GitHub kiln#300)
        KilnShell.Nav.Focused("mod:keep-focus");
        _ui.Frame.Number++;
        CallShell("Input", _ui, 50.0, false, false, false);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.True(FakeUiTable.MenuOpen);
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);
        Assert.Equal("mod:keep-focus", KilnShell.Nav.Remembered(ShellSection.Mods, ""));

        // 5. Esc still closes the shell from root
        FakeUiTable.Pressed.Clear();
        FakeUiTable.Pressed.Add(UiKey.Escape);
        _ui.Frame.Number++;
        CallShell("Input", _ui, 60.0, false, false, false);
        Assert.False(KilnShell.Nav.IsOpen);
        Assert.False(FakeUiTable.MenuOpen);
    }

    [Fact]
    public void Mouse4_respects_pageHolds_pageHeld_and_UiWidgets_HeldBack()
    {
        FakeUiTable.MenuOpen = true;
        CallShell("OpenNow", 10.0, MenuHost.Standalone);
        typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, true);
        KilnShell.Nav.Go(ShellSection.Settings);
        KilnShell.Nav.Push("owner:kiln");
        FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
        FakeUiTable.Mods = KeyMods.None;

        // pageHolds = true (e.g. PageKeys._searchTyping or Capture holding keys)
        _ui.Frame.Number++;
        var holdsPress = ShellKeys.Press(_ui.FrameNumber, pageHolds: true, pageHeld: false, modal: false, claimed: true,
            gameDialogWas: false, escape: false, padB: false, backClicked: false, queued: 0, lb: false, rb: false,
            stepClicked: false, mouseBack: _ui.MouseBackPressed());
        Assert.False(holdsPress.Back);

        // pageHeld = true (held previous frame)
        _ui.Frame.Number++;
        var heldPress = ShellKeys.Press(_ui.FrameNumber, pageHolds: false, pageHeld: true, modal: false, claimed: true,
            gameDialogWas: false, escape: false, padB: false, backClicked: false, queued: 0, lb: false, rb: false,
            stepClicked: false, mouseBack: _ui.MouseBackPressed());
        Assert.False(heldPress.Back);

        // UiWidgets.HeldBack: Active in Frame N holds Back in Frame N+1 (_backLast), and Cancelled holds Back in its frame
        _ui.Frame.Number++;
        _widgetAnswer = WidgetsNative.Active;
        var index = 0;
        _ui.Dropdown("Mode", ref index, ["A", "B"]);
        _ui.Frame.Number++;
        _widgetAnswer = WidgetsNative.Cancelled;
        _ui.Dropdown("Mode", ref index, ["A", "B"]);
        var widgetPress = ShellKeys.Press(_ui.FrameNumber, pageHolds: false, pageHeld: false, modal: false, claimed: true,
            gameDialogWas: false, escape: false, padB: false, backClicked: false, queued: 0, lb: false, rb: false,
            stepClicked: false, mouseBack: _ui.MouseBackPressed());
        Assert.False(widgetPress.Back);

        // Next frame without any active/cancelled widget: plain Mouse4 walks back from owner:kiln -> Settings directory -> Mods root
        _ui.Frame.Number++;
        _widgetAnswer = 0;
        _ui.Dropdown("Mode", ref index, ["A", "B"]);
        CallShell("Input", _ui, 60.0, false, false, false);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.Equal(ShellSection.Settings, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);

        _ui.Frame.Number++;
        CallShell("Input", _ui, 70.0, false, false, false);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
        Assert.Equal("", KilnShell.Nav.Route);

        // At history root, extra Mouse4 does nothing and leaves shell open
        _ui.Frame.Number++;
        CallShell("Input", _ui, 80.0, false, false, false);
        Assert.True(KilnShell.Nav.IsOpen);
        Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
    }

    [Fact]
    public void Mouse4_is_not_Back_while_PageKeys_is_capturing_even_before_next_Tick()
    {
        var binding = Register("test.mouse4.capture", "F2");
        var page = new PageKeys();
        page.RefreshForTests();
        var action = page.Action(binding.Id)!;
        var ctx = new ShellPageContext(new ShellNav());
        FakeUiTable.MenuOpen = true;

        // Player clicks the keyboard cell in Frame N: StartCapture arms capture immediately.
        page.StartCapture(action, KeyDevice.Keyboard);
        Assert.True(page.Capture.Armed);

        // Mouse4 arrives on the window thread BEFORE Frame N+1's Tick runs: it must bind Mouse4 (not cancel/Back).
        Assert.True(SendKey(0x05));
        SendKey(0x05, down: false);
        Assert.Equal("F2", binding.Key.ToString());  // asked first
        Assert.False(page.Capture.Armed);
        page.Answer(true);
        Assert.Equal("Mouse4", binding.Key.ToString());

        // On Frame N+1 Tick, _holdFrames started by StartCapture still calls ctx.HoldKeys() so ShellKeys never backs out.
        page.Tick(ctx);
        Assert.True(ctx.HoldsKeys);
        FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
        FakeUiTable.Mods = KeyMods.None;
        var press = ShellKeys.Press(_ui.FrameNumber, ctx.HoldsKeys, pageHeld: false, modal: false, claimed: true,
            gameDialogWas: false, escape: false, padB: false, backClicked: false, queued: 0, lb: false, rb: false,
            stepClicked: false, mouseBack: _ui.MouseBackPressed());
        Assert.False(press.Back);

        // Controller cell capture: Mouse4 is refused and keeps waiting; never triggers Back either.
        page.StartCapture(action, KeyDevice.Controller);
        Assert.True(page.Capture.Armed);
        Assert.True(SendKey(0x05));
        SendKey(0x05, down: false);
        Assert.True(page.Capture.Armed);
        Assert.Equal("Mouse4", binding.Key.ToString());
        var ctrlCtx = new ShellPageContext(new ShellNav());
        page.Tick(ctrlCtx);
        Assert.True(ctrlCtx.HoldsKeys);
    }

    [Fact]
    public void Mouse4_binds_in_ShroudForge_capture_box_and_legacy_remapping_without_backing()
    {
        var binding = Register("test.mouse4.remap", "F3");
        FakeUiTable.MenuOpen = true;

        // ShroudForge capture box: binds Mouse4 cleanly (with or without modifiers) and Capturing holds shell keys
        var captured = new List<(uint Vk, KeyMods Mods)>();
        UiEngine.ArmCapture(new UiEngine.CaptureBox("sf\ntest\nkey", (vk, scan, mods) =>
        {
            captured.Add((vk, mods));
            return UiEngine.CaptureResult.Done;
        }));
        Assert.True(SendKey(0x05));
        SendKey(0x05, down: false);
        Assert.Equal([(0x05u, KeyMods.None)], captured);
        Assert.True(ShroudForgeUi.Capturing);

        // Legacy Keys tab _remapping: plain Mouse4 binds Mouse4 cleanly without passing through
        Remapping.SetValue(null, binding.Id);
        Assert.True(SendKey(0x05));
        SendKey(0x05, down: false);
        UiEngine.AnswerInTab(change: true);
        Assert.Equal("Mouse4", binding.Key.ToString());
        Assert.Null(Remapping.GetValue(null));
    }

    [Fact]
    public void Mouse4_closes_ConfirmPanel_over_UiScreen_then_closes_screen_while_modifiers_do_nothing()
    {
        FakeUiTable.MenuOpen = false;
        var screenClosed = 0;
        using var screen = UiEngine.AddScreen(new UiScreen("Mouse4 Screen", _ => { }, new UiScreenOptions { FullScreen = true, CloseOnEscape = true }, null));
        screen.Closed += () => screenClosed++;
        screen.Open();
        Assert.Contains(screen, UiEngine.OpenScreens());

        ConfirmPanel.Observe(ConfirmHost.Screens, shellOpen: false);
        var answers = new List<bool>();
        var r = ConfirmPanel.Ask(new ConfirmQuestion("Discard?", "Discard?", "Stay", "Discard", ConfirmTone.Main), a => answers.Add(a));
        Assert.NotNull(r);
        FakeUiTable.Pressed.Clear();
        _ui.Frame.Number++;
        ConfirmPanel.Frame(_ui);  // marks ConfirmPanel as shown with a valid _shown generation

        // 1. Shift+Mouse4 on window thread must neither answer ConfirmPanel nor close the screen
        Assert.False(SendKey(0x05, mods: KeyMods.Shift, captured: true));
        Assert.Empty(answers);
        Assert.Equal(0, screenClosed);

        // 2. Plain Mouse4 on window thread is taken by ConfirmPanel.KeyBack BEFORE the UiScreen
        Assert.True(SendKey(0x05, mods: KeyMods.None, captured: true));
        Assert.True(ConfirmPanel.ScreenBack(padB: false));
        Assert.Equal(0, screenClosed);
        ConfirmPanel.Choose(false);
        Assert.Equal([false], answers);
        ConfirmPanel.Observe(ConfirmHost.None, shellOpen: false);

        // 3. TextInput active blocks plain Mouse4 from closing UiScreen
        Assert.False(SendKey(0x05, mods: KeyMods.None, captured: true, textInput: true));
        Assert.Equal(0, screenClosed);

        // 4. Plain Mouse4 with no ConfirmPanel/TextInput closes top CloseOnEscape UiScreen
        Assert.True(SendKey(0x05, mods: KeyMods.None, captured: true));
        Assert.Equal(1, screenClosed);
        Assert.Empty(UiEngine.OpenScreens());

        // 5. In play with no screen/menu, plain Mouse4 fires a mod binding normally
        var fired = 0;
        var playBind = Register("test.mouse4.play", "Mouse4", () => fired++);
        Assert.True(SendKey(0x05, mods: KeyMods.None, captured: false));
        SendKey(0x05, mods: KeyMods.None, down: false, captured: false);
        Assert.Equal(1, fired);
    }

    [Fact]
    public void Mouse4_closes_ServerDialog_UrlPrompt_PanelFocus_and_LetterBoard()
    {
        // PageServer dialog: plain Mouse4 closes when not typing/held/modal/link, Shift+Mouse4 does not
        FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
        FakeUiTable.Mods = KeyMods.None;
        Assert.True(ServerDialogKeys.Closes(escape: false, padB: false, typing: false, typedBefore: false,
            widgetHeld: false, modalUp: false, linkAsked: false, mouseBack: _ui.MouseBackPressed()));
        Assert.False(ServerDialogKeys.Closes(escape: false, padB: false, typing: true, typedBefore: false,
            widgetHeld: false, modalUp: false, linkAsked: false, mouseBack: _ui.MouseBackPressed()));
        Assert.False(ServerDialogKeys.Closes(escape: false, padB: false, typing: false, typedBefore: false,
            widgetHeld: true, modalUp: false, linkAsked: false, mouseBack: _ui.MouseBackPressed()));
        Assert.False(ServerDialogKeys.Closes(escape: false, padB: false, typing: false, typedBefore: false,
            widgetHeld: false, modalUp: true, linkAsked: false, mouseBack: _ui.MouseBackPressed()));
        Assert.False(ServerDialogKeys.Closes(escape: false, padB: false, typing: false, typedBefore: false,
            widgetHeld: false, modalUp: false, linkAsked: true, mouseBack: _ui.MouseBackPressed()));

        FakeUiTable.Mods = KeyMods.Shift;
        Assert.False(_ui.MouseBackPressed());
        Assert.False(ServerDialogKeys.Closes(escape: false, padB: false, typing: false, typedBefore: false,
            widgetHeld: false, modalUp: false, linkAsked: false, mouseBack: _ui.MouseBackPressed()));

        // UiPanelFocus: plain Mouse4 returns panel focus when not HeldBack; Shift+Mouse4 does not
        UiNative.ScreenTargetOverride = () => 12205;
        FakeUiTable.Table->Base.Base.Base.Begin = &BeginAlways;
        Crafting.GetMethod("ScreenChanged", AnyStatic)!.Invoke(null, [GameScreen.None, GameScreen.From(new UiNative.Screen
        {
            Size = (uint)Unsafe.SizeOf<UiNative.Screen>(),
            UiState = (byte)GameUiState.Play,
            HudScreen = (byte)HudScreen.StationBasedCrafting,
            Crafting = 1,
            Available = 1,
            Interaction = 0x4da88f73,
        })]);
        using var panel = (IDisposable)Crafting.GetMethod("AddPanel", AnyStatic)!.Invoke(
            null, [(UiText)"test", (Action<UiDraw, CraftingScreen>)((_, _) => { }), new CraftingPanelOptions()])!;
        Assert.True((bool)Crafting.GetMethod("FocusPanel", AnyStatic)!.Invoke(null, [panel])!);
        _ui.Frame.Number++;
        FakeUiTable.Mods = KeyMods.Shift;
        Crafting.GetMethod("DrawPanels", AnyStatic)!.Invoke(null, [_ui]);
        Assert.True((bool)Crafting.GetMethod("PanelFocused", AnyStatic)!.Invoke(null, [panel])!);
        _ui.Frame.Number++;
        FakeUiTable.Mods = KeyMods.None;
        Crafting.GetMethod("DrawPanels", AnyStatic)!.Invoke(null, [_ui]);
        Assert.False((bool)Crafting.GetMethod("PanelFocused", AnyStatic)!.Invoke(null, [panel])!);

        // UiLetterBoard: plain Mouse4 KeyBack consumes press before UiScreen without closing screen; HoldsBack blocks other MouseBackPressed
        FakeUiTable.MenuOpen = false;
        var screenClosed = 0;
        using var hostScreen = UiEngine.AddScreen(new UiScreen("Board Host", _ => { }, new UiScreenOptions(), null));
        hostScreen.Closed += () => screenClosed++;
        hostScreen.Open();
        var board = new UiLetterBoard();
        board.Open("abc");
        _ui.Frame.Number++;
        FakeUiTable.Pressed.Clear();
        board.Draw(_ui, "Name");
        Assert.False(SendKey(0x05, KeyMods.Shift, captured: true));
        Assert.Equal(0, screenClosed);
        Assert.True(SendKey(0x05, KeyMods.None, captured: true));
        Assert.Equal(0, screenClosed);
        Assert.False(_ui.MouseBackPressed());  // board holds MouseBack from other callers while open
        _ui.Frame.Number++;
        Assert.Equal(UiLetterBoardResult.Cancelled, board.Draw(_ui, "Name"));
        Assert.Equal(0, screenClosed);
        // Next plain Mouse4 after board closed now closes the hosting UiScreen
        Assert.True(SendKey(0x05, KeyMods.None, captured: true));
        Assert.Equal(1, screenClosed);

        // ChatLogPanel: LogBack steps back cleanly (search clear -> close)
        ChatLogPanel.ResetForTests();
        var prevReadAll = ChatLogPanel.ReadAll;
        var prevCloseKeys = ChatLogPanel.CloseKeys;
        try
        {
            ChatLogPanel.ReadAll = () => new ChatLogPage(1, 1, 1, 100, []);
            ChatLogPanel.CloseKeys = () => true;
            ChatLogPanel.Handle(ChatLogPanel.LogOpen, 0, default);
            ChatLogPanel.Handle(ChatLogPanel.LogCharacter, 'x', default);
            Assert.True(ChatLogPanel.IsOpen);
            Assert.Equal("x", ChatLogPanel.View.Query);
            ChatLogPanel.Handle(ChatLogPanel.LogBack, 0, default);
            Assert.True(ChatLogPanel.IsOpen);
            Assert.Equal("", ChatLogPanel.View.Query);
            ChatLogPanel.Handle(ChatLogPanel.LogBack, 0, default);
            Assert.False(ChatLogPanel.IsOpen);
        }
        finally
        {
            ChatLogPanel.ReadAll = prevReadAll;
            ChatLogPanel.CloseKeys = prevCloseKeys;
            ChatLogPanel.ResetForTests();
        }

        // UrlPromptDialog: plain Mouse4 cancels the prompt cleanly; Shift+Mouse4 does not
        try
        {
            var task = (Task)typeof(UrlPromptDialog).GetMethod("Prompt", PrivateStatic)!.Invoke(null, ["https://example.com", "example.com"])!;
            Assert.False(task.IsCompleted);
            Assert.Equal(["example.com"], UrlPromptDialog.WaitingHosts());
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            _ui.Frame.Number++;  // move past the frame where UiLetterBoard took Back
            FakeUiTable.Mods = KeyMods.Shift;
            typeof(UrlPromptDialog).GetMethod("Draw", PrivateStatic)!.Invoke(null, [_ui]);
            Assert.False(task.IsCompleted);
            _ui.Frame.Number++;
            FakeUiTable.Mods = KeyMods.None;
            typeof(UrlPromptDialog).GetMethod("Draw", PrivateStatic)!.Invoke(null, [_ui]);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Empty(UrlPromptDialog.WaitingHosts());
            Assert.Equal("Cancel", task.GetType().GetProperty("Result")!.GetValue(task)!.ToString());
        }
        finally
        {
            ResetUrlPromptForTests();
        }
    }

    [Fact]
    public void Mouse4_respects_active_TextInput_in_KilnShell_and_PanelFocus_while_LetterBoard_still_cancels()
    {
        _widgets->GetInput = &WidgetGetInput;
        try
        {
            FakeUiTable.MenuOpen = true;
            CallShell("OpenNow", 10.0, MenuHost.Standalone);
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, true);
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            FakeUiTable.Mods = KeyMods.None;

            // Active ImGui text input (e.g. a mod MenuSection InputText) blocks MouseBackPressed -> shell stays open
            _textActive = true;
            _ui.Frame.Number++;
            Assert.False(_ui.MouseBackPressed());
            CallShell("Input", _ui, 20.0, false, false, false);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);

            // UiLetterBoard has its own InputText and still cancels on plain Mouse4 via BoardMouseBackPressed
            var board = new UiLetterBoard();
            board.Open("typed");
            _ui.Frame.Number++;
            Assert.Equal(UiLetterBoardResult.Cancelled, board.Draw(_ui, "Save"));
            Assert.False(board.IsOpen);

            // Once text input is inactive (after board's HeldBack frame drains), plain Mouse4 at history root leaves shell open
            _textActive = false;
            _ui.Frame.Number += 2;
            CallShell("Input", _ui, 30.0, false, false, false);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            // Esc still closes the shell
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiKey.Escape);
            _ui.Frame.Number++;
            CallShell("Input", _ui, 40.0, false, false, false);
            Assert.False(KilnShell.Nav.IsOpen);
            Assert.False(FakeUiTable.MenuOpen);
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);

            // Crafting panel focus also stays put on Mouse4 while TextActive is true, then returns focus once inactive
            UiNative.ScreenTargetOverride = () => 12205;
            FakeUiTable.Table->Base.Base.Base.Begin = &BeginAlways;
            Crafting.GetMethod("ScreenChanged", AnyStatic)!.Invoke(null, [GameScreen.None, GameScreen.From(new UiNative.Screen
            {
                Size = (uint)Unsafe.SizeOf<UiNative.Screen>(),
                UiState = (byte)GameUiState.Play,
                HudScreen = (byte)HudScreen.StationBasedCrafting,
                Crafting = 1,
                Available = 1,
                Interaction = 0x4da88f73,
            })]);
            using var panel = (IDisposable)Crafting.GetMethod("AddPanel", AnyStatic)!.Invoke(
                null, [(UiText)"test", (Action<UiDraw, CraftingScreen>)((_, _) => { }), new CraftingPanelOptions()])!;
            Assert.True((bool)Crafting.GetMethod("FocusPanel", AnyStatic)!.Invoke(null, [panel])!);
            _textActive = true;
            _ui.Frame.Number++;
            Crafting.GetMethod("DrawPanels", AnyStatic)!.Invoke(null, [_ui]);
            Assert.True((bool)Crafting.GetMethod("PanelFocused", AnyStatic)!.Invoke(null, [panel])!);
            _textActive = false;
            _ui.Frame.Number++;
            Crafting.GetMethod("DrawPanels", AnyStatic)!.Invoke(null, [_ui]);
            Assert.False((bool)Crafting.GetMethod("PanelFocused", AnyStatic)!.Invoke(null, [panel])!);
        }
        finally
        {
            _textActive = false;
            _widgets->GetInput = null;
        }
    }

    [Fact]
    public void Mouse5_walks_forward_respects_modifiers_modals_holds_TextActive_and_rebinding()
    {
        _widgets->GetInput = &WidgetGetInput;
        try
        {
            FakeUiTable.MenuOpen = true;
            CallShell("OpenNow", 10.0, MenuHost.Standalone);
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, true);
            KilnShell.Nav.Go(ShellSection.Settings);
            KilnShell.Nav.Push("owner:kiln");
            // Walk back twice with Mouse4: Settings/owner:kiln -> Settings/"" -> Mods/""
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            _ui.Frame.Number++;
            CallShell("Input", _ui, 20.0, false, false, false);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));
            _ui.Frame.Number++;
            CallShell("Input", _ui, 30.0, false, false, false);
            Assert.Equal((ShellSection.Mods, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));
            Assert.True(KilnShell.Nav.CanGoForward());

            // 1. Modifier chords + Mouse5 do nothing
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseForward);
            foreach (var mod in new[] { KeyMods.Shift, KeyMods.Ctrl, KeyMods.Alt })
            {
                FakeUiTable.Mods = mod;
                _ui.Frame.Number++;
                Assert.False(_ui.MouseForwardPressed());
                CallShell("Input", _ui, 40.0, false, false, false);
                Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
            }
            FakeUiTable.Mods = KeyMods.None;

            // 2. TextActive blocks Mouse5 Forward
            _textActive = true;
            _ui.Frame.Number++;
            Assert.False(_ui.MouseForwardPressed());
            CallShell("Input", _ui, 50.0, false, false, false);
            Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
            _textActive = false;

            // 3. Modal blocks Mouse5 Forward (Mouse4 dismisses modal, Mouse5 does nothing)
            ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
            var answered = new List<bool>();
            ConfirmPanel.Ask(new ConfirmQuestion("Confirm?", "Ask?", "Keep", "Reset", ConfirmTone.Destructive), a => answered.Add(a));
            _ui.Frame.Number++;
            CallShell("Input", _ui, 60.0, true, false, false);
            Assert.Equal(ShellSection.Mods, KilnShell.Nav.Section);
            Assert.NotNull(ConfirmPanel.Current);
            Assert.Empty(answered);
            ConfirmPanel.Choose(false);

            // 4. pageHolds / pageHeld / UiWidgets.HeldBack block Mouse5 Forward
            _ui.Frame.Number++;
            Assert.Equal((false, false), ShellKeys.MouseHistory(_ui.FrameNumber, pageHolds: true, pageHeld: false, modal: false,
                gameDialogWas: false, mouseBack: false, mouseForward: _ui.MouseForwardPressed()));
            Assert.Equal((false, false), ShellKeys.MouseHistory(_ui.FrameNumber, pageHolds: false, pageHeld: true, modal: false,
                gameDialogWas: false, mouseBack: false, mouseForward: _ui.MouseForwardPressed()));
            _widgetAnswer = WidgetsNative.Active;
            var idx = 0;
            _ui.Dropdown("Mode", ref idx, ["A", "B"]);
            _ui.Frame.Number++;
            _widgetAnswer = WidgetsNative.Cancelled;
            _ui.Dropdown("Mode", ref idx, ["A", "B"]);
            Assert.Equal((false, false), ShellKeys.MouseHistory(_ui.FrameNumber, pageHolds: false, pageHeld: false, modal: false,
                gameDialogWas: false, mouseBack: false, mouseForward: _ui.MouseForwardPressed()));
            _widgetAnswer = 0;
            _ui.Frame.Number += 2;

            // 5. Plain Mouse5 walks forward one step per press: Mods -> Settings -> Settings/owner:kiln
            CallShell("Input", _ui, 70.0, false, false, false);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));
            _ui.Frame.Number++;
            CallShell("Input", _ui, 80.0, false, false, false);
            Assert.Equal((ShellSection.Settings, "owner:kiln"), (KilnShell.Nav.Section, KilnShell.Nav.Route));
            Assert.False(KilnShell.Nav.CanGoForward());

            // 6. Both Mouse4 and Mouse5 in the same frame perform at most one move (Back wins over Forward)
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            _ui.Frame.Number++;
            CallShell("Input", _ui, 90.0, false, false, false);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // 7. Key rebind capture takes Mouse5 (VK_XBUTTON2 = 0x06) cleanly and holds shell keys against Forward
            var binding = Register("test.mouse5.capture", "F4");
            var page = new PageKeys();
            page.RefreshForTests();
            var action = page.Action(binding.Id)!;
            page.StartCapture(action, KeyDevice.Keyboard);
            Assert.True(SendKey(0x06));
            SendKey(0x06, down: false);
            page.Answer(true);
            Assert.Equal("Mouse5", binding.Key.ToString());
            var keyCtx = new ShellPageContext(new ShellNav());
            page.Tick(keyCtx);
            Assert.True(keyCtx.HoldsKeys);
            Assert.Equal((false, false), ShellKeys.MouseHistory(_ui.FrameNumber, keyCtx.HoldsKeys, pageHeld: false, modal: false,
                gameDialogWas: false, mouseBack: false, mouseForward: _ui.MouseForwardPressed()));
        }
        finally
        {
            _textActive = false;
            _widgets->GetInput = null;
        }
    }

    [Fact]
    public void Unclaimed_shell_path_handles_Mouse4_once_keeps_menu_open_and_preserves_Esc_reopen()
    {
        // Simulate an older 32.34-33.6 kiln-ui.dll where ClaimBackSlot is absent or lapsed, so native ui.cpp cleared MenuOpen
        // on Mouse4 (and on Escape). Verify: exactly ONE history move per press even when ClaimBack flips true mid-frame,
        // Mouse4 at root keeps the menu open, and Esc unwinds then closes with reopen target intact.
        var prevBegin = FakeUiTable.Table->Base.Base.Base.Begin;
        FakeUiTable.Table->Base.Base.Base.Begin = &BeginAlways;
        try
        {
            FakeUiTable.MenuOpen = true;
            CallShell("OpenNow", 10.0, MenuHost.Standalone);
            KilnShell.Nav.Go(ShellSection.Settings);
            KilnShell.Nav.Push("owner:kiln");
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, false);
            typeof(KilnShell).GetField("_lastHost", PrivateStatic)!.SetValue(null, MenuHost.Standalone);

            // Frame 1: native dropped MenuOpen on Mouse4 (host == MenuHost.None), while ClaimBack succeeds on this frame
            // (transition false -> true: ClaimBack returns UiNative.Ok == 0). Body + Input also run and must NOT double-step.
            FakeUiTable.MenuOpen = false;
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            _claimValue = UiNative.Ok;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            // Exactly ONE step back (owner:kiln -> Settings directory, NOT two steps back to Mods), menu kept open
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 2: walk back to Mods root via unclaimed drop (ClaimBack returns non-zero -> unclaimed)
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, false);
            FakeUiTable.MenuOpen = false;
            _claimValue = 1;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Mods, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 3: extra Mouse4 at root while unclaimed keeps shell open and re-arms MenuOpen
            FakeUiTable.MenuOpen = false;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Mods, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 4: Mouse5 Forward still works even when ClaimBack fails (unclaimed, native keeps MenuOpen = true)
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseForward);
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.Standalone, default);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.Standalone, default);
            Assert.Equal((ShellSection.Settings, "owner:kiln"), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 5 & 6: Esc unwinds Settings/owner:kiln -> directory -> closes on unclaimed path, and reopen restores owner:kiln
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiKey.Escape);
            FakeUiTable.MenuOpen = false;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            FakeUiTable.MenuOpen = false;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.False(KilnShell.Nav.IsOpen);
            Assert.False(FakeUiTable.MenuOpen);

            FakeUiTable.Pressed.Clear();
            FakeUiTable.MenuOpen = true;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.Standalone, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.Equal((ShellSection.Settings, "owner:kiln"), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 7: Unclaimed Escape unwinding owner:kiln -> Settings directory when ClaimBack transitions false -> true
            // mid-frame must unwind ONCE and keep the shell open (never double-step into Close).
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, false);
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiKey.Escape);
            FakeUiTable.MenuOpen = false;
            _claimValue = UiNative.Ok;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));

            // Frame 8: Unclaimed Escape while page held keys last frame (e.g. PageKeys capture cancelled on window thread)
            // must keep the shell open instead of closing on the same Escape press.
            typeof(KilnShell).GetField("_claimed", PrivateStatic)!.SetValue(null, false);
            typeof(KilnShell).GetField("_holdKeys", PrivateStatic)!.SetValue(null, true);
            FakeUiTable.MenuOpen = false;
            _claimValue = 1;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.None, default);
            Assert.True(KilnShell.Nav.IsOpen);
            Assert.True(FakeUiTable.MenuOpen);
            Assert.Equal((ShellSection.Settings, ""), (KilnShell.Nav.Section, KilnShell.Nav.Route));
        }
        finally
        {
            FakeUiTable.Table->Base.Base.Base.Begin = prevBegin;
        }
    }

    [Fact]
    public void Explicit_request_with_target_from_closed_state_records_history_even_without_route_change()
    {
        var binding = Register("test.req.history", "F6");
        var prevBegin = FakeUiTable.Table->Base.Base.Base.Begin;
        FakeUiTable.Table->Base.Base.Base.Begin = &BeginAlways;
        try
        {
            FakeUiTable.MenuOpen = true;
            CallShell("OpenNow", 10.0, MenuHost.Standalone);
            KilnShell.Nav.Go(ShellSection.Settings);
            KilnShell.Nav.Push("owner:kiln");
            // Close directly, then open Keys with an explicit binding target (PageKeys.Open does not push a route)
            CallShell("CloseNow", 20.0, false);
            FakeUiTable.MenuOpen = false;
            KilnShell.Request(ShellSection.Keys, "binding:" + binding.Id);
            FakeUiTable.MenuOpen = true;
            _ui.Frame.Number++;
            KilnShell.Frame(_ui, MenuHost.Standalone, default);
            Assert.Equal(ShellSection.Keys, KilnShell.Nav.Section);

            // Mouse4 must step back to Settings/owner:kiln (not skip it to Settings directory)
            FakeUiTable.Pressed.Clear();
            FakeUiTable.Pressed.Add(UiDraw.KeyMouseBack);
            _ui.Frame.Number++;
            CallShell("Input", _ui, 30.0, false, false, false);
            Assert.Equal((ShellSection.Settings, "owner:kiln"), (KilnShell.Nav.Section, KilnShell.Nav.Route));
        }
        finally
        {
            FakeUiTable.Table->Base.Base.Base.Begin = prevBegin;
        }
    }

    private static void ResetUrlPromptForTests()
    {
        var waiting = (System.Collections.ICollection?)typeof(UrlPromptDialog).GetField("Waiting", PrivateStatic)?.GetValue(null);
        waiting?.GetType().GetMethod("Clear")?.Invoke(waiting, null);
        var winField = typeof(UrlPromptDialog).GetField("_window", PrivateStatic);
        if (winField?.GetValue(null) is IDisposable w)
        {
            w.Dispose();
            winField.SetValue(null, null);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BeginAlways(NativeStr title, byte* open, uint flags) => 1;
}
