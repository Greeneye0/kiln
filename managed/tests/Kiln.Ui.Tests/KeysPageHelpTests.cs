// SPDX-License-Identifier: MIT
// Optional shortcut help in the Keys page's Binding Inspector (kiln#297): KeyBinding.Help (UiText?, any thread),
// direct and window registrations, live updates and clearing while the page is open, game-language fallback,
// layout preservation when absent/empty/whitespace, capture precedence, clashes, raw ID, large UI scale wrapping/ellipsizing/omission,
// and disposal followed by ID reuse without retaining disposed bindings or confusing owners. And KeyBinding.ContextLabel
// (kiln#332): when a shortcut works, beside its description, in the inspector, at a shared key and in the search.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // Keys page and window key experimental surface

namespace Kiln.KeysPageHelpTests;

[Collection(UiSerial.Name)]
public sealed unsafe class KeysPageHelpTests : IDisposable
{
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;

    private readonly record struct DrawnText(uint Style, float X, float Y, string Text, UiToken ColorToken);

    private static readonly List<DrawnText> Texts = [];
    private static readonly List<string> ButtonIds = [];
    private static readonly List<string> SelectableIds = [];
    private static readonly Stack<UiToken?> PushedTextColor = new();
    private static float _scale = 1f, _textScale = 1f, _canvasW = 1920f, _canvasH = 1080f;
    private static float _bodyX = 356f, _bodyY = 154f, _bodyW = 921f, _bodyH = 804f;
    private static float _placedX0, _placedY0;
    private static uint _screenLanguageId = 1;
    private static string? _focusSelectableId;
    private static bool _lastSelectableFocused;
    private static string? _clickButtonId;

    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "kiln-keys-help-" + Guid.NewGuid().ToString("N"));
    private readonly object? _savedBindings = typeof(KeyBindings).GetField("_saved", Static)!.GetValue(null);
    private readonly object? _savedSlots = typeof(KeyBindings).GetField("_choices", Static)!.GetValue(null);
    private readonly object? _savedPadKeys = typeof(KeyBindings).GetField("_savedPad", Static)!.GetValue(null);
    private readonly object? _loadedBindings = typeof(KeyBindings).GetField("_loaded", Static)!.GetValue(null);
    private readonly object? _loadedPath = typeof(KeyBindings).GetField("_loadedPath", Static)?.GetValue(null);
    private readonly Dictionary<KeyBinding, KeySlots> _existingKeys = KeyBindings.All.ToDictionary(b => b, b => b.Keys);
    private readonly List<KeyBinding> _bindings = [];
    private readonly List<ModContext> _mods = [];
    private readonly ModContext? _previousHost = HostAccess.Current;

    private readonly ThemeNative.Table* _themeTable;
    private readonly WidgetsNative.Table* _widgetsTable;

    public KeysPageHelpTests()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "config"));
        KilnPaths.Root = _tempRoot;
        KilnPaths.Config = null!;
        ForgetSaved();

        FakeUiTable.Install();
        FakeUiTable.Table->Base.Base.Base.GetScreen = &GetScreen;
        FakeUiTable.Table->Base.GetCursor = &BodyCursor;
        FakeUiTable.Table->Base.DrawRectIn = &DrawRectIn;
        FakeUiTable.Table->Base.SelectableEx = &SelectableEx;
        FakeUiTable.Table->Base.GetItem = &GetItem;
        FakeUiTable.Table->Base.Base.Base.IsItemHovered = &IsItemHovered;
        FakeUiTable.Table->Base.SetKeyboardFocusHere = &FocusHere;

        _themeTable = (ThemeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _themeTable->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _themeTable->GetTokens = &GetTokens;
        _themeTable->PushTokens = &PushTokens;
        _themeTable->PushLook = &PushLook;
        _themeTable->Pop = &Pop;
        _themeTable->SetPlayer = &SetPlayer;
        _themeTable->GetScale = &GetScale;
        _themeTable->Text = &DrawStyledText;
        _themeTable->TextSize = &TextSize;
        _themeTable->GetArt = &GetArt;
        _themeTable->GetArtPath = &GetArtPath;
        _themeTable->DrawNineSlice = &DrawNineSlice;
        _themeTable->Preload = &Preload;
        _themeTable->PlaySound = &PlaySound;
        _themeTable->GetStatus = &GetThemeStatus;
        _themeTable->GetPadGlyph = &GetPadGlyph;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_themeTable;

        _widgetsTable = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _widgetsTable->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _widgetsTable->Place = &WidgetPlace;
        _widgetsTable->GetState = &GetWidgetState;
        _widgetsTable->GetInput = &GetWidgetInput;
        _widgetsTable->SetGlyphs = &SetGlyphs;
        _widgetsTable->Button = &WidgetButton;
        _widgetsTable->Toggle = &WidgetToggle;
        _widgetsTable->Check = &WidgetCheck;
        _widgetsTable->Slider = &WidgetSlider;
        _widgetsTable->Dropdown = &WidgetDropdown;
        _widgetsTable->TextField = &WidgetTextField;
        _widgetsTable->Search = &WidgetSearch;
        _widgetsTable->Tabs = &WidgetTabs;
        _widgetsTable->Divider = &WidgetDivider;
        _widgetsTable->ValueRow = &WidgetValueRow;
        _widgetsTable->Badge = &WidgetBadge;
        _widgetsTable->Hint = &WidgetHint;
        _widgetsTable->InfoTip = &WidgetInfoTip;
        _widgetsTable->FocusRing = &WidgetFocusRing;
        _widgetsTable->PanelBegin = &PanelBegin;
        _widgetsTable->PanelEnd = &PanelEnd;
        _widgetsTable->ListBegin = &WidgetListBegin;
        _widgetsTable->ListEnd = &WidgetListEnd;
        _widgetsTable->ListRow = &WidgetListRow;
        _widgetsTable->CardFn = &WidgetCard;
        _widgetsTable->ItemSlot = &WidgetItemSlot;
        _widgetsTable->Meter = &WidgetMeter;
        _widgetsTable->HintBar = &WidgetHintBar;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgetsTable;

        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        KilnText.ResetForTests();
        KilnShell.ResetForTests();
        SetScreenLanguage(1); // en-us
        // a press that ended a Keys page capture in an earlier test (another class, within its 300 ms: UiEngine.CaptureJustEnded)
        // would keep this one's name clicks from selecting a row
        UiEngine.ResetCaptureForTests();

        Texts.Clear();
        ButtonIds.Clear();
        PushedTextColor.Clear();
        _scale = 1f;
        _textScale = 1f;
        _canvasW = 1920f;
        _canvasH = 1080f;
        _focusSelectableId = null;
        _lastSelectableFocused = false;
        _clickButtonId = null;
    }

    public void Dispose()
    {
        UiEngine.ResetCaptureForTests();
        FakeUiTable.MenuOpen = false;
        HostAccess.Current = _previousHost;
        foreach (var b in _bindings) b.Dispose();
        foreach (var m in _mods) m.Retire();
        foreach (var (b, keys) in _existingKeys) b.Keys = keys;
        if (KilnShell.Provided(ShellSection.Keys) is PageKeys k)
        {
            k.SearchForTests("");
            k.RefreshForTests();
        }
        SetScreenLanguage(0);
        KilnShell.ResetForTests();
        KilnText.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        RestoreSaved();
        Backend.Current = _previousBackend;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_themeTable);
        NativeMemory.Free(_widgetsTable);
        Texts.Clear();
        ButtonIds.Clear();
        SelectableIds.Clear();
        Sounds.Clear();
        PushedTextColor.Clear();
        _focusSelectableId = null;
        _lastSelectableFocused = false;
        _clickButtonId = null;
        try { Directory.Delete(_tempRoot, true); }
        catch (IOException) { }
    }

    private void RestoreSaved()
    {
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, _loadedBindings);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, _savedBindings);
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, _savedPadKeys);
        typeof(KeyBindings).GetField("_choices", Static)!.SetValue(null, _savedSlots);
        typeof(KeyBindings).GetField("_loadedPath", Static)?.SetValue(null, _loadedPath);
    }

    private static void ForgetSaved()
    {
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, false);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static void SetScreenLanguage(uint languageId)
    {
        _screenLanguageId = languageId;
        var field = Type.GetType("Kiln.Ui+Screens, Kiln.Ui")!.GetField("_current", Static)!;
        var screen = new GameScreen(GameUiState.Play, HudScreen.InGame, ScreenKind.InGame, 0, null, languageId, 1);
        field.SetValue(null, new StrongBox<GameScreen>(screen));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreen(UiNative.Screen* s)
    {
        var size = s->Size;
        *s = default;
        s->Size = size;
        s->UiState = (byte)GameUiState.PreGame;
        s->Available = 1;
        s->Language = _screenLanguageId;
        return UiNative.Ok;
    }

    private KeyBinding Register(string id, string key, string description, string category)
    {
        var b = KeyBindings.Register(id, key, null, description, category);
        _bindings.Add(b);
        return b;
    }

    private ModContext NewMod(string id, string name, ulong owner)
    {
        var m = HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(m);
        return m;
    }

    private static string Str(NativeStr s) => s.Len == 0 || s.Ptr == null ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BodyCursor(UiNative.Cursor* c)
    {
        var size = c->Size;
        *c = default;
        c->Size = size;
        c->WindowX = _bodyX;
        c->WindowY = _bodyY;
        c->WindowWidth = _bodyW;
        c->WindowHeight = _bodyH;
        c->AvailWidth = _bodyW;
        c->AvailHeight = _bodyH;
        c->FontSize = 16;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte SelectableEx(NativeStr label, byte selected, uint flags, float w, float h)
    {
        var id = Str(label);
        SelectableIds.Add(id);
        _lastSelectableFocused = _focusSelectableId is not null && id == _focusSelectableId && (flags & (uint)UiSelectableFlags.Disabled) == 0;
        if (_clickButtonId == id && (flags & (uint)UiSelectableFlags.Disabled) == 0)
        {
            _clickButtonId = null;
            return 1;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetItem(UiNative.Item* it)
    {
        var size = it->Size;
        *it = default;
        it->Size = size;
        it->Focused = _lastSelectableFocused ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte IsItemHovered() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawRectIn(uint layer, float x0, float y0, float x1, float y1, uint c, float r, float t) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetTokens(ThemeNative.Tokens* t)
    {
        var d = UiGameLook.Defaults();
        d.TextScale = _textScale;
        *t = d;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PushTokens(ThemeNative.Override* o)
    {
        UiToken? ink = null;
        if (o->TypeMask != 0)
        {
            var tt = (ThemeNative.TypeToken*)o->Type;
            for (var i = 0; i < ThemeNative.TypeStyles; i++)
            {
                if ((o->TypeMask & (1u << i)) != 0)
                {
                    ink = (UiToken)tt[i].Color;
                    break;
                }
            }
        }
        PushedTextColor.Push(ink);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PushLook(uint flags)
    {
        PushedTextColor.Push(null);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Pop()
    {
        if (PushedTextColor.Count > 0) PushedTextColor.Pop();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScale(ThemeNative.Scale* s)
    {
        *s = new ThemeNative.Scale
        {
            Size = s->Size, Source = 1, Value = _scale, PixelsPerUnit = _scale, GameScale = 1, PlayerScale = _scale,
            TextScale = _textScale, CanvasWidth = _canvasW, CanvasHeight = _canvasH, UiFrame = 1,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawStyledText(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        var ink = PushedTextColor.Count > 0 && PushedTextColor.Peek() is { } ov
            ? ov
            : UiGameLook.Tokens.TypeOf((GameTextStyle)style).Color;
        lock (Texts) Texts.Add(new DrawnText(style, x, y, Str(text), ink));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        var s = size > 0 ? size : UiGameLook.Tokens.TypeOf((GameTextStyle)style).Size;
        if (s <= 0) s = 18;
        var ts = _textScale > 0 ? _textScale : 1f;
        *w = text.Len * s * 0.45f * ts * _scale;
        *h = s * 1.2f * ts * _scale;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArt(uint id, ThemeNative.Art* a) { a->State = 0; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArtPath(NativeStr path, ThemeNative.Art* a) { a->State = 0; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlayer(ThemeNative.Player* p) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawNineSlice(ulong image, ThemeNative.NineSlice* n) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Preload() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlaySound(uint s)
    {
        Sounds.Add(s);
        return 0;
    }

    private static readonly List<uint> Sounds = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetThemeStatus(ThemeNative.Status* s) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetPadGlyph(uint family, uint button, ThemeNative.Art* a) { a->State = 0; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetPlace(float x0, float y0, float x1, float y1)
    {
        _placedX0 = x0;
        _placedY0 = y0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetWidgetState(WidgetsNative.State* s)
    {
        *s = new WidgetsNative.State { Size = s->Size };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusHere(int offset) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetWidgetInput(WidgetsNative.Input* i)
    {
        *i = new WidgetsNative.Input { Size = i->Size };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGlyphs(uint family) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetButton(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        var s = Str(id);
        lock (ButtonIds) ButtonIds.Add(s);
        lock (ButtonPlaces) ButtonPlaces.Add((s, _cursorY, flags));
        if (_clickButtonId is not null && s.Contains(_clickButtonId, StringComparison.Ordinal))
        {
            _clickButtonId = null;
            return WidgetsNative.Clicked;
        }
        return 0;
    }

    // Each button drawn: its id, the cursor's height it was drawn at (FakeUiTable.OnSetCursorPos, where a test sets it) and
    // its flags (WidgetsNative.FCompact)
    private static readonly List<(string Id, float Y, uint Flags)> ButtonPlaces = [];
    private static float _cursorY;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetToggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetCheck(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetSlider(NativeStr id, NativeStr label, float* v, float min, float max, float step, NativeStr fmt, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetDropdown(NativeStr id, NativeStr label, int* idx, NativeStr* items, uint count, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetTextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr ph, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetSearch(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetTabs(NativeStr id, NativeStr* labels, uint count, int* sel, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetDivider(NativeStr label, NativeStr error) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetValueRow(NativeStr label, NativeStr val, uint tone) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetBadge(NativeStr label, uint tone, uint flags)
    {
        lock (Texts) Texts.Add(new DrawnText((uint)GameTextStyle.UiControl, MathF.Max(_placedX0, _infoX + 1), _placedY0, Str(label), UiToken.Ink));
        return 0;
    }

    private static float _infoX = 1299f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetHint(uint action, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetInfoTip(NativeStr text, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetFocusRing(float x0, float y0, float x1, float y1) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PanelEnd() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte WidgetListBegin(NativeStr id, uint style, float h, WidgetsNative.ListState* state) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetListEnd(WidgetsNative.ListState* state) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetListRow(NativeStr id, WidgetsNative.Row* row, uint flags) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetCard(NativeStr id, WidgetsNative.Card* card, uint flags) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetItemSlot(NativeStr id, ulong img, uint rarity, uint flags, NativeStr corner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetMeter(NativeStr label, float frac, NativeStr val, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WidgetHintBar(WidgetsNative.Hint* hints, uint count) => 0;

    private static (List<DrawnText> Book, List<DrawnText> Info, List<string> Buttons, PageRect InfoRect, float Scale) Draw(
        PageKeys page, string? focusCell = null, float width = 1920f, float height = 1080f, float scale = 1f, float textScale = 1f, bool mouse = false,
        ShellDevice device = ShellDevice.Keyboard)
    {
        _focusSelectableId = focusCell;
        _textScale = textScale;
        _scale = ShellLayout.Fit(width, height, scale);
        _canvasW = width / _scale;
        _canvasH = height / _scale;
        var layout = ShellLayout.Compute(width, height, scale, UiGameLook.Tokens);
        var split = SystemSplit.Of(layout.Content, layout.Scale);
        var s = layout.Scale;
        _infoX = split.Info.X;
        _bodyX = split.Book.X + s;
        _bodyY = split.Book.Y + 163f * s;
        _bodyW = split.Book.Width - 2f * s;
        _bodyH = Math.Max(40f * s, split.Book.Height - 221f * s);
        Texts.Clear();
        ButtonIds.Clear();
        ButtonPlaces.Clear();
        SelectableIds.Clear();
        var ui = new UiDraw();
        ui.Frame.Width = (int)width;
        ui.Frame.Height = (int)height;
        ui.Frame.DpiScale = 1;
        ui.Frame.Number++;
        var nav = new ShellNav();
        nav.Open(ShellSection.Keys);
        var ctx = new ShellPageContext(nav)
        {
            Content = layout.Content,
            Scale = layout.Scale,
            NavVisible = !mouse,
            NowMs = 0,
            Device = device,
        };
        ctx.BeginFrame(nav.TakeEntry());
        page.Draw(ui, ctx);
        var book = Texts.Where(t => t.X < split.Info.X).ToList();
        var info = Texts.Where(t => t.X >= split.Info.X).ToList();
        return (book, info, [.. ButtonIds], split.Info, s);
    }

    private static string Join(IEnumerable<DrawnText> texts) => string.Join(" ", texts.Select(t => t.Text));

    [Fact]
    public void Public_register_and_window_key_signatures_remain_unchanged_and_support_optional_help()
    {
        var reg = typeof(KeyBindings).GetMethod(nameof(KeyBindings.Register), BindingFlags.Public | BindingFlags.Static)!;
        Assert.Equal(typeof(KeyBinding), reg.ReturnType);
        Assert.Equal([typeof(string), typeof(string), typeof(Action), typeof(string), typeof(string)],
            reg.GetParameters().Select(p => p.ParameterType));
        Assert.True(reg.GetParameters()[3].HasDefaultValue && reg.GetParameters()[3].DefaultValue is null);
        Assert.True(reg.GetParameters()[4].HasDefaultValue && reg.GetParameters()[4].DefaultValue is null);

        var win = typeof(KeyBindings).GetMethod(nameof(KeyBindings.RegisterWindowKey), BindingFlags.Public | BindingFlags.Static)!;
        Assert.Equal(typeof(KeyBinding), win.ReturnType);
        Assert.Equal([typeof(string), typeof(string), typeof(string), typeof(string)],
            win.GetParameters().Select(p => p.ParameterType));
        Assert.True(win.GetParameters()[2].HasDefaultValue && win.GetParameters()[2].DefaultValue is null);
        Assert.True(win.GetParameters()[3].HasDefaultValue && win.GetParameters()[3].DefaultValue is null);

        var helpProp = typeof(KeyBinding).GetProperty(nameof(KeyBinding.Help), BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(helpProp);
        Assert.Equal(typeof(UiText), helpProp!.PropertyType);
        Assert.True(helpProp.GetMethod is { IsPublic: true });
        Assert.True(helpProp.SetMethod is { IsPublic: true });
        Assert.NotNull(helpProp.GetCustomAttribute<AnyThreadAttribute>());

        // Existing call shapes compile and run without specifying Help.
        var direct = Register("help.compat." + Guid.NewGuid().ToString("N"), "F8", "Highlight nearby", "Worst Map Mod");
        Assert.Null(direct.Help);
        direct.Help = "Double-tap during gameplay to reveal nearby objects for 14 seconds.";
        Assert.Equal("Double-tap during gameplay to reveal nearby objects for 14 seconds.", direct.Help!.ToString());
        direct.Help = null;
        Assert.Null(direct.Help);

        var window = KeyBindings.RegisterWindowKey("help.win.compat." + Guid.NewGuid().ToString("N"), "R", "Refresh pins", "Worst Map Mod");
        _bindings.Add(window);
        Assert.Null(window.Help);
        window.Help = UiText.Of(("en", "Refresh markers while the map window is open."), ("de", "Markierungen aktualisieren."));
        Assert.Equal("Refresh markers while the map window is open.", window.Help!.For("en-us"));
    }

    [Fact]
    public void Inspector_shows_help_while_keeping_short_label_and_supports_live_replace_and_clear()
    {
        var b = Register("help.live." + Guid.NewGuid().ToString("N"), "F", "Highlight nearby", "The Worst Map Mod");
        b.Help = "Double-tap during gameplay to reveal nearby unopened chests, unread lore, and quest targets through walls for 14 seconds.";
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        var (book, info, _, _, _) = Draw(page, cell);
        Assert.Contains(book, t => t.Text == "Highlight nearby");
        Assert.DoesNotContain("Double-tap", Join(book));
        Assert.Contains(info, t => t.Text == "Highlight nearby" && t.Style == (uint)GameTextStyle.UiWindowTitle);
        Assert.Contains("The Worst Map Mod", Join(info));
        Assert.Contains("Double-tap during gameplay", Join(info));
        Assert.Contains("14 seconds.", Join(info));

        // Live replacement when a mod setting changes (key, label, category and count unchanged; page stays open).
        b.Help = "Double-tap during gameplay to reveal nearby objects for 20 seconds.";
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("20 seconds.", Join(info));
        Assert.DoesNotContain("14 seconds.", Join(info));

        // Clearing via null, empty string, and whitespace-only string immediately hides help.
        foreach (var cleared in new UiText?[] { null, "", "   \t\r\n  " })
        {
            b.Help = cleared;
            (_, info, _, _, _) = Draw(page, cell);
            Assert.DoesNotContain("Double-tap", Join(info));
            Assert.Contains(info, t => t.Text == "Highlight nearby" && t.Style == (uint)GameTextStyle.UiWindowTitle);
        }

        // Updating Help from a worker thread ([AnyThread]) shows up on the next frame.
        var worker = new Thread(() => b.Help = "Updated from a background thread.");
        worker.Start();
        worker.Join();
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Updated from a background thread.", Join(info));
    }

    [Fact]
    public void A_description_in_several_languages_follows_the_games_language_on_an_open_page()
    {
        var b = Register("desc.lang." + Guid.NewGuid().ToString("N"), "F", "Dive bomb", "Worst Map Mod");
        b.DescriptionText = UiText.Of(("en", "Dive bomb"), ("de", "Sturzflug"));
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        SetScreenLanguage(1);  // en-us
        var (list, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Dive bomb", Join(list));
        Assert.Contains("Dive bomb", Join(info));

        SetScreenLanguage(3);  // de-de, with nothing else changed
        (list, info, _, _, _) = Draw(page, cell);
        Assert.Equal("Sturzflug", b.Description);
        Assert.Contains("Sturzflug", Join(list));
        Assert.Contains("Sturzflug", Join(info));
        Assert.DoesNotContain("Dive bomb", Join(list) + Join(info));

        SetScreenLanguage(5);  // fr-fr: not given, so English
        Draw(page, cell);
        Assert.Equal("Dive bomb", b.Description);

        b.Description = "Dive";  // a plain text set later is the text for every language
        SetScreenLanguage(3);
        (list, _, _, _, _) = Draw(page, cell);
        Assert.Equal("Dive", b.Description);
        Assert.DoesNotContain("Sturzflug", Join(list));
    }

    [Fact]
    public void Reading_a_description_in_several_languages_again_makes_no_new_text()
    {
        var b = Register("desc.same." + Guid.NewGuid().ToString("N"), "F", "Dive bomb", "Worst Map Mod");
        b.DescriptionText = UiText.Of(("en", "Dive bomb"), ("de", "Sturzflug"));
        SetScreenLanguage(3);
        Assert.Equal("Sturzflug", b.Description);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) _ = b.Description;  // the Keys page reads every binding's each frame
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void Inspector_follows_game_language_and_UiText_fallbacks_even_when_key_and_label_never_change()
    {
        var b = Register("help.lang." + Guid.NewGuid().ToString("N"), "F", "Highlight nearby", "Worst Map Mod");
        b.Help = UiText.Of(
            ("en", "Double-tap to reveal nearby objects for 14 seconds."),
            ("de-de", "Doppelt tippen, um Objekte 14 Sekunden lang anzuzeigen."),
            ("pt", "Toque duas vezes para revelar objetos por 14 segundos."));
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        SetScreenLanguage(1); // en-us -> en
        var (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Double-tap to reveal nearby objects for 14 seconds.", Join(info));

        SetScreenLanguage(3); // de-de -> exact match
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Doppelt tippen", Join(info));
        Assert.DoesNotContain("Double-tap", Join(info));

        SetScreenLanguage(16); // pt-br -> primary language "pt" fallback
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Toque duas vezes", Join(info));

        SetScreenLanguage(5); // fr-fr -> "en" fallback
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Double-tap to reveal nearby objects for 14 seconds.", Join(info));

        // Explicit blank translation for the active language omits help while leaving English intact.
        b.Help = UiText.Of(("en", "English only help"), ("de", "   "));
        SetScreenLanguage(3); // de-de -> "de" -> blank -> omitted
        (_, info, _, _, _) = Draw(page, cell);
        Assert.DoesNotContain("English only help", Join(info));
        SetScreenLanguage(1); // en-us -> "en"
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("English only help", Join(info));
    }

    [Fact]
    public void Window_key_shows_help_in_inspector_while_keeping_window_key_semantics()
    {
        var b = KeyBindings.RegisterWindowKey("help.win." + Guid.NewGuid().ToString("N"), "R", "Refresh pins", "Worst Map Mod");
        _bindings.Add(b);
        b.Help = "Refreshes nearby map markers while the mod window is open.";
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        var action = page.Action(b.Id);
        Assert.NotNull(action);
        Assert.Equal("kiln", action!.Window);
        Assert.False(action.Accepts(KeyDevice.Controller));
        Assert.Equal("Refreshes nearby map markers while the mod window is open.", action.Help);

        var (book, info, _, _, _) = Draw(page, cell);
        Assert.Contains(book, t => t.Text == "Refresh pins");
        Assert.Contains("Refreshes nearby map markers", Join(info));
    }

    [Fact]
    public void Absent_empty_and_whitespace_help_keep_existing_inspector_layout_and_labels()
    {
        var b = Register("help.layout." + Guid.NewGuid().ToString("N"), "F6", "Highlight nearby", "Worst Map Mod");
        var other = Register("help.layout.other." + Guid.NewGuid().ToString("N"), "F6", "Other action", "Other Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:RT+RB"));
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        var (bookNone, infoNone, buttonsNone, _, _) = Draw(page, cell);

        b.Help = "";
        var (bookEmpty, infoEmpty, buttonsEmpty, _, _) = Draw(page, cell);
        Assert.Equal(bookNone, bookEmpty);
        Assert.Equal(infoNone, infoEmpty);
        Assert.Equal(buttonsNone, buttonsEmpty);

        b.Help = "  \t\n  ";
        var (bookBlank, infoBlank, buttonsBlank, _, _) = Draw(page, cell);
        Assert.Equal(bookNone, bookBlank);
        Assert.Equal(infoNone, infoBlank);
        Assert.Equal(buttonsNone, buttonsBlank);

        // Toggle raw ID on and verify blank help still matches absent help pixel-for-pixel.
        _clickButtonId = "kiln.keys.raw";
        Draw(page, cell);
        b.Help = null;
        var (_, infoRawNone, _, _, _) = Draw(page, cell);
        Assert.Contains(infoRawNone, t => t.Text == "# " + b.Id);
        b.Help = "   ";
        var (_, infoRawBlank, _, _, _) = Draw(page, cell);
        Assert.Equal(infoRawNone, infoRawBlank);
        Assert.NotNull(other);
    }

    // Unbind comes up where Cancel stood when the key has nothing to reset: the second click of a double-click on Cancel
    // unbound the key (kiln#378, Maskinen, seen in the game)
    [Fact]
    public void The_second_click_of_a_double_click_on_Cancel_presses_nothing_that_came_up_under_it()
    {
        var b = Register("twice." + Guid.NewGuid().ToString("N"), "F9", "Open the map twice", "Twice");
        var page = new PageKeys();
        long now = 0;
        page.ClockForTests = () => now;
        var cell = "##kiln.keys." + b.Id + ".k";
        Draw(page, cell);
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        var listening = Draw(page, cell).Buttons;
        Assert.Contains("kiln.keys.cancel", listening[1], StringComparison.Ordinal);  // "Add a second key" stands over it
        _clickButtonId = "kiln.keys.cancel";
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.False(page.Capture.Armed);
        var after = Draw(page, cell, mouse: true).Buttons;
        // the panel's buttons stand on its foot: "Add a second key" is where Cancel was (the last but one, counted from there)
        Assert.Equal(listening.Count, after.Count);
        Assert.Contains("kiln.keys.addkey", after[^2], StringComparison.Ordinal);
        now += 300;
        _clickButtonId = "kiln.keys.addkey";  // the second click
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);  // it reached the button
        Assert.False(page.Capture.Armed);
        Assert.Equal("F9", b.KeyboardKey.ToString());
        now += 250;  // a click of its own, later
        _clickButtonId = "kiln.keys.addkey";
        Draw(page, cell, mouse: true);
        Assert.True(page.Capture.Armed);
    }

    // The same for Unbind and Reset to default. A changed key's Unbind leaves Reset to default where Unbind stood (the owner's
    // Reset stays under it), and while another key of the owner is changed, Reset to default leaves Unbind where it stood: the
    // second click of a double-click on either undid it.
    [Fact]
    public void The_second_click_of_a_double_click_on_Unbind_or_Reset_presses_nothing_that_came_up_under_it()
    {
        var b = Register("twice.ur." + Guid.NewGuid().ToString("N"), "F9", "Open the map twice", "Twice");
        var c = Register("twice.uc." + Guid.NewGuid().ToString("N"), "F8", "Close the map twice", "Twice");
        Assert.True(KeyBindings.Rebind(b.Id, "F10"));
        Assert.True(KeyBindings.Rebind(c.Id, "F11"));  // the owner keeps a changed key: its Reset stays
        var page = new PageKeys();
        page.SearchForTests("Twice");
        long now = 0;
        page.ClockForTests = () => now;
        var cell = "##kiln.keys." + b.Id + ".k";
        // the button that came up where `pressed` stood: the buttons stand on the panel's foot, so counted from the bottom
        static string Under(List<string> before, string pressed, List<string> after)
        {
            var fromFoot = before.Count - before.FindIndex(id => id.Contains(pressed, StringComparison.Ordinal));
            Assert.InRange(fromFoot, 1, after.Count);
            return after[after.Count - fromFoot];
        }

        var before = Draw(page, cell, mouse: true).Buttons;  // Reset to default, Unbind, the owner's Reset, Show raw ID
        _clickButtonId = "kiln.keys.unbind";
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.True(b.KeyboardKey.IsNone, "Unbind unbinds");
        var after = Draw(page, cell, mouse: true).Buttons;
        var under = Under(before, "kiln.keys.unbind", after);
        Assert.EndsWith("##kiln.keys.reset", under, StringComparison.Ordinal);  // Reset to default, not the owner's
        now += 300;
        _clickButtonId = under;  // Unbind's second click
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);  // it reached the button
        Assert.True(b.KeyboardKey.IsNone, $"Unbind's second click pressed what came up under it: {b.KeyboardKey}");
        Assert.Equal(after, Draw(page, cell, mouse: true).Buttons);

        now += 1000;
        before = after;
        _clickButtonId = under;  // Reset to default, a click of its own
        Draw(page, cell, mouse: true);
        Assert.Equal("F9", b.KeyboardKey.ToString());
        after = Draw(page, cell, mouse: true).Buttons;
        under = Under(before, under, after);
        Assert.Contains("kiln.keys.unbind", under, StringComparison.Ordinal);
        now += 300;
        _clickButtonId = under;  // Reset's second click
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Equal("F9", b.KeyboardKey.ToString());

        // Show raw ID moves no button: a click straight after it counts
        now += 1000;
        _clickButtonId = "kiln.keys.raw";
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);
        _clickButtonId = "kiln.keys.unbind";
        Draw(page, cell, mouse: true);
        Assert.True(b.KeyboardKey.IsNone, "a click straight after Show raw ID counts");
    }

    // The guard holds only a click where the pressed button stood: a quick click on another of the panel's buttons (Unbind,
    // then at once the owner's reset under where it stood) is a press of its own
    [Fact]
    public void A_quick_click_on_another_side_panel_button_is_a_press_of_its_own()
    {
        var b = Register("quick.ur." + Guid.NewGuid().ToString("N"), "F9", "Open the map quick", "Quick");
        var c = Register("quick.uc." + Guid.NewGuid().ToString("N"), "F8", "Close the map quick", "Quick");
        Assert.True(KeyBindings.Rebind(b.Id, "F10"));
        Assert.True(KeyBindings.Rebind(c.Id, "F11"));  // the owner keeps a changed key: its Reset stays
        var page = new PageKeys();
        page.SearchForTests("Quick");
        long now = 0;
        page.ClockForTests = () => now;
        var cell = "##kiln.keys." + b.Id + ".k";
        var before = Draw(page, cell, mouse: true).Buttons;  // Reset to default, Unbind, the owner's Reset, Show raw ID
        Assert.Contains(before, id => id.EndsWith("##kiln.keys.resetowner", StringComparison.Ordinal));
        _clickButtonId = "kiln.keys.unbind";
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.True(b.KeyboardKey.IsNone, "Unbind unbinds");
        Assert.Contains(Draw(page, cell, mouse: true).Buttons, id => id.EndsWith("##kiln.keys.resetowner", StringComparison.Ordinal));
        now += 100;  // at once
        _clickButtonId = "kiln.keys.resetowner";
        Draw(page, cell, mouse: true);
        Assert.Null(_clickButtonId);  // it reached the button
        var asked = Draw(page, cell, mouse: true).Buttons;
        Assert.Contains(asked, id => id.EndsWith("##kiln.keys.keep", StringComparison.Ordinal));
        Assert.Contains(asked, id => id.EndsWith("##kiln.keys.resetgroup", StringComparison.Ordinal));
        Assert.True(b.KeyboardKey.IsNone);
        Assert.Equal("F11", c.KeyboardKey.ToString());
    }

    // The buttons change size between the two clicks: at 150 % UI scale on a 1080p screen Cancel and Unbind (while the page
    // listens, the action having its second key already) are the full buttons and the four after Cancel (Reset to default,
    // Unbind, the owner's Reset, Show raw ID) the compact ones, so Unbind comes up part of a step higher than Cancel stood
    // (its top more than half a step from Cancel's) and still reaches into Cancel's place: the second click of a double-click
    // on Cancel's upper edge unbound the key, kiln#378 again. It is held, and a quick click on a button clear of Cancel's
    // place is a press of its own.
    [Fact]
    public void The_second_click_of_a_double_click_is_held_also_when_the_buttons_change_size()
    {
        var b = Register("resize.r." + Guid.NewGuid().ToString("N"), "F9", "Open the map resized", "Resized");
        var c = Register("resize.c." + Guid.NewGuid().ToString("N"), "F8", "Close the map resized", "Resized");
        Assert.True(KeyBindings.Rebind(b.Id, "F10"));
        Assert.True(KeyBindings.Rebind(c.Id, "F11"));  // the owner keeps a changed key: its Reset stays
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard.extra", "F6"));  // no "Add a second key" in the Keyboard column
        var page = new PageKeys();
        page.SearchForTests("Resized");
        long now = 0;
        page.ClockForTests = () => now;
        var cell = "##kiln.keys." + b.Id + ".k";
        static bool Compact((string Id, float Y, uint Flags) p) => (p.Flags & WidgetsNative.FCompact) != 0;
        FakeUiTable.OnSetCursorPos = (_, y) => _cursorY = y;
        try
        {
            var after = Draw(page, cell, scale: 1.5f, mouse: true).Buttons;
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            var scale = Draw(page, cell, scale: 1.5f, mouse: true).Scale;
            var listening = ButtonPlaces.ToList();
            Assert.Equal(2, listening.Count);
            Assert.DoesNotContain(listening, Compact);  // the full buttons
            var cancel = listening[0];
            Assert.EndsWith("##kiln.keys.cancel", cancel.Id, StringComparison.Ordinal);

            _clickButtonId = "kiln.keys.cancel";
            Draw(page, cell, scale: 1.5f, mouse: true);
            Assert.Null(_clickButtonId);
            Assert.False(page.Capture.Armed);
            Assert.Equal(after, Draw(page, cell, scale: 1.5f, mouse: true).Buttons);
            var places = ButtonPlaces.ToList();
            Assert.Equal(4, places.Count);
            Assert.All(places, x => Assert.True(Compact(x)));  // the compact ones
            var tokens = UiGameLook.Defaults();
            var full = scale * tokens.Metrics[(int)UiMetric.ButtonHeight];
            var compact = scale * UiKit.CompactButtonHeightUnits;
            var compactStep = scale * (UiKit.CompactButtonHeightUnits + 10);
            // the button the second click lands on: it reaches into Cancel's place, its top more than half a step from Cancel's
            var under = Assert.Single(places, x => x.Y < cancel.Y + full && x.Y + compact > cancel.Y && MathF.Abs(x.Y - cancel.Y) >= compactStep / 2);
            Assert.EndsWith("##kiln.keys.unbind", under.Id, StringComparison.Ordinal);
            now += 100;
            _clickButtonId = under.Id;  // the second click
            Draw(page, cell, scale: 1.5f, mouse: true);
            Assert.Null(_clickButtonId);  // it reached the button
            Assert.False(page.Capture.Armed);
            Assert.Equal("F10", b.KeyboardKey.ToString());

            // Reset to default, the top button, stands clear of Cancel's place: a quick click on it is a press of its own
            var reset = places[0];
            Assert.EndsWith("##kiln.keys.reset", reset.Id, StringComparison.Ordinal);
            Assert.True(reset.Y + compact <= cancel.Y);
            now += 50;
            _clickButtonId = reset.Id;
            Draw(page, cell, scale: 1.5f, mouse: true);
            Assert.Null(_clickButtonId);
            Assert.Equal("F9", b.KeyboardKey.ToString());
            Assert.Equal("F11", c.KeyboardKey.ToString());
        }
        finally
        {
            FakeUiTable.OnSetCursorPos = null;
            _cursorY = 0;
        }
    }

    // Enter and a controller's A press only the button with the focus, and a button that comes up has none (Cancel and the
    // answers send it back to the cell, Unbind and Reset too on a controller): the guard holds only the pointer, so a quick
    // press from the keys or a controller is never lost
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keys_and_a_controller_are_not_held_after_a_press(bool pad)
    {
        var b = Register("twice.nav." + Guid.NewGuid().ToString("N"), "F9", "Open the map twice", "Twice");
        var page = new PageKeys();
        page.ClockForTests = () => 0;  // every press in the same instant
        var device = pad ? ShellDevice.Gamepad : ShellDevice.Keyboard;
        var cell = "##kiln.keys." + b.Id + ".k";
        Draw(page, cell, device: device);
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        Draw(page, cell, device: device);
        _clickButtonId = "kiln.keys.cancel";
        Draw(page, cell, device: device);
        Assert.Null(_clickButtonId);
        Assert.False(page.Capture.Armed);
        _clickButtonId = "kiln.keys.unbind";
        Draw(page, cell, device: device);
        Assert.Null(_clickButtonId);
        Assert.True(b.KeyboardKey.IsNone, $"Unbind straight after Cancel ({device}) was held: {b.KeyboardKey}");
        _clickButtonId = Draw(page, cell, device: device).Buttons.Single(id => id.EndsWith("##kiln.keys.reset", StringComparison.Ordinal));
        Draw(page, cell, device: device);
        Assert.Null(_clickButtonId);
        Assert.Equal("F9", b.KeyboardKey.ToString());
    }

    [Fact]
    public void Clicking_an_action_inspects_its_conflicts_without_rebinding_and_keeps_selection()
    {
        var a = Register("map." + Guid.NewGuid().ToString("N"), "Shift+F", "Search the world map", "Map");
        Register("find." + Guid.NewGuid().ToString("N"), "Shift+F", "Search off map", "Find");
        var other = Register("other." + Guid.NewGuid().ToString("N"), "G", "Other action", "Other");
        var page = new PageKeys();
        var previous = "##kiln.keys." + other.Id + ".k";
        Draw(page, previous);
        _clickButtonId = "##kiln.keys." + a.Id + ".name";
        var (_, info, _, _, _) = Draw(page, previous, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Contains("Search the world map", Join(info));
        Assert.Contains("Search off map", Join(info));
        Assert.False(page.Capture.Armed);
        Assert.Contains("Search off map", Join(Draw(page, mouse: true).Info));
        Assert.Equal("Shift+F", a.KeyboardKey.ToString());
        _clickButtonId = "##kiln.keys." + a.Id + ".k";
        Draw(page, mouse: true);
        Assert.True(page.Capture.Armed);
        Assert.Equal(a.Id, page.Capture.Id);
    }

    [Fact]
    public void Clicking_a_name_plays_the_focus_sound_once_as_selecting_a_cell_does()
    {
        var a = Register("sound.a." + Guid.NewGuid().ToString("N"), "F7", "Sound first", "Sound Owner");
        var b = Register("sound.b." + Guid.NewGuid().ToString("N"), "F8", "Sound second", "Sound Owner");
        var page = new PageKeys();
        page.SearchForTests("Sound Owner");
        Draw(page, "##kiln.keys." + a.Id + ".k");
        Sounds.Clear();
        _clickButtonId = "##kiln.keys." + b.Id + ".name";
        var (_, info, _, _, _) = Draw(page, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Contains("Sound second", Join(info));
        Assert.Equal(1, Sounds.Count(x => x == (uint)UiSound.Focus));

        // the name of the action already shown: nothing changes, nothing plays
        Sounds.Clear();
        _clickButtonId = "##kiln.keys." + b.Id + ".name";
        Draw(page, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.DoesNotContain((uint)UiSound.Focus, Sounds);
    }

    [Fact]
    public void Clicking_a_name_keeps_the_owner_reset_question_for_that_owner_and_drops_it_for_another()
    {
        var a1 = Register("ask.a1." + Guid.NewGuid().ToString("N"), "F7", "Ask first", "Ask Owner");
        var a2 = Register("ask.a2." + Guid.NewGuid().ToString("N"), "F8", "Ask second", "Ask Owner");
        var b = Register("ask.b." + Guid.NewGuid().ToString("N"), "F9", "Ask elsewhere", "Ask Other");
        Assert.True(KeyBindings.Rebind(a1.Id, "F10"));
        var page = new PageKeys();
        page.SearchForTests("Ask ");
        var cell = "##kiln.keys." + a1.Id + ".k";
        Draw(page, cell);
        _clickButtonId = "kiln.keys.resetowner";
        Draw(page, cell);
        Assert.Null(_clickButtonId);
        Assert.Contains(Draw(page, cell).Buttons, id => id.Contains("kiln.keys.keep", StringComparison.Ordinal));

        // another action of the owner being asked about: the question stays, as when its cell takes the focus
        _clickButtonId = "##kiln.keys." + a2.Id + ".name";
        var (_, info, buttons, _, _) = Draw(page, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Contains("Ask second", Join(info));
        Assert.Contains(buttons, id => id.Contains("kiln.keys.keep", StringComparison.Ordinal));

        // another owner's action: the question goes
        _clickButtonId = "##kiln.keys." + b.Id + ".name";
        (_, info, buttons, _, _) = Draw(page, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Contains("Ask elsewhere", Join(info));
        Assert.DoesNotContain(buttons, id => id.Contains("kiln.keys.keep", StringComparison.Ordinal));
    }

    [Fact]
    public void Name_targets_stay_out_of_keyboard_and_controller_navigation_and_never_interrupt_a_capture()
    {
        var a = Register("nav.a." + Guid.NewGuid().ToString("N"), "F7", "Nav first", "Nav Owner");
        var b = Register("nav.b." + Guid.NewGuid().ToString("N"), "F8", "Nav second", "Nav Owner");
        var page = new PageKeys();
        page.SearchForTests("Nav Owner");
        var cellA = "##kiln.keys." + a.Id + ".k";
        Draw(page, cellA);
        Assert.Contains(cellA, SelectableIds);
        Assert.DoesNotContain(SelectableIds, id => id.EndsWith(".name", StringComparison.Ordinal));

        // listening for A's key: B's name is no target, so a click there neither selects B nor ends the capture
        _clickButtonId = cellA;
        Draw(page, mouse: true);
        Assert.True(page.Capture.Armed);
        _clickButtonId = "##kiln.keys." + b.Id + ".name";
        var (_, info, _, _, _) = Draw(page, mouse: true);
        Assert.NotNull(_clickButtonId);
        Assert.DoesNotContain(SelectableIds, id => id.EndsWith(".name", StringComparison.Ordinal));
        Assert.True(page.Capture.Armed);
        Assert.Equal(a.Id, page.Capture.Id);
        Assert.DoesNotContain("Nav second", Join(info));
        _clickButtonId = null;
    }

    [Fact]
    public void Every_hit_on_the_list_has_its_own_id_when_one_action_id_looks_like_another_rows_name_target()
    {
        // binding ids are any text: "inspect.<x>"'s keyboard cell and "<x>.k"'s name target must not share an ImGui id
        var x = Guid.NewGuid().ToString("N");
        Register("inspect." + x, "F7", "Lookalike cell", "Lookalike A");
        Register(x + ".k", "F8", "Lookalike name", "Lookalike B");
        var page = new PageKeys();
        page.SearchForTests("Lookalike");
        Draw(page, mouse: true);
        var ids = SelectableIds.Where(i => i.StartsWith("##kiln.keys.", StringComparison.Ordinal)).ToList();
        Assert.Contains("##kiln.keys.inspect." + x + ".k", ids);
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_second_cell_has_its_own_conflict_capture_clear_reset_and_focus_at_large_scale()
    {
        var id = "test.zoom." + Guid.NewGuid().ToString("N");
        using var zoom = KeyBindings.RegisterSlots(id, "RightBracket", new Dictionary<string, string>
        {
            ["keyboard.num"] = "NumpadAdd", ["controller"] = "Pad:RS+Up", ["controller.other"] = "Pad:LS+X",
        }, null, "Minimap zoom", "Map");
        zoom.Help = "Zoom one step.";
        var other = Register("test.other." + Guid.NewGuid().ToString("N"), "NumpadAdd", "Another action", "Home");
        var page = new PageKeys();
        page.SearchForTests("Map");
        Assert.Single(page.ShownForTests.SelectMany(g => g.Actions), a => a.Id == id);
        var cell = "##kiln.keys." + id + ".k.1";
        var (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Zoom one step.", Join(info));
        Assert.Contains("Another action", Join(info));
        var row = page.Action(id)!;
        Assert.Equal(2, row.Count(KeyDevice.Controller));
        Assert.Equal("Pad:LS+X", row.On(KeyDevice.Controller, 1).ToString());
        Assert.True(KeysModel.RightGoesToPanel(row, KeyDevice.Controller, 1));
        page.StartCapture(row, KeyDevice.Keyboard, 1);
        FakeUiTable.MenuOpen = true;
        UiEngine.Key(new UiNative.Key { Vk = 0x75, Down = 1, Captured = 1 });
        page.Answer(true);
        Assert.Equal("F6", zoom.Assignments[1].Key.ToString());
        Assert.Equal("RightBracket", zoom.KeyboardKey.ToString());
        (_, info, _, _, _) = Draw(page, cell);
        Assert.DoesNotContain("Another action", Join(info));
        Assert.True(page.Action(id)!.Slot(KeyDevice.Keyboard, 1)!.IsOverridden);
        long now = 0;
        page.ClockForTests = () => now;
        _clickButtonId = "kiln.keys.unbind";
        Draw(page, cell, 1280, 720, 1.5f, 1.4f);
        Assert.True(zoom.Assignments[1].Key.IsNone);
        now += 1000;  // a press of its own, not a double-click's second
        _clickButtonId = "kiln.keys.reset";
        Draw(page, cell, 1280, 720, 1.5f, 1.4f);
        Assert.Equal("NumpadAdd", zoom.Assignments[1].Key.ToString());
        Assert.Equal("Pad:RS+Up", zoom.PadKey.ToString());
        Assert.Equal("Pad:LS+X", zoom.Assignments[3].Key.ToString());
        Assert.Equal("NumpadAdd", other.Key.ToString());
        KeyBindings.Save();
    }

    [Fact]
    public void Stick_shortcuts_keep_the_trigger_visible_in_narrow_cells_and_leave_room_for_conflict_names()
    {
        var id = "test.sticks." + Guid.NewGuid().ToString("N");
        const string longChord = "Pad:LT+LB+LS+RS+Right";
        using var zoom = KeyBindings.RegisterSlots(id, "RightBracket", new Dictionary<string, string>
        {
            ["controller"] = "Pad:RS+Up", ["controller.other"] = "Pad:LS+X", ["controller.long"] = longChord,
        }, null, "Zoom", "Map");
        Register("test.other." + Guid.NewGuid().ToString("N"), longChord, "Peer", "Home");
        var page = new PageKeys();
        page.SearchForTests("Map");
        var cell = "##kiln.keys." + id + ".c.2";
        var (book, _, _, _, _) = Draw(page, cell, 1280, 720, 1.5f, 1.4f);
        Assert.Contains(book, t => t.Text is "RS+Up" or "Right stick press + D-pad up");
        Assert.Contains(book, t => t.Text is "LS+X" or "Left stick press + X");
        var (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains(info, t => t.Text == "Peer");
        Assert.Contains(info, t => t.Text == "LB+LT+LS+RS+Right");
    }

    [Fact]
    public void Capture_prompts_and_refusals_take_precedence_over_help_on_keyboard_and_controller()
    {
        var b = Register("help.cap." + Guid.NewGuid().ToString("N"), "F", "Highlight nearby", "Worst Map Mod");
        b.Help = "Double-tap during gameplay to reveal nearby objects for 14 seconds.";
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";
        Draw(page, cell);
        var action = page.Action(b.Id)!;
        FakeUiTable.MenuOpen = true;

        // Keyboard capture hides help and shows the keyboard prompt.
        page.StartCapture(action, KeyDevice.Keyboard);
        var (_, info, _, _, _) = Draw(page, cell);
        Assert.DoesNotContain("Double-tap", Join(info));
        Assert.Contains("press", Join(info), StringComparison.OrdinalIgnoreCase);

        // A refused controller input shows the refusal reason while still hiding help.
        UiEngine.Key(new UiNative.Key { Size = 24, Vk = PadKeys.A, Down = 1, Captured = 1 });
        (_, info, _, _, _) = Draw(page, cell);
        Assert.DoesNotContain("Double-tap", Join(info));
        Assert.Contains(info, t => t.ColorToken == UiToken.Warn);

        // Controller capture hides help and shows the controller prompt.
        page.StartCapture(action, KeyDevice.Controller);
        (_, info, _, _, _) = Draw(page, cell);
        Assert.DoesNotContain("Double-tap", Join(info));
        Assert.Contains("controller", Join(info), StringComparison.OrdinalIgnoreCase);

        // Cancelling capture restores help immediately.
        UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x1B, Down = 1, Captured = 1 });
        (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Double-tap during gameplay", Join(info));
    }

    [Fact]
    public void Long_conflict_owners_leave_room_for_actions_and_keycaps()
    {
        var name = "Storage " + new string('W', 150);
        var map = Register("map." + Guid.NewGuid().ToString("N"), "F6", "Map search", "Map");
        Register("find." + Guid.NewGuid().ToString("N"), "F6", "Find item", name);
        var page = new PageKeys();
        var (_, info, _, _, _) = Draw(page, "##kiln.keys." + map.Id + ".k");
        var owner = Assert.Single(info, t => t.Text == "Storage");
        var rest = Assert.Single(info, t => t.Text.StartsWith("WWW", StringComparison.Ordinal));
        Assert.EndsWith("…", rest.Text);
        var action = Assert.Single(info, t => t.Text == "Find item");
        Assert.True(owner.Y < rest.Y && rest.Y < action.Y);
        Assert.Contains(info, t => t.Text == "F6");
    }

    [Fact]
    public void Inspector_identifies_both_mods_even_when_their_actions_have_the_same_name()
    {
        var map = Register("map." + Guid.NewGuid().ToString("N"), "Shift+F", "Search", "The Worst Map Mod");
        Register("find." + Guid.NewGuid().ToString("N"), "Shift+F", "Search", "Find - Base Storage Search");
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var (_, info, _, _, _) = Draw(page, "##kiln.keys." + map.Id + ".k");
        Assert.Contains(info, t => t.Text == "The Worst Map Mod");
        Assert.Contains(info, t => t.Text == "Find - Base Storage Search");
        Assert.Equal(2, info.Count(t => t.Text == "Search" && t.Style == (uint)GameTextStyle.UiControl));
    }

    [Fact]
    public void Too_many_clashes_to_stack_keep_owner_and_action_on_one_42_unit_line()
    {
        // twelve actions on one key: owners over their actions would not all fit, so each row keeps the inspector's 42 units
        // (the room HelpLines saves for a clash) with the owner beside the action, and as many rows show as before owners
        KeyBinding? first = null;
        for (var i = 1; i <= 12; i++)
        {
            var b = Register($"many.{i:D2}." + Guid.NewGuid().ToString("N"), "F6", $"Clash {i:D2}", $"Owner {i:D2}");
            first ??= b;
        }
        var page = new PageKeys();
        var (_, info, _, _, scale) = Draw(page, "##kiln.keys." + first!.Id + ".k");
        var actions = info.Where(t => t.Style == (uint)GameTextStyle.UiControl && t.Text.StartsWith("Clash ", StringComparison.Ordinal))
            .OrderBy(t => t.Y).ToList();
        var owners = info.Where(t => t.Style == (uint)GameTextStyle.UiSecondary && t.Text.StartsWith("Owner ", StringComparison.Ordinal))
            .OrderBy(t => t.Y).ToList();
        Assert.Equal(12, actions.Count);  // all of them: the list scrolls (1.0; it cut them off before)
        Assert.Equal(actions.Count, owners.Count);
        for (var i = 0; i < actions.Count; i++)
        {
            Assert.True(owners[i].X < actions[i].X, $"row {i}: owner '{owners[i].Text}' is not beside '{actions[i].Text}'");
            if (i > 0) Assert.Equal(42 * scale, actions[i].Y - actions[i - 1].Y, 0.5f);
        }
    }

    [Fact]
    public void A_cut_conflict_row_shows_owner_and_action_whole_on_hover_in_the_texts_language()
    {
        var drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
        try
        {
            KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
            KilnText.Configure("fr");
            var name = "Storage " + new string('W', 150);
            var map = Register("map." + Guid.NewGuid().ToString("N"), "F6", "Map search", "Map");
            Register("find." + Guid.NewGuid().ToString("N"), "F6", "Find item", name);
            var page = new PageKeys();
            var cell = "##kiln.keys." + map.Id + ".k";
            var (_, info, _, _, _) = Draw(page, cell);
            var owner = Assert.Single(info, t => t.Text == "Storage");
            Assert.Contains(info, t => t.Text.StartsWith("WWW", StringComparison.Ordinal) && t.Text.EndsWith('…'));

            drag->PointerFn = &FakePointer;
            UiNative.DragOverride = drag;
            _pointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = owner.X + 2, Y = owner.Y + 2 };
            var (book, hovered, _, _, _) = Draw(page, cell);
            // French puts a no-break space before the colon (fr.json): the tip is the locale's, not a fixed ": "
            Assert.Contains(book.Concat(hovered), t => t.Text == name + "\u00a0: Find item");
        }
        finally
        {
            UiNative.DragOverride = null;
            NativeMemory.Free(drag);
            _pointer = default;
            KilnText.ResetForTests();
        }
    }

    private static UiNative.Pointer _pointer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakePointer(UiNative.Pointer* p)
    {
        if (p->Size < (uint)sizeof(UiNative.Pointer)) return 0;
        var size = p->Size;
        *p = _pointer;
        p->Size = size;
        return 1;
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Fact]
    public void Long_help_preserves_owner_default_guidance_raw_id_clashes_and_buttons_and_ellipsizes_or_omits_first()
    {
        var b = Register("help.clash.a." + Guid.NewGuid().ToString("N"), "F6", "Highlight nearby", "Worst Map Mod");
        var c1 = Register("help.clash.b." + Guid.NewGuid().ToString("N"), "F6", "Settlement ledger", "Hearth & Home");
        var c2 = Register("help.clash.c." + Guid.NewGuid().ToString("N"), "F6", "Craft ledger", "Craft Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:RT+RB"));
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var cell = "##kiln.keys." + b.Id + ".k";

        var longHelp = string.Join(" ", Enumerable.Repeat(
            "Doppelt tippen im Spiel, um nahegelegene ungeoeffnete Truhen, ungelesene Lore und Questziele 14 Sekunden lang durch Waende hindurch sichtbar zu machen.",
            6));

        // 1) Normal scale, raw ID off and on: all baseline elements stay visible and buttons stay intact.
        foreach (var rawOn in new[] { false, true })
        {
            if (rawOn)
            {
                _clickButtonId = "kiln.keys.raw";
                Draw(page, cell);
            }
            b.Help = null;
            var (_, baseInfo, baseButtons, infoRect, scale) = Draw(page, cell, 1920, 1080, 1f, 1f);
            var baseJoin = Join(baseInfo);
            var baseHadRaw = baseInfo.Any(t => t.Text == "# " + b.Id);
            var baseHadHow = baseJoin.Contains("hold RT, then press RB", StringComparison.Ordinal);
            var baseClashRows = new[] { "Highlight nearby", "Settlement ledger", "Craft ledger" }
                .Where(n => baseInfo.Any(t => t.Style == (uint)GameTextStyle.UiControl && t.Text.StartsWith(n[..8], StringComparison.Ordinal)))
                .ToArray();

            b.Help = longHelp;
            var (_, withInfo, withButtons, _, _) = Draw(page, cell, 1920, 1080, 1f, 1f);
            var withJoin = Join(withInfo);
            Assert.Equal(baseButtons, withButtons);
            Assert.Contains("Worst Map Mod", withJoin);
            if (baseHadHow) Assert.Contains("hold RT, then press RB", withJoin);
            if (baseHadRaw) Assert.Contains(withInfo, t => t.Text == "# " + b.Id);
            foreach (var name in baseClashRows)
                Assert.Contains(withInfo, t => t.Style == (uint)GameTextStyle.UiControl && t.Text.StartsWith(name[..8], StringComparison.Ordinal));
            var bottomRoom = infoRect.Bottom - UiKit.InspectorFoot * scale - withButtons.Count * (49 + 15) * scale;
            Assert.All(withInfo.Where(t => t.Y > 0), t => Assert.True(t.Y < bottomRoom, $"Text '{t.Text}' at y={t.Y} ran past bottomRoom={bottomRoom}"));
            var helpDrawn = withInfo.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink).ToList();
            if (helpDrawn.Count > 0) Assert.EndsWith("…", helpDrawn[^1].Text);
        }

        // 2) Tight large UI scales (1920x1080 at 1.25/1.4 and 1280x720 at 1.5/1.4) with raw ID on and clashes:
        // help wraps and ellipsizes first or omits itself when no room remains, while keeping every baseline non-help
        // element (owner, default, guidance, raw ID, conflicts, buttons) visible.
        foreach (var (w, h, sc, ts) in new[] { (1920f, 1080f, 1.25f, 1.4f), (1280f, 720f, 1.5f, 1.4f) })
        {
            b.Help = null;
            var (_, largeBaseInfo, largeBaseButtons, largeRect, largeScale) = Draw(page, cell, w, h, sc, ts);
            var largeBaseJoin = Join(largeBaseInfo);
            var largeBaseHadOwner = largeBaseJoin.Contains("Worst Map Mod", StringComparison.Ordinal);
            var largeBaseHadHow = largeBaseJoin.Contains("hold RT, then press RB", StringComparison.Ordinal);
            var largeBaseHadRaw = largeBaseInfo.Any(t => t.Text == "# " + b.Id);
            var largeBaseHadConflicts = largeBaseInfo.Any(t => t.Style == (uint)GameTextStyle.UiCaption && t.Text.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase));
            var largeBaseClashCount = largeBaseInfo.Count(t => t.Style == (uint)GameTextStyle.UiControl &&
                (t.Text.StartsWith("Highlight", StringComparison.Ordinal) || t.Text.StartsWith("Settlement", StringComparison.Ordinal) || t.Text.StartsWith("Craft", StringComparison.Ordinal)));

            b.Help = longHelp;
            var (_, largeWithInfo, largeWithButtons, _, _) = Draw(page, cell, w, h, sc, ts);
            var largeWithJoin = Join(largeWithInfo);
            Assert.Equal(largeBaseButtons, largeWithButtons);
            if (largeBaseHadOwner) Assert.Contains("Worst Map Mod", largeWithJoin);
            if (largeBaseHadHow) Assert.Contains("hold RT, then press RB", largeWithJoin);
            if (largeBaseHadRaw) Assert.Contains(largeWithInfo, t => t.Text == "# " + b.Id);
            if (largeBaseHadConflicts)
                Assert.Contains(largeWithInfo, t => t.Style == (uint)GameTextStyle.UiCaption && t.Text.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase));
            var largeWithClashCount = largeWithInfo.Count(t => t.Style == (uint)GameTextStyle.UiControl &&
                (t.Text.StartsWith("Highlight", StringComparison.Ordinal) || t.Text.StartsWith("Settlement", StringComparison.Ordinal) || t.Text.StartsWith("Craft", StringComparison.Ordinal)));
            Assert.Equal(largeBaseClashCount, largeWithClashCount);
            var largeBottomRoom = largeRect.Bottom - UiKit.InspectorFoot * largeScale - largeWithButtons.Count * (49 + 15) * largeScale;
            var largeHelpLines = largeWithInfo.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink).ToList();
            if (largeHelpLines.Count > 0)
            {
                Assert.EndsWith("…", largeHelpLines[^1].Text);
                Assert.All(largeHelpLines, t => Assert.True(t.Y < largeBottomRoom, $"Large-scale ({w}x{h}@{sc}/{ts}) help '{t.Text}' at y={t.Y} ran past bottomRoom={largeBottomRoom}"));
            }
            else
            {
                Assert.Equal(largeBaseInfo, largeWithInfo);
            }
        }

        // 3) Reset-owner confirmation prompt active: long help stays strictly above the confirmation text.
        Draw(page, cell, 1920, 1080, 1f, 1f);
        _clickButtonId = "kiln.keys.resetowner";
        Draw(page, cell, 1920, 1080, 1f, 1f);
        b.Help = longHelp;
        var (_, confirmInfo, confirmButtons, _, _) = Draw(page, cell, 1920, 1080, 1f, 1f);
        Assert.Contains(confirmButtons, id => id.Contains("kiln.keys.keep", StringComparison.Ordinal));
        var confirmAsk = confirmInfo.Where(t => t.Text.Contains("Worst Map Mod", StringComparison.Ordinal) && t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink && !t.Text.Contains("Doppelt", StringComparison.Ordinal)).ToList();
        var confirmHelp = confirmInfo.Where(t => t.Text.Contains("Doppelt", StringComparison.Ordinal) || t.Text.Contains("Truhen", StringComparison.Ordinal)).ToList();
        if (confirmAsk.Count > 0 && confirmHelp.Count > 0)
            Assert.True(confirmHelp.Max(t => t.Y) < confirmAsk.Min(t => t.Y));

        // 4) Large UI scales at 140% text scale with raw ID on and no global clashes:
        //    - 2560x1440 @ 1.5 / 1.4 (tight height): help ellipsizes cleanly without colliding with raw ID or bottomRoom.
        //    - 2560x1440 @ 1.25 / 1.4 (multi-line room): long German translation wraps into >= 2 non-overlapping lines
        //      and ellipsizes its last line while keeping owner/default, raw ID, Conflicts, and foot buttons intact.
        b.Dispose();
        c1.Dispose();
        c2.Dispose();
        var wrapBinding = Register("help.wrap." + Guid.NewGuid().ToString("N"), "G", "Highlight nearby", "Wrap Mod");
        wrapBinding.Help = longHelp;
        var wrapPage = new PageKeys();
        wrapPage.SearchForTests("Wrap Mod");
        var wrapCell = "##kiln.keys." + wrapBinding.Id + ".k";
        Draw(wrapPage, wrapCell, 2560, 1440, 1.5f, 1.4f);
        _clickButtonId = "kiln.keys.raw";
        Draw(wrapPage, wrapCell, 2560, 1440, 1.5f, 1.4f);
        foreach (var (scaleArg, minLines) in new[] { (1.5f, 1), (1.25f, 2) })
        {
            var (_, wrapInfo, wrapButtons, wrapRect, wrapScale) = Draw(wrapPage, wrapCell, 2560, 1440, scaleArg, 1.4f);
            Assert.Contains("Wrap Mod", Join(wrapInfo));
            Assert.Contains(wrapInfo, t => t.Text == "# " + wrapBinding.Id);
            Assert.Contains(wrapInfo, t => t.Style == (uint)GameTextStyle.UiCaption && t.Text.Contains("CONFLICT", StringComparison.OrdinalIgnoreCase));
            var wrappedHelp = wrapInfo.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink).ToList();
            Assert.True(wrappedHelp.Count >= minLines, $"At scale {scaleArg}/1.4 expected >= {minLines} wrapped help line(s), got {wrappedHelp.Count}");
            Assert.EndsWith("…", wrappedHelp[^1].Text);
            var helpLineH = 20f * UiKit.LineEm * 1.4f * wrapScale;
            for (var i = 1; i < wrappedHelp.Count; i++)
                Assert.True(wrappedHelp[i].Y >= wrappedHelp[i - 1].Y + helpLineH,
                    $"Large text-scale help line {i} at y={wrappedHelp[i].Y} overlapped line {i - 1} bottom={wrappedHelp[i - 1].Y + helpLineH}");
            var rawLine = wrapInfo.First(t => t.Text == "# " + wrapBinding.Id);
            Assert.True(wrappedHelp[^1].Y + helpLineH <= rawLine.Y,
                $"Last help line bottom={wrappedHelp[^1].Y + helpLineH} ran into raw ID at y={rawLine.Y}");
            var wrapBottomRoom = wrapRect.Bottom - UiKit.InspectorFoot * wrapScale - wrapButtons.Count * (49 + 15) * wrapScale;
            Assert.All(wrapInfo.Where(t => t.Y > 0), t => Assert.True(t.Y < wrapBottomRoom));
            Assert.True(wrappedHelp[^1].Y + helpLineH <= wrapBottomRoom);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<KeyBinding> weak) => weak.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<KeyBinding> RegisterAndDrawThenDispose(PageKeys page, string id, out string cell)
    {
        var b = KeyBindings.Register(id, "F9", null, "Temp highlight", "Temp Mod");
        b.Help = "Temporary binding help.";
        cell = "##kiln.keys." + id + ".k";
        page.SearchForTests("Temp Mod");
        var (_, info, _, _, _) = Draw(page, cell);
        Assert.Contains("Temporary binding help.", Join(info));
        var weak = new WeakReference<KeyBinding>(b);
        b.Dispose();
        return weak;
    }

    [Fact]
    public void Disposing_a_binding_and_reusing_its_id_never_retains_disposed_binding_or_confuses_owners()
    {
        var page = new PageKeys();
        var tempId = "help.gc." + Guid.NewGuid().ToString("N");
        var weak = RegisterAndDrawThenDispose(page, tempId, out var tempCell);

        // Next draw drops the disposed binding and clears its help.
        var (_, afterDispose, _, _, _) = Draw(page, tempCell);
        Assert.DoesNotContain("Temporary binding help.", Join(afterDispose));
        Assert.Null(page.Action(tempId));

        for (var i = 0; i < 4; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (!IsAlive(weak)) break;
        }
        Assert.False(IsAlive(weak), "PageKeys retained a disposed KeyBinding instance.");

        // Reuse the exact same ID across two owners (with identical label, key, and category) while the page is open.
        var sharedId = "help.reuse." + Guid.NewGuid().ToString("N");
        var modA = NewMod("mod-a", "Shared Group", 701);
        var modB = NewMod("mod-b", "Shared Group", 702);
        KeyBinding first;
        HostAccess.Current = modA;
        try
        {
            first = KeyBindings.RegisterWindowKey(sharedId, "J", "Highlight nearby", "Shared Group");
            first.Help = "Owner A help text.";
        }
        finally { HostAccess.Current = _previousHost; }

        page.SearchForTests("Shared Group");
        var cell = "##kiln.keys." + sharedId + ".k";
        var (_, infoA, _, _, _) = Draw(page, cell);
        Assert.Contains("Owner A help text.", Join(infoA));
        var actionA = page.Action(sharedId)!;
        Assert.Equal("mod-a", actionA.Window);

        // Arm capture on owner A's binding, then dispose A and immediately register B under the same ID.
        FakeUiTable.MenuOpen = true;
        page.StartCapture(actionA, KeyDevice.Keyboard);
        first.Dispose();

        KeyBinding second;
        HostAccess.Current = modB;
        try
        {
            second = KeyBindings.RegisterWindowKey(sharedId, "J", "Highlight nearby", "Shared Group");
            _bindings.Add(second);
        }
        finally { HostAccess.Current = _previousHost; }

        // A late key press for owner A's capture must NOT rebind owner B's replacement, even confirmed.
        UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x4B, Down = 1, Captured = 1 }); // K
        page.Answer(true);
        Assert.Equal("J", second.Key.ToString());

        // Drawing the open page must cancel any stale capture, reflect owner B, and omit owner A's help.
        var (_, infoB, _, _, _) = Draw(page, cell);
        Assert.False(page.Capture.Armed);
        Assert.DoesNotContain("Owner A help text.", Join(infoB));
        var actionB = page.Action(sharedId)!;
        Assert.Equal("mod-b", actionB.Window);
        Assert.Null(actionB.Help);

        // Setting help on owner B now shows owner B's help.
        second.Help = "Owner B replacement help.";
        (_, infoB, _, _, _) = Draw(page, cell);
        Assert.Contains("Owner B replacement help.", Join(infoB));
    }

    [Fact]
    public void Help_preserves_menu_emf_sorting_clashes_rebinding_and_keybinds_json_format()
    {
        var alpha = Register("help.sort.a." + Guid.NewGuid().ToString("N"), "F7", "Alpha action", "Alpha Mod");
        var zeta = Register("help.sort.z." + Guid.NewGuid().ToString("N"), "F7", "Zeta action", "Zeta Mod");
        alpha.Help = "Alpha explanation.";
        zeta.Help = "Zeta explanation.";

        var page = new PageKeys();
        page.SearchForTests("");
        var groups = page.ShownForTests;
        Assert.Equal("Kiln", groups[0].Name);
        Assert.Equal(KeyBindings.MenuId, groups[0].Actions[0].Id);
        Assert.Null(groups[0].Actions[0].Help);
        var alphaIdx = groups.ToList().FindIndex(g => g.Name == "Alpha Mod");
        var zetaIdx = groups.ToList().FindIndex(g => g.Name == "Zeta Mod");
        Assert.True(alphaIdx > 0 && zetaIdx > alphaIdx);

        Assert.True(page.AttentionDot); // F7 clashes
        Assert.True(KeyBindings.Rebind(alpha.Id, "F9"));
        var json = File.ReadAllText(KeyBindings.FilePath!);
        Assert.Contains("\"bindings\"", json);
        Assert.Contains(alpha.Id, json);
        Assert.DoesNotContain("Alpha explanation", json);
        Assert.DoesNotContain("\"help\"", json);
    }

    // ---- KeyBinding.ContextLabel (kiln#332): when a shortcut works, beside its description ----

    private static bool IsLabel(DrawnText t, string label) => t.Text == label && t.ColorToken == UiToken.Muted;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hud_mouse_has_a_searchable_second_line_and_keeps_a_shared_key_readable(bool clash)
    {
        using var key = HudMouseKey.Register();
        if (clash) Register("notes.open", "F2", "Open notes", "Journal");
        var page = new PageKeys();
        foreach (var term in new[] { "use hud panels", "MOUSE MODE" })
        {
            page.SearchForTests(term);
            Assert.Equal(key.Id, Assert.Single(page.ShownForTests.SelectMany(g => g.Actions)).Id);
        }
        var cell = "##kiln.keys." + key.Id + ".k";
        var (book, info, _, _, _) = Draw(page, cell);
        var name = Assert.Single(book, t => t.Text == "Use HUD panels");
        var mode = Assert.Single(book, t => IsLabel(t, "Mouse mode"));
        Assert.Equal(name.X, mode.X);
        Assert.True(mode.Y > name.Y);
        var heading = Assert.Single(info, t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.Text == name.Text);
        var subtitle = info.First(t => IsLabel(t, mode.Text));
        Assert.Equal(heading.X, subtitle.X);
        Assert.InRange(subtitle.Y, heading.Y + 1, info.First(t => t.Text.Contains("Default: F2")).Y - 1);
        if (clash)
        {
            var other = Assert.Single(book, t => t.ColorToken == UiToken.Ember && t.Text.Contains("Journal: Open notes"));
            Assert.Equal(mode.Y, other.Y);
            Assert.True(other.X > mode.X + mode.Text.Length * 16 * 0.45f);
            Assert.True(other.X + other.Text.Length * 16 * 0.45f < book.First(t => t.Text == "F2").X);
        }
    }

    [Fact]
    public void Hud_mouse_keeps_both_parts_of_its_name_in_clashes_and_controller_prompts()
    {
        using var key = HudMouseKey.Register();
        var other = Register("notes.open", "F2", "Open notes", "Journal");
        const string full = "Use HUD panels (Mouse mode)";
        Assert.Equal(full, key.Description);
        var page = new PageKeys();
        var action = page.Action(key.Id)!;
        Assert.Contains(full, KeysModel.SharedLine([action]));
        page.SearchForTests("Journal");
        Assert.Contains(Draw(page, "##kiln.keys." + other.Id + ".k").Book,
            t => t.Text.Contains("Use HUD panels (Mouse mode)"));
        page.SearchForTests("Mouse mode");
        FakeUiTable.MenuOpen = true;
        page.StartCapture(action, KeyDevice.Controller);
        Assert.Contains(full, Join(Draw(page, "##kiln.keys." + key.Id + ".c").Info));
    }

    private (KeyBinding Loop, KeyBinding Copy) SharedMiddleMouse(string x)
    {
        var loop = Register("ctx.loop." + x, "MouseMiddle", "Loop or corkscrew", "Air Time");
        var copy = Register("ctx.copy." + x, "MouseMiddle", "Copy coordinates at cursor", "The Worst Map Mod");
        return (loop, copy);
    }

    [Fact]
    public void A_context_label_reads_back_and_is_null_by_default()
    {
        var b = Register("ctx.get." + Guid.NewGuid().ToString("N"), "F8", "Loop or corkscrew", "Air Time");
        Assert.Null(b.ContextLabel);
        var label = UiText.Of(("en", "While gliding"), ("de", "Beim Gleiten"));
        b.ContextLabel = label;
        Assert.Same(label, b.ContextLabel);
        b.ContextLabel = "World map";
        Assert.Equal("World map", b.ContextLabel!.For("fr-fr"));
        b.ContextLabel = null;
        Assert.Null(b.ContextLabel);
        Assert.NotNull(typeof(KeyBinding).GetProperty(nameof(KeyBinding.ContextLabel))!.GetCustomAttribute<AnyThreadAttribute>());
    }

    [Fact]
    public void The_row_shows_the_context_label_after_the_description_and_the_inspector_shows_it_too()
    {
        var b = Register("ctx.row." + Guid.NewGuid().ToString("N"), "F8", "Loop or corkscrew", "Air Time");
        b.ContextLabel = "While gliding";
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var (book, info, _, _, _) = Draw(page, "##kiln.keys." + b.Id + ".k");
        var name = Assert.Single(book, t => t.Text == "Loop or corkscrew");
        var label = Assert.Single(book, t => IsLabel(t, "While gliding"));
        Assert.True(label.X > name.X + name.Text.Length * 23 * 0.45f, "the label starts after the description's end");
        Assert.InRange(label.Y - name.Y, 0, 23 * 1.2f);
        Assert.Contains(info, t => t.Text == "Loop or corkscrew" && t.Style == (uint)GameTextStyle.UiWindowTitle);
        Assert.Contains(info, t => t.Text == "While gliding");
    }

    [Fact]
    public void A_context_label_changed_while_the_page_is_open_shows_in_the_next_frame_from_any_thread_and_in_the_games_language()
    {
        var b = Register("ctx.live." + Guid.NewGuid().ToString("N"), "F8", "Loop or corkscrew", "Air Time");
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var cell = "##kiln.keys." + b.Id + ".k";
        Assert.DoesNotContain(Draw(page, cell).Book, t => IsLabel(t, "While gliding"));

        b.ContextLabel = "While gliding";
        Assert.Contains(Draw(page, cell).Book, t => IsLabel(t, "While gliding"));

        var worker = new Thread(() => b.ContextLabel = UiText.Of(("en", "In the air"), ("de", "In der Luft")));
        worker.Start();
        worker.Join();
        var book = Draw(page, cell).Book;
        Assert.Contains(book, t => IsLabel(t, "In the air"));
        Assert.DoesNotContain(book, t => IsLabel(t, "While gliding"));

        SetScreenLanguage(3); // de-de
        Assert.Contains(Draw(page, cell).Book, t => IsLabel(t, "In der Luft"));
        SetScreenLanguage(5); // fr-fr -> "en" fallback
        Assert.Contains(Draw(page, cell).Book, t => IsLabel(t, "In the air"));
    }

    [Fact]
    public void Without_a_context_label_or_with_a_blank_one_the_page_is_drawn_as_before()
    {
        var x = Guid.NewGuid().ToString("N");
        var (loop, copy) = SharedMiddleMouse(x);
        var page = new PageKeys();
        var cell = "##kiln.keys." + loop.Id + ".k";
        var (bookNone, infoNone, buttonsNone, _, _) = Draw(page, cell);
        foreach (var blank in new UiText?[] { "", "  \t\n ", null })
        {
            loop.ContextLabel = copy.ContextLabel = blank;
            var (book, info, buttons, _, _) = Draw(page, cell);
            Assert.Equal(bookNone, book);
            Assert.Equal(infoNone, info);
            Assert.Equal(buttonsNone, buttons);
        }
    }

    [Fact]
    public void In_a_narrow_row_the_description_is_cut_and_the_context_label_stays_whole()
    {
        var name = "Copy the exact world coordinates under the mouse cursor to the clipboard as text";
        var b = Register("ctx.narrow." + Guid.NewGuid().ToString("N"), "F8", name, "The Worst Map Mod");
        b.ContextLabel = "World map";
        var page = new PageKeys();
        page.SearchForTests("Worst Map");
        var (book, _, _, _, scale) = Draw(page, mouse: true);
        Assert.Contains(book, t => IsLabel(t, "World map"));
        var shown = Assert.Single(book, t => t.Style == (uint)GameTextStyle.UiBody && t.Text.StartsWith("Copy the exact", StringComparison.Ordinal));
        Assert.NotEqual(name, shown.Text);
        Assert.EndsWith("…", shown.Text);
        var label = Assert.Single(book, t => IsLabel(t, "World map"));
        var key = book.Where(t => t.Text == "F8").Min(t => t.X);
        Assert.True(label.X + "World map".Length * 17 * 0.45f * scale < key, "the label ends before the key's cell");
    }

    [Fact]
    public void A_context_label_as_long_as_the_row_leaves_the_description_room()
    {
        var b = Register("ctx.long." + Guid.NewGuid().ToString("N"), "F8", "Loop or corkscrew", "Air Time");
        b.ContextLabel = "Only while gliding " + string.Join(" ", Enumerable.Repeat("over the open sea", 12));
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var (book, _, _, _, _) = Draw(page, mouse: true);
        Assert.Contains(book, t => t.Text == "Loop or corkscrew");
        var label = Assert.Single(book, t => t.ColorToken == UiToken.Muted && t.Text.StartsWith("Only while", StringComparison.Ordinal));
        Assert.EndsWith("…", label.Text);
        Assert.True(label.X + label.Text.Length * 17 * 0.45f < book.Where(t => t.Text == "F8").Min(t => t.X));
    }

    [Fact]
    public void In_a_row_too_narrow_for_a_readable_label_the_description_keeps_its_room_and_the_focus_shows_both()
    {
        // Kiln's size at 150 %: the row's name column is so narrow that both would be cut to a few letters
        var b = Register("ctx.large." + Guid.NewGuid().ToString("N"), "F8", "Loop or corkscrew in the open air", "Air Time");
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var plain = Draw(page, scale: 1.5f, mouse: true).Book;
        b.ContextLabel = "While gliding over the open sea";
        Assert.Equal(plain, Draw(page, scale: 1.5f, mouse: true).Book);

        var (book, info, _, _, _) = Draw(page, "##kiln.keys." + b.Id + ".k", scale: 1.5f);
        Assert.Contains(book.Concat(info), t => t.Text == "Loop or corkscrew in the open air (While gliding over the open sea)");
    }

    [Fact]
    public void A_row_cut_short_shows_its_description_and_context_label_whole_on_hover()
    {
        var drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
        try
        {
            var name = "Copy the exact world coordinates under the mouse cursor to the clipboard as text";
            var b = Register("ctx.hover." + Guid.NewGuid().ToString("N"), "F8", name, "The Worst Map Mod");
            b.ContextLabel = "World map";
            var page = new PageKeys();
            page.SearchForTests("Worst Map");
            var row = Assert.Single(Draw(page, mouse: true).Book, t => IsLabel(t, "World map"));
            drag->PointerFn = &FakePointer;
            UiNative.DragOverride = drag;
            _pointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = row.X + 2, Y = row.Y + 2 };
            var (book, info, _, _, _) = Draw(page, mouse: true);
            Assert.Contains(book.Concat(info), t => t.Text == name + " (World map)");
        }
        finally
        {
            UiNative.DragOverride = null;
            NativeMemory.Free(drag);
            _pointer = default;
        }
    }

    [Fact]
    public void A_shared_key_names_the_other_actions_context_in_the_row_and_in_the_inspector()
    {
        var (loop, copy) = SharedMiddleMouse(Guid.NewGuid().ToString("N"));
        loop.ContextLabel = "While gliding";
        copy.ContextLabel = "World map";
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var (book, info, _, _, _) = Draw(page, "##kiln.keys." + loop.Id + ".k");
        Assert.Contains(book, t => t.Text == "Shared with The Worst Map Mod: Copy coordinates at cursor (World map)");
        var action = Assert.Single(info, t => t.Text == "Copy coordinates at cursor");
        var label = Assert.Single(info, t => IsLabel(t, "World map"));
        Assert.True(label.X > action.X, "beside the action");
        Assert.InRange(label.Y - action.Y, 0, 22 * 1.2f);
    }

    [Fact]
    public void The_search_finds_a_context_label_and_leaves_only_its_rows()
    {
        var x = Guid.NewGuid().ToString("N");
        var (loop, copy) = SharedMiddleMouse(x);
        var boost = Register("ctx.boost." + x, "F9", "Boost", "Air Time");
        loop.ContextLabel = "While gliding";
        copy.ContextLabel = "World map";
        var page = new PageKeys();

        page.SearchForTests(" while GLIDING ");
        var group = Assert.Single(page.ShownForTests);
        Assert.Equal("Air Time", group.Name);
        Assert.Equal([loop.Id], group.Actions.Select(a => a.Id));

        // the mod's own name leaves all its actions, as before
        page.SearchForTests("air time");
        Assert.Equal([loop.Id, boost.Id], Assert.Single(page.ShownForTests).Actions.Select(a => a.Id));

        // an action's own name finds it, and only it
        page.SearchForTests("corkscrew");
        Assert.Equal([loop.Id], Assert.Single(page.ShownForTests).Actions.Select(a => a.Id));
    }

    [Fact]
    public void A_context_label_is_not_stored_in_keybinds_json()
    {
        var b = Register("ctx.json." + Guid.NewGuid().ToString("N"), "F7", "Copy coordinates at cursor", "The Worst Map Mod");
        b.ContextLabel = "World map";
        Assert.True(KeyBindings.Rebind(b.Id, "F9"));
        var json = File.ReadAllText(KeyBindings.FilePath!);
        Assert.Contains(b.Id, json);
        Assert.DoesNotContain("World map", json);
        Assert.DoesNotContain("label", json, StringComparison.OrdinalIgnoreCase);
    }

    // The row's tip by the keyboard's or a controller's focus (no pointer): at 100 % the description is cut beside a whole
    // label; at 150 % and at 150 % with 140 % text the label would keep only a few letters, so it leaves the row (the row is
    // drawn as without one) and never shows as a stub. Both show whole in the tip, and only while the row has the focus.
    [Theory]
    [InlineData(1f, 1f, "Copy the exact world coordinates under the mouse cursor to the clipboard as text", "World map", false)]
    [InlineData(1.5f, 1f, "Loop or corkscrew in the open air", "While gliding over the open sea", true)]
    [InlineData(1.5f, 1.4f, "Loop or corkscrew in the open air", "While gliding over the open sea", true)]
    public void A_focused_row_cut_short_shows_its_description_and_context_label_whole_in_its_tip(float scale, float textScale,
        string name, string context, bool labelLeaves)
    {
        var b = Register("ctx.tip." + Guid.NewGuid().ToString("N"), "F8", name, "Air Time");
        var page = new PageKeys();
        page.SearchForTests("Air Time");
        var plain = Draw(page, scale: scale, textScale: textScale, mouse: true).Book;
        b.ContextLabel = context;
        var unfocused = Draw(page, scale: scale, textScale: textScale, mouse: true).Book;
        if (labelLeaves) Assert.Equal(plain, unfocused);
        else Assert.Contains(unfocused, t => IsLabel(t, context));
        Assert.DoesNotContain(unfocused, t => t.ColorToken == UiToken.Muted && t.Text.EndsWith('…') && t.Text.Length <= 6);
        Assert.DoesNotContain(unfocused, t => t.Text == name + " (" + context + ")");  // no tip without the focus

        var (book, info, _, _, _) = Draw(page, "##kiln.keys." + b.Id + ".k", scale: scale, textScale: textScale);
        Assert.Contains(book.Concat(info), t => t.Text == name + " (" + context + ")");
    }

    // A mod sets the label on its own thread while the page draws: within each frame the "Shared with" line of the action it
    // shares its key with, the inspector's conflict line, its own row and the search all use one read of it
    // (PageKeys.Refresh), never one text here and another there.
    [Fact]
    public void A_context_label_set_on_another_thread_is_one_text_in_the_shared_line_the_inspector_the_row_and_the_search()
    {
        var (loop, copy) = SharedMiddleMouse(Guid.NewGuid().ToString("N"));
        UiText gliding = "While gliding", map = "World map";
        string[] both = ["While gliding", "World map"];
        copy.ContextLabel = map;
        var page = new PageKeys();
        var cell = "##kiln.keys." + loop.Id + ".k";
        const string Shared = "Shared with The Worst Map Mod: Copy coordinates at cursor";
        var stop = 0;
        var writer = new Thread(() =>
        {
            for (var flip = false; Volatile.Read(ref stop) == 0; flip = !flip) copy.ContextLabel = flip ? gliding : map;
        });
        var seen = new HashSet<string>();
        writer.Start();
        try
        {
            for (var frame = 0; frame < 3000 && (frame < 200 || seen.Count < 2); frame++)
            {
                if (frame % 2 == 1)
                {
                    // the term is in one of the two labels only: the other mod's row is there with that label, or not at all
                    page.SearchForTests("gliding");
                    var shown = Draw(page, mouse: true).Book;
                    var labels = shown.Where(t => t.ColorToken == UiToken.Muted && both.Contains(t.Text)).Select(t => t.Text);
                    if (shown.Any(t => t.Text == "Copy coordinates at cursor")) Assert.Equal(["While gliding"], labels);
                    else Assert.Empty(labels);
                    continue;
                }
                page.SearchForTests("Air Time");
                var (book, info, _, _, _) = Draw(page, cell);
                // the row's line, and when the row cut it, the focused row's tip with it whole: one label in both
                var lines = book.Where(t => t.Text.StartsWith(Shared, StringComparison.Ordinal)).Select(t => t.Text).ToArray();
                var whole = Assert.Single(lines.Where(t => !t.EndsWith('…')).Distinct());
                var label = both.Single(l => whole == Shared + " (" + l + ")");
                Assert.All(lines.Where(t => t.EndsWith('…')), t => Assert.StartsWith(t[..^1].TrimEnd(), whole, StringComparison.Ordinal));
                seen.Add(label);
                Assert.Equal([label], info.Where(t => both.Contains(t.Text)).Select(t => t.Text));
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            writer.Join();
        }
        Assert.Equal(2, seen.Count);  // the writer's sets did reach the page between frames
    }

    // A second key per action (Kiln 1.0). A row with a keyboard key, its cell focused, and the side panel's "Add a second
    // key" pressed: the capture is on Kiln's extra slot (index 1 of the Keyboard column). Draws without a focused cell
    // afterwards, as the real focus goes to the new listening cell (the fake's SetKeyboardFocusHere does nothing).
    private (PageKeys Page, KeyBinding Binding) AddingSecondKey()
    {
        var b = Register("second." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Second Key Mod");
        var page = new PageKeys();
        page.SearchForTests("Second Key Mod");
        var cell = "##kiln.keys." + b.Id + ".k";
        Draw(page, cell);
        Assert.DoesNotContain("##kiln.keys." + b.Id + ".k.1", SelectableIds);
        _clickButtonId = "kiln.keys.addkey";
        Draw(page, cell);
        Assert.Null(_clickButtonId);  // the button was there to press
        Assert.True(page.Capture.Armed);
        Assert.Equal((b.Id, KeyDevice.Keyboard, 1), (page.Capture.Id, page.Capture.Device, page.Capture.Index));
        return (page, b);
    }

    [Fact]
    public void Add_a_second_key_listens_in_a_new_cell_and_Confirm_writes_keyboard_extra()
    {
        var (page, b) = AddingSecondKey();
        var (_, _, buttons, _, _) = Draw(page);
        Assert.Contains("##kiln.keys." + b.Id + ".k.1", SelectableIds);
        Assert.Contains("kiln.keys.cancel", Assert.Single(buttons));  // nothing to unbind yet
        FakeUiTable.MenuOpen = true;
        UiEngine.Key(new UiNative.Key { Vk = 0x75, Down = 1, Captured = 1 });  // F6
        Draw(page);
        page.Answer(true);
        Assert.Equal(["keyboard", "controller", "keyboard.extra"], b.Assignments.Select(a => a.Id));
        Assert.Equal("F6", b.Assignments[2].Key.ToString());
        Assert.Equal("F9", b.KeyboardKey.ToString());
        Draw(page);
        Assert.Contains("##kiln.keys." + b.Id + ".k.1", SelectableIds);
        Assert.DoesNotContain("##kiln.keys." + b.Id + ".k.2", SelectableIds);
    }

    // The new cell holds no key until Confirm: the question says "Bind it to F6?" (never "Change F9"), the panel names no
    // default for it, and the cell stays while the question is up, also after the page reads its rows again. "Cancel" on the
    // question writes nothing and takes the cell away.
    [Fact]
    public void The_new_second_key_cell_is_empty_while_the_captured_key_is_asked_about()
    {
        var (page, b) = AddingSecondKey();
        var added = "##kiln.keys." + b.Id + ".k.1";
        FakeUiTable.MenuOpen = true;
        UiEngine.Key(new UiNative.Key { Vk = 0x75, Down = 1, Captured = 1 });  // F6
        Draw(page);
        var (_, info, _, _, _) = Draw(page);
        Assert.True(page.Action(b.Id)!.On(KeyDevice.Keyboard, 1).IsNone);
        var said = Join(info);
        Assert.Contains("Bind it to F6?", said);
        Assert.DoesNotContain("Change F9", said);
        Assert.Contains("Default: Unbound", said);
        Assert.Contains(added, SelectableIds);
        page.RefreshForTests();
        (_, info, _, _, _) = Draw(page);
        Assert.Contains(added, SelectableIds);
        Assert.Contains("Bind it to F6?", Join(info));
        page.Answer(false);
        Draw(page);
        Assert.DoesNotContain(added, SelectableIds);
        Assert.Equal(["keyboard", "controller"], b.Assignments.Select(a => a.Id));
        Assert.Equal("F9", b.KeyboardKey.ToString());
    }

    // The Controller column's button is "Add a second button": Confirm writes controller.extra. Where an action has no Kiln
    // extra slot there is no button: a window key has no controller column, a click modifier, the chat log's one key and the
    // Kiln menu's key have no second key at all.
    [Fact]
    public void Add_a_second_button_writes_controller_extra_and_there_is_none_where_there_is_no_extra_slot()
    {
        var b = Register("second.pad." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Second Key Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:Y"));
        var page = new PageKeys();
        page.SearchForTests("Second Key Mod");
        var cell = "##kiln.keys." + b.Id + ".c";
        Draw(page, cell);
        _clickButtonId = "kiln.keys.addkey";
        Draw(page, cell);
        Assert.Null(_clickButtonId);
        Assert.Equal((b.Id, KeyDevice.Controller, 1), (page.Capture.Id, page.Capture.Device, page.Capture.Index));
        Draw(page);
        Assert.Contains("##kiln.keys." + b.Id + ".c.1", SelectableIds);
        FakeUiTable.MenuOpen = true;
        UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x20E, Down = 1, Captured = 1 });  // X
        Draw(page);
        page.Answer(true);
        Assert.Equal("Pad:X", b.Assignments.Single(a => a.Id == "controller.extra").Key.ToString());
        Assert.Equal("Pad:Y", b.PadKey.ToString());
        Assert.Equal("F9", b.KeyboardKey.ToString());

        // no button where there is no extra slot: each cell is focused and drawn, and the panel shows its other buttons
        var window = KeyBindings.RegisterWindowKey("second.win." + Guid.NewGuid().ToString("N"), "R", "Refresh pins", "No Second Mod");
        _bindings.Add(window);
        var modifier = KeyBindings.RegisterClickModifier("second.mod." + Guid.NewGuid().ToString("N"), "Ctrl", "Place precisely",
            "No Second Mod");
        _bindings.Add(modifier);
        var had = KeyBindings.Find(ChatLogKey.Id);
        var chat = ChatLogKey.Register();  // Kiln's own
        if (had is null) _bindings.Add(chat);  // as before the test: other tests register it themselves
        var kiln = KilnText.T("keyspage.kiln");  // the search matches owners, not action names
        List<string> ButtonsOn(string search, string focus)
        {
            var other = new PageKeys();
            other.SearchForTests(search);
            Draw(other, focus);
            var (_, _, buttons, _, _) = Draw(other, focus);
            Assert.Contains(focus, SelectableIds);
            Assert.Contains(buttons, x => x.Contains("kiln.keys.raw", StringComparison.Ordinal));
            return buttons;
        }
        static bool Add(string id) => id.Contains("kiln.keys.addkey", StringComparison.Ordinal);
        Assert.Contains(ButtonsOn("No Second Mod", "##kiln.keys." + window.Id + ".k"), Add);
        Assert.DoesNotContain(ButtonsOn("No Second Mod", "##kiln.keys." + modifier.Id + ".k"), Add);
        Assert.DoesNotContain(ButtonsOn(kiln, "##kiln.keys." + chat.Id + ".k"), Add);
        Assert.DoesNotContain(ButtonsOn(kiln, "##kiln.keys.kiln.menu.k"), Add);
    }

    private static void Press(uint vk)
    {
        var down = new UiNative.Key { Vk = vk, Down = 1, Captured = 1 };
        UiEngine.Key(down);
        UiEngine.Key(down with { Down = 0 });
    }

    // A press of a key the action already has on the column is refused while listening: the panel says so and the capture
    // waits on. The first cell refuses the second key's in the same way, and its own key again asks nothing.
    [Fact]
    public void The_actions_other_key_is_refused_while_capturing_and_the_panel_says_why()
    {
        var (page, b) = AddingSecondKey();  // F9
        FakeUiTable.MenuOpen = true;
        Press(0x78);  // F9
        var (_, info, _, _, _) = Draw(page);
        Assert.Contains("That key already runs this action. Press another one.", Join(info));
        Assert.True(page.Capture.Armed);
        Press(0x75);  // F6
        Draw(page);
        page.Answer(true);
        Assert.Equal("F6", b.Assignments.Single(a => a.Id == "keyboard.extra").Key.ToString());

        Draw(page);
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        Press(0x75);  // F6 is the second key's
        (_, info, _, _, _) = Draw(page);
        Assert.Contains("That key already runs this action.", Join(info));
        Assert.True(page.Capture.Armed);
        Press(0x78);  // F9, the cell's own key: the capture ends and nothing is asked
        Draw(page);
        Assert.False(page.Capture.Armed);
        Assert.Null(page.AskedForTests);
        Assert.Equal("F9", b.KeyboardKey.ToString());
    }

    // A click on the new "Listening…" cell cancels it and takes it away, and the next action's row moves up to where it
    // stood: the second click of a double-click there started a capture for that other action.
    [Fact]
    public void The_second_click_of_a_double_click_on_the_new_second_cell_starts_no_capture_of_the_row_that_moved_up()
    {
        var a = Register("second.twice.a." + Guid.NewGuid().ToString("N"), "F9", "Alpha", "Twice Second Mod");
        var b = Register("second.twice.b." + Guid.NewGuid().ToString("N"), "F8", "Beta", "Twice Second Mod");
        var page = new PageKeys();
        page.SearchForTests("Twice Second Mod");
        long now = 0;
        page.ClockForTests = () => now;
        string first = "##kiln.keys." + a.Id + ".k", added = first + ".1", next = "##kiln.keys." + b.Id + ".k";
        void CancelByClick()
        {
            now += 1000;
            Draw(page, mouse: true);
            page.StartCapture(page.Action(a.Id)!, KeyDevice.Keyboard, 1);
            Draw(page, mouse: true);
            _clickButtonId = added;
            Draw(page, mouse: true);
            Assert.Null(_clickButtonId);  // the listening cell was there to click
            Assert.False(page.Capture.Armed);
            Draw(page, mouse: true);
            Assert.DoesNotContain(added, SelectableIds);
        }
        CancelByClick();
        now += 300;
        _clickButtonId = next;  // the second click
        Draw(page, mouse: true);
        Assert.Null(_clickButtonId);  // it reached the cell
        Assert.False(page.Capture.Armed, $"the second click listens for {page.Capture.Id}");
        now += 250;  // a click of its own, later
        _clickButtonId = next;
        Draw(page, mouse: true);
        Assert.Equal((true, b.Id), (page.Capture.Armed, page.Capture.Id));

        CancelByClick();
        now += 300;
        _clickButtonId = first;  // a quick click on a cell that stood elsewhere is a press of its own
        Draw(page, mouse: true);
        Assert.Equal((true, a.Id, 0), (page.Capture.Armed, page.Capture.Id, page.Capture.Index));
    }

    private static string Named(string button) => button[(button.LastIndexOf("##", StringComparison.Ordinal) + 2)..];

    // matenm, in the game (12-23): a click on a cell listens at once and the panel then offered only "Cancel rebind" and
    // "Unbind", so with a mouse "Add a second key" needed "Cancel rebind" first. It is there while the cell listens too: the
    // key in the cell stays, the new cell listens, and the click is not its key.
    [Theory]
    [InlineData(false, 0x75u, "keyboard.extra", "F6")]
    [InlineData(true, 0x20Eu, "controller.extra", "Pad:X")]
    public void Add_a_second_key_while_a_cell_listens_leaves_its_key_and_listens_in_the_new_cell(bool pad, uint press, string slot,
        string named)
    {
        var b = Register("second.listening." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Second Listening Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:Y"));
        var page = new PageKeys();
        page.SearchForTests("Second Listening Mod");
        var device = pad ? KeyDevice.Controller : KeyDevice.Keyboard;
        var cell = "##kiln.keys." + b.Id + (pad ? ".c" : ".k");
        Draw(page, mouse: true);
        _clickButtonId = cell;
        Draw(page, mouse: true);  // the click that starts listening
        Assert.Null(_clickButtonId);
        Assert.Equal((b.Id, device, 0), (page.Capture.Id, page.Capture.Device, page.Capture.Index));
        var buttons = Draw(page, mouse: true).Buttons;
        Assert.Equal(["kiln.keys.addkey", "kiln.keys.cancel", "kiln.keys.unbind"], buttons.Select(Named));

        _clickButtonId = "kiln.keys.addkey";
        Draw(page, mouse: true);
        Assert.Null(_clickButtonId);
        Assert.Equal((b.Id, device, 1), (page.Capture.Id, page.Capture.Device, page.Capture.Index));
        Assert.Null(page.AskedForTests);
        buttons = Draw(page, mouse: true).Buttons;
        Assert.Contains(cell + ".1", SelectableIds);
        Assert.Equal(["kiln.keys.cancel"], buttons.Select(Named));  // the new cell has nothing to unbind
        Assert.True(page.Capture.Armed);
        Assert.Equal(["keyboard", "controller"], b.Assignments.Select(x => x.Id));  // nothing written by the click

        FakeUiTable.MenuOpen = true;
        UiEngine.Key(new UiNative.Key { Size = 24, Vk = press, Down = 1, Captured = 1 });  // the next press is the new cell's
        Draw(page, mouse: true);
        page.Answer(true);
        Assert.Equal(named, b.Assignments.Single(x => x.Id == slot).Key.ToString());
        Assert.Equal("F9", b.KeyboardKey.ToString());
        Assert.Equal("Pad:Y", b.PadKey.ToString());
    }

    // "Add a second key" stands over "Cancel rebind" while a cell listens, and the new cell's one button is at the panel's
    // foot: the second click of a double-click on it lands on no button, at the full size and with the compact ones.
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void The_second_click_of_a_double_click_on_Add_a_second_key_while_listening_lands_on_no_button(float scale)
    {
        var b = Register("second.double." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Second Double Mod");
        var page = new PageKeys();
        page.SearchForTests("Second Double Mod");
        var tokens = UiGameLook.Defaults();
        var full = tokens.Metrics[(int)UiMetric.ButtonHeight];
        FakeUiTable.OnSetCursorPos = (_, y) => _cursorY = y;
        try
        {
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            var s = Draw(page, scale: scale, mouse: true).Scale;
            float Height((string Id, float Y, uint Flags) p) =>
                s * ((p.Flags & WidgetsNative.FCompact) != 0 ? UiKit.CompactButtonHeightUnits : full);
            var add = Assert.Single(ButtonPlaces, p => p.Id.EndsWith("##kiln.keys.addkey", StringComparison.Ordinal));
            var bottom = add.Y + Height(add);
            _clickButtonId = "kiln.keys.addkey";
            Draw(page, scale: scale, mouse: true);
            Assert.Null(_clickButtonId);
            Draw(page, scale: scale, mouse: true);
            Assert.Equal(1, page.Capture.Index);
            var cancel = Assert.Single(ButtonPlaces);
            Assert.EndsWith("##kiln.keys.cancel", cancel.Id, StringComparison.Ordinal);
            Assert.True(cancel.Y >= bottom, $"Cancel rebind at {cancel.Y} reaches into the pressed button's place, to {bottom}");
        }
        finally
        {
            FakeUiTable.OnSetCursorPos = null;
            _cursorY = 0;
        }
    }

    // Where there is no second key to add, a listening cell offers none: a click modifier, the chat log's one key, the Kiln
    // menu's key, and a column that has its second key already (on either of its cells; the other column still offers it).
    [Fact]
    public void A_listening_cell_without_a_free_second_key_offers_none()
    {
        var modifier = KeyBindings.RegisterClickModifier("second.none.mod." + Guid.NewGuid().ToString("N"), "Ctrl", "Place precisely",
            "None Second Mod");
        _bindings.Add(modifier);
        var full = Register("second.none.full." + Guid.NewGuid().ToString("N"), "F9", "Dash", "None Second Mod");
        Assert.True(KeyBindings.RebindSlot(full.Id, "keyboard.extra", "F7"));
        var had = KeyBindings.Find(ChatLogKey.Id);
        var chat = ChatLogKey.Register();  // Kiln's own
        if (had is null) _bindings.Add(chat);
        IEnumerable<string> Listening(string search, string id, KeyDevice device, int index = 0)
        {
            var page = new PageKeys();
            page.SearchForTests(search);
            page.StartCapture(page.Action(id)!, device, index);
            var buttons = Draw(page, mouse: true).Buttons;
            Assert.True(page.Capture.Armed);
            return buttons.Select(Named).ToList();
        }
        Assert.DoesNotContain("kiln.keys.addkey", Listening("None Second Mod", modifier.Id, KeyDevice.Keyboard));
        Assert.DoesNotContain("kiln.keys.addkey", Listening("None Second Mod", full.Id, KeyDevice.Keyboard));
        Assert.DoesNotContain("kiln.keys.addkey", Listening("None Second Mod", full.Id, KeyDevice.Keyboard, 1));
        Assert.Contains("kiln.keys.addkey", Listening("None Second Mod", full.Id, KeyDevice.Controller));
        Assert.DoesNotContain("kiln.keys.addkey", Listening(KilnText.T("keyspage.kiln"), chat.Id, KeyDevice.Keyboard));
        Assert.DoesNotContain("kiln.keys.addkey", Listening(KilnText.T("keyspage.kiln"), KeyBindings.MenuId, KeyDevice.Keyboard));
    }
}
