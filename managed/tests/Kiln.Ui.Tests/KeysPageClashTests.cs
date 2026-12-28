// SPDX-License-Identifier: MIT
// In-game Keys page clash highlight (PageKeys.cs, PageKeysModel.cs, KilnShell.cs, runtime/locales/*.json):
// inline "Shared with <mod>: <action>" (+N more) text, pulsing-orange ember treatment on clashing rows and key badges
// (respecting ReducedMotion), the Keys tab orange attention dot appearing/clearing as clashes arise and resolve, and
// localized formatting across shipped locales. No game: fake kiln.ui, theme and widgets tables.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KeysPageClashTests;

[Collection(UiSerial.Name)]
public sealed unsafe partial class KeysPageClashTests : IDisposable
{
    private const System.Reflection.BindingFlags Static =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

    private readonly record struct DrawnRect(uint Layer, float X0, float Y0, float X1, float Y1, Color Color, float Rounding, float Thickness);
    private readonly record struct DrawnText(uint Style, float X, float Y, string Text, UiToken ColorToken, float Size);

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
    // the side panel's buttons as drawn: the label, where the cursor put it (screen pixels), its width in UI units (0: its
    // label's own) and whether it is the compact one
    private static readonly List<(string Label, float X, float Y, float Width, bool Compact)> ButtonPlaces = [];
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

        _widgetsTable = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table3));
        ((WidgetsNative.Table3*)_widgetsTable)->ShowFocus = &ShowFocus;  // seen by a test that says the table is that large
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
        UiEngine.ResetCaptureForTests();  // no capture an earlier test ended just now (CaptureJustEnded keeps clicks off a row)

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
        _clickSelectable = null;
        _lastSelectableFocused = false;
        _lastSelectableHovered = false;
    }

    public void Dispose()
    {
        _letters = false;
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
        _tick = null;
        _drawing = null;
        _onPanel = null;
        _onPlace = null;
        _listRows = false;
        _clickRow = null;
        ListRows.Clear();
        Checks.Clear();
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
        if (_clickSelectable is null || id != _clickSelectable || (flags & (uint)UiSelectableFlags.Disabled) != 0) return 0;
        _clickSelectable = null;
        return 1;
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
        lock (Texts) Texts.Add(new DrawnText(style, x, y, Str(text), ink, size));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        var s = size > 0 ? size : UiGameLook.Tokens.TypeOf((GameTextStyle)style).Size;
        if (s <= 0) s = 18;
        var ts = _textScale > 0 ? _textScale : 1f;
        // The native theme scales the button's type token. An explicit size bypasses it (text_style.h).
        if (style == (uint)GameTextStyle.UiButton && size > 0) ts = 1;
        *w = (_letters ? Str(text).EnumerateRunes().Sum(c => c.Value >= 0x2E80 ? 1f : 0.6f) : text.Len * 0.45f) * s * ts * _scale;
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
    private static void WidgetPlace(float x0, float y0, float x1, float y1)
    {
        _lastButton = null;
        _placed = (x0, y0, x1, y1);
        _onPlace?.Invoke(x0, y0, x1, y1);
    }

    private static (float X0, float Y0, float X1, float Y1) _placed;  // the next widget's rectangle (PlaceNextWidget)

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
        _drawing?.Invoke(_lastButton);
        ButtonPlaces.Add((Str(label), _cursorAt.X, _cursorAt.Y, width, (flags & WidgetsNative.FCompact) != 0));
        if (_clickButton is null || !_lastButton.Contains(_clickButton, StringComparison.Ordinal)) return 0;
        _clickButton = null;
        return WidgetsNative.Clicked;
    }

    // the selectable the player activates on its next draw (a click, Enter, or A: ImGui's answer is one and the same)
    private static string? _clickSelectable;

    // text measured by its letters, about as wide as a bold serif's (a CJK one is a square), instead of by its bytes
    private static bool _letters;

    // the side panel's button the player presses on the next frame (part of its id)
    private static string? _clickButton;

    // runs as a button or a check box is drawn (its id), before the fake answers whether it was pressed: what another thread
    // does at that moment of the render thread's frame
    private static Action<string>? _drawing;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetToggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetCheck(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        _lastButton = Str(id);
        if (_recording) Calls.Add("check " + _lastButton);
        _drawing?.Invoke(_lastButton);
        Checks[_lastButton] = (*v != 0, Str(label));
        CheckRects[_lastButton] = _placed;
        if (_tick is null || !_lastButton.Contains(_tick, StringComparison.Ordinal)) return 0;
        _tick = null;
        *v = (byte)(*v == 0 ? 1 : 0);
        return WidgetsNative.Changed;
    }

    // the page's check boxes as drawn last (by id: on, label), and the one the player clicks on the next frame (part of its id)
    private static readonly Dictionary<string, (bool On, string Label)> Checks = [];
    private static readonly Dictionary<string, (float X0, float Y0, float X1, float Y1)> CheckRects = [];
    private static string? _tick;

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
        if (Str(id) == "##kiln.keys.search") (_searchHint, _searchField) = (Str(placeholder), _placed);
        return 0;
    }

    private static string? _searchHint;  // the Keys page's search field's hint as drawn last, and the field
    private static (float X0, float Y0, float X1, float Y1) _searchField;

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
    private static byte PanelBegin(NativeStr id, uint style, float w, float h)
    {
        _onPanel?.Invoke(Str(id), w, h);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PanelEnd() { }

    // a panel as it begins (its id and size in UI units) and each widget's rectangle: the Mods page's layout tests
    private static Action<string, float, float>? _onPanel;
    private static Action<float, float, float, float>? _onPlace;
    // a scroll list's rows are drawn only where a test says so (ids of the rows drawn, the one activated next)
    private static bool _listRows;
    private static string? _clickRow;
    private static readonly List<string> ListRows = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte WidgetListBegin(NativeStr id, uint count, float h, WidgetsNative.ListState* state)
    {
        if (!_listRows || count == 0) return 0;
        state->Request = 0;
        state->Count = count;
        state->First = state->FirstFull = 0;
        state->Last = state->LastFull = (int)count - 1;
        if (state->Selected < 0 || state->Selected >= (int)count) state->Selected = 0;
        state->Flags = WidgetsNative.ListAtTop | WidgetsNative.ListAtBottom | WidgetsNative.ListFits;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void WidgetListEnd(WidgetsNative.ListState* state) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint WidgetListRow(NativeStr id, WidgetsNative.Row* row, uint flags)
    {
        ListRows.Add(Str(id));
        if (_clickRow != Str(id)) return 0;
        _clickRow = null;
        return WidgetsNative.Clicked;
    }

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

    private static (List<DrawnRect> Rects, List<DrawnText> Texts) DrawPageAt(IKilnPage page, float width, float height,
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
        ButtonPlaces.Clear();
        var ui = new UiDraw();
        ui.Frame.Width = (int)width;
        ui.Frame.Height = (int)height;
        ui.Frame.DpiScale = 1;
        ui.Frame.Number++;
        var nav = new ShellNav();
        nav.Open(page.Section);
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
            Assert.Equal([KeysButton.Reset, KeysButton.Unbind, KeysButton.AddKey, KeysButton.ResetOwner, KeysButton.Raw],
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

    // ---- the filters: "Conflicts only" (#334) and "Non-default only" (#336); the model's rules are KeysPageFilterTests' ----

    private const string ConflictsBox = "kiln.keys.conflicts", ChangedBox = "kiln.keys.changed";

    private string[] FilterRows(PageKeys page) => page.ShownForTests.SelectMany(g => g.Actions).Select(a => a.Name).ToArray();

    // three mods: a clash of the first two, a changed key of the second, the third as it came
    private (KeyBinding Air, KeyBinding Map, KeyBinding Quiet) FilterDemo()
    {
        var n = Guid.NewGuid().ToString("N");
        var air = Register("filter.air." + n, "F9", "Loop", "Air Filter Demo");
        var map = Register("filter.map." + n, "F8", "Copy", "Map Filter Demo");
        var quiet = Register("filter.quiet." + n, "F7", "Hum", "Quiet Filter Demo");
        Assert.True(KeyBindings.Rebind(map.Id, "F9"));
        return (air, map, quiet);
    }

    [Fact]
    public void The_check_boxes_filter_the_list_and_unticked_the_whole_list_is_back_under_the_same_search()
    {
        FilterDemo();
        var page = new PageKeys();
        page.SearchForTests("Filter Demo");
        string[] Captions() => DrawPage(page, 0).Texts.Select(t => t.Text).Where(t => t.EndsWith("FILTER DEMO")).ToArray();
        string[] all = ["AIR FILTER DEMO", "MAP FILTER DEMO", "QUIET FILTER DEMO"];
        try
        {
            Assert.Equal(all, Captions());
            Assert.Contains(Checks, c => c.Key.Contains(ConflictsBox) && !c.Value.On && c.Value.Label == "Conflicts only");
            Assert.Contains(Checks, c => c.Key.Contains(ChangedBox) && !c.Value.On && c.Value.Label == "Non-default only");
            _tick = ConflictsBox;
            Assert.Equal(["AIR FILTER DEMO", "MAP FILTER DEMO"], Captions());  // at once, on the click's own frame
            _tick = ChangedBox;
            Assert.Equal(["MAP FILTER DEMO"], Captions());                     // both: a clash and changed
            _tick = ConflictsBox;
            Assert.Equal(["MAP FILTER DEMO"], Captions());
            _tick = ChangedBox;
            Assert.Equal(all, Captions());                                     // the search stayed
        }
        finally { _tick = null; }
    }

    [Fact]
    public void Only_the_changed_key_has_the_mark_and_a_reset_takes_it_away()
    {
        var n = Guid.NewGuid().ToString("N");
        Register("mark.same." + n, "F9", "As it came", "Mark Demo");
        var b = Register("mark.pad." + n, "F8", "Pad changed", "Mark Demo");
        Assert.True(KeyBindings.RebindSlot(b.Id, "controller", "Pad:A"));
        var page = new PageKeys();
        page.SearchForTests("Mark Demo");
        // the round marks among the drawn rects, in the list
        (float X, float Y)[] Marks() => DrawPage(page, 0).Rects
            .Where(r => r.Color == UiGameLook.Tokens[UiToken.CaptionGold] && r.Rounding > 0 && Math.Abs(r.X1 - r.X0 - PageKeys.MarkUnits) < 0.01f && r.Y0 < _bodyY + _bodyH)
            .Select(r => (r.X0, r.Y0)).ToArray();
        var texts = DrawPage(page, 0).Texts;
        var controller = texts.First(t => t.Text == "CONTROLLER").X;
        var row = texts.First(t => t.Text == "Pad changed").Y;
        var mark = Assert.Single(Marks());
        Assert.True(mark.X >= controller, "in the Controller column");
        Assert.InRange(mark.Y, row - 24, row + 24);
        Assert.Contains(texts, t => t.Text == "Not the default");  // the foot says what the mark means
        Assert.True(KeyBindings.ResetSlot(b.Id, "controller"));
        Assert.Empty(Marks());
        Assert.DoesNotContain(DrawPage(page, 0).Texts, t => t.Text == "Not the default");
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard", "None"));   // a cleared default is a change
        Assert.True(Assert.Single(Marks()).X < controller, "in the Keyboard column");
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard", "F8"));     // the default again, chosen by hand
        Assert.Empty(Marks());
    }

    [Fact]
    public void A_row_back_at_its_default_leaves_the_list_and_a_controllers_focus_goes_on()
    {
        var n = Guid.NewGuid().ToString("N");
        var a = Register("leave.a." + n, "F9", "First", "Leave Demo");
        var b = Register("leave.b." + n, "F8", "Second", "Leave Demo");
        Assert.True(KeyBindings.Rebind(a.Id, "F10"));
        Assert.True(KeyBindings.Rebind(b.Id, "F11"));
        var page = new PageKeys();
        page.SearchForTests("Leave Demo");
        // (each frame here opens the page anew, so the first row's Keyboard cell has the default focus: the Controller cells tell)
        List<string> Frame()
        {
            Calls.Clear();
            DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
            return [.. Calls];
        }
        static bool FocusOn(List<string> calls, string what)
        {
            var i = calls.FindIndex(c => c.Contains(what, StringComparison.Ordinal));
            Assert.True(i >= 0, what + " is not drawn");
            return i > 0 && calls[i - 1] == "focus";
        }
        try
        {
            _recording = true;
            _tick = ChangedBox;
            Frame();
            Assert.Equal(["First", "Second"], FilterRows(page));
            _focusSelectableId = "##kiln.keys." + a.Id + ".c";
            Frame();
            // the side panel's Reset to default, pressed on a controller: its row goes at once
            _focusSelectableId = null;
            _focusButton = "kiln.keys.reset";
            Frame();
            KeyBindings.Reset(a.Id);
            _focusButton = null;
            var calls = Frame();
            Assert.Equal(["Second"], FilterRows(page));
            Assert.True(FocusOn(calls, "cell ##kiln.keys." + b.Id + ".c"));
            _focusSelectableId = "##kiln.keys." + b.Id + ".c";
            Assert.False(FocusOn(Frame(), "cell ##kiln.keys." + b.Id + ".c"));  // once
            // the last row: the focus goes to the filter that is on
            KeyBindings.Reset(b.Id);
            _focusSelectableId = null;
            calls = Frame();
            Assert.Empty(FilterRows(page));
            Assert.True(FocusOn(calls, "##" + ChangedBox));
            Assert.False(FocusOn(calls, "##" + ConflictsBox));
            Assert.False(FocusOn(Frame(), "##" + ChangedBox));  // once
            // off again: nothing kept a wish for the focus of a row that had gone
            _tick = ChangedBox;
            Frame();
            calls = Frame();
            Assert.False(FocusOn(calls, "cell ##kiln.keys." + a.Id + ".c") || FocusOn(calls, "cell ##kiln.keys." + b.Id + ".c"));
        }
        finally
        {
            _recording = false;
            _tick = null;
            _focusSelectableId = null;
            _focusButton = null;
        }
    }

    // kiln#332: under a search alone, a mod that changes or clears the context label the term found takes its row from the
    // list. A controller's focus on that row goes on to the next row still there; with no row left, to the first filter box
    // (never into the search's text field, which would take the keyboard), once, and the box stays as it was.
    [Fact]
    public void Under_a_search_a_row_whose_context_label_changed_hands_the_focus_on()
    {
        var n = Guid.NewGuid().ToString("N");
        var a = Register("ctxleave.a." + n, "F9", "First", "Label Leave Demo");
        var b = Register("ctxleave.b." + n, "F8", "Second", "Label Leave Demo");
        a.ContextLabel = b.ContextLabel = "While gliding " + n;
        var page = new PageKeys();
        page.SearchForTests("gliding " + n);
        // (each frame here opens the page anew, so the first row's Keyboard cell has the default focus: the Controller cells tell)
        List<string> Frame()
        {
            Calls.Clear();
            DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
            return [.. Calls];
        }
        static bool FocusOn(List<string> calls, string what)
        {
            var i = calls.FindIndex(c => c.Contains(what, StringComparison.Ordinal));
            Assert.True(i >= 0, what + " is not drawn");
            return i > 0 && calls[i - 1] == "focus";
        }
        try
        {
            _recording = true;
            Frame();
            Assert.Equal(["First", "Second"], FilterRows(page));
            _focusSelectableId = "##kiln.keys." + a.Id + ".c";
            Frame();
            _focusSelectableId = null;
            a.ContextLabel = "World map";
            var calls = Frame();
            Assert.Equal(["Second"], FilterRows(page));
            Assert.True(FocusOn(calls, "cell ##kiln.keys." + b.Id + ".c"));
            _focusSelectableId = "##kiln.keys." + b.Id + ".c";
            Assert.False(FocusOn(Frame(), "cell ##kiln.keys." + b.Id + ".c"));  // once
            b.ContextLabel = null;
            _focusSelectableId = null;
            calls = Frame();
            Assert.Empty(FilterRows(page));
            Assert.True(FocusOn(calls, "##" + ConflictsBox));
            Assert.False(FocusOn(calls, "##" + ChangedBox));
            Assert.False(FocusOn(Frame(), "##" + ConflictsBox));  // once
            Assert.Contains(Checks, c => c.Key.Contains(ConflictsBox) && !c.Value.On);
            Assert.Contains(Checks, c => c.Key.Contains(ChangedBox) && !c.Value.On);
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
        }
    }

    [Fact]
    public void With_the_mouse_a_row_that_leaves_the_list_moves_no_focus()
    {
        var n = Guid.NewGuid().ToString("N");
        var a = Register("mouse.a." + n, "F9", "First", "Mouse Demo");
        var b = Register("mouse.b." + n, "F8", "Second", "Mouse Demo");
        Assert.True(KeyBindings.Rebind(a.Id, "F10"));
        Assert.True(KeyBindings.Rebind(b.Id, "F11"));
        var page = new PageKeys();
        page.SearchForTests("Mouse Demo");
        try
        {
            _tick = ChangedBox;
            DrawPage(page, 0);
            _focusSelectableId = "##kiln.keys." + a.Id + ".c";
            DrawPage(page, 0);
            _focusSelectableId = null;
            KeyBindings.Reset(a.Id);
            Calls.Clear();
            _recording = true;
            var (_, texts) = DrawPage(page, 0);
            var cell = Calls.IndexOf("cell ##kiln.keys." + b.Id + ".c");
            Assert.True(cell > 0 && Calls[cell - 1] != "focus");
            // the side panel still shows the action that was reset
            Assert.Contains(texts, t => t.X >= 1280 && t.Text.Contains("First", StringComparison.Ordinal));
        }
        finally
        {
            _recording = false;
            _tick = null;
            _focusSelectableId = null;
        }
    }

    [Theory]
    [InlineData(ConflictsBox, "Empty Demo", "No shortcuts match the search and the filters.")]
    [InlineData(ChangedBox, "Empty Demo", "No shortcuts match the search and the filters.")]
    [InlineData(null, "no such mod", "No mod or action matches that search.")]
    public void An_empty_list_says_why(string? box, string term, string says)
    {
        Register("empty." + Guid.NewGuid().ToString("N"), "Ctrl+Alt+F9", "Alone", "Empty Demo");
        var page = new PageKeys();
        page.SearchForTests(term);
        try
        {
            _tick = box;
            Assert.Contains(DrawPage(page, 0).Texts, t => t.Text == says);
        }
        finally { _tick = null; }
    }

    [Fact]
    public void An_empty_list_without_a_search_names_the_filter()
    {
        Assert.Equal("No shortcuts share a key.", PageKeys.EmptyText("", true, false));
        Assert.Equal("Every shortcut is at its default.", PageKeys.EmptyText(" ", false, true));
        Assert.Equal("No shortcuts match both filters.", PageKeys.EmptyText("", true, true));  // no search to name
        Assert.Equal("No shortcuts match the search and the filters.", PageKeys.EmptyText("x", true, true));
        Assert.Equal("No mod or action matches that search.", PageKeys.EmptyText("x", false, false));
    }

    [Fact]
    public void An_action_opened_directly_is_never_hidden_by_a_filter()
    {
        var (_, _, quiet) = FilterDemo();
        var page = new PageKeys();
        try
        {
            _tick = ConflictsBox;
            DrawPage(page, 0);
            Assert.DoesNotContain("Hum", FilterRows(page));
            Assert.True(page.Open("binding:" + quiet.Id, new ShellPageContext(new ShellNav())));
            Assert.Contains("Hum", FilterRows(page));
            DrawPage(page, 0);
            Assert.Contains(Checks, c => c.Key.Contains(ConflictsBox) && !c.Value.On);  // the box says so
        }
        finally { _tick = null; }
    }

    [Fact]
    public void Ticking_a_filter_ends_a_listening_capture()
    {
        var (air, _, _) = FilterDemo();
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.StartCapture(page.Action(air.Id)!, KeyDevice.Keyboard);
            DrawPage(page, 0);
            Assert.True(page.Capture.Armed);
            _tick = ChangedBox;  // the listening row goes from the list: the next key press must not rebind it unseen
            DrawPage(page, 16);
            Assert.False(page.Capture.Armed);
            Assert.Null(UiEngine.CaptureId);
        }
        finally
        {
            _tick = null;
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    // ---- a captured key asks first (#335) ----

    private const string ConfirmButton = "kiln.keys.confirm", KeepButton = "kiln.keys.keepkey";

    private static bool PressKey(uint vk, KeyMods mods = KeyMods.None)
    {
        var down = new UiNative.Key { Size = 24, Vk = vk, Down = 1, Mods = (uint)mods, Captured = 1 };
        var taken = UiEngine.Key(down);
        UiEngine.Key(down with { Down = 0 });
        return taken;
    }

    // one action on F9 and the page listening for its new keyboard key, with the menu open; the test's end puts all back
    private void Asking(string mod, Action<PageKeys, KeyBinding> test, string key = "F9", KeyDevice device = KeyDevice.Keyboard)
    {
        var b = Register("ask." + Guid.NewGuid().ToString("N"), key, "Open the map", mod);
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        _recording = true;
        try
        {
            page.SearchForTests(mod);
            page.StartCapture(page.Action(b.Id)!, device);
            DrawPage(page, 0);
            test(page, b);
        }
        finally
        {
            _recording = false;
            _clickButton = null;
            _drawing = null;
            page.StepForTests = null;
            _focusSelectableId = null;
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    private static List<string> DrawnButtons(PageKeys page)
    {
        Calls.Clear();
        DrawPage(page, 0);
        return ButtonsIn(Calls);
    }

    private static List<string> ButtonsIn(List<string> calls) =>
        calls.Where(c => c.StartsWith("button ", StringComparison.Ordinal)).Select(c => c[(c.LastIndexOf("##", StringComparison.Ordinal) + 2)..]).ToList();

    [Fact]
    public void A_captured_key_is_only_proposed_until_the_player_confirms_it() => Asking("Ask Demo", (page, b) =>
    {
        Assert.True(PressKey(0x4B));  // K
        Assert.False(page.Capture.Armed);
        Assert.Equal("F9", b.Key.ToString());
        var texts = DrawPage(page, 0).Texts;
        Assert.Contains(texts, t => t.Text == "Change F9 to K?");
        Assert.Equal(2, texts.Count(t => t.Text == "Open the map"));  // its row, and the panel's heading
        Assert.Contains(texts, t => t.Text.StartsWith("Ask Demo", StringComparison.Ordinal));
        Assert.Equal([KeepButton, ConfirmButton], DrawnButtons(page));
        UiEngine.ResetCaptureForTests();  // the moment the captured press itself is ignored for has passed
        _clickButton = ConfirmButton;
        DrawPage(page, 0);
        Assert.Equal("K", b.Key.ToString());
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
    });

    [Fact]
    public void Cancel_and_Back_keep_the_key_there_was() => Asking("Ask Cancel", (page, b) =>
    {
        PressKey(0x4B);
        DrawPage(page, 0);
        UiEngine.ResetCaptureForTests();
        _clickButton = KeepButton;
        DrawPage(page, 0);
        Assert.Equal("F9", b.Key.ToString());
        Assert.DoesNotContain(KeepButton, DrawnButtons(page));

        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        DrawPage(page, 0);
        PressKey(0x4B);
        DrawPage(page, 0);
        var ctx = new ShellPageContext(new ShellNav());
        Assert.True(page.Back(ctx));   // Escape or B: the question goes, the page stays
        Assert.Equal("F9", b.Key.ToString());
        Assert.DoesNotContain(KeepButton, DrawnButtons(page));
        Assert.False(page.Back(ctx));
    });

    // "Add a second key" comes up where Cancel stood (Unbind did before 1.0, and the second click of a double-click on Cancel
    // unbound the key, seen in the game): that second click is held
    [Theory]
    [InlineData(KeepButton)]
    [InlineData("kiln.keys.cancel")]  // "Cancel rebind", while the page listens
    public void The_second_click_of_a_double_click_presses_nothing_that_came_up_under_it(string first) => Asking("Ask Twice", (page, b) =>
    {
        const string under = "kiln.keys.addkey";
        if (first == KeepButton)
        {
            PressKey(0x4B);
            UiEngine.ResetCaptureForTests();
        }
        _clickButton = first;
        DrawPage(page, 0);
        Assert.Null(_clickButton);
        Assert.Equal(under, DrawnButtons(page)[^2]);  // where the pressed one stood, counted from the panel's foot
        _clickButton = under;
        DrawPage(page, 0);
        Assert.Null(_clickButton);  // it was pressed
        Assert.False(page.Capture.Armed);
        page.ForgetPressForTests();  // a click of its own, later
        _clickButton = under;
        DrawPage(page, 0);
        Assert.True(page.Capture.Armed);
        Assert.Equal("F9", b.Key.ToString());
    });

    // The buttons stand from the panel's foot up: unbinding a key puts Reset where Unbind stood, and resetting an unbound key
    // puts Unbind where Reset stood (here the owner's reset stays: another of its keys is changed). The second click of a
    // double-click on either pressed the other, and the key was back as it had been.
    [Fact]
    public void A_double_click_on_Unbind_or_Reset_presses_only_that_button() => Asking("Ask Double", (page, b) =>
    {
        const string unbind = "kiln.keys.unbind", reset = "kiln.keys.reset", add = "kiln.keys.addkey", owner = "kiln.keys.resetowner", raw = "kiln.keys.raw";
        var other = Register("ask.o." + Guid.NewGuid().ToString("N"), "F8", "Open the log", "Ask Double");
        Assert.True(KeyBindings.Rebind(other.Id, "F11"));
        page.RefreshForTests();
        void Click(string id)
        {
            _clickButton = id;
            DrawPage(page, 0);
            Assert.Null(_clickButton);  // drawn and pressed
        }
        Click("kiln.keys.cancel");      // the page stops listening
        page.ForgetPressForTests();
        Assert.Equal([unbind, add, owner, raw], DrawnButtons(page));
        Click(unbind);
        Assert.Equal("None", b.Key.ToString());
        Assert.Equal([reset, add, owner, raw], DrawnButtons(page));
        Click(reset);                   // the second click
        Assert.Equal("None", b.Key.ToString());
        page.ForgetPressForTests();     // a click of its own, later
        Click(reset);
        Assert.Equal("F9", b.Key.ToString());
        Assert.Equal([unbind, add, owner, raw], DrawnButtons(page));
        Click(unbind);                  // the second click
        Assert.Equal("F9", b.Key.ToString());
        page.ForgetPressForTests();
        Click(unbind);
        Assert.Equal("None", b.Key.ToString());
        Assert.Equal("F11", other.Key.ToString());
    });

    // Enter and a controller's A press the button with the focus, and a button that comes up has none: the guard holds only
    // the pointer, so a quick press from the keys or a controller is never lost
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keys_and_a_controller_are_not_held_after_an_answer(bool pad) => Asking("Ask Nav", (page, b) =>
    {
        var device = pad ? ShellDevice.Gamepad : ShellDevice.Keyboard;
        PressKey(0x4B);
        UiEngine.ResetCaptureForTests();
        _clickButton = KeepButton;
        DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: device);
        Assert.Null(_clickButton);
        Assert.Equal("F9", b.Key.ToString());
        _clickButton = "kiln.keys.unbind";
        DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: device);
        Assert.Null(_clickButton);
        Assert.Equal("None", b.Key.ToString());
    });

    [Theory]
    [InlineData(ConfirmButton)]
    [InlineData(KeepButton)]
    public void The_press_that_was_captured_never_answers_its_own_question(string button) => Asking("Ask Enter", (page, b) =>
    {
        Assert.True(PressKey(0x0D));  // Enter: ImGui gets that press too, and it lands on the button with the focus
        _clickButton = button;
        DrawPage(page, 0);
        Assert.Equal("F9", b.Key.ToString());
        Assert.Equal([KeepButton, ConfirmButton], DrawnButtons(page));  // still asked
    });

    [Fact]
    public void The_question_takes_the_focus_once_on_the_answer_that_changes_nothing() => Asking("Ask Focus", (page, b) =>
    {
        PressKey(0x4B);
        bool FocusOn(string what)
        {
            Calls.Clear();
            DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
            var i = Calls.FindIndex(c => c.Contains(what, StringComparison.Ordinal));
            return i > 0 && Calls[i - 1] == "focus";
        }
        Assert.True(FocusOn(KeepButton));
        Assert.False(FocusOn(KeepButton) || FocusOn(ConfirmButton));
        Assert.False(page.RestoresCellForTests);
        page.Answer(false);
        Assert.True(page.RestoresCellForTests);
    });

    // ImGui gives Enter (and a controller's A) only to a focus it shows, and a focus taken after a click is not shown: the
    // question came from a press, so its outline shows too, one frame after the focus was taken, once.
    [Fact]
    public void The_question_shows_its_focus_so_that_Enter_answers_it_after_a_click_too() => Asking("Ask Shown", (page, b) =>
    {
        _widgetsTable->Header.Size = (uint)sizeof(WidgetsNative.Table3);
        int Shown()
        {
            Calls.Clear();
            DrawPage(page, 0);
            return Calls.Count(c => c == "show focus");
        }
        bool Taken() => Calls.FindIndex(c => c.Contains(KeepButton, StringComparison.Ordinal)) is > 0 and var i && Calls[i - 1] == "focus";
        Assert.Equal(0, Shown());  // listening
        PressKey(0x4B);
        Assert.Equal(0, Shown());  // the focus is taken
        Assert.True(Taken());
        Assert.Equal(1, Shown());  // and shown
        Assert.False(Taken());
        Assert.Equal(0, Shown());  // a moved pointer may hide it again

        void AskAgain()
        {
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            DrawPage(page, 0);
            PressKey(0x4C);
        }
        AskAgain();
        DrawPage(page, 0);
        page.Answer(false);        // answered before it was shown: nothing to show, nor to be left over for the next one
        Assert.Equal(0, Shown());
        AskAgain();
        Assert.Equal(0, Shown());
        Assert.Equal(1, Shown());
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ShowFocus()
    {
        if (_recording) Calls.Add("show focus");
    }

    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(1.5f, 1f)]
    [InlineData(1.5f, 1.4f)]  // the largest Kiln size and text scale
    public void The_question_stands_clear_under_its_actions_name_at_every_size(float scale, float text)
    {
        var b = Register("ask.size." + Guid.NewGuid().ToString("N"), "F9", "Open the storage terminal of the settlement", "Ask Size");
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.SearchForTests("Ask Size");
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            DrawPageAt(page, 1920, 1080, scale, text, 0);
            PressKey(0x4B);
            var texts = DrawPageAt(page, 1920, 1080, scale, text, 0).Texts;
            var name = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle).ToArray();
            Assert.Equal(2, name.Length);
            var question = Assert.Single(texts, t => t.Text.StartsWith("Change F9", StringComparison.Ordinal));
            Assert.True(name[1].Y + 43 * 1.2f * scale * text <= question.Y + 0.5f, $"the name ends at {name[1].Y + 43 * 1.2f * scale * text}, the question starts at {question.Y}");
            Assert.True(texts.Single(t => t.Text == "BINDING INSPECTOR").Y < name[0].Y);
        }
        finally
        {
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    [Fact]
    public void The_same_key_again_asks_nothing() => Asking("Ask Same", (page, b) =>
    {
        PressKey(0x78);  // F9
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
        Assert.Equal("F9", b.Key.ToString());
        Assert.False(page.Action(b.Id)!.Changed);
    });

    [Fact]
    public void An_action_without_a_key_is_asked_in_other_words() => Asking("Ask Unbound", (page, b) =>
    {
        PressKey(0x20F);  // Y on a controller
        var texts = DrawPage(page, 0).Texts;
        Assert.Contains(texts, t => t.Text == "Bind it to Y? Nothing is bound there now.");
        page.Answer(true);
        Assert.Equal("Pad:Y", b.PadKey.ToString());
        Assert.Equal("F9", b.KeyboardKey.ToString());
    }, device: KeyDevice.Controller);

    [Fact]
    public void The_question_names_who_uses_the_new_key_already()
    {
        Register("ask.other." + Guid.NewGuid().ToString("N"), "K", "Hold a torch", "Torch Mod");
        Asking("Ask Clash", (page, b) =>
        {
            Assert.DoesNotContain(DrawPage(page, 0).Texts, t => t.Text == "Hold a torch");
            PressKey(0x4B);
            var texts = DrawPage(page, 0).Texts;
            Assert.Contains(texts, t => t.Text == "Hold a torch");
            Assert.Contains(texts, t => t.Text == "Torch Mod");
        });
    }

    [Fact]
    public void A_question_nobody_can_see_or_answer_rightly_any_more_is_dropped() => Asking("Ask Drop", (page, b) =>
    {
        var other = Register("ask.drop." + Guid.NewGuid().ToString("N"), "F8", "Another one", "Ask Drop");
        page.RefreshForTests();
        void Ask()
        {
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            DrawPage(page, 0);
            PressKey(0x4B);
            Assert.Contains(ConfirmButton, DrawnButtons(page));
        }
        void Gone()
        {
            Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
            page.Answer(true);
            Assert.NotEqual("K", b.Key.ToString());
        }
        Ask();
        ((IKilnPage)page).Hidden();                                        // another section, or the menu closed
        Gone();
        Ask();
        _focusSelectableId = "##kiln.keys." + other.Id + ".c";             // another action's cell
        DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true);
        _focusSelectableId = null;
        Gone();
        Ask();
        page.StartCapture(page.Action(other.Id)!, KeyDevice.Keyboard);     // ... or its capture
        page.Answer(true);
        Assert.Equal("F9", b.Key.ToString());
        UiEngine.ResetCaptureForTests();
        DrawPage(page, 0);
        Ask();
        Assert.True(KeyBindings.Rebind(b.Id, "F7"));                       // the key it asked about is another one now
        Gone();
        Ask();
        b.Dispose();                                                       // its mod went
        DrawPage(page, 0);
        page.Answer(true);
        Assert.Null(KeyBindings.Find(b.Id));
    });

    // One way each to lose sight of the question: whichever it is, its key is never taken afterwards.
    [Theory]
    [InlineData("another action")]
    [InlineData("the other column")]
    [InlineData("the action's second key")]
    [InlineData("a search without its row")]
    [InlineData("registered anew")]
    public void A_question_is_dropped_by(string what)
    {
        var id = "ask.lost." + Guid.NewGuid().ToString("N");
        KeyBinding Zoom() => KeyBindings.RegisterSlots(id, "F9", new Dictionary<string, string>
        {
            ["keyboard.num"] = "NumpadAdd", ["controller"] = "Pad:RS+Up",
        }, null, "Zoom the map", "Ask Lost");
        var b = Zoom();
        var other = Register("ask.lost.other." + Guid.NewGuid().ToString("N"), "F8", "Another one", "Ask Lost");
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.SearchForTests("Ask Lost");
            page.StartCapture(page.Action(id)!, KeyDevice.Keyboard);
            DrawPage(page, 0);
            PressKey(0x4B);
            DrawPage(page, 0);
            Assert.NotNull(page.AskedForTests);
            void Focus(string cell)
            {
                _focusSelectableId = "##kiln.keys." + cell;
                DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true);
                _focusSelectableId = null;
            }
            switch (what)
            {
                case "another action": Focus(other.Id + ".k"); break;
                case "the other column": Focus(id + ".c"); break;
                case "the action's second key": Focus(id + ".k.1"); break;
                case "a search without its row": page.SearchForTests("no such mod"); break;
                default:  // the same id and key from another owner: not the binding that was asked about
                    b.Dispose();
                    b = Zoom();
                    page.RefreshForTests();
                    break;
            }
            DrawPage(page, 0);
            Assert.Null(page.AskedForTests);
            page.Answer(true);
            Assert.Equal("F9", b.Key.ToString());
        }
        finally
        {
            b.Dispose();
            _focusSelectableId = null;
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    // A press reaches its capture on the window thread; the player may choose the same cell again on the render thread in
    // between (StartCapture: a new capture). The old capture's press asks nothing then: its question would come up once the new
    // capture is cancelled, for a key the player is no longer choosing.
    [Fact]
    public void A_press_for_a_capture_replaced_meanwhile_asks_nothing() => Asking("Ask Late", (page, b) =>
    {
        var first = page.Capture;
        var firstBox = Box();
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);  // the cell chosen again
        DrawPage(page, 0);
        first.Arm(b.Id, KeyDevice.Keyboard);  // the old capture still had the press it was taking when the new one came
        Assert.Equal(UiEngine.CaptureResult.Done, firstBox.Take(0x4B, 0, KeyMods.None, true, -1, false));  // K
        Assert.Null(page.AskedForTests);
        Assert.True(page.Capture.Armed);
        Assert.True(page.Back(new ShellPageContext(new ShellNav())));  // the new capture cancelled
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
        page.Answer(true);
        Assert.Equal("F9", b.Key.ToString());

        // a question there while a capture listens is not kept for after it
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        DrawPage(page, 0);
        page.AskForTests(page.Action(b.Id)!, KeyDevice.Keyboard, KeyChord.Parse("K"));
        DrawPage(page, 0);
        Assert.Null(page.AskedForTests);
        Assert.True(page.Back(new ShellPageContext(new ShellNav())));
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
        Assert.Equal("F9", b.Key.ToString());
    });

    // the page's capture box as UiEngine holds it: what the window thread's press goes to
    private static UiEngine.CaptureBox Box() => (UiEngine.CaptureBox)typeof(UiEngine).GetField("_box", Static)!.GetValue(null)!;

    // Two threads' steps in one given order, a letter each: a thread waits for its step's turn, takes the step, and says it is
    // done. A step out of its turn, or one that never comes (10 s), fails the test instead of hanging it.
    private sealed class Turns(string order)
    {
        private readonly object _gate = new();
        private int _at;

        public void Wait(char step)
        {
            lock (_gate)
                while (_at >= order.Length || order[_at] != step)
                    if (_at >= order.Length || !Monitor.Wait(_gate, 10_000))
                        throw new TimeoutException($"step {step} of {order} never got its turn (at {_at})");
        }

        public void Done(char step)
        {
            lock (_gate)
            {
                if (_at >= order.Length || order[_at] != step) throw new InvalidOperationException($"step {step} of {order} done out of its turn (at {_at})");
                _at++;
                Monitor.PulseAll(_gate);
            }
        }

        public bool Finished
        {
            get { lock (_gate) return _at == order.Length; }
        }
    }

    // The page's hand-over points (PageKeys.StepForTests) as steps: the window thread's press has taken its key (B), put its
    // question up (E); the render thread has replaced or ended the capture (R). Each waits there for the next step's turn.
    private static void Hand(Turns turns, string point)
    {
        switch (point)
        {
            case "asking": turns.Done('B'); turns.Wait('E'); break;
            case "asked": turns.Done('E'); turns.Wait('C'); break;
            case "replaced": turns.Done('R'); turns.Wait('D'); break;
        }
    }

    // K pressed for the page's capture on a thread of its own (the window thread): B, E, and its look at the capture (C)
    private static Thread PressOnWindowThread(Turns turns, Action<Exception> failed)
    {
        var box = Box();
        var press = new Thread(() =>
        {
            try
            {
                turns.Wait('B');
                box.Take(0x4B, 0, KeyMods.None, true, -1, false);
                turns.Done('C');
            }
            catch (Exception e)
            {
                failed(e);
            }
        }) { IsBackground = true, Name = "window thread (test)" };
        press.Start();
        return press;
    }

    // The test above, step by step in every order the two threads can take: the window thread's press for the old capture
    // (B, E, C) and the render thread choosing the cell again (R: the capture replaced; D: the question dropped, the new
    // capture armed). Nothing is asked in any order.
    [Theory]
    [InlineData("BECRD")]
    [InlineData("BERCD")]
    [InlineData("BERDC")]
    [InlineData("BRECD")]
    [InlineData("BREDC")]
    [InlineData("BRDEC")]
    public void A_press_and_the_cell_chosen_again_ask_nothing_in_any_order(string order) => Asking("Ask Race", (page, b) =>
    {
        var turns = new Turns(order);
        Exception? failed = null;
        page.StepForTests = point => Hand(turns, point);
        var press = PressOnWindowThread(turns, e => failed = e);
        turns.Wait('R');
        page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
        turns.Done('D');
        Assert.True(press.Join(TimeSpan.FromSeconds(30)));
        page.StepForTests = null;
        Assert.Null(failed);
        Assert.True(turns.Finished);
        Assert.Null(page.AskedForTests);
        Assert.True(page.Capture.Armed);
        Assert.True(page.Back(new ShellPageContext(new ShellNav())));
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
        Assert.Equal("F9", b.Key.ToString());
    });

    // Cancel rebind clicked as a key goes down: the render thread's frame up to the click (P), then the capture ended and
    // replaced (R), the question dropped and the frame done (D), against the press (B, E, C). In any order nothing is asked,
    // and the page has stopped listening: the player chose Cancel.
    [Theory]
    [InlineData("PBECRD")]
    [InlineData("PBERCD")]
    [InlineData("PBERDC")]
    [InlineData("PBRECD")]
    [InlineData("PBREDC")]
    [InlineData("PBRDEC")]
    public void A_press_and_Cancel_rebind_ask_nothing_in_any_order(string order) => Asking("Ask Cancel Race", (page, b) =>
    {
        var turns = new Turns(order);
        Exception? failed = null;
        page.StepForTests = point => Hand(turns, point);
        var clicked = false;
        _drawing = id =>
        {
            if (clicked || !id.Contains("kiln.keys.cancel", StringComparison.Ordinal)) return;
            clicked = true;
            turns.Done('P');
            turns.Wait('R');
            _clickButton = "kiln.keys.cancel";
        };
        var press = PressOnWindowThread(turns, e => failed = e);
        turns.Wait('P');
        DrawPage(page, 0);
        turns.Done('D');
        Assert.True(press.Join(TimeSpan.FromSeconds(30)));
        _drawing = null;
        page.StepForTests = null;
        Assert.Null(failed);
        Assert.True(turns.Finished);
        Assert.True(clicked);
        Assert.Null(page.AskedForTests);
        Assert.False(page.Capture.Armed);
        var buttons = DrawnButtons(page);
        Assert.DoesNotContain(KeepButton, buttons);
        Assert.DoesNotContain(ConfirmButton, buttons);
        Assert.Equal("F9", b.Key.ToString());
    });

    // "Add a second key" clicked (while the cell listens) as a key goes down, in every order as for Cancel rebind above: the
    // old capture's press asks nothing, and the new cell listens.
    [Theory]
    [InlineData("PBECRD")]
    [InlineData("PBERCD")]
    [InlineData("PBERDC")]
    [InlineData("PBRECD")]
    [InlineData("PBREDC")]
    [InlineData("PBRDEC")]
    public void A_press_and_Add_a_second_key_ask_nothing_in_any_order(string order) => Asking("Ask Add Race", (page, b) =>
    {
        var turns = new Turns(order);
        Exception? failed = null;
        page.StepForTests = point => Hand(turns, point);
        var clicked = false;
        _drawing = id =>
        {
            if (clicked || !id.Contains("kiln.keys.addkey", StringComparison.Ordinal)) return;
            clicked = true;
            turns.Done('P');
            turns.Wait('R');
            _clickButton = "kiln.keys.addkey";
        };
        var press = PressOnWindowThread(turns, e => failed = e);
        turns.Wait('P');
        DrawPage(page, 0);
        turns.Done('D');
        Assert.True(press.Join(TimeSpan.FromSeconds(30)));
        _drawing = null;
        page.StepForTests = null;
        Assert.Null(failed);
        Assert.True(turns.Finished);
        Assert.True(clicked);
        Assert.Null(page.AskedForTests);
        Assert.True(page.Capture.Armed);
        Assert.Equal(1, page.Capture.Index);
        Assert.DoesNotContain(ConfirmButton, DrawnButtons(page));
        Assert.Equal("F9", b.Key.ToString());
    });

    // The press that was captured reaches ImGui too (Enter; a controller's A): landing on "Add a second key" it does not
    // press it. The first cell's question stands, and nothing listens for a second key.
    [Theory]
    [InlineData(false, 0x0Du)]
    [InlineData(true, PadKeys.A)]
    public void The_press_that_was_captured_never_presses_Add_a_second_key(bool pad, uint press) => Asking("Ask Add Enter", (page, b) =>
    {
        var clicked = false;
        _drawing = id =>
        {
            if (clicked || !id.Contains("kiln.keys.addkey", StringComparison.Ordinal)) return;
            clicked = true;
            Assert.True(PressKey(press));
            _clickButton = "kiln.keys.addkey";
        };
        DrawPage(page, 0);
        _drawing = null;
        Assert.True(clicked);
        Assert.Null(_clickButton);  // it reached the button
        Assert.False(page.Capture.Armed);
        Assert.NotNull(page.AskedForTests);
        Assert.Equal(0, page.AskedForTests!.Index);
        Assert.Equal([KeepButton, ConfirmButton], DrawnButtons(page));
    }, device: pad ? KeyDevice.Controller : KeyDevice.Keyboard);

    // The window thread's press may land while the render thread draws a frame, after the frame's look at the question: the
    // side panel shows that question at once (never the plain buttons for a frame, with Unbind where Cancel stood), and it
    // takes the focus on the next frame, checked as every question is.
    [Fact]
    public void A_question_asked_during_a_frame_shows_at_once_and_takes_the_focus_on_the_next() => Asking("Ask Midframe", (page, b) =>
    {
        var pressed = false;
        _drawing = id =>
        {
            if (pressed || !id.Contains(ConflictsBox, StringComparison.Ordinal)) return;
            pressed = true;
            Assert.True(PressKey(0x4B));  // K, as the book's filters are drawn
        };
        List<string> Frame()
        {
            Calls.Clear();
            DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: ShellDevice.Gamepad);
            return [.. Calls];
        }
        static bool Focused(List<string> calls) => calls.FindIndex(c => c.Contains(KeepButton, StringComparison.Ordinal)) is > 0 and var i && calls[i - 1] == "focus";
        var during = Frame();
        Assert.True(pressed);
        Assert.Equal([KeepButton, ConfirmButton], ButtonsIn(during));
        Assert.False(Focused(during));
        _drawing = null;
        Assert.True(Focused(Frame()));
        Assert.Equal("F9", b.Key.ToString());
    });

    // Two answers in one frame (a click on one, Enter on the other): the first answers, the second finds no question
    [Fact]
    public void Two_answers_in_one_frame_answer_once() => Asking("Ask Both", (page, b) =>
    {
        PressKey(0x4B);
        DrawPage(page, 0);
        UiEngine.ResetCaptureForTests();
        _clickButton = KeepButton;
        _drawing = id =>
        {
            if (id.Contains(ConfirmButton, StringComparison.Ordinal)) _clickButton = ConfirmButton;
        };
        DrawPage(page, 0);
        _drawing = null;
        Assert.Null(_clickButton);  // both drawn and pressed
        Assert.Equal("F9", b.Key.ToString());
        Assert.Null(page.AskedForTests);
    });

    // A click answers the question its panel showed: another one asked between the panel's read and the click stays, for its
    // own answer
    [Fact]
    public void Confirm_answers_only_the_question_it_was_drawn_for() => Asking("Ask Swap", (page, b) =>
    {
        PressKey(0x4B);
        DrawPage(page, 0);
        UiEngine.ResetCaptureForTests();
        _drawing = id =>
        {
            if (!id.Contains(ConfirmButton, StringComparison.Ordinal)) return;
            _drawing = null;
            page.AskForTests(page.Action(b.Id)!, KeyDevice.Keyboard, KeyChord.Parse("L"));
            _clickButton = ConfirmButton;
        };
        DrawPage(page, 0);
        Assert.Null(_clickButton);
        Assert.Equal("F9", b.Key.ToString());
        Assert.Contains(DrawPage(page, 0).Texts, t => t.Text == "Change F9 to L?");
    });

    // A mod's code may change or drop its binding on its own thread as the player confirms: the answer is the later word for
    // the binding asked about, and nothing at all for one that went or was registered again (keybinds.json keeps no key for
    // it; the page's answer is checked by the binding's registration under the bindings' lock)
    [Theory]
    [InlineData("changed")]
    [InlineData("unloaded")]
    [InlineData("registered again")]
    public void A_binding_changed_or_gone_as_the_player_confirms(string what) => Asking("Ask Mod", (page, b) =>
    {
        var token = page.Action(b.Id)!.BindingToken;
        PressKey(0x4B);
        DrawPage(page, 0);
        UiEngine.ResetCaptureForTests();
        _drawing = id =>
        {
            if (!id.Contains(ConfirmButton, StringComparison.Ordinal)) return;
            _drawing = null;
            switch (what)
            {
                case "changed": Assert.True(KeyBindings.Rebind(b.Id, "F10")); break;
                case "unloaded": b.Dispose(); break;
                default:
                    b.Dispose();
                    Register(b.Id, "F9", "Open the map", "Ask Mod");
                    break;
            }
            _clickButton = ConfirmButton;
        };
        DrawPage(page, 0);
        Assert.Null(_clickButton);
        if (what == "changed")
        {
            Assert.Equal("K", b.Key.ToString());
            return;
        }
        Assert.False(KeyBindings.RebindSoon(b.Id, KeyChord.Parse("K"), token: token));  // the answer's write, however late
        Assert.Equal(what == "unloaded" ? null : "F9", KeyBindings.Find(b.Id)?.Key.ToString());
        var saved = (Dictionary<string, string>)typeof(KeyBindings).GetField("_saved", Static)!.GetValue(null)!;
        Assert.False(saved.ContainsKey(b.Id));
    });

    // Unbind as the binding's mod registers it again: the page's row is the old registration, so the new one keeps its key
    // and keybinds.json gets nothing for it (the press passes the row's registration, checked under the bindings' lock)
    [Fact]
    public void Unbind_for_a_binding_registered_again_as_the_player_clicks_changes_nothing() => Asking("Ask Unbind", (page, b) =>
    {
        _drawing = id =>
        {
            if (!id.Contains("kiln.keys.unbind", StringComparison.Ordinal)) return;
            _drawing = null;
            b.Dispose();
            Register(b.Id, "F9", "Open the map", "Ask Unbind");
        };
        _clickButton = "kiln.keys.unbind";
        DrawPage(page, 0);
        Assert.Null(_clickButton);  // drawn and pressed
        Assert.Equal("F9", KeyBindings.Find(b.Id)?.Key.ToString());
        var saved = (Dictionary<string, string>)typeof(KeyBindings).GetField("_saved", Static)!.GetValue(null)!;
        Assert.False(saved.ContainsKey(b.Id));
    });

    // The side panel draws a question only under its own action: another action's cell chosen this frame heads the panel,
    // which shows that one's buttons (no Confirm for the first one's question)
    [Fact]
    public void A_question_is_drawn_only_under_its_own_action() => Asking("Ask Other", (page, b) =>
    {
        var other = Register("ask.o." + Guid.NewGuid().ToString("N"), "F8", "Open the log", "Ask Other");
        page.RefreshForTests();
        PressKey(0x4B);
        Assert.Contains(DrawPage(page, 0).Texts, t => t.Text == "Change F9 to K?");
        UiEngine.ResetCaptureForTests();
        _focusSelectableId = "##kiln.keys." + other.Id + ".k";
        _clickButton = ConfirmButton;
        var drawn = DrawPage(page, 0);
        _focusSelectableId = null;
        Assert.DoesNotContain(drawn.Texts, t => t.Text == "Change F9 to K?");
        Assert.Equal(ConfirmButton, _clickButton);  // not drawn
        _clickButton = null;
        Assert.Equal("F9", b.Key.ToString());
        Assert.Equal("F8", other.Key.ToString());
    });

    // The guard holds only a click where the pressed button stood: a quick click on another of the panel's buttons (Unbind,
    // then at once the owner's reset above where it stood) is a press of its own
    [Fact]
    public void A_quick_click_on_another_side_panel_button_is_a_press_of_its_own() => Asking("Ask Quick", (page, b) =>
    {
        const string unbind = "kiln.keys.unbind", reset = "kiln.keys.reset", add = "kiln.keys.addkey", owner = "kiln.keys.resetowner", raw = "kiln.keys.raw";
        var other = Register("ask.q." + Guid.NewGuid().ToString("N"), "F8", "Open the log", "Ask Quick");
        Assert.True(KeyBindings.Rebind(other.Id, "F11"));
        page.RefreshForTests();
        void Click(string id)
        {
            _clickButton = id;
            DrawPage(page, 0);
            Assert.Null(_clickButton);  // drawn and pressed
        }
        Click("kiln.keys.cancel");
        page.ForgetPressForTests();
        Assert.Equal([unbind, add, owner, raw], DrawnButtons(page));
        Click(unbind);
        Assert.Equal("None", b.Key.ToString());
        Assert.Equal([reset, add, owner, raw], DrawnButtons(page));
        Click(owner);                   // at once
        Assert.Equal(["kiln.keys.keep", "kiln.keys.resetgroup"], DrawnButtons(page));
        Assert.Equal("None", b.Key.ToString());
        Assert.Equal("F11", other.Key.ToString());
    });

    [Fact]
    public void The_filters_stand_beside_the_title_and_on_a_line_of_their_own_where_they_do_not_fit()
    {
        // widths in units: the page's line, the title, the two boxes with their words, and with their shorter words
        var beside = PageKeys.FilterPlaces(861, 300, 170, 190, 120, 110);
        Assert.False(beside.OwnLine || beside.Stacked || beside.Short);
        Assert.Equal(861, beside.Changed + 190, 2);                       // up to the line's right end
        Assert.True(beside.Conflicts >= 300 + 24);                        // clear of the title
        Assert.True(beside.Conflicts + 170 < beside.Changed);
        var under = PageKeys.FilterPlaces(861, 500, 170, 190, 120, 110);
        Assert.True(under.OwnLine);
        Assert.False(under.Stacked || under.Short);
        Assert.Equal(0, under.Conflicts);
        Assert.True(under.Conflicts + 170 < under.Changed && under.Changed + 190 <= 861);
    }

    // The largest Kiln size with a large text scale (and a long translation) cut both boxes' words ("Conflicts o…",
    // "Non-defa…"): where they do not fit side by side the boxes take their shorter words, where even those do not, they stand
    // one under the other; a word is cut only where it is longer than the whole line.
    [Fact]
    public void Filters_too_long_for_their_line_take_shorter_words_or_stand_one_under_the_other_and_are_never_cut()
    {
        var brief = PageKeys.FilterPlaces(400, 300, 230, 260, 150, 140);
        Assert.True(brief.OwnLine && brief.Short);
        Assert.False(brief.Stacked);
        Assert.Equal((150f, 140f), (brief.ConflictsWidth, brief.ChangedWidth));  // whole
        Assert.True(brief.ConflictsWidth < brief.Changed && brief.Changed + brief.ChangedWidth <= 400);
        var stacked = PageKeys.FilterPlaces(300, 300, 230, 260, 170, 160);      // the shorter ones side by side: 344
        Assert.True(stacked.OwnLine && stacked.Stacked);
        Assert.False(stacked.Short);                                             // each line has room for the words
        Assert.Equal((0f, 230f, 0f, 260f), (stacked.Conflicts, stacked.ConflictsWidth, stacked.Changed, stacked.ChangedWidth));
        var narrow = PageKeys.FilterPlaces(200, 300, 230, 260, 170, 160);
        Assert.True(narrow.Stacked && narrow.Short);
        Assert.Equal((170f, 160f), (narrow.ConflictsWidth, narrow.ChangedWidth));
        var cut = PageKeys.FilterPlaces(150, 300, 230, 260, 170, 160);          // only a word longer than the line
        Assert.Equal((150f, 150f), (cut.ConflictsWidth, cut.ChangedWidth));
    }

    [Theory]
    [InlineData(1920, 1080, 1f, 1f)]
    [InlineData(1920, 1080, 1.5f, 1f)]
    [InlineData(1920, 1080, 1.5f, 1.4f)]
    [InlineData(1280, 720, 1.5f, 1.4f)]
    [InlineData(1024, 768, 1.5f, 1.4f)]
    public void The_filters_words_are_never_cut_at_any_size(float width, float height, float scale, float textScale)
    {
        var page = new PageKeys();
        Checks.Clear();
        CheckRects.Clear();
        DrawPageAt(page, width, height, scale, textScale, 0);
        var labels = Checks.Where(c => c.Key.Contains(ConflictsBox) || c.Key.Contains(ChangedBox)).Select(c => c.Value.Label).ToArray();
        Assert.Equal(2, labels.Length);
        Assert.All(labels, l => Assert.DoesNotContain("…", l));
        Assert.Contains(labels, l => l is "Conflicts only" or "Conflicts");
        Assert.Contains(labels, l => l is "Non-default only" or "Changed");
        // side by side or one under the other, never over each other
        var (a, b) = (CheckRects.Single(c => c.Key.Contains(ConflictsBox)).Value, CheckRects.Single(c => c.Key.Contains(ChangedBox)).Value);
        Assert.True(a.X1 <= b.X0 || a.Y1 <= b.Y0, $"{a} and {b}");
    }

    // Leave room for the magnifier and padding, and use the shorter search hint when necessary.
    [Theory]
    [InlineData(1920, 1080, 1f)]
    [InlineData(1920, 1080, 1.5f)]
    [InlineData(1024, 768, 1.5f)]
    public void The_search_hint_fits_its_field_whole(float width, float height, float scale)
    {
        var page = new PageKeys();
        _searchHint = null;
        DrawPageAt(page, width, height, scale, 1f, 0);
        Assert.NotNull(_searchHint);
        var room = (_searchField.X1 - _searchField.X0) / _scale - 55;
        var size = UiGameLook.Tokens.TypeOf(GameTextStyle.UiPlaceholder).Size;  // the fake's measure: 0.45 of the size a character
        if (size <= 0) size = 18;
        Assert.True(_searchHint!.Length * size * 0.45f <= room + 0.5f, $"\"{_searchHint}\" in {room} units");
        if ("Search mods and actions".Length * size * 0.45f <= room) Assert.Equal("Search mods and actions", _searchHint);
        else Assert.Equal(KilnText.T("shell.hints.search"), _searchHint);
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
    [InlineData(1920f, 1080f, 1.0f, 1.0f)]
    [InlineData(1920f, 1080f, 1.5f, 1.0f)]
    [InlineData(1920f, 1080f, 1.5f, 1.4f)]
    [InlineData(1280f, 720f, 1.5f, 1.4f)]
    public void The_side_panels_buttons_stay_in_the_panel_under_its_heading(float screenW, float screenH, float scale, float textScale)
    {
        var b = Register("foot." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            var (_, texts) = DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            var s = ShellLayout.Fit(screenW, screenH, scale);
            var info = SystemSplit.Of(ShellLayout.Compute(screenW, screenH, scale, UiGameLook.Tokens).Content, s).Info;
            float x0 = info.X + 35 * s, x1 = info.Right - 35 * s, foot = info.Bottom - UiKit.InspectorFoot * s;
            var heading = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.X >= info.X).ToArray();
            Assert.NotEmpty(heading);
            var under = heading.Max(t => t.Y) + 43 * UiKit.LineEm * textScale * s;  // the heading's last line's bottom
            Assert.Equal(5, ButtonPlaces.Count);  // Reset to default, Unbind keyboard, Add a second key, Reset <owner>, Show raw ID
            Assert.Equal("Add a second key", ButtonText(2));
            var top = float.MinValue;
            foreach (var (label, x, y, width, compact) in ButtonPlaces)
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
    // 100 % with 140 % text on a 16:10 screen), and a capture (Add a second key, Cancel and Unbind; its "Press a key" line was left out at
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
                Assert.Equal(count, ButtonPlaces.Count);
                var top = float.MinValue;
                foreach (var (label, _, y, _, compact) in ButtonPlaces)
                {
                    Assert.True(y >= top - 0.5f, $"{label} at {y} over the button before it (its bottom {top})");
                    top = y + (compact ? 40 : 49) * s;
                    Assert.True(top <= foot + 0.5f, $"{label}: bottom {top} under the foot {foot}");
                }
                return ButtonPlaces[0].Y;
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
            var first = Buttons(3);  // Add a second key, Cancel, Unbind
            Assert.True(first >= HeadingBottom(texts) - 0.5f, $"the first button at {first} over the heading's bottom {HeadingBottom(texts)}");
            Assert.True(press.Max(t => t.Y) + KitLine(24) <= first + 0.5f, $"'{press[^1].Text}' runs into the first button at {first}");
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
        ButtonPlaces.Clear();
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
    [InlineData("fr", "Partagée avec Hearth & Home\u00a0: Open ledger", "Partagée avec Hearth & Home\u00a0: Open ledger (+2 de plus)")]
    [InlineData("it", "Condivisa con Hearth & Home: Open ledger", "Condivisa con Hearth & Home: Open ledger (+2 altre)")]
    [InlineData("ja", "Hearth & Home と共有: Open ledger", "Hearth & Home と共有: Open ledger（+2 件）")]
    [InlineData("ko", "함께 사용 중: Hearth & Home: Open ledger", "함께 사용 중: Hearth & Home: Open ledger (+2개 더)")]
    [InlineData("pl", "Wspólne z Hearth & Home: Open ledger", "Wspólne z Hearth & Home: Open ledger (+2)")]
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
            Assert.False(page.AttentionDot);  // only asked about so far
            page.Answer(true);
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

        _letters = true;  // by letters: a Cyrillic or Japanese one is more than one byte
        var rects = DrawRail(ShellSection.Keys, nowMs: 700);
        var dot = rects.Where(r => IsEmberRgb(r.Color) && r.Rounding > 0).ToArray();
        Assert.Equal(2, dot.Length);
        var label = Assert.Single(Texts);
        var labelW = label.Text.EnumerateRunes().Sum(c => c.Value >= 0x2E80 ? 1f : 0.6f) * label.Size;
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
            Assert.Equal(20, label.Size);  // smaller first, then cut
            var labelW = label.Text.Length * label.Size * 0.45f;
            Assert.EndsWith("…", label.Text, StringComparison.Ordinal);
            Assert.True(label.X + labelW <= dot[1].X0);
        }
        finally
        {
            KilnText.Directory = prevDir;
        }
    }

    // A second key per action (Kiln 1.0). The calls of one frame with a controller's or the keyboard's focus shown.
    private static List<string> FrameCalls(PageKeys page, UiKey? pressed = null, ShellDevice device = ShellDevice.Keyboard)
    {
        Calls.Clear();
        FakeUiTable.Pressed.Clear();
        if (pressed is { } k) FakeUiTable.Pressed.Add(k);
        DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true, device: device);
        FakeUiTable.Pressed.Clear();
        return [.. Calls];
    }

    private static string CallBefore(List<string> calls, Func<string, bool> what)
    {
        var i = calls.FindIndex(c => what(c));
        Assert.True(i >= 0, "not drawn");
        return i > 0 ? calls[i - 1] : "";
    }

    // The new cell takes the focus as it starts to listen. Escape and "Cancel rebind" end it: the cell goes, the focus is
    // back on the cell the player came from (the second declared one here), and nothing is written.
    [Theory]
    [InlineData("escape", false)]
    [InlineData("cancel", false)]
    [InlineData("escape", true)]  // "Add a second key" pressed while the cell listens
    [InlineData("cancel", true)]
    public void Cancelling_a_second_key_takes_its_cell_away_and_returns_the_focus(string how, bool listening)
    {
        var id = "second.cancel." + Guid.NewGuid().ToString("N");
        var b = KeyBindings.RegisterSlots(id, "F9", new Dictionary<string, string> { ["keyboard.num"] = "NumpadAdd" }, null,
            "Zoom", "Cancel Second Mod");
        _bindings.Add(b);
        var page = new PageKeys();
        var from = "##kiln.keys." + id + ".k.1";
        var added = "##kiln.keys." + id + ".k.2";
        FakeUiTable.MenuOpen = true;
        try
        {
            page.SearchForTests("Cancel Second Mod");
            _recording = true;
            _focusSelectableId = from;
            FrameCalls(page);
            Assert.DoesNotContain("cell " + added, FrameCalls(page));
            if (listening)
            {
                page.StartCapture(page.Action(id)!, KeyDevice.Keyboard, 1);
                FrameCalls(page);
            }
            _clickButton = "kiln.keys.addkey";
            FrameCalls(page);
            Assert.Null(_clickButton);
            _focusSelectableId = null;
            var calls = FrameCalls(page);
            Assert.True(page.Capture.Armed);
            Assert.Equal(2, page.Capture.Index);
            Assert.Equal("focus", CallBefore(calls, c => c == "cell " + added));
            if (how == "escape") Assert.True(PressKey(0x1B));
            else
            {
                _clickButton = "kiln.keys.cancel";
                FrameCalls(page);
                Assert.Null(_clickButton);
            }
            calls = FrameCalls(page);
            Assert.False(page.Capture.Armed);
            Assert.DoesNotContain("cell " + added, calls);
            Assert.Equal("focus", CallBefore(calls, c => c == "cell " + from));
            Assert.DoesNotContain(b.Assignments, a => a.Id == "keyboard.extra");
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
            FakeUiTable.MenuOpen = false;
        }
    }

    // With a controller: Right from the Controller cell reaches the panel's buttons, "Add a second button" listens in a new
    // Controller cell which takes the focus, and B goes back to the cell the player came from with nothing written.
    [Fact]
    public void A_controller_adds_a_second_button_from_the_side_panel_and_B_goes_back()
    {
        var b = Register("second.b." + Guid.NewGuid().ToString("N"), "F9", "Pad test", "Pad Second Mod");
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:Y"));
        var page = new PageKeys();
        var padCell = "##kiln.keys." + b.Id + ".c";
        var added = padCell + ".1";
        FakeUiTable.MenuOpen = true;
        try
        {
            page.SearchForTests("Pad Second Mod");
            _recording = true;
            static bool FirstButton(string c) => c.StartsWith("button ", StringComparison.Ordinal);
            _focusSelectableId = padCell;
            FrameCalls(page, device: ShellDevice.Gamepad);
            var calls = FrameCalls(page, UiKey.GamepadDpadRight, ShellDevice.Gamepad);
            Assert.Equal("focus", CallBefore(calls, FirstButton));
            _focusSelectableId = null;
            _focusButton = "kiln.keys.addkey";
            FrameCalls(page, device: ShellDevice.Gamepad);
            _clickButton = "kiln.keys.addkey";
            FrameCalls(page, device: ShellDevice.Gamepad);
            Assert.Null(_clickButton);
            _focusButton = null;
            Assert.True(page.Capture.Armed);
            Assert.Equal((KeyDevice.Controller, 1), (page.Capture.Device, page.Capture.Index));
            calls = FrameCalls(page, device: ShellDevice.Gamepad);
            Assert.Equal("focus", CallBefore(calls, c => c == "cell " + added));
            Assert.True(PressKey(PadKeys.B));
            calls = FrameCalls(page, device: ShellDevice.Gamepad);
            Assert.False(page.Capture.Armed);
            Assert.DoesNotContain("cell " + added, calls);
            Assert.Equal("focus", CallBefore(calls, c => c == "cell " + padCell));
            Assert.DoesNotContain(b.Assignments, a => a.Id == "controller.extra");
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
            _focusButton = null;
            FakeUiTable.MenuOpen = false;
        }
    }

    // On the second key's cell the panel's Unbind reads "Remove this key" (or "button"), and there is no Reset (its default
    // is no key) and no "Add". Pressing it resets the slot (no "None" is written to keybinds.json), the cell goes and the focus
    // is on the column's first cell; the second click of a double-click on it presses nothing that came up under it.
    [Theory]
    [InlineData(false, "Mouse4", "Remove this key")]
    [InlineData(true, "Pad:X", "Remove this button")]
    public void Remove_on_a_second_keys_cell_takes_the_key_and_its_cell_away(bool pad, string key, string label)
    {
        var device = pad ? KeyDevice.Controller : KeyDevice.Keyboard;
        var b = Register("second.remove." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Remove Second Mod");
        var slot = device == KeyDevice.Keyboard ? "keyboard.extra" : "controller.extra";
        Assert.True(KeyBindings.RebindSlot(b.Id, slot, key));
        JsonNode? Saved()
        {
            KeyBindings.Save();
            return JsonNode.Parse(File.ReadAllText(KeyBindings.FilePath!))!["slots"]?[b.Id]?[slot];
        }
        Assert.Equal(key, (string?)Saved());
        var page = new PageKeys();
        var column = "##kiln.keys." + b.Id + (device == KeyDevice.Keyboard ? ".k" : ".c");
        var added = column + ".1";
        try
        {
            page.SearchForTests("Remove Second Mod");
            _recording = true;
            _focusSelectableId = added;
            DrawPage(page, 0);
            Calls.Clear();
            DrawPage(page, 0);
            Assert.Contains("cell " + added, Calls);
            var buttons = ButtonsIn(Calls);
            Assert.DoesNotContain("kiln.keys.reset", buttons);
            Assert.DoesNotContain("kiln.keys.addkey", buttons);
            Assert.Contains(ButtonPlaces, p => p.Label.Split("##")[0] == label);
            _focusSelectableId = null;
            _clickButton = "kiln.keys.unbind";
            DrawPage(page, 0);
            Assert.Null(_clickButton);
            Assert.Null(Saved());
            Assert.DoesNotContain(b.Assignments, s => s.Id == slot);
            // the next frame: the cell is gone, the focus is on the column's first cell, and a second click where "Remove" stood
            // (Unbind came up there for the keyboard) presses nothing
            _clickButton = "kiln.keys.unbind";
            Calls.Clear();
            DrawPage(page, 0);
            Assert.Equal("focus", CallBefore(Calls, c => c == "cell " + column));
            Assert.DoesNotContain("cell " + added, Calls);
            Assert.Equal(device == KeyDevice.Keyboard, _clickButton is null);  // a controller column left empty has no Unbind
            Assert.Equal("F9", b.KeyboardKey.ToString());
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
            _clickButton = null;
        }
    }

    // The page's Reset (a one-key action's) and the owner's reset name the registration the page read: one that went and
    // came back between that and the press (a mod reloaded) is not reset.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reset_pressed_for_a_binding_registered_again_since_resets_nothing(bool chat)
    {
        var id = chat ? ChatLogKey.Id : "token." + Guid.NewGuid().ToString("N");
        var had = KeyBindings.Find(ChatLogKey.Id);  // Kiln's own: left as it was, other tests register it themselves
        KeyBinding Again() => chat ? ChatLogKey.Register() : Register(id, "F9", "Token test", "Token Mod");
        var b = Again();
        Assert.True(KeyBindings.Rebind(id, "F10"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests(chat ? KilnText.T("keyspage.kiln") : "Token Mod");
            _focusSelectableId = "##kiln.keys." + id + ".k";
            DrawPage(page, 0);
            var reset = "##kiln.keys.reset";
            if (!chat)
            {
                _clickButton = "kiln.keys.resetowner";
                DrawPage(page, 0);
                Assert.Null(_clickButton);
                reset = "##kiln.keys.resetgroup";
            }
            KeyBinding? again = null;
            _drawing = button =>
            {
                if (again is not null || !button.EndsWith(reset, StringComparison.Ordinal)) return;
                b.Dispose();
                again = Again();
            };
            page.ForgetPressForTests();
            _clickButton = reset;
            DrawPage(page, 0);
            Assert.Null(_clickButton);  // pressed
            Assert.NotNull(again);
            Assert.NotSame(b, again);
            Assert.Equal("F10", again.Key.ToString());
        }
        finally
        {
            _drawing = null;
            _focusSelectableId = null;
            _clickButton = null;
            KeyBindings.Reset(id);
            if (chat && had is null) KeyBindings.Find(id)?.Dispose();
        }
    }

    // The second key counts like any key: on another action's it clashes (its own cell says with whom), and "Conflicts only"
    // and "Non-default only" keep its row.
    [Fact]
    public void A_second_key_on_another_actions_key_clashes_and_the_filters_keep_it()
    {
        var a = Register("second.clash.a." + Guid.NewGuid().ToString("N"), "F9", "Clash one", "Clash Second Mod");
        var b = Register("second.clash.b." + Guid.NewGuid().ToString("N"), "F8", "Clash two", "Clash Second Mod");
        Assert.True(KeyBindings.RebindSlot(a.Id, "keyboard.extra", "F8"));
        var page = new PageKeys();
        page.SearchForTests("Clash Second Mod");
        DrawPage(page, 0);
        var texts = DrawPage(page, 0).Texts;
        Assert.Contains(texts, t => t.Text.Contains("Clash two", StringComparison.Ordinal) && t.Text.Contains("Shared with", StringComparison.Ordinal));
        var row = page.Action(a.Id)!;
        var clashes = KeysModel.Clashes(page.ShownForTests);
        Assert.Equal([b.Id], KeysModel.SharedOn(row, KeyDevice.Keyboard, clashes, 1).Select(x => x.Id));
        Assert.Empty(KeysModel.SharedOn(row, KeyDevice.Keyboard, clashes, 0));
        page.FilterForTests(conflictsOnly: true, changedOnly: false);
        Assert.Contains(page.ShownForTests.SelectMany(g => g.Actions), x => x.Id == a.Id);
        page.FilterForTests(conflictsOnly: false, changedOnly: true);
        Assert.Equal([a.Id], page.ShownForTests.SelectMany(g => g.Actions).Select(x => x.Id));
        page.FilterForTests(false, false);
    }

    // Read what was painted on the button, including any lines the page centred inside the stone itself.
    private static string ButtonText(int index)
    {
        var b = ButtonPlaces[index];
        if (b.Label.Length != 0) return b.Label;
        var bottom = b.Y + (b.Compact ? 40 : 49) * _scale;
        var lines = Texts.Where(t => t.Style == (uint)GameTextStyle.UiButton && t.Y >= b.Y - .5f && t.Y < bottom).ToArray();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            var letters = line.Text.EnumerateRunes().Sum(c => c.Value >= 0x2E80 ? 1f : .6f);
            if (_letters) Assert.True(letters * line.Size <= b.Width + 0.5f, $"'{line.Text}' spills out of its button");
            Assert.True(line.Y + line.Size * 1.2f * _scale <= bottom + .5f, $"'{line.Text}' below its button");
        }
        return string.Join(" ", lines.Select(t => t.Text));
    }

    // A line break may replace a space or come between two characters in Japanese or Chinese.
    private static string Joined(string text) => text.Replace(" ", "");

    // The two devices used to offer identical "Add a second…" buttons.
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
    public void The_second_keys_buttons_can_be_told_apart_at_the_largest_sizes(string language)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        var free = Register("short.a." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Short Labels");
        var full = Register("short.b." + Guid.NewGuid().ToString("N"), "F8", "Jump", "Short Labels");
        Assert.True(KeyBindings.RebindSlot(free.Id, "controller", "Pad:Y"));
        Assert.True(KeyBindings.RebindSlot(full.Id, "keyboard.extra", "F7"));
        Assert.True(KeyBindings.RebindSlot(full.Id, "controller.extra", "Pad:X"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Short Labels");
            _recording = true;
            _letters = true;
            string Shown(string cell, string button, float scale, float textScale)
            {
                _focusSelectableId = "##kiln.keys." + cell;
                DrawPageAt(page, 1920, 1080, scale, textScale, 0, navVisible: true);
                Calls.Clear();
                DrawPageAt(page, 1920, 1080, scale, textScale, 0, navVisible: true);
                var at = Calls.Where(c => c.StartsWith("button ", StringComparison.Ordinal)).ToList()
                    .FindIndex(c => c.EndsWith("kiln.keys." + button, StringComparison.Ordinal));
                Assert.True(at >= 0, $"no {button} on {cell}");
                return ButtonText(at);
            }
            Assert.NotEqual(Shown(free.Id + ".k", "addkey", 1.5f, 1.4f), Shown(free.Id + ".c", "addkey", 1.5f, 1.4f));
            Assert.NotEqual(Shown(full.Id + ".k.1", "unbind", 1.5f, 1.4f), Shown(full.Id + ".c.1", "unbind", 1.5f, 1.4f));
            foreach (var (key, cell, button) in new[]
                     {
                         ("add_key", free.Id + ".k", "addkey"), ("add_button", free.Id + ".c", "addkey"),
                         ("remove_key", full.Id + ".k.1", "unbind"), ("remove_button", full.Id + ".c.1", "unbind"),
                     })
            {
                var whole = KilnText.T("keyspage." + key);
                Assert.Equal(whole, Shown(cell, button, 1f, 1f));
                Assert.Equal(Joined(whole), Joined(Shown(cell, button, 1.5f, 1.4f)));
            }
        }
        finally
        {
            _recording = false;
            _letters = false;
            _focusSelectableId = null;
        }
    }

    // A button with smaller lettering also offers the full label in a tip at the usual size.
    [Fact]
    public void A_button_whose_label_does_not_fit_says_it_whole_in_a_tip()
    {
        var b = Register("tip." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0, navVisible: true);
            _focusSelectableId = null;
            string[] Tips(string? button, float scale, float textScale, bool nav)
            {
                _focusButton = button;
                var (_, texts) = DrawPageAt(page, 1920, 1080, scale, textScale, 0, navVisible: nav);
                return [.. texts.Where(t => t.Style == (uint)GameTextStyle.UiControl).Select(t => t.Text)];
            }
            Assert.Contains("Add a second key", Tips("kiln.keys.addkey", 1.5f, 1.4f, nav: true));
            Assert.Contains(KilnText.T("keyspage.reset_owner", ("owner", "Busy Hands Workshop")), Tips("kiln.keys.resetowner", 1.5f, 1.4f, nav: true));
            Assert.DoesNotContain("Add a second key", Tips(null, 1.5f, 1.4f, nav: true));
            Assert.DoesNotContain("Add a second key", Tips("kiln.keys.addkey", 1.5f, 1.4f, nav: false));  // a clicked button keeps ImGui's focus: no tip stays up
            Assert.DoesNotContain("Add a second key", Tips("kiln.keys.addkey", 1f, 1f, nav: true));  // whole on the button
        }
        finally
        {
            _focusSelectableId = null;
            _focusButton = null;
        }
    }

    // The side panel's five buttons at the largest sizes fitted under a heading of two lines with less than a pixel to spare,
    // and only pushed together. The inspector's caption line gives way first (as its picture does before), and the buttons
    // keep their distance from each other and from the heading.
    [Theory]
    [InlineData(1920f, 1080f, 1.5f, 1.4f, false)]
    [InlineData(1366f, 768f, 1.5f, 1.4f, false)]
    [InlineData(1280f, 720f, 1.5f, 1.4f, false)]
    [InlineData(1920f, 1080f, 1.5f, 1.0f, true)]
    [InlineData(1920f, 1080f, 1.0f, 1.4f, true)]
    public void Five_buttons_keep_their_distance_and_the_caption_goes_only_where_they_need_its_room(float screenW, float screenH,
        float scale, float textScale, bool caption)
    {
        var b = Register("room." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            var (_, texts) = DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            var s = ShellLayout.Fit(screenW, screenH, scale);
            var info = SystemSplit.Of(ShellLayout.Compute(screenW, screenH, scale, UiGameLook.Tokens).Content, s).Info;
            var under = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.X >= info.X).Max(t => t.Y) +
                        43 * UiKit.LineEm * textScale * s;
            Assert.Equal(5, ButtonPlaces.Count);
            var room = (ButtonPlaces[0].Y - under) / s;
            // the head's own 12, and some to spare where the caption went
            Assert.True(room >= (caption ? 12 : 12 + 4), $"{room:0.0} units between the heading and the buttons");
            var height = ButtonPlaces[0].Compact ? 40 : 49;
            for (var i = 1; i < ButtonPlaces.Count; i++)
            {
                var gap = (ButtonPlaces[i].Y - ButtonPlaces[i - 1].Y) / s - height;
                Assert.True(gap >= 9.9f, $"{gap:0.0} units between {ButtonPlaces[i - 1].Label} and {ButtonPlaces[i].Label}");
            }
            var said = KilnText.T("keyspage.info.caption").ToUpper(System.Globalization.CultureInfo.CurrentCulture);
            Assert.Equal(caption, texts.Any(t => t.X >= info.X && t.Text == said));
        }
        finally
        {
            _focusSelectableId = null;
        }
    }

    // The owner's reset takes the second key and its cell away, and so may the mod (ResetSlot) while the player is on it: the
    // focus was on that cell (or on the panel's buttons for it) and would be on nothing. It goes to the column's first cell.
    [Theory]
    [InlineData("owner", false)]
    [InlineData("owner", true)]
    [InlineData("mod", false)]
    [InlineData("mod", true)]
    public void The_focus_goes_to_the_columns_first_cell_when_the_second_keys_cell_goes(string how, bool pad)
    {
        Register("second.gone.first." + Guid.NewGuid().ToString("N"), "F8", "Aim", "Gone Second Mod");  // the page's own first focus
        var b = Register("second.gone." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Gone Second Mod");
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard.extra", "F6"));
        var device = pad ? ShellDevice.Gamepad : ShellDevice.Keyboard;
        var page = new PageKeys();
        var first = "##kiln.keys." + b.Id + ".k";
        var added = first + ".1";
        try
        {
            page.SearchForTests("Gone Second Mod");
            _recording = true;
            _focusSelectableId = added;
            FrameCalls(page, device: device);
            Assert.Contains("cell " + added, FrameCalls(page, device: device));
            _focusSelectableId = null;
            if (how == "owner")
            {
                foreach (var button in new[] { "kiln.keys.resetowner", "kiln.keys.resetgroup" })
                {
                    page.ForgetPressForTests();
                    (_focusButton, _clickButton) = (button, button);
                    FrameCalls(page, device: device);
                    Assert.Null(_clickButton);
                }
                _focusButton = null;
            }
            else Assert.True(KeyBindings.ResetSlot(b.Id, "keyboard.extra"));
            var calls = FrameCalls(page, device: device);
            Assert.DoesNotContain("cell " + added, calls);
            Assert.Equal("focus", CallBefore(calls, c => c == "cell " + first));
            Assert.NotEqual("focus", CallBefore(FrameCalls(page, device: device), c => c == "cell " + first));  // once
            // no wish for the cell that went is left: a second key set later does not take the focus
            Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard.extra", "F7"));
            Assert.NotEqual("focus", CallBefore(FrameCalls(page, device: device), c => c == "cell " + added));
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
            _focusButton = null;
            _clickButton = null;
        }
    }

    // With the mouse nothing takes the focus when a mod removes the second key that is shown.
    [Fact]
    public void A_mods_reset_of_a_second_key_moves_no_focus_for_the_mouse()
    {
        Register("second.mouse.first." + Guid.NewGuid().ToString("N"), "F8", "Aim", "Mouse Gone Mod");  // the page's own first focus
        var b = Register("second.mouse." + Guid.NewGuid().ToString("N"), "F9", "Dash", "Mouse Gone Mod");
        Assert.True(KeyBindings.RebindSlot(b.Id, "keyboard.extra", "F6"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Mouse Gone Mod");
            _recording = true;
            _focusSelectableId = "##kiln.keys." + b.Id + ".k.1";
            DrawPage(page, 0);
            _focusSelectableId = null;
            Assert.True(KeyBindings.ResetSlot(b.Id, "keyboard.extra"));
            Calls.Clear();
            DrawPage(page, 0);
            Assert.NotEqual("focus", CallBefore(Calls, c => c == "cell ##kiln.keys." + b.Id + ".k"));
        }
        finally
        {
            _recording = false;
            _focusSelectableId = null;
        }
    }

    // "Show raw ID" showed nothing at the largest sizes: the fifth button took the room of its line under a heading of one
    // line (four buttons left it there). The inspector's caption gives way for it.
    [Theory]
    [InlineData(1920f, 1080f, 1.5f, 1.4f)]
    [InlineData(1366f, 768f, 1.5f, 1.4f)]
    [InlineData(1920f, 1080f, 1.5f, 1.0f)]
    [InlineData(3440f, 1440f, 2.0f, 1.4f)]
    public void The_raw_id_shows_between_the_heading_and_five_buttons(float screenW, float screenH, float scale, float textScale)
    {
        var b = Register("raw." + Guid.NewGuid().ToString("N"), "J", "Dash", "Busy Hands Workshop");
        Assert.True(KeyBindings.Rebind(b.Id, "Ctrl+J"));
        var page = new PageKeys();
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            _focusSelectableId = "##kiln.keys." + b.Id + ".k";
            DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            _clickButton = "kiln.keys.raw";
            DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            Assert.Null(_clickButton);
            var (_, texts) = DrawPageAt(page, screenW, screenH, scale, textScale, 0, navVisible: true);
            var s = ShellLayout.Fit(screenW, screenH, scale);
            Assert.Equal(5, ButtonPlaces.Count);
            var raw = Assert.Single(texts, t => t.Text == "# " + b.Id);
            var info = SystemSplit.Of(ShellLayout.Compute(screenW, screenH, scale, UiGameLook.Tokens).Content, s).Info;
            var under = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.X >= info.X).Max(t => t.Y) +
                        43 * UiKit.LineEm * textScale * s;
            Assert.True(raw.Y >= under - 0.5f, $"the raw ID at {raw.Y} over the heading's bottom {under}");
            Assert.True(raw.Y + 17 * UiKit.LineEm * textScale * s <= ButtonPlaces[0].Y + 0.5f, $"the raw ID at {raw.Y} runs into the buttons at {ButtonPlaces[0].Y}");
        }
        finally
        {
            _focusSelectableId = null;
            _clickButton = null;
        }
    }

    // While a cell listens the panel has three buttons with "Add a second key". They stand clear of the heading at the largest
    // sizes, and why a press was refused still shows over them (it took the room of the instruction's later lines: with the
    // third button it had none left).
    [Theory]
    [InlineData(1920f, 1080f, 1.5f, 1.0f)]
    [InlineData(1920f, 1080f, 1.5f, 1.4f)]
    [InlineData(1366f, 768f, 1.5f, 1.4f)]
    [InlineData(1280f, 720f, 1.5f, 1.4f)]
    [InlineData(1920f, 1080f, 1.0f, 1.4f)]
    public void While_a_cell_listens_the_three_buttons_fit_and_a_refused_press_is_still_said(float screenW, float screenH,
        float scale, float textScale)
    {
        var b = Register("room.listen." + Guid.NewGuid().ToString("N"), "J", "Open workshop orders", "Busy Hands Workshop");
        var page = new PageKeys();
        FakeUiTable.MenuOpen = true;
        try
        {
            page.SearchForTests("Busy Hands Workshop");
            page.StartCapture(page.Action(b.Id)!, KeyDevice.Keyboard);
            DrawPageAt(page, screenW, screenH, scale, textScale, 0);
            PressKey(PadKeys.A);  // refused: the column takes a key
            var (_, texts) = DrawPageAt(page, screenW, screenH, scale, textScale, 0);
            Assert.True(page.Capture.Armed);
            Assert.Equal(3, ButtonPlaces.Count);
            var s = ShellLayout.Fit(screenW, screenH, scale);
            var info = SystemSplit.Of(ShellLayout.Compute(screenW, screenH, scale, UiGameLook.Tokens).Content, s).Info;
            var under = texts.Where(t => t.Style == (uint)GameTextStyle.UiWindowTitle && t.X >= info.X).Max(t => t.Y) +
                        43 * UiKit.LineEm * textScale * s;
            Assert.True(ButtonPlaces[0].Y >= under - 0.5f, $"the first button at {ButtonPlaces[0].Y} over the heading's bottom {under}");
            var height = ButtonPlaces[0].Compact ? 40 : 49;
            for (var i = 1; i < ButtonPlaces.Count; i++)
            {
                var gap = (ButtonPlaces[i].Y - ButtonPlaces[i - 1].Y) / s - height;
                Assert.True(gap >= 9.9f, $"{gap:0.0} units between {ButtonPlaces[i - 1].Label} and {ButtonPlaces[i].Label}");
            }
            var why = Assert.Single(texts, t => t.X >= info.X && t.Text.StartsWith("That was", StringComparison.Ordinal));
            Assert.True(why.Y < ButtonPlaces[0].Y, $"the refusal at {why.Y}, the first button at {ButtonPlaces[0].Y}");
        }
        finally
        {
            FakeUiTable.MenuOpen = false;
        }
    }
}
