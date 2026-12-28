// SPDX-License-Identifier: MIT
// In-game Keys page clash highlight (PageKeys.cs, PageKeysModel.cs, KilnShell.cs, runtime/locales/*.json):
// inline "Shared with <mod>: <action>" (+N more) text, pulsing-orange ember treatment on clashing rows and key badges
// (respecting ReducedMotion), the Keys tab orange attention dot appearing/clearing as clashes arise and resolve, and
// localized formatting across shipped locales. No game: fake kiln.ui, theme and widgets tables.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KeysPageClashTests;

[Collection(UiSerial.Name)]
public sealed unsafe class KeysPageClashTests : IDisposable
{
    private const System.Reflection.BindingFlags Static =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    private readonly record struct DrawnRect(uint Layer, float X0, float Y0, float X1, float Y1, Color Color, float Rounding, float Thickness);
    private readonly record struct DrawnText(uint Style, float X, float Y, string Text, UiToken ColorToken);

    private static readonly List<DrawnRect> Rects = [];
    private static readonly List<DrawnText> Texts = [];
    private static readonly List<(float X0, float Y0, float X1, float Y1)> FocusRings = [];
    private static readonly Stack<UiToken?> PushedTextColor = new();
    private static bool _reducedMotion;
    private static float _scale = 1f, _textScale = 1f, _canvasW = 1920f, _canvasH = 1080f;
    private static float _bodyX = 356f, _bodyY = 154f, _bodyW = 921f, _bodyH = 804f;
    private static string? _focusSelectableId, _hoverSelectableId;
    // the controller's route to the side panel: what was asked for in order ("focus", "cell <id>", "button <id>"), the
    // button that has the focus (part of its id), the last widget a button
    private static readonly List<string> Calls = [];
    private static bool _recording;
    private static string? _focusButton, _lastButton;
    // the next button whose id holds this is pressed (then null)
    private static string? _clickButton;
    // the side panel's buttons as drawn: the label, where the cursor put it (screen pixels), its width in UI units (0: its
    // label's own) and whether it is the compact one
    private static readonly List<(string Label, float X, float Y, float Width, bool Compact)> DrawnButtons = [];
    private static (float X, float Y) _cursorAt;
    private static bool _lastSelectableFocused, _lastSelectableHovered;
    // the sort selector: a choice its next draw makes (then null), and its list open
    private static ModsSort? _chooseSort;
    private static bool _sortOpen;

    private static readonly Color Ember = UiGameLook.Tokens[UiToken.Ember];
    private static readonly Color Keycap = UiGameLook.Tokens[UiToken.Keycap];

    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "kiln-keys-clash-" + Guid.NewGuid().ToString("N"));
    private readonly object? _savedBindings = typeof(KeyBindings).GetField("_saved", Static)!.GetValue(null);
    private readonly object? _savedPadKeys = typeof(KeyBindings).GetField("_savedPad", Static)!.GetValue(null);
    private readonly object? _loadedBindings = typeof(KeyBindings).GetField("_loaded", Static)!.GetValue(null);
    private readonly object? _loadedPath = typeof(KeyBindings).GetField("_loadedPath", Static)?.GetValue(null);
    private readonly Dictionary<KeyBinding, KeySlots> _existingKeys = KeyBindings.All.ToDictionary(b => b, b => b.Keys);
    private readonly List<KeyBinding> _bindings = [];

    private readonly ThemeNative.Table* _themeTable;
    private readonly WidgetsNative.Table* _widgetsTable;

    public KeysPageClashTests()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "config"));
        KilnPaths.Root = _tempRoot;
        KilnPaths.Config = null!;
        ForgetSaved();

        FakeUiTable.Install();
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
        FakeUiTable.OnSetCursorPos = (x, y) => _cursorAt = (_bodyX + x, _bodyY + y);  // BodyCursor's window, not scrolled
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

        Rects.Clear();
        Texts.Clear();
        FocusRings.Clear();
        PushedTextColor.Clear();
        _reducedMotion = false;
        _scale = 1f;
        _textScale = 1f;
        _canvasW = 1920f;
        _canvasH = 1080f;
        _bodyX = 356f;
        _bodyY = 154f;
        _bodyW = 921f;
        _bodyH = 804f;
        _focusSelectableId = null;
        _hoverSelectableId = null;
        _clickButton = null;
        _lastSelectableFocused = false;
        _lastSelectableHovered = false;
    }

    public void Dispose()
    {
        foreach (var b in _bindings) b.Dispose();
        foreach (var (b, keys) in _existingKeys) b.Keys = keys;
        if (KilnShell.Provided(ShellSection.Keys) is PageKeys k)
        {
            k.SearchForTests("");
            k.RefreshForTests();
        }
        KilnShell.ResetForTests();
        KilnText.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        RestoreSaved();  // after the last page refresh, which loads the temporary bindings (including the test menu key)
        Backend.Current = _previousBackend;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_themeTable);
        NativeMemory.Free(_widgetsTable);
        Rects.Clear();
        Texts.Clear();
        FocusRings.Clear();
        PushedTextColor.Clear();
        _reducedMotion = false;
        _focusSelectableId = null;
        _hoverSelectableId = null;
        _clickButton = null;
        _lastSelectableFocused = false;
        _lastSelectableHovered = false;
        Calls.Clear();
        _recording = false;
        _focusButton = null;
        _lastButton = null;
        try { Directory.Delete(_tempRoot, true); }
        catch (IOException) { }
    }

    private void RestoreSaved()
    {
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, _loadedBindings);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, _savedBindings);
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, _savedPadKeys);
        typeof(KeyBindings).GetField("_loadedPath", Static)?.SetValue(null, _loadedPath);
    }

    private static void ForgetSaved()
    {
        typeof(KeyBindings).GetField("_loaded", Static)!.SetValue(null, false);
        typeof(KeyBindings).GetField("_saved", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
        typeof(KeyBindings).GetField("_savedPad", Static)!.SetValue(null, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private KeyBinding Register(string id, string key, string description, string category)
    {
        var b = KeyBindings.Register(id, key, null, description, category);
        _bindings.Add(b);
        return b;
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
        if (_recording) Calls.Add("cell " + id);
        _lastSelectableFocused = _focusSelectableId is not null && id == _focusSelectableId && (flags & (uint)UiSelectableFlags.Disabled) == 0;
        _lastSelectableHovered = _hoverSelectableId is not null && id == _hoverSelectableId;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetItem(UiNative.Item* it)
    {
        var size = it->Size;
        *it = default;
        it->Size = size;
        it->Focused = _lastSelectableFocused ? (byte)1 : (byte)0;
        it->Hovered = _lastSelectableHovered ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte IsItemHovered() => _lastSelectableHovered ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawRectIn(uint layer, float x0, float y0, float x1, float y1, uint c, float r, float t)
    {
        lock (Rects) Rects.Add(new DrawnRect(layer, x0, y0, x1, y1, Color.FromRgba(c), r, t));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetTokens(ThemeNative.Tokens* t)
    {
        var d = UiGameLook.Defaults();
        d.TextScale = _textScale;
        if (_reducedMotion) d.Flags |= 1;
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
        var ts = _textScale > 0 ? _textScale : 1f;  // kiln.ui measures with the player's text scale
        *w = text.Len * s * 0.45f * ts * _scale;
        *h = s * 1.2f * ts * _scale;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArt(uint id, ThemeNative.Art* a)
    {
        a->State = 0;  // missing -> flat fallback DrawRect runs cleanly
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetArtPath(NativeStr path, ThemeNative.Art* a)
    {
        a->State = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlayer(ThemeNative.Player* p) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawNineSlice(ulong image, ThemeNative.NineSlice* n) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Preload() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlaySound(uint s) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetThemeStatus(ThemeNative.Status* s) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetPadGlyph(uint family, uint button, ThemeNative.Art* a)
    {
        a->State = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetPlace(float x0, float y0, float x1, float y1) => _lastButton = null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetWidgetState(WidgetsNative.State* s)
    {
        var focused = _focusButton is not null && _lastButton is not null && _lastButton.Contains(_focusButton, StringComparison.Ordinal);
        *s = new WidgetsNative.State { Size = s->Size, Result = (focused ? WidgetsNative.Focused : 0) | _sortState };
        _sortState = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusHere(int offset)
    {
        if (_recording) Calls.Add("focus");
    }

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
        _lastButton = Str(id);
        if (_recording) Calls.Add("button " + _lastButton);
        DrawnButtons.Add((Str(label), _cursorAt.X, _cursorAt.Y, width, (flags & WidgetsNative.FCompact) != 0));
        if (_clickButton is null || !Str(id).Contains(_clickButton, StringComparison.Ordinal)) return 0;
        _clickButton = null;
        return WidgetsNative.Clicked;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetToggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetCheck(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetSlider(NativeStr id, NativeStr label, float* v, float min, float max, float step, NativeStr fmt, uint flags, NativeStr error) => 0;

    // the sort selector's result, for the page's read of its state right after it (GetWidgetState, once)
    private static uint _sortState;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetDropdown(NativeStr id, NativeStr label, int* idx, NativeStr* items, uint count, uint flags, NativeStr error)
    {
        if (Str(id) != "##kiln.keys.sort" || count != 7) return 0;
        _sortState = _sortOpen ? WidgetsNative.Active : 0;
        if (_chooseSort is { } mode)
        {
            *idx = (int)mode;
            _chooseSort = null;
            _sortState |= WidgetsNative.Changed;
        }
        return _sortState;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetTextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr ph, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetSearch(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error)
    {
        _lastButton = null;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetTabs(NativeStr id, NativeStr* labels, uint count, int* sel, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetDivider(NativeStr label, NativeStr error) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetValueRow(NativeStr label, NativeStr val, uint tone) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetBadge(NativeStr label, uint tone, uint flags) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetHint(uint action, NativeStr label) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetInfoTip(NativeStr text, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetFocusRing(float x0, float y0, float x1, float y1)
    {
        lock (FocusRings) FocusRings.Add((x0, y0, x1, y1));
    }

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

    private static (List<DrawnRect> Rects, List<DrawnText> Texts) DrawPage(PageKeys page, double nowMs, bool reducedMotion = false) =>
        DrawPageAt(page, 1920, 1080, 1f, 1f, nowMs, reducedMotion, navVisible: false);

    private static (List<DrawnRect> Rects, List<DrawnText> Texts) DrawPageAt(PageKeys page, float width, float height,
        float scale, float textScale, double nowMs, bool reducedMotion = false, bool navVisible = false,
        ShellDevice device = ShellDevice.Keyboard)
    {
        _reducedMotion = reducedMotion;
        _textScale = textScale;
        _scale = ShellLayout.Fit(width, height, scale);
        _canvasW = width / _scale;
        _canvasH = height / _scale;
        var layout = ShellLayout.Compute(width, height, scale, UiGameLook.Tokens);
        var split = SystemSplit.Of(layout.Content, layout.Scale);
        var s = layout.Scale;
        _bodyX = split.Book.X + s;
        _bodyY = split.Book.Y + 163f * s;
        _bodyW = split.Book.Width - 2f * s;
        _bodyH = Math.Max(40f * s, split.Book.Height - 221f * s);
        Rects.Clear();
        Texts.Clear();
        FocusRings.Clear();
        DrawnButtons.Clear();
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
            NavVisible = navVisible,
            NowMs = nowMs,
            Device = device,
        };
        ctx.BeginFrame(nav.TakeEntry());
        page.Draw(ui, ctx);
        return ([.. Rects], [.. Texts]);
    }

    // Steam Deck report (0.2.0-dev.32.38): the side panel's Reset to default, Unbind and Reset keys could not be reached with
    // a controller (ImGui's navigation moves right only to an item level with the cell; the buttons sit at the panel's foot)
    [Fact]
    public void A_controllers_Right_on_a_rows_last_cell_reaches_the_side_panels_buttons_and_Left_goes_back()
    {
        var b = Register("route.a." + Guid.NewGuid().ToString("N"), "F9", "Route test", "Route Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:A"));  // changed: Reset to default, Unbind and the owner's reset show
        var page = new PageKeys();
        var keyboardCell = "##kiln.keys." + b.Id + ".k";
        var padCell = "##kiln.keys." + b.Id + ".c";
        try
        {
            page.SearchForTests("Route Mod");
            _recording = true;
            List<string> Frame(UiKey? pressed = null)
            {
                Calls.Clear();
                FakeUiTable.Pressed.Clear();
                if (pressed is { } k) FakeUiTable.Pressed.Add(k);
                DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
                FakeUiTable.Pressed.Clear();
                return [.. Calls];
            }
            static string Before(List<string> calls, Func<string, bool> what)
            {
                var i = calls.FindIndex(c => what(c));
                Assert.True(i >= 0, "not drawn");
                return i > 0 ? calls[i - 1] : "";
            }
            static bool FirstButton(string c) => c.StartsWith("button ", StringComparison.Ordinal);

            // the Controller cell has the focus; the side panel shows its action's buttons, the first is Reset to default
            _focusSelectableId = padCell;
            var calls = Frame();
            Assert.Contains("kiln.keys.reset", calls.First(FirstButton));
            Assert.NotEqual("focus", Before(calls, FirstButton));
            Assert.Equal([KeysButton.Reset, KeysButton.Unbind, KeysButton.ResetOwner, KeysButton.Raw],
                KeysModel.InfoButtons(page.Action(b.Id), KeyDevice.Controller, null, false, true));
            // Right there: the first button takes the focus
            calls = Frame(UiKey.GamepadDpadRight);
            Assert.Equal("focus", Before(calls, FirstButton));
            Assert.Contains("kiln.keys.reset", calls.First(FirstButton));
            calls = Frame();  // once
            Assert.NotEqual("focus", Before(calls, FirstButton));
            // Right on the Keyboard cell is ImGui's own (on to the Controller cell)
            _focusSelectableId = keyboardCell;
            calls = Frame(UiKey.GamepadDpadRight);
            Assert.NotEqual("focus", Before(calls, FirstButton));

            // on a button (the Controller column's Unbind), Left goes back to the Controller cell on the next frame
            _focusSelectableId = padCell;
            Frame();
            _focusSelectableId = null;
            _focusButton = "kiln.keys.unbind";
            calls = Frame();
            Assert.Contains(calls, c => c.Contains("kiln.keys.unbind", StringComparison.Ordinal));
            Assert.NotEqual("focus", Before(calls, c => c == "cell " + padCell));
            Frame(UiKey.GamepadDpadLeft);
            _focusButton = null;
            calls = Frame();
            Assert.Equal("focus", Before(calls, c => c == "cell " + padCell));
            calls = Frame();  // once
            Assert.NotEqual("focus", Before(calls, c => c == "cell " + padCell));
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
            _focusButton = null;
            FakeUiTable.Pressed.Clear();
        }
    }

    // The left stick moves the focus like the D-pad (ImGui's navigation reads both): tilted right on a row's last cell it
    // reaches the side panel's buttons too, and tilted left on a button it goes back to the cell. Once per tilt.
    private static float _stickX;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StickState(uint controller, UiNative.PadState* out_)
    {
        if (out_->Size < (uint)sizeof(UiNative.PadState)) return 2;
        *out_ = default;
        out_->Size = (uint)sizeof(UiNative.PadState);
        out_->Controller = controller;
        if (controller == 0)
        {
            out_->Connected = 1;
            out_->LeftX = _stickX;
        }
        return 0;
    }

    [Fact]
    public void A_controllers_left_stick_reaches_the_side_panels_buttons_and_goes_back()
    {
        var b = Register("route.s." + Guid.NewGuid().ToString("N"), "F9", "Stick test", "Stick Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:A"));
        var page = new PageKeys();
        var padCell = "##kiln.keys." + b.Id + ".c";
        var input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        input->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 };
        input->PadStateFn = &StickState;
        UiNative.SetInputForTests(input);
        try
        {
            page.SearchForTests("Stick Mod");
            _recording = true;
            List<string> Frame(float stick, ShellDevice device = ShellDevice.Gamepad)
            {
                _stickX = stick;
                Calls.Clear();
                DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: device);
                return [.. Calls];
            }
            static string Before(List<string> calls, Func<string, bool> what)
            {
                var i = calls.FindIndex(c => what(c));
                Assert.True(i >= 0, "not drawn");
                return i > 0 ? calls[i - 1] : "";
            }
            static bool FirstButton(string c) => c.StartsWith("button ", StringComparison.Ordinal);

            _focusSelectableId = padCell;
            Frame(0);
            Assert.Equal("focus", Before(Frame(1f), FirstButton));     // tilted right: the first button
            Assert.NotEqual("focus", Before(Frame(1f), FirstButton));  // still tilted: once
            Frame(0);
            Assert.NotEqual("focus", Before(Frame(0.3f), FirstButton));  // a nudge is no tilt

            // on a button, tilted left: back to the cell on the next frame
            _focusSelectableId = null;
            _focusButton = "kiln.keys.unbind";
            Frame(0);
            Frame(-1f);
            _focusButton = null;
            Assert.Equal("focus", Before(Frame(-1f), c => c == "cell " + padCell));

            // the keyboard and the mouse never read the stick
            _focusSelectableId = padCell;
            Frame(0, ShellDevice.Keyboard);
            Assert.NotEqual("focus", Before(Frame(1f, ShellDevice.Keyboard), FirstButton));
        }
        finally
        {
            UiNative.SetInputForTests(null);
            NativeMemory.Free(input);
            _stickX = 0;
            _recording = false;
            _focusSelectableId = null;
            _focusButton = null;
        }
    }

    // The sort selector (#350): a choice reorders the groups the search leaves, at once, and stays.
    [Fact]
    public void Changing_sort_reorders_the_filtered_groups_and_keeps_the_choice()
    {
        Register("sort.a." + Guid.NewGuid().ToString("N"), "F9", "First", "Alpha Sort Demo");
        Register("sort.z." + Guid.NewGuid().ToString("N"), "F8", "Last", "Zulu Sort Demo");
        var page = new PageKeys();
        page.SearchForTests("Sort Demo");
        string[] Captions() => DrawPage(page, 0).Texts.Select(t => t.Text).Where(t => t.EndsWith("SORT DEMO")).ToArray();
        try
        {
            Assert.Equal(new[] { "ALPHA SORT DEMO", "ZULU SORT DEMO" }, Captions());
            _chooseSort = ModsSort.NameZa;
            Assert.Equal(new[] { "ZULU SORT DEMO", "ALPHA SORT DEMO" }, Captions());
            Assert.Equal(new[] { "ZULU SORT DEMO", "ALPHA SORT DEMO" }, Captions());  // the choice stays
            // the search stays: only its two groups are shown (no Kiln group, no other mod's)
            Assert.Equal(new[] { "Alpha Sort Demo", "Zulu Sort Demo" }, page.ShownForTests.Select(g => g.Name).Order().ToArray());
        }
        finally { _chooseSort = null; }
    }

    // The sort selector's open list takes the arrows and Enter, and it is no text field: a capture that was listening would take
    // them as the action's new key. Opening it ends the capture.
    [Fact]
    public void Opening_the_sort_selector_ends_a_listening_capture()
    {
        var b = Register("sort.capture." + Guid.NewGuid().ToString("N"), "F9", "Capture", "Capture Sort Demo");
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            DrawPage(page, 0);
            Assert.True(page.Capture.Armed);
            _sortOpen = true;
            DrawPage(page, 16);
            Assert.False(page.Capture.Armed);
            Assert.Null(UiEngine.CaptureId);
            Assert.False(page.RestoresCellForTests);  // the focus stays on the selector
        }
        finally
        {
            _sortOpen = false;
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    // A controller combination is "hold the first, press the last" (Steam Deck report: RT + RB): Pad:RT+RB fires when RB is
    // pressed with RT held, not the other way round, so the side panel says which one to hold.
    [Fact]
    public void The_side_panel_says_which_button_of_a_combination_to_hold()
    {
        var b = Register("order." + Guid.NewGuid().ToString("N"), "F9", "Order test", "Order Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:RT+RB"));
        var plain = Register("order.plain." + Guid.NewGuid().ToString("N"), "F8", "Plain test", "Order Mod");
        Assert.True(KeyBindings.Rebind(plain.Id, "Pad:A"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Order Mod");
            string Panel(string cell)
            {
                _focusSelectableId = cell;
                DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
                var (_, texts) = DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
                return string.Join(" ", texts.Where(t => t.X >= 1280).Select(t => t.Text));
            }
            Assert.Contains("hold RT, then press RB", Panel("##kiln.keys." + b.Id + ".c"));
            Assert.DoesNotContain("then press", Panel("##kiln.keys." + plain.Id + ".c"));  // one button: nothing to hold
        }
        finally
        {
            _focusSelectableId = null;
        }
    }

    // At a 150 % Kiln size and 140 % text, a changed row selected: the side panel's four buttons (Reset to default, Unbind
    // keyboard, the owner's Reset, Show raw ID) ran over the heading and out of the panel (one point oh's #371 review,
    // keys-changed-max.png). Each one now stays inside the panel's padding, under the heading's last line and over its foot.
    [Theory]
    [InlineData(1.0f, 1.0f)]
    [InlineData(1.5f, 1.0f)]
    [InlineData(1.5f, 1.4f)]
    public void The_side_panels_buttons_stay_in_the_panel_under_its_heading(float scale, float textScale)
    {
        var b = Register("foot." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            DrawPageAt(page, 1920, 1080, scale, textScale, 0, navVisible: true);
            var (_, texts) = DrawPageAt(page, 1920, 1080, scale, textScale, 0, navVisible: true);
            var s = ShellLayout.Fit(1920, 1080, scale);
            var info = SystemSplit.Of(ShellLayout.Compute(1920, 1080, scale, UiGameLook.Tokens).Content, s).Info;
            float x0 = info.X + 35 * s, x1 = info.Right - 35 * s, foot = info.Bottom - UiKit.InspectorFoot * s;
            var heading = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.X >= info.X).ToArray();
            Assert.NotEmpty(heading);
            var under = heading.Max(t => t.Y) + 43 * UiKit.LineEm * textScale * s;  // the heading's last line's bottom
            Assert.Equal(4, DrawnButtons.Count);  // Reset to default, Unbind keyboard, Reset <owner>, Show raw ID
            var top = float.MinValue;
            foreach (var (label, x, y, width, compact) in DrawnButtons)
            {
                // kiln.ui.widgets' size: the width asked for, else the label's and 19 units each side (at least 170, 120
                // compact); 49 units high, 40 compact (the fake measures 0.45 of the style's size a character, at the text scale)
                var shown = label.Split("##")[0];
                var size = UiGameLook.Tokens.TypeOf(GameTextStyle.UiButton).Size;
                var w = width > 0 ? width * s : Math.Max((compact ? 120 : 170) * s, shown.Length * size * 0.45f * textScale * s + 38 * s);
                var h = (compact ? 40 : 49) * s;
                Assert.True(x >= x0 - 0.5f && x + w <= x1 + 0.5f, $"{label}: {x}..{x + w} outside {x0}..{x1}");
                Assert.True(y >= under - 0.5f, $"{label} at {y} over the heading's bottom {under}");
                Assert.True(y + h <= foot + 0.5f, $"{label}: bottom {y + h} under the foot {foot}");
                Assert.True(y >= top - 0.5f, $"{label} at {y} over the button before it (its bottom {top})");
                top = y + h;
            }
        }
        finally
        {
            _focusSelectableId = null;
        }
    }

    // The side panel's foot at the sizes where it runs out of room, for the two states the four-button test above does not
    // draw: the owner's reset question over Keep and Reset (it ran over the heading at 150 %, and over the action's text at
    // 100 % with 140 % text on a 16:10 screen), and a capture (Cancel and Unbind; its "Press a key" line was left out at
    // 150 %). The question stays under the heading's last line and the text over it, and over its buttons; a capture keeps a
    // line of what to press; the buttons stay in the panel.
    [Theory]
    [InlineData(1920f, 1080f, 1.0f, 1.0f)]
    [InlineData(1920f, 1080f, 1.5f, 1.0f)]
    [InlineData(1920f, 1080f, 1.5f, 1.4f)]
    [InlineData(1280f, 800f, 1.5f, 1.4f)]
    public void The_owners_question_and_a_captures_line_stay_between_the_heading_and_the_buttons(float width, float height,
        float scale, float textScale)
    {
        var b = Register("ask." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            var s = ShellLayout.Fit(width, height, scale);
            var info = SystemSplit.Of(ShellLayout.Compute(width, height, scale, UiGameLook.Tokens).Content, s).Info;
            var foot = info.Bottom - UiKit.InspectorFoot * s;
            float Line(float size) => size * UiKit.LineEm * textScale * s;  // the fake's line: its size, at the text scale
            float KitLine(float size) => size * UiKit.LineEm * s;  // the kit's (UiKit.LineHeight), which every paragraph wraps by
            DrawnText[] Panel()
            {
                DrawPageAt(page, width, height, scale, textScale, 0, navVisible: true);
                return [.. Texts.Where(t => t.X >= info.X && t.Y >= info.Y)];
            }
            // the buttons in the panel, in order, over its foot; answers the first one's top
            float Buttons(int count)
            {
                Assert.Equal(count, DrawnButtons.Count);
                var top = float.MinValue;
                foreach (var (label, _, y, _, compact) in DrawnButtons)
                {
                    Assert.True(y >= top - 0.5f, $"{label} at {y} over the button before it (its bottom {top})");
                    top = y + (compact ? 40 : 49) * s;
                    Assert.True(top <= foot + 0.5f, $"{label}: bottom {top} under the foot {foot}");
                }
                return DrawnButtons[0].Y;
            }
            float HeadingBottom(DrawnText[] texts)
            {
                var heading = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle).ToArray();
                Assert.NotEmpty(heading);
                return heading.Max(t => t.Y) + Line(43);
            }

            Panel();
            _clickButton = "##kiln.keys.resetowner";
            Panel();
            Assert.Null(_clickButton);  // the owner's Reset asks
            var texts = Panel();
            var ask = texts.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink).ToArray();
            Assert.NotEmpty(ask);  // at least its first line (cut with "…" where no more fit)
            float askTop = ask.Min(t => t.Y), askBottom = ask.Max(t => t.Y) + Line(22);
            Assert.True(askTop >= HeadingBottom(texts) - 0.5f, $"the question at {askTop} over the heading's bottom {HeadingBottom(texts)}");
            var keys = Buttons(2);  // Keep keys, Reset keys
            Assert.True(askBottom <= keys + 0.5f, $"the question's bottom {askBottom} under Keep's top {keys}");
            foreach (var t in texts.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken != UiToken.Ink))
                Assert.True(t.Y + KitLine(24) <= askTop + 0.5f, $"'{t.Text}' at {t.Y} runs into the question at {askTop}");

            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            texts = Panel();
            var press = texts.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Sub).ToArray();
            Assert.NotEmpty(press);  // "Press a keyboard key to bind …", at least its first line
            var cancel = Buttons(2);  // Cancel, Unbind
            Assert.True(cancel >= HeadingBottom(texts) - 0.5f, $"Cancel at {cancel} over the heading's bottom {HeadingBottom(texts)}");
            Assert.True(press.Max(t => t.Y) + KitLine(24) <= cancel + 0.5f, $"'{press[^1].Text}' runs into Cancel at {cancel}");
        }
        finally
        {
            UiEngine.ResetCaptureForTests();
            _focusSelectableId = null;
        }
    }

    [Fact]
    public void Without_a_controller_button_the_keyboard_cell_is_the_rows_last()
    {
        // the menu's key, a window key and an EMF mod's key have no controller button to set: Right from their keyboard cell
        var g = KeysModel.Build([("x.y", "X", "M", KeyChord.Parse("F9"), KeyChord.Parse("F9"), true)], KeyChord.Parse("Insert"), "Kiln", "Menu");
        var menu = g[0].Actions[0];
        var action = g.Single(x => x.Name == "M").Actions[0];
        Assert.True(KeysModel.RightGoesToPanel(menu, KeyDevice.Keyboard));
        Assert.False(KeysModel.RightGoesToPanel(action, KeyDevice.Keyboard));
        Assert.True(KeysModel.RightGoesToPanel(action, KeyDevice.Controller));
        Assert.True(KeysModel.RightGoesToPanel(action with { Window = "Some mod" }, KeyDevice.Keyboard));
    }

    [Fact]
    public void LockedEmfRowsRemainFocusableToExplainTheLock()
    {
        var config = Path.Combine(_tempRoot, "config");
        var schema = Directory.CreateDirectory(Path.Combine(config, ".schema", "emf"));
        File.WriteAllText(Path.Combine(schema.FullName, "demo.json"),
            """{"id":"demo","entries":[{"path":"demo.toggle","emfType":"keybind","default":"G","label":"Toggle overlay"}]}""");
        var mod = new EmfSettingsStore.ModRef("demo", "Demo", config);
        EmfSettingsStore.ResetForTests();
        try
        {
            EmfSettingsStore.Mods = () => [mod];
            EmfSettingsStore.Hosting = () => false;
            EmfSettingsStore.Read(mod);
            var page = new PageKeys();
            page.SearchForTests("Demo");
            _focusSelectableId = "##kiln.keys.emf/demo/toggle.k";
            var (_, texts) = DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true);
            Assert.Single(FocusRings);
            Assert.Contains("world you host", string.Join(" ", texts.Select(t => t.Text)), StringComparison.Ordinal);
            Assert.False(page.Capture.Armed);
        }
        finally { EmfSettingsStore.ResetForTests(); }
    }

    private static List<DrawnRect> DrawRail(ShellSection sec, double nowMs, bool reducedMotion = false)
    {
        _reducedMotion = reducedMotion;
        _scale = 1f;
        _textScale = 1f;
        _canvasW = 1920f;
        _canvasH = 1080f;
        Rects.Clear();
        Texts.Clear();
        FocusRings.Clear();
        DrawnButtons.Clear();
        var ui = new UiDraw();
        ui.Frame.Width = 1920;
        ui.Frame.Height = 1080;
        ui.Frame.DpiScale = 1;
        ui.Frame.Number++;
        KilnShell.RailRowForTests(ui, sec, 72, 234, 254, 66, 1, nowMs);
        return [.. Rects];
    }

    private static bool IsEmberRgb(Color c) => c.R == Ember.R && c.G == Ember.G && c.B == Ember.B;

    private static bool IsEmberTintedKeycap(DrawnRect r) =>
        r.Rounding > 0 && MathF.Abs((r.Y1 - r.Y0) - 21f) < 0.05f &&
        r.Color.A == Keycap.A && r.Color.R > Keycap.R && r.Color.G < Keycap.G && r.Color.B < Keycap.B && r.Color.B >= Ember.B;

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Fact]
    public void Single_clash_names_mod_and_action_inline_in_model_and_drawn_row()
    {
        var f6 = KeyChord.Parse("F6");
        var j = KeyChord.Parse("J");
        var groups = KeysModel.Build(
        [
            ("altars.ledger", "Open altar ledger", "Flame Altars", f6, f6, true),
            ("hearth.ledger", "Open settlement ledger", "Hearth & Home", f6, f6, true),
            ("hands.pause", "Pause workshop", "Busy Hands", j, j, true),
        ], KeyChord.Parse("Insert"), "Kiln", "Open Kiln menu");
        var clashes = KeysModel.Clashes(groups);
        var altars = groups.Single(g => g.Name == "Flame Altars").Actions.Single();
        var hearth = groups.Single(g => g.Name == "Hearth & Home").Actions.Single();
        var hands = groups.Single(g => g.Name == "Busy Hands").Actions.Single();

        Assert.Equal("Shared with Hearth & Home: Open settlement ledger", KeysModel.SharedLine(KeysModel.SharedWith(altars, clashes)));
        Assert.Equal("Shared with Flame Altars: Open altar ledger", KeysModel.SharedLine(KeysModel.SharedWith(hearth, clashes)));
        Assert.Equal("", KeysModel.SharedLine(KeysModel.SharedWith(hands, clashes)));

        // Drawn row on the real PageKeys
        Register("altars.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Flame Altars");
        Register("hearth.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open settlement ledger", "Hearth & Home");
        Register("hands.pause." + Guid.NewGuid().ToString("N"), "J", "Pause workshop", "Busy Hands");

        var page = new PageKeys();
        var (_, texts) = DrawPage(page, nowMs: 700);

        Assert.Contains(texts, t => t.Text == "Shared with Hearth & Home: Open settlement ledger" && t.ColorToken == UiToken.Ember);
        Assert.Contains(texts, t => t.Text == "Shared with Flame Altars: Open altar ledger" && t.ColorToken == UiToken.Ember);
        Assert.DoesNotContain(texts, t => t.X < 1280 && t.Text.Contains("Shared binding", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_clash_formats_first_other_action_and_remaining_count()
    {
        var f6 = KeyChord.Parse("F6");
        var groups = KeysModel.Build(
        [
            ("busy.orders", "Open workshop orders", "Busy Hands", f6, f6, true),
            ("altars.ledger", "Open altar ledger", "Flame Altars", f6, f6, true),
            ("hearth.ledger", "Open settlement ledger", "Hearth & Home", f6, f6, true),
            ("craft.open", "Open crafting book", "Craft Bench", f6, f6, true),
        ], KeyChord.Parse("Insert"), "Kiln", "Open Kiln menu");
        var clashes = KeysModel.Clashes(groups);

        var busy = groups.Single(g => g.Name == "Busy Hands").Actions.Single();
        Assert.Equal("Shared with Craft Bench: Open crafting book (+2 more)", KeysModel.SharedLine(KeysModel.SharedWith(busy, clashes)));

        // Three-way clash (+1 more) on real PageKeys.Draw
        Register("busy.orders." + Guid.NewGuid().ToString("N"), "F6", "Open workshop orders", "Busy Hands");
        Register("altars.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Flame Altars");
        Register("hearth.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open settlement ledger", "Hearth & Home");

        var page = new PageKeys();
        var (_, texts) = DrawPage(page, nowMs: 350);

        Assert.Contains(texts, t => t.Text == "Shared with Flame Altars: Open altar ledger (+1 more)" && t.ColorToken == UiToken.Ember);
        Assert.Contains(texts, t => t.Text == "Shared with Busy Hands: Open workshop orders (+1 more)" && t.ColorToken == UiToken.Ember);
    }

    [Fact]
    public void Disabled_and_unbound_bindings_do_not_clash_or_show_attention()
    {
        var a = Register("test.disabled.a." + Guid.NewGuid().ToString("N"), "F6", "Active action", "Alpha Mod");
        var b = Register("test.disabled.b." + Guid.NewGuid().ToString("N"), "F6", "Disabled action", "Beta Mod");
        b.Enabled = false;
        Register("test.none.c." + Guid.NewGuid().ToString("N"), "None", "Unbound action A", "Alpha Mod");
        Register("test.none.d." + Guid.NewGuid().ToString("N"), "None", "Unbound action B", "Beta Mod");

        var page = new PageKeys();
        Assert.False(page.AttentionDot);
        var (rects, texts) = DrawPage(page, nowMs: 700);
        Assert.DoesNotContain(texts, t => t.Text.Contains("Shared with", StringComparison.Ordinal));
        Assert.DoesNotContain(rects, r => IsEmberRgb(r.Color));
        Assert.True(a.Enabled);
    }

    [Fact]
    public void Clashing_rows_and_key_badges_pulse_warm_ember_and_respect_reduced_motion()
    {
        Assert.Equal(0f, PageKeys.EmberPulse(0, reducedMotion: false), 3);
        Assert.Equal(1f, PageKeys.EmberPulse(PageKeys.PulsePeriodMs / 2, reducedMotion: false), 3);
        Assert.Equal(0f, PageKeys.EmberPulse(PageKeys.PulsePeriodMs, reducedMotion: false), 3);
        Assert.Equal(0.75f, PageKeys.EmberPulse(0, reducedMotion: true), 3);
        Assert.Equal(0.75f, PageKeys.EmberPulse(700, reducedMotion: true), 3);

        Register("altars.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Flame Altars");
        Register("hearth.ledger." + Guid.NewGuid().ToString("N"), "F6", "Open settlement ledger", "Hearth & Home");
        Register("hands.pause." + Guid.NewGuid().ToString("N"), "J", "Pause workshop", "Busy Hands");

        var page = new PageKeys();
        var (troughRects, _) = DrawPage(page, nowMs: 0, reducedMotion: false);
        var (peakRects, _) = DrawPage(page, nowMs: 700, reducedMotion: false);

        // Two clashing rows -> 2 left ember bars (width 3), 2 clashing keyboard cell borders (thickness >= 1.5), and keycaps
        var troughBars = troughRects.Where(r => IsEmberRgb(r.Color) && MathF.Abs((r.X1 - r.X0) - 3f) < 0.05f && r.Thickness == 0).ToArray();
        var peakBars = peakRects.Where(r => IsEmberRgb(r.Color) && MathF.Abs((r.X1 - r.X0) - 3f) < 0.05f && r.Thickness == 0).ToArray();
        Assert.Equal(2, troughBars.Length);
        Assert.Equal(2, peakBars.Length);
        Assert.True(peakBars[0].Color.A > troughBars[0].Color.A);

        var troughCellBorders = troughRects.Where(r => IsEmberRgb(r.Color) && r.Thickness >= 1.4f).ToArray();
        var peakCellBorders = peakRects.Where(r => IsEmberRgb(r.Color) && r.Thickness >= 1.4f).ToArray();
        Assert.Equal(2, troughCellBorders.Length);
        Assert.Equal(2, peakCellBorders.Length);
        Assert.True(peakCellBorders[0].Color.A > troughCellBorders[0].Color.A);

        // Clashing keycaps (plus inspector keycaps) mix toward Ember more strongly at peak than trough; non-clashing J keeps standard Keycap
        var troughEmberCaps = troughRects.Where(IsEmberTintedKeycap).ToArray();
        var peakEmberCaps = peakRects.Where(IsEmberTintedKeycap).ToArray();
        Assert.Equal(4, troughEmberCaps.Length);
        Assert.Equal(4, peakEmberCaps.Length);
        Assert.True(peakEmberCaps[0].Color.R > troughEmberCaps[0].Color.R);
        Assert.True(peakEmberCaps[0].Color.B < troughEmberCaps[0].Color.B);

        // Non-clashing J key and Kiln's Insert menu key still draw standard Keycap color (no ember mixing)
        Assert.Contains(peakRects, r => r.Rounding > 0 && r.Color == Keycap);

        // Reduced motion: ember treatment stays clearly visible, and frame times produce identical colors
        var (rmA, _) = DrawPage(page, nowMs: 0, reducedMotion: true);
        var (rmB, _) = DrawPage(page, nowMs: 700, reducedMotion: true);
        Assert.Equal(rmA.Where(r => IsEmberRgb(r.Color) || IsEmberTintedKeycap(r)).ToArray(),
            rmB.Where(r => IsEmberRgb(r.Color) || IsEmberTintedKeycap(r)).ToArray());
    }

    [Fact]
    public void Controller_clash_pulses_controller_cell_and_badge()
    {
        Register("altars.pin." + Guid.NewGuid().ToString("N"), "Pad:X", "Pin nearest altar", "Flame Altars");
        Register("hearth.pin." + Guid.NewGuid().ToString("N"), "Pad:X", "Mark hearth", "Hearth & Home");
        Register("busy.combo." + Guid.NewGuid().ToString("N"), "Pad:LB+A", "Quick order", "Busy Hands");
        Register("craft.combo." + Guid.NewGuid().ToString("N"), "Pad:LB+A", "Quick craft", "Craft Bench");

        var page = new PageKeys();
        var (troughRects, troughTexts) = DrawPage(page, nowMs: 0, reducedMotion: false);
        var (peakRects, _) = DrawPage(page, nowMs: 700, reducedMotion: false);

        Assert.Contains(troughTexts, t => t.Text == "Shared with Hearth & Home: Mark hearth" && t.ColorToken == UiToken.Ember);
        Assert.Contains(troughTexts, t => t.Text == "Shared with Craft Bench: Quick craft" && t.ColorToken == UiToken.Ember);
        Assert.Contains(troughTexts, t => t.Text == "LB + A" && t.ColorToken == UiToken.Ember);
        // Each clashing Pad:X cell has a rounded ember halo behind the glyph, and all 4 clashing controller cells have ember borders
        var troughHalos = troughRects.Where(r => IsEmberRgb(r.Color) && r.Rounding > 10f && r.Thickness == 0).ToArray();
        var peakHalos = peakRects.Where(r => IsEmberRgb(r.Color) && r.Rounding > 10f && r.Thickness == 0).ToArray();
        Assert.Equal(2, troughHalos.Length);
        Assert.Equal(2, peakHalos.Length);
        Assert.True(peakHalos[0].Color.A > troughHalos[0].Color.A);
        Assert.Equal(4, peakRects.Count(r => IsEmberRgb(r.Color) && r.Thickness >= 1.4f));
    }

    [Fact]
    public void Keys_tab_shows_orange_attention_dot_on_clash_and_clears_when_resolved()
    {
        var keysPage = Assert.IsType<PageKeys>(KilnShell.PageFor(ShellSection.Keys));
        Assert.False(keysPage.AttentionDot);
        Assert.DoesNotContain(DrawRail(ShellSection.Keys, nowMs: 700), r => IsEmberRgb(r.Color));

        var a = Register("rail.clash.a." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Flame Altars");
        var b = Register("rail.clash.b." + Guid.NewGuid().ToString("N"), "F6", "Open settlement ledger", "Hearth & Home");

        // Even while the shell is on another section (Mods) and a search on Keys hides one group, the Keys tab shows the dot
        KilnShell.Nav.Open(ShellSection.Mods);
        keysPage.SearchForTests("no match");
        Assert.True(keysPage.AttentionDot);

        var troughDot = DrawRail(ShellSection.Keys, nowMs: 0).Where(r => IsEmberRgb(r.Color) && r.Rounding > 0).ToArray();
        var peakDot = DrawRail(ShellSection.Keys, nowMs: 700).Where(r => IsEmberRgb(r.Color) && r.Rounding > 0).ToArray();
        Assert.Equal(2, troughDot.Length);  // outer glow + inner circle dot
        Assert.Equal(2, peakDot.Length);
        Assert.True(peakDot[1].Color.A > troughDot[1].Color.A);

        // Other tabs have no attention dot
        Assert.DoesNotContain(DrawRail(ShellSection.Mods, nowMs: 700), r => IsEmberRgb(r.Color));
        Assert.DoesNotContain(DrawRail(ShellSection.Settings, nowMs: 700), r => IsEmberRgb(r.Color));

        // Rebinding one binding to a free key clears the dot immediately
        Assert.True(KeyBindings.Rebind(b.Id, "F8"));
        Assert.False(keysPage.AttentionDot);
        Assert.DoesNotContain(DrawRail(ShellSection.Keys, nowMs: 700), r => IsEmberRgb(r.Color));

        // Clashing with Kiln's own MenuKey also raises the attention dot and clearing it removes it
        Assert.True(KeyBindings.Rebind(a.Id, KeyBindings.MenuKey));
        Assert.True(keysPage.AttentionDot);
        Assert.Contains(DrawRail(ShellSection.Keys, nowMs: 700), r => IsEmberRgb(r.Color) && r.Rounding > 0);

        Assert.True(KeyBindings.Rebind(a.Id, KeyChord.None));
        Assert.False(keysPage.AttentionDot);
        Assert.DoesNotContain(DrawRail(ShellSection.Keys, nowMs: 700), r => IsEmberRgb(r.Color));
    }

    [Theory]
    [InlineData("en", "Shared with Hearth & Home: Open ledger", "Shared with Hearth & Home: Open ledger (+2 more)")]
    [InlineData("de", "Geteilt mit Hearth & Home: Open ledger", "Geteilt mit Hearth & Home: Open ledger (+2 weitere)")]
    [InlineData("es", "Compartida con Hearth & Home: Open ledger", "Compartida con Hearth & Home: Open ledger (+2 más)")]
    [InlineData("fr", "Partagée avec Hearth & Home : Open ledger", "Partagée avec Hearth & Home : Open ledger (+2 de plus)")]
    [InlineData("it", "Condivisa con Hearth & Home: Open ledger", "Condivisa con Hearth & Home: Open ledger (+altre 2)")]
    [InlineData("ja", "Hearth & Home と共有: Open ledger", "Hearth & Home と共有: Open ledger（+2 件）")]
    [InlineData("ko", "함께 사용 중: Hearth & Home: Open ledger", "함께 사용 중: Hearth & Home: Open ledger (+2개 더)")]
    [InlineData("pl", "Wspólne z Hearth & Home: Open ledger", "Wspólne z Hearth & Home: Open ledger (+jeszcze 2)")]
    [InlineData("pt-BR", "Compartilhado com Hearth & Home: Open ledger", "Compartilhado com Hearth & Home: Open ledger (+2 mais)")]
    [InlineData("ru", "Совпадает с Hearth & Home: Open ledger", "Совпадает с Hearth & Home: Open ledger (+ещё 2)")]
    [InlineData("zh-CN", "与 Hearth & Home 共用：Open ledger", "与 Hearth & Home 共用：Open ledger（+2 个）")]
    public void Shared_line_formats_across_shipped_locales(string language, string expectedSingle, string expectedMulti)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        var f6 = KeyChord.Parse("F6");
        var first = new KeyAction("h.1", "Open ledger", "Hearth & Home", f6, f6, false, true);
        var second = new KeyAction("b.1", "Second", "Busy Hands", f6, f6, false, true);
        var third = new KeyAction("c.1", "Third", "Craft Bench", f6, f6, false, true);

        Assert.Equal(expectedSingle, KeysModel.SharedLine([first]));
        Assert.Equal(expectedMulti, KeysModel.SharedLine([first, second, third]));
    }

    // ShroudForge's own window (its helper) reads the keyboard itself: its key is a row that clashes and is never changed here
    [Fact]
    public void The_key_of_ShroudForge_s_own_window_clashes_and_is_only_shown()
    {
        var toggle = Register("looter.toggle." + Guid.NewGuid().ToString("N"), "F9", "Looting on or off", "Looter");
        var page = new PageKeys();
        try
        {
            Assert.False(page.AttentionDot);  // before: Kiln had no word of the other side of this clash
            ShroudForgeMenu.WindowKeyForTests("SDL:66");
            Assert.True(page.AttentionDot);
            var (rects, texts) = DrawPage(page, nowMs: 700);
            Assert.Contains(texts, t => t.Text == "Open ShroudForge's window");
            Assert.Contains(texts, t => t.Text == "Shared with ShroudForge: Open ShroudForge's window" && t.ColorToken == UiToken.Ember);
            Assert.Contains(texts, t => t.Text == "Set in ShroudForge · Shared with Looter: Looting on or off" && t.ColorToken == UiToken.Ember);
            Assert.Equal(2, rects.Count(r => IsEmberRgb(r.Color) && MathF.Abs((r.X1 - r.X0) - 3f) < 0.05f && r.Thickness == 0));

            var row = page.Action(KeysModel.WindowId)!;
            Assert.Equal((new KeyChord(0x78, KeyMods.None), "ShroudForge", false), (row.Key, row.Group, row.Changed));
            page.StartCapture(row, KeyDevice.Keyboard);  // neither column listens
            page.StartCapture(row, KeyDevice.Controller);
            Assert.False(page.Capture.Armed);
            Assert.Equal([KeysButton.Raw], KeysModel.InfoButtons(row, KeyDevice.Keyboard, null, false, true));

            // the mod's key changed here: the row stays and says where its own key is set, nothing glows
            Assert.True(KeyBindings.Rebind(toggle.Id, "F7"));
            Assert.False(page.AttentionDot);
            (rects, texts) = DrawPage(page, nowMs: 700);
            Assert.Contains(texts, t => t.Text == "Set in ShroudForge" && t.ColorToken == UiToken.Muted);
            Assert.DoesNotContain(rects, r => IsEmberRgb(r.Color));

            ShroudForgeMenu.WindowKeyForTests(null);  // the window ended: Kiln's own binding takes over
            Assert.Null(page.Action(KeysModel.WindowId));
        }
        finally { ShroudForgeMenu.WindowKeyForTests(null); }
    }

    [Fact]
    public void EmberPulse_is_safe_for_non_finite_and_negative_times()
    {
        Assert.Equal(0.75f, PageKeys.EmberPulse(double.NaN, reducedMotion: false), 3);
        Assert.Equal(0.75f, PageKeys.EmberPulse(double.PositiveInfinity, reducedMotion: false), 3);
        Assert.Equal(0.75f, PageKeys.EmberPulse(double.NegativeInfinity, reducedMotion: false), 3);
        Assert.Equal(0.75f, PageKeys.EmberPulse(double.NaN, reducedMotion: true), 3);
        Assert.Equal(0.5f, PageKeys.EmberPulse(-350.0, reducedMotion: false), 3);
    }

    [Fact]
    public void AttentionDot_allocates_nothing_when_steady_and_updates_on_enable_capture_and_dispose()
    {
        Assert.True(KeyBindings.Rebind(KeyBindings.MenuId, "Ctrl+F9"));
        var a = Register("dyn.clash.a." + Guid.NewGuid().ToString("N"), "F6", "Action A", "Alpha Mod");
        var b = Register("dyn.clash.b." + Guid.NewGuid().ToString("N"), "F6", "Action B", "Beta Mod");

        var page = new PageKeys();
        // AttentionDot works cleanly before PageKeys.Draw is ever called
        Assert.True(page.AttentionDot);
        Assert.True(page.AttentionDot);  // warm cache

        var before = GC.GetAllocatedBytesForCurrentThread();
        var active = true;
        for (var i = 0; i < 100; i++)
            active &= page.AttentionDot;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(active);
        Assert.Equal(0, allocated);

        // Toggling Enabled clears and restores AttentionDot immediately
        b.Enabled = false;
        Assert.False(page.AttentionDot);
        b.Enabled = true;
        Assert.True(page.AttentionDot);

        // Disposing one binding clears AttentionDot immediately
        b.Dispose();
        Assert.False(page.AttentionDot);

        // Rebinding another binding via KeyCapture onto F6 raises AttentionDot immediately
        var c = Register("dyn.clash.c." + Guid.NewGuid().ToString("N"), "F8", "Action C", "Gamma Mod");
        Assert.False(page.AttentionDot);
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(page.Action(c.Id)!, KeyDevice.Keyboard);
            Assert.True(UiEngine.Key(new UiNative.Key { Size = 24, Vk = 0x75, Down = 1, Captured = 1 }));  // F6
            Assert.True(page.AttentionDot);
        }
        finally
        {
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    [Theory]
    [InlineData(1920, 1080, 1.0f, 1.0f)]
    [InlineData(2560, 1440, 0.0f, 1.0f)]
    [InlineData(2560, 1440, 1.0f, 1.0f)]
    [InlineData(3840, 2160, 0.0f, 1.0f)]
    [InlineData(3840, 2160, 1.0f, 1.0f)]
    [InlineData(1920, 1080, 1.5f, 1.0f)]
    [InlineData(1920, 1080, 1.0f, 1.4f)]
    [InlineData(1920, 1080, 1.5f, 1.4f)]
    public void Clashing_row_layout_does_not_overlap_or_clip_across_resolutions_scales_and_states(
        float width, float height, float scale, float textScale)
    {
        var a = Register("layout.a." + Guid.NewGuid().ToString("N"), "Ctrl+Shift+Alt+F12",
            "Very Long Action Title That Must Truncate Before Keycap Columns Even At Full WorkMaxWidth",
            "Alpha Long Mod Name For Layout Verification");
        var b = Register("layout.b." + Guid.NewGuid().ToString("N"), "Ctrl+Shift+Alt+F12",
            "Another Very Long Second Action Name That Also Truncates Cleanly Before Columns",
            "Alpha Long Mod Name For Layout Verification");

        var page = new PageKeys();
        try
        {
            page.SearchForTests("Alpha");
            _focusSelectableId = "##kiln.keys." + a.Id + ".k";
            _hoverSelectableId = "##kiln.keys." + b.Id + ".k";
            var (rects, texts) = DrawPageAt(page, width, height, scale, textScale, nowMs: 700, navVisible: true);

            var s = ShellLayout.Fit(width, height, scale);
            var x0 = _bodyX + 31f * s;
            var x1 = _bodyX + _bodyW - 31f * s;

            // Every clashing 3u left bar and outline stays cleanly inside the row content column [x0, x1]
            var leftBars = rects.Where(r => IsEmberRgb(r.Color) && MathF.Abs((r.X1 - r.X0) - 3f * s) < 0.1f && r.Thickness == 0).ToArray();
            Assert.Equal(2, leftBars.Length);
            foreach (var bar in leftBars)
            {
                Assert.True(bar.X0 >= x0 - 0.1f && bar.X1 <= x1 + 0.1f);
                Assert.True(bar.Y0 >= _bodyY - 0.1f);
                Assert.True(bar.Y0 < _bodyY + _bodyH);
            }

            // Clashing keyboard cells sit to the right of both the action name and the inline shared line
            var cellBorders = rects.Where(r => IsEmberRgb(r.Color) && r.Thickness >= Math.Max(1f, 1.5f * s) - 0.1f && r.X0 > x0 + 50f * s).ToArray();
            Assert.Equal(2, cellBorders.Length);
            var key0 = cellBorders[0].X0;
            Assert.All(cellBorders, c => Assert.True(c.X0 >= x0 && c.X1 <= x1));

            // Focused clashing cell also draws its FocusRing outside the cell without losing its ember border
            Assert.Single(FocusRings);
            Assert.Equal(cellBorders[0].X0, FocusRings[0].X0, 1);

            foreach (var bar in leftBars)
            {
                var sharedTexts = texts.Where(t => t.Style == (uint)GameTextStyle.UiSecondary && t.ColorToken == UiToken.Ember && t.X < key0 && t.Y >= bar.Y0 && t.Y <= bar.Y1).ToArray();
                var titleTexts = texts.Where(t => t.Style == (uint)GameTextStyle.UiBody && t.ColorToken == UiToken.Ink && t.X < key0 && t.Y >= bar.Y0 && t.Y <= bar.Y1).ToArray();
                Assert.Single(sharedTexts);
                Assert.Single(titleTexts);
                Assert.True(titleTexts[0].Y + 23f * 1.2f * s <= sharedTexts[0].Y + 0.1f);
                Assert.True(sharedTexts[0].Y + 16f * 1.2f * s <= bar.Y1 + 0.1f);
                Assert.True(titleTexts[0].X + titleTexts[0].Text.Length * 23f * 0.45f * s <= key0 + 0.1f);
                Assert.True(sharedTexts[0].X + sharedTexts[0].Text.Length * 16f * 0.45f * s <= key0 + 0.1f);
            }
            // Ellipsized title shows its full-text tooltip on focus without colliding with row body styles
            Assert.Contains(texts, t => t.Style == (uint)GameTextStyle.UiControl && t.Text == a.Description);

            // Recording a key in a clashing cell switches that cell to gold "Listening…" while the row keeps its ember treatment
            _focusSelectableId = null;
            _hoverSelectableId = null;
            page.StartCapture(page.Action(a.Id)!, KeyDevice.Keyboard);
            var (recRects, recTexts) = DrawPageAt(page, width, height, scale, textScale, nowMs: 700);
            Assert.Contains(recTexts, t => t.ColorToken == UiToken.Gold && t.Text == KilnText.T("keyspage.listening"));
            Assert.Single(recRects, r => IsEmberRgb(r.Color) && r.Thickness >= Math.Max(1f, 1.5f * s) - 0.1f && r.X0 > x0 + 50f * s);
            Assert.Equal(2, recRects.Count(r => IsEmberRgb(r.Color) && MathF.Abs((r.X1 - r.X0) - 3f * s) < 0.1f && r.Thickness == 0));
        }
        finally
        {
            _focusSelectableId = null;
            _hoverSelectableId = null;
            UiEngine.ResetCaptureForTests();
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("it")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("pl")]
    [InlineData("pt-BR")]
    [InlineData("ru")]
    [InlineData("zh-CN")]
    public void Keys_rail_label_never_overlaps_attention_dot_in_any_locale(string language)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        Register("rail.locale.a." + Guid.NewGuid().ToString("N"), "F6", "Action A", "Alpha Mod");
        Register("rail.locale.b." + Guid.NewGuid().ToString("N"), "F6", "Action B", "Beta Mod");

        var rects = DrawRail(ShellSection.Keys, nowMs: 700);
        var dot = rects.Where(r => IsEmberRgb(r.Color) && r.Rounding > 0).ToArray();
        Assert.Equal(2, dot.Length);
        var label = Assert.Single(Texts);
        var labelW = label.Text.Length * 26f * 0.45f;
        var dotLeft = dot[1].X0;
        Assert.True(label.X + labelW <= dotLeft - 4f, $"{language}: '{label.Text}' ({label.X + labelW}) overlaps dot ({dotLeft})");
        Assert.DoesNotContain("…", label.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_rail_section_label_ellipsizes_before_attention_dot()
    {
        var localesDir = Path.Combine(_tempRoot, "locales");
        Directory.CreateDirectory(localesDir);
        File.WriteAllText(Path.Combine(localesDir, "xx.json"), """{"shell":{"sections":{"keys":"Very Long Translated Section Title"}}}""");
        var prevDir = KilnText.Directory;
        try
        {
            KilnText.Directory = localesDir;
            KilnText.Configure("xx");
            Register("rail.long.a." + Guid.NewGuid().ToString("N"), "F6", "Action A", "Alpha Mod");
            Register("rail.long.b." + Guid.NewGuid().ToString("N"), "F6", "Action B", "Beta Mod");

            var rects = DrawRail(ShellSection.Keys, nowMs: 700);
            var dot = rects.Where(r => IsEmberRgb(r.Color) && r.Rounding > 0).ToArray();
            var label = Assert.Single(Texts);
            var labelW = label.Text.Length * 26f * 0.45f;
            Assert.EndsWith("…", label.Text, StringComparison.Ordinal);
            Assert.True(label.X + labelW <= dot[1].X0);
        }
        finally
        {
            KilnText.Directory = prevDir;
        }
    }
}
