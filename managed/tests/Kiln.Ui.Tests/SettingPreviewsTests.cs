// SPDX-License-Identifier: MIT
// End-to-end tests for optional local PNG and animated PNG sprite-sheet previews in the Settings inspector (kiln#304):
// transient dropdown and tile browsing without commits, cancel/confirm, partial option fallback, stable choice matching
// after translation/reordering, mixed pointer/keyboard input with stationary cursor protection, two openable dropdowns,
// synthetic 2880x1080 6x4 24-frame 12 fps sprite sheet (frame 0, row wrap 5->6, frame 23, loop 23->0, incomplete final
// row, clipping pause, reduced motion on/off), late async discard, same-ID mod reload, malformed/missing/oversized/bomb/
// mismatched-sheet assets, package ModFiles, high scale + long translations, #315 search + #299 back history, and handle
// release on close/eviction/unload.
#pragma warning disable KILNX033

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.SettingPreviewsTests;

internal static class PngSynth
{
    /// <summary>Creates a valid 8-bit grayscale PNG with exact pixel dimensions <paramref name="width"/> x
    /// <paramref name="height"/> and valid zlib-compressed IDAT data.</summary>
    public static byte[] Create(int width, int height, byte fill = 0x40)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 0; // grayscale (1 byte/px, fast to synthesize even for 2880x1080)
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] compressed;
        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[1 + width];
                row[0] = 0; // filter None
                Array.Fill(row, fill, 1, width);
                for (var y = 0; y < height; y++) z.Write(row, 0, row.Length);
            }
            compressed = idat.ToArray();
        }
        WriteChunk(ms, "IDAT"u8, compressed);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    /// <summary>Creates a valid PNG header claiming <paramref name="width"/> x <paramref name="height"/> whose IDAT
    /// expands past <see cref="ModIcons.InflatesWithinSize"/> (a synthetic zlib bomb).</summary>
    public static byte[] CreateZlibBomb(int width, int height, int inflatedBytes)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] compressed;
        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var block = new byte[32 * 1024];
                var left = inflatedBytes;
                while (left > 0)
                {
                    var n = Math.Min(left, block.Length);
                    z.Write(block, 0, n);
                    left -= n;
                }
            }
            compressed = idat.ToArray();
        }
        WriteChunk(ms, "IDAT"u8, compressed);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);
        // CRC32 not checked by PngSize / InflatesWithinSize; fake decoder uses PngSize directly.
        Span<byte> crc = stackalloc byte[4];
        s.Write(crc);
    }
}

internal sealed class NonSeekableMemoryStream(byte[] data) : Stream
{
    private int _pos;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = Math.Min(count, data.Length - _pos);
        if (n <= 0) return 0;
        Array.Copy(data, _pos, buffer, offset, n);
        _pos += n;
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

[Collection(UiSerial.Name)]
public sealed unsafe class SettingPreviewsTests : IDisposable
{
    private sealed record DrawnImageCall(ulong Handle, float Width, float Height, float U0, float V0, float U1, float V1);

    private sealed class FakeSource(string id, string name, Func<IReadOnlyList<SettingField>> fields) : ISettingsSource
    {
        public readonly List<(string Key, object Value)> Applied = [];
        public SettingsOwner Owner() => new(id, name, SettingsOwnerKind.Mod, fields(), id);
        public bool Set(string key, object value) { Applied.Add((key, value)); return true; }
        public object? Typed(string key, string text) => double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        public IReadOnlyList<string> Notes() => [];
    }

    // ---- native fake state ----
    private static readonly Dictionary<ulong, (int W, int H, byte[] Bytes)> LiveImages = [];
    private static readonly List<ulong> FreedHandles = [];
    private static readonly List<DrawnImageCall> DrawnImages = [];
    private static readonly List<string> DrawnDividers = [];
    private static readonly List<(string Key, string Value)> DrawnValueRows = [];
    private static readonly List<string> DrawnTexts = [];
    private static readonly List<string> DrawnBadges = [];
    private static readonly List<string> DrawnTextBoxes = [];
    private static readonly List<string> DrawnItemSlots = [];
    private static ulong _nextImageHandle = 100;

    private static string? _activeDropdownId;
    private static int _activeDropdownHighlight = -1;
    private static int? _commitDropdownIndex;
    private static bool _cancelDropdown;
    private static string? _focusFieldId;
    private static string? _hoverFieldId;
    private static int _hoverTileIndex = -1;
    private static int _focusTileIndex = -1;
    private static int _clickTileIndex = -1;
    private static string? _tileRowKey;
    private static uint _lastWidgetId;
    private static uint _lastWidgetResult;
    private static float _inspectorScrollY;
    private static float _inspectorWindowH = 760f;
    private static float _inspectorWindowW = 540f;
    private static float _inspectorScrollMaxY = 400f;
    private static float _inspectorEndY;
    private static float _valueDividerY;
    private static bool _inInspector;
    private static bool _inBody;
    private static float _lastCursorY;
    private static bool _toggleRawCheck;
    private static uint _nextId = 1;
    private static readonly Dictionary<string, uint> WidgetIds = new(StringComparer.Ordinal);
    private static string _currentIdPrefix = "";

    private static uint IdOf(string s)
    {
        var full = _currentIdPrefix + "|" + s;
        if (!WidgetIds.TryGetValue(full, out var id)) WidgetIds[full] = id = _nextId++;
        return id;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ulong FakeImageLoad(ulong owner, void* ptr, nuint len)
    {
        var bytes = new byte[(int)len];
        Marshal.Copy((nint)ptr, bytes, 0, bytes.Length);
        if (ModIcons.PngSize(bytes) is not var (w, h)) return 0;
        var hdl = ++_nextImageHandle;
        LiveImages[hdl] = (w, h, bytes);
        return hdl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeImageSize(ulong h, uint* w, uint* hh)
    {
        if (!LiveImages.TryGetValue(h, out var info)) return 0;
        *w = (uint)info.W;
        *hh = (uint)info.H;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeImageFree(ulong h)
    {
        LiveImages.Remove(h);
        FreedHandles.Add(h);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakeImageEx(NativeStr id, ulong h, UiNative.ImageDraw* d)
    {
        DrawnImages.Add(new DrawnImageCall(h, d->Width, d->Height, d->U0, d->V0, d->U1, d->V1));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakePushId(NativeStr id) => _currentIdPrefix = _currentIdPrefix + "/" + id;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakePopId()
    {
        var idx = _currentIdPrefix.LastIndexOf('/');
        _currentIdPrefix = idx >= 0 ? _currentIdPrefix[..idx] : "";
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakePlace(float x0, float y0, float x1, float y1) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetState(WidgetsNative.State* s)
    {
        if (s == null) return 1;
        s->Id = _lastWidgetId;
        s->Result = _lastWidgetResult;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetInput(WidgetsNative.Input* i)
    {
        if (i == null) return 1;
        *i = new WidgetsNative.Input { Size = (uint)sizeof(WidgetsNative.Input), Glyphs = WidgetsNative.PadGlyphsXbox };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDropdownHighlight(uint widgetId)
    {
        if (_activeDropdownId is null) return -1;
        return widgetId == IdOf(_activeDropdownId) ? _activeDropdownHighlight : -1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeDropdown(NativeStr id, NativeStr label, int* index, NativeStr* choices, uint count, uint flags, NativeStr error)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        uint bits = 0;
        if (s == _focusFieldId) bits |= WidgetsNative.Focused;
        if (s == _hoverFieldId) bits |= WidgetsNative.Hovered;
        if (s == _activeDropdownId)
        {
            if (_cancelDropdown)
            {
                _cancelDropdown = false;
                _activeDropdownId = null;
                _activeDropdownHighlight = -1;
                bits |= WidgetsNative.Cancelled;
            }
            else if (_commitDropdownIndex is { } pick)
            {
                _commitDropdownIndex = null;
                _activeDropdownId = null;
                _activeDropdownHighlight = -1;
                if (pick != *index)
                {
                    *index = pick;
                    bits |= WidgetsNative.Changed;
                }
            }
            else
            {
                bits |= WidgetsNative.Active;
            }
        }
        _lastWidgetResult = bits;
        return bits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeToggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        uint bits = 0;
        if (s == _focusFieldId) bits |= WidgetsNative.Focused;
        if (s == _hoverFieldId) bits |= WidgetsNative.Hovered;
        _lastWidgetResult = bits;
        return bits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeSlider(NativeStr id, NativeStr label, float* v, float min, float max, float step, NativeStr fmt, uint flags, NativeStr err)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        uint bits = 0;
        if (s == _focusFieldId) bits |= WidgetsNative.Focused;
        if (s == _hoverFieldId) bits |= WidgetsNative.Hovered;
        _lastWidgetResult = bits;
        return bits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeCheck(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        uint bits = 0;
        if (_toggleRawCheck && s.EndsWith("##raw", StringComparison.Ordinal))
        {
            _toggleRawCheck = false;
            *v = *v == 0 ? (byte)1 : (byte)0;
            bits |= WidgetsNative.Changed;
        }
        _lastWidgetResult = bits;
        return bits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeTextBox(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr ph, uint flags, NativeStr err)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        if (_inInspector) DrawnTextBoxes.Add(s);
        _lastWidgetResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeSearch(NativeStr id, byte* buf, nuint cap, NativeStr ph, uint flags, NativeStr err)
    {
        _lastWidgetId = IdOf(id.ToString());
        _lastWidgetResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeButton(NativeStr id, NativeStr label, uint kind, float w, uint flags, NativeStr err)
    {
        _lastWidgetId = IdOf(id.ToString());
        _lastWidgetResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeItemSlot(NativeStr id, ulong img, uint rarity, uint flags, NativeStr err)
    {
        var s = id.ToString();
        _lastWidgetId = IdOf(s);
        DrawnItemSlots.Add(_currentIdPrefix + "|" + s);
        uint bits = 0;
        if (_tileRowKey is not null && _currentIdPrefix.EndsWith("/" + _tileRowKey, StringComparison.Ordinal) &&
            s.StartsWith("##t", StringComparison.Ordinal) && int.TryParse(s.AsSpan(3), out var tileIdx))
        {
            if (tileIdx == _focusTileIndex) bits |= WidgetsNative.Focused;
            if (tileIdx == _hoverTileIndex) bits |= WidgetsNative.Hovered;
            if (tileIdx == _clickTileIndex)
            {
                _clickTileIndex = -1;
                bits |= WidgetsNative.Clicked;
            }
        }
        _lastWidgetResult = bits;
        return bits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeValueRow(NativeStr k, NativeStr v, uint flags)
    {
        if (_inInspector) DrawnValueRows.Add((k.ToString(), v.ToString()));
        _lastWidgetId = 0;
        _lastWidgetResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeBadge(NativeStr text, uint tone, uint flags)
    {
        if (_inInspector) DrawnBadges.Add(text.ToString());
        _lastWidgetId = 0;
        _lastWidgetResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeDivider(NativeStr caption, NativeStr trailing)
    {
        if (_inInspector)
        {
            var cap = caption.ToString();
            DrawnDividers.Add(cap);
            if (cap.Equals(KilnText.T("settingspage.inspector.value"), StringComparison.OrdinalIgnoreCase))
                _valueDividerY = _lastCursorY;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte FakePanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakePanelEnd() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeDrawTextIn(uint layer, float x, float y, uint color, float size, float wrap, NativeStr text)
    {
        if (_inInspector) DrawnTexts.Add(text.ToString());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Zero() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailTokens(ThemeNative.Tokens* t) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeThemeText(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        if (_inInspector) DrawnTexts.Add(text.ToString());
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeThemeTextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        *w = 8f * (float)text.Len;
        *h = 18f;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeSpace(float w, float h)
    {
        if (_inInspector) _inspectorEndY = _lastCursorY;
    }

    private readonly IKilnBackend _previousBackend;
    private readonly string _previousRoot;
    private readonly string? _previousConfig;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-setting-previews-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly WidgetsNative.Table4* _widgets;
    private readonly ThemeNative.Table* _theme;
    private readonly UiNative.TableImageEx* _imageEx;
    private readonly UiDraw _ui = new();

    public SettingPreviewsTests()
    {
        _previousBackend = Backend.Current;
        _previousRoot = KilnPaths.Root;
        _previousConfig = KilnPaths.Config;

        FakeUiTable.Install();
        ref var uiBase = ref FakeUiTable.Table->Base.Base.Base;
        uiBase.ImageLoad = &FakeImageLoad;
        uiBase.ImageSize = &FakeImageSize;
        uiBase.ImageFree = &FakeImageFree;
        uiBase.PushId = &FakePushId;
        uiBase.PopId = &FakePopId;
        uiBase.Dummy = &FakeSpace;
        FakeUiTable.Table->Base.DrawTextIn = &FakeDrawTextIn;

        _imageEx = (UiNative.TableImageEx*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableImageEx));
        _imageEx->ImageEx = &FakeImageEx;

        _theme = (ThemeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _theme->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _theme->GetTokens = &FailTokens;
        _theme->Text = &FakeThemeText;
        _theme->TextSize = &FakeThemeTextSize;
        FillZeroSlots((byte*)_theme, sizeof(ThemeNative.Table));

        _widgets = (WidgetsNative.Table4*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table4));
        ref var w1 = ref _widgets->V3.V2.V1;
        w1.Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table4), Version = 1 };
        w1.Place = &FakePlace;
        w1.GetState = &FakeGetState;
        w1.GetInput = &FakeGetInput;
        w1.Button = &FakeButton;
        w1.Toggle = &FakeToggle;
        w1.Check = &FakeCheck;
        w1.Slider = &FakeSlider;
        w1.Dropdown = &FakeDropdown;
        w1.TextField = &FakeTextBox;
        w1.Search = &FakeSearch;
        w1.Divider = &FakeDivider;
        w1.ValueRow = &FakeValueRow;
        w1.Badge = &FakeBadge;
        w1.PanelBegin = &FakePanelBegin;
        w1.PanelEnd = &FakePanelEnd;
        w1.ItemSlot = &FakeItemSlot;
        _widgets->DropdownHighlight = &FakeDropdownHighlight;
        FillZeroSlots((byte*)_widgets, sizeof(WidgetsNative.Table4));

        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiNative.ImageExOverride = _imageEx;
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        ConfirmPanel.ResetForTests();

        ResetFrameState();

        var childStack = new Stack<string>();
        FakeUiTable.OnBeginChild = (id, w, h) =>
        {
            childStack.Push(id);
            if (id == "kiln.settings.inspector.in") _inInspector = true;
            if (id == "kiln.settings.body") _inBody = true;
        };
        FakeUiTable.OnEndChild = () =>
        {
            if (childStack.Count == 0) return;
            var pop = childStack.Pop();
            if (pop == "kiln.settings.inspector.in") _inInspector = false;
            if (pop == "kiln.settings.body") _inBody = false;
        };
        FakeUiTable.OnSetCursorPos = (_, y) => _lastCursorY = y;
        FakeUiTable.CustomCursor = c =>
        {
            if (_inInspector)
            {
                c.WindowX = 1280;
                c.WindowY = 154;
                c.WindowWidth = _inspectorWindowW;
                c.WindowHeight = _inspectorWindowH;
                c.ScrollY = _inspectorScrollY;
                c.ScrollMaxY = _inspectorScrollMaxY;
                c.ScreenX = 1280;
                c.ScreenY = 154 - _inspectorScrollY;
                return c;
            }
            if (_inBody)
            {
                c.WindowX = 376;
                c.WindowY = 291;
                c.WindowWidth = 860;
                c.WindowHeight = 520;
                c.AvailWidth = 860;
                c.AvailHeight = 520;
                c.ScreenX = 376;
                c.ScreenY = 291;
                return c;
            }
            c.WindowX = 356;
            c.WindowY = 154;
            c.WindowWidth = _inspectorWindowW;
            c.WindowHeight = _inspectorWindowH;
            return c;
        };

        Directory.CreateDirectory(_root);
        KilnPaths.Root = _root;
        KilnPaths.Config = Path.Combine(_root, "config");
        Directory.CreateDirectory(KilnPaths.Config);
    }

    private static void ResetFrameState()
    {
        LiveImages.Clear();
        FreedHandles.Clear();
        DrawnImages.Clear();
        DrawnDividers.Clear();
        DrawnValueRows.Clear();
        DrawnTexts.Clear();
        DrawnBadges.Clear();
        DrawnTextBoxes.Clear();
        DrawnItemSlots.Clear();
        WidgetIds.Clear();
        _nextId = 1;
        _nextImageHandle = 100;
        _activeDropdownId = null;
        _activeDropdownHighlight = -1;
        _commitDropdownIndex = null;
        _cancelDropdown = false;
        _focusFieldId = _hoverFieldId = null;
        _hoverTileIndex = _focusTileIndex = _clickTileIndex = -1;
        _tileRowKey = null;
        _lastWidgetId = 0;
        _lastWidgetResult = 0;
        _inspectorScrollY = 0f;
        _inspectorWindowH = 760f;
        _inspectorWindowW = 540f;
        _inspectorScrollMaxY = 400f;
        _inspectorEndY = 0f;
        _valueDividerY = 0f;
        _inInspector = _inBody = false;
        _lastCursorY = 0f;
        _toggleRawCheck = false;
        _currentIdPrefix = "";
    }

    private static void FillZeroSlots(byte* table, int totalBytes)
    {
        var slots = (nint*)(table + sizeof(ServiceHeader));
        var count = (totalBytes - sizeof(ServiceHeader)) / sizeof(nint);
        for (var i = 0; i < count; i++)
            if (slots[i] == 0) slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
    }

    public void Dispose()
    {
        UiNative.ImageExOverride = null;
        ConfirmPanel.ResetForTests();
        SettingItems.Reset();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = _previousConfig!;
        Backend.Current = _previousBackend;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_widgets);
        NativeMemory.Free(_theme);
        NativeMemory.Free(_imageEx);
        try { Directory.Delete(_root, true); } catch { }
    }

    private static UiTokens MakeTokens(bool reducedMotion = false, float textScale = 1f)
    {
        var raw = MemoryMarshal.Read<ThemeNative.Tokens>(UiGameLook.Tokens.Bytes);
        raw.Flags = reducedMotion ? (raw.Flags | 1u) : (raw.Flags & ~1u);
        raw.TextScale = textScale;
        return new UiTokens(in raw);
    }

    private (ModContext Mod, SettingPreviewOwner Owner, string Dir, List<string> Warnings) MakeFolderMod(string id, string folderName)
    {
        var dir = Path.Combine(_root, folderName);
        Directory.CreateDirectory(Path.Combine(dir, "previews"));
        var warnings = new List<string>();
        var mod = new ModContext(new ModInfo(id, id, "1.0.0", dir), new Logger(1), dir);
        var owner = new SettingPreviewOwner(mod, id, mod.Files, msg => warnings.Add(msg));
        return (mod, owner, dir, warnings);
    }

    private void DrawPageFrame(PageSettings page, ShellPageContext ctx, double nowMs, float scale = 1f)
    {
        DrawnImages.Clear();
        DrawnDividers.Clear();
        DrawnValueRows.Clear();
        DrawnTexts.Clear();
        DrawnBadges.Clear();
        DrawnTextBoxes.Clear();
        DrawnItemSlots.Clear();
        _ui.Frame.Number++;
        ctx.NowMs = nowMs;
        ctx.Scale = scale;
        page.Draw(_ui, ctx);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("timed out waiting for preview load");
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void Dropdown_browse_previews_choices_without_saving_cancels_cleanly_and_commits_only_on_confirm()
    {
        var (_, owner, dir, warnings) = MakeFolderMod("worst-map", "mod-border");
        File.WriteAllBytes(Path.Combine(dir, "previews", "border-solid.png"), PngSynth.Create(160, 90, 0x11));
        File.WriteAllBytes(Path.Combine(dir, "previews", "border-dotted.png"), PngSynth.Create(160, 90, 0x22));
        File.WriteAllBytes(Path.Combine(dir, "previews", "border-default.png"), PngSynth.Create(160, 90, 0x33));

        var borderField = new SettingField
        {
            Key = "worst-map/borderStyle",
            Label = "Border style",
            Description = "How region borders appear on the map.",
            Kind = SettingControl.Choice,
            Value = "Solid",
            Default = "Solid",
            PreviewOwner = owner,
            Choices =
            [
                new("Solid", "Solid") { Preview = new ConfigPreview("previews/border-solid.png") },
                new("Dotted", "Dotted") { Preview = new ConfigPreview("previews/border-dotted.png") },
                new("None", "None"),
            ],
        };
        var fallbackField = new SettingField
        {
            Key = "worst-map/borderWithFallback",
            Label = "Fallback border",
            Description = "Untagged choice inherits setting preview.",
            Kind = SettingControl.Choice,
            Value = "None",
            Default = "None",
            Preview = new ConfigPreview("previews/border-default.png"),
            PreviewOwner = owner,
            Choices =
            [
                new("Solid", "Solid") { Preview = new ConfigPreview("previews/border-solid.png") },
                new("None", "None"),
            ],
        };

        var src = new FakeSource("worst-map", "Worst Map Mod", () => [borderField, fallbackField]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "worst-map" ? src : null };
        Assert.True(page.Open("owner:worst-map", ctx));

        // Initial closed state shows Solid preview without edits
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var solidHandle = DrawnImages[0].Handle;
        Assert.Equal(0, page.Target.Revision);
        Assert.False(page.Editor.History.CanUndo("worst-map"));

        // Open dropdown and highlight Dotted (1): preview switches to Dotted, zero saves/commits/undo steps
        _activeDropdownId = "##" + borderField.Key;
        _activeDropdownHighlight = 1;
        WaitUntil(() => { DrawPageFrame(page, ctx, 120); return DrawnImages.Count == 1 && DrawnImages[0].Handle != solidHandle; });
        var dottedHandle = DrawnImages[0].Handle;
        Assert.Equal("Dotted", page.HighlightedChoice);
        Assert.Equal("Solid", page.Editor.Shown("worst-map", borderField));
        Assert.Equal(0, page.Target.Revision);
        Assert.False(page.Editor.History.CanUndo("worst-map"));

        // Highlight None (2, no choice image and no field fallback): no preview drawn (never keeps Dotted)
        _activeDropdownHighlight = 2;
        DrawPageFrame(page, ctx, 140);
        Assert.Empty(DrawnImages);
        Assert.Equal(0, page.Target.Revision);

        // Cancel dropdown (Esc / outside click): value stays Solid, preview returns to Solid immediately
        _cancelDropdown = true;
        DrawPageFrame(page, ctx, 160);
        Assert.Null(page.HighlightedChoice);
        Assert.Single(DrawnImages);
        Assert.Equal(solidHandle, DrawnImages[0].Handle);
        Assert.Equal("Solid", page.Editor.Shown("worst-map", borderField));
        Assert.Equal(0, page.Target.Revision);

        // Reopen, browse Dotted, then confirm: exactly one edit committed, preview stays Dotted
        _activeDropdownId = "##" + borderField.Key;
        _activeDropdownHighlight = 1;
        DrawPageFrame(page, ctx, 180);
        Assert.Equal(dottedHandle, DrawnImages[0].Handle);
        _commitDropdownIndex = 1;
        DrawPageFrame(page, ctx, 200);
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(1, page.Target.Revision);
        Assert.True(page.Editor.History.CanUndo("worst-map"));
        // Simulate external live config update reflecting the committed value after refresh interval
        borderField = borderField with { Value = "Dotted" };
        DrawPageFrame(page, ctx, 200 + PageSettings.FormRefreshMs);
        Assert.Equal("Dotted", page.Editor.Shown("worst-map", borderField));
        Assert.Single(DrawnImages);
        Assert.Equal(dottedHandle, DrawnImages[0].Handle);

        // Field with fallback preview: untagged choice None inherits field's border-default.png
        _focusFieldId = "##" + fallbackField.Key;
        WaitUntil(() => { DrawPageFrame(page, ctx, 500); return DrawnImages.Count == 1 && DrawnImages[0].Handle != solidHandle && DrawnImages[0].Handle != dottedHandle; });
        Assert.Equal(fallbackField.Key, page.Inspected);
        Assert.Empty(warnings);

        // Closing releases all handles cleanly
        page.Hidden();
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Choice_matching_uses_stable_value_after_translation_and_reordering()
    {
        var field = new SettingField
        {
            Key = "mod/border",
            Label = "Rahmenstil",
            Kind = SettingControl.Choice,
            Value = "Dotted",
            Preview = new ConfigPreview("previews/fallback.png"),
            Choices =
            [
                // Reordered and translated labels; Value stays stable enum name
                new("None", "Kein Rahmen"),
                new("Dotted", "Gepunktete Linie") { Preview = new ConfigPreview("previews/dotted.png") },
                new("Solid", "Durchgehende Linie") { Preview = new ConfigPreview("previews/solid.png") },
            ],
        };

        Assert.Equal("previews/dotted.png", SettingPreviewResolver.Resolve(field, "dotted")?.Path);
        Assert.Equal("previews/solid.png", SettingPreviewResolver.Resolve(field, "Dotted", "SOLID")?.Path);
        Assert.Equal("previews/fallback.png", SettingPreviewResolver.Resolve(field, "Dotted", "None")?.Path);
    }

    [Fact]
    public void Two_openable_dropdowns_keep_inspector_pinned_while_popup_overlaps_other_rows()
    {
        var (_, owner, dir, _) = MakeFolderMod("two-dd", "mod-two-dd");
        File.WriteAllBytes(Path.Combine(dir, "previews", "a1.png"), PngSynth.Create(64, 64, 0x10));
        File.WriteAllBytes(Path.Combine(dir, "previews", "a2.png"), PngSynth.Create(64, 64, 0x20));
        File.WriteAllBytes(Path.Combine(dir, "previews", "b1.png"), PngSynth.Create(64, 64, 0x30));
        File.WriteAllBytes(Path.Combine(dir, "previews", "b2.png"), PngSynth.Create(64, 64, 0x40));

        var f1 = new SettingField
        {
            Key = "two-dd/first", Label = "First", Kind = SettingControl.Choice, Value = "A1", PreviewOwner = owner,
            Choices = [new("A1", "A1") { Preview = new("previews/a1.png") }, new("A2", "A2") { Preview = new("previews/a2.png") }],
        };
        var f2 = new SettingField
        {
            Key = "two-dd/second", Label = "Second", Kind = SettingControl.Choice, Value = "B1", PreviewOwner = owner,
            Choices = [new("B1", "B1") { Preview = new("previews/b1.png") }, new("B2", "B2") { Preview = new("previews/b2.png") }],
        };

        var src = new FakeSource("two-dd", "Two Dropdowns", () => [f1, f2]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "two-dd" ? src : null };
        Assert.True(page.Open("owner:two-dd", ctx));

        // Open first dropdown while pointer hovers over second row (popup overlaps row 2)
        _activeDropdownId = "##" + f1.Key;
        _activeDropdownHighlight = 1;
        _hoverFieldId = "##" + f2.Key;
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var a2Handle = DrawnImages[0].Handle;
        Assert.Equal(f1.Key, page.Inspected);
        Assert.Equal("A2", page.HighlightedChoice);

        // Close first, open second dropdown and highlight B2
        _cancelDropdown = true;
        DrawPageFrame(page, ctx, 120);
        _hoverFieldId = null;
        _activeDropdownId = "##" + f2.Key;
        _activeDropdownHighlight = 1;
        WaitUntil(() => { DrawPageFrame(page, ctx, 140); return DrawnImages.Count == 1 && DrawnImages[0].Handle != a2Handle; });
        Assert.Equal(f2.Key, page.Inspected);
        Assert.Equal("B2", page.HighlightedChoice);
        page.Hidden();
    }

    [Fact]
    public void Swatch_and_item_tile_choices_preview_with_mixed_input_and_stationary_cursor_protection()
    {
        // Unit checks for SettingPreviewTileBrowse
        var browse = new SettingPreviewTileBrowse();
        Assert.Equal(-1, browse.Step("k", hovered: 2, focused: -1, pointerMoved: false, count: 3)); // stationary cursor ignored on entry
        Assert.Equal(0, browse.Step("k", hovered: 2, focused: 0, pointerMoved: false, count: 3));  // focus wins
        Assert.Equal(1, browse.Step("k", hovered: 2, focused: 1, pointerMoved: false, count: 3));  // focus move beats stationary hover
        Assert.Equal(2, browse.Step("k", hovered: 2, focused: 1, pointerMoved: true, count: 3));   // intentional pointer move takes over
        Assert.Equal(2, browse.Step("k", hovered: 2, focused: 1, pointerMoved: false, count: 3));  // holds hover
        Assert.Equal(0, browse.Step("k", hovered: 2, focused: 0, pointerMoved: false, count: 3));  // keyboard focus retakes over stationary cursor
        Assert.Equal(2, browse.Step("k", hovered: 2, focused: 0, pointerMoved: true, count: 3));
        Assert.Equal(0, browse.Step("k", hovered: -1, focused: 0, pointerMoved: true, count: 3));  // leaving tiles falls back to focus

        // Full PageSettings check with Swatches visual picker + per-choice previews
        var (_, owner, dir, _) = MakeFolderMod("tiles-mod", "mod-tiles");
        File.WriteAllBytes(Path.Combine(dir, "previews", "gold.png"), PngSynth.Create(64, 64, 0x51));
        File.WriteAllBytes(Path.Combine(dir, "previews", "frost.png"), PngSynth.Create(64, 64, 0x52));
        File.WriteAllBytes(Path.Combine(dir, "previews", "heather.png"), PngSynth.Create(64, 64, 0x53));

        var swatchField = new SettingField
        {
            Key = "tiles-mod/colour",
            Label = "Compass colour",
            Kind = SettingControl.Choice,
            Visual = SettingVisual.Swatches,
            Value = "Gold",
            Default = "Gold",
            PreviewOwner = owner,
            Choices =
            [
                new("Gold", "Gold") { Swatch = new Color(0xF5, 0xC5, 0x58), Preview = new("previews/gold.png") },
                new("Frost", "Frost") { Swatch = new Color(0x93, 0xCD, 0xDB), Preview = new("previews/frost.png") },
                new("Heather", "Heather") { Swatch = new Color(0xBE, 0x9C, 0xDB), Preview = new("previews/heather.png") },
            ],
        };
        var src = new FakeSource("tiles-mod", "Tiles Mod", () => [swatchField]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "tiles-mod" ? src : null };
        Assert.True(page.Open("owner:tiles-mod", ctx));

        // Focus tile 1 (Frost) while stationary pointer sits over tile 2 (Heather): Frost wins!
        _tileRowKey = swatchField.Key;
        _focusTileIndex = 1;
        _hoverTileIndex = 2;
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        Assert.Equal(3, DrawnItemSlots.Count); // swatch tiles still drawn
        Assert.Equal("Frost", page.HighlightedChoice);
        Assert.Equal("Gold", page.Editor.Shown("tiles-mod", swatchField)); // not committed

        // Click tile 2 (Heather) commits choice and clears transient highlight
        _clickTileIndex = 2;
        _focusTileIndex = -1;
        _hoverTileIndex = -1;
        DrawPageFrame(page, ctx, 120);
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(1, page.Target.Revision);
        Assert.True(page.Editor.History.CanUndo("tiles-mod"));
        page.Hidden();
    }

    [Fact]
    public void The_details_draw_kilns_own_line_below_the_description()
    {
        var field = new SettingField
        {
            Key = "horse/camera", Label = "Camera", Description = "About it.", Kind = SettingControl.Toggle, Value = true, Default = true,
        };
        List<string> Drawn(SettingField f)
        {
            var nav = new ShellNav();
            nav.Open(ShellSection.Settings);
            var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
            DrawnTexts.Clear();
            new SettingsInspector().Draw(_ui, ctx, MakeTokens(), new SettingsOwner("horse", "Horse", SettingsOwnerKind.Mod, [f], "horse"), f,
                true, (_, _) => { }, (_, _) => null, 540, 760);
            return [.. DrawnTexts];
        }
        var plain = Drawn(field);
        var marked = Drawn(field with { Note = "Read there." });
        Assert.DoesNotContain("Read there.", plain);
        Assert.Equal(marked.IndexOf("About it.") + 1, marked.IndexOf("Read there."));
        Assert.Contains("About it.", marked);
        Assert.Equal(plain, marked.Where(x => x != "Read there."));
    }

    [Fact]
    public void Sprite_sheet_2880x1080_6x4_24frames_12fps_row_wraps_loops_pauses_when_clipped_and_respects_reduced_motion()
    {
        var (_, owner, dir, warnings) = MakeFolderMod("worst-map-anim", "mod-anim");
        // Greeneye0's exact spec: 2880x1080 PNG, 6x4 grid of 480x270 frames, 24 frames at 12 fps (2.0 s loop)
        File.WriteAllBytes(Path.Combine(dir, "previews", "stacked-pins.png"), PngSynth.Create(2880, 1080, 0x77));

        var pinsField = new SettingField
        {
            Key = "worst-map/stackedPins",
            Label = "Stacked pins",
            Description = "Animates stacked pins expanding.",
            Kind = SettingControl.Toggle,
            Value = true,
            Default = true,
            Preview = new ConfigPreview("previews/stacked-pins.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 24, FramesPerSecond = 12 },
            PreviewOwner = owner,
        };
        var ownerModel = new SettingsOwner("worst-map", "Worst Map Mod", SettingsOwnerKind.Mod, [pinsField], "worst-map");
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var inspector = new SettingsInspector();

        void DrawInspector(double nowMs, bool reducedMotion = false, float scrollY = 0f)
        {
            DrawnImages.Clear();
            _inspectorScrollY = scrollY;
            ctx.NowMs = nowMs;
            var tokens = MakeTokens(reducedMotion: reducedMotion);
            inspector.Draw(_ui, ctx, tokens, ownerModel, pinsField, true, (_, _) => { }, (_, _) => null, 540, 760);
        }

        // Wait for async load and verify frame 0 at t = 1000 ms
        WaitUntil(() => { DrawInspector(1000); return DrawnImages.Count == 1; });
        AssertUv(DrawnImages[0], 0f / 6f, 0f / 4f, 1f / 6f, 1f / 4f);
        // Preserves 480:270 (16:9) aspect ratio without distortion
        Assert.Equal(480f / 270f, DrawnImages[0].Width / DrawnImages[0].Height, 3);

        // Frame 5 (last frame of row 0): +417 ms -> col 5, row 0
        DrawInspector(1417);
        AssertUv(DrawnImages[0], 5f / 6f, 0f / 4f, 6f / 6f, 1f / 4f);

        // Frame 6 (row wrap 5 -> 6): +500 ms -> col 0, row 1
        DrawInspector(1500);
        AssertUv(DrawnImages[0], 0f / 6f, 1f / 4f, 1f / 6f, 2f / 4f);

        // Frame 23 (last frame of row 3): +1917 ms -> col 5, row 3
        DrawInspector(2917);
        AssertUv(DrawnImages[0], 5f / 6f, 3f / 4f, 6f / 6f, 4f / 4f);

        // Loop 23 -> 0: +2000 ms -> col 0, row 0
        DrawInspector(3000);
        AssertUv(DrawnImages[0], 0f / 6f, 0f / 4f, 1f / 6f, 1f / 4f);

        // Advance to frame 6 (+500 ms = 3500), then scroll preview completely off-screen (scrollY = 900)
        DrawInspector(3500);
        AssertUv(DrawnImages[0], 0f / 6f, 1f / 4f, 1f / 6f, 2f / 4f);
        DrawInspector(4500, scrollY: 900f); // clipped for 1000 ms: paused on frame 6
        AssertUv(DrawnImages[0], 0f / 6f, 1f / 4f, 1f / 6f, 2f / 4f);
        DrawInspector(4600, scrollY: 0f);   // scrolled back into view: resumes cleanly from frame 6 (no 1000 ms jump!)
        AssertUv(DrawnImages[0], 0f / 6f, 1f / 4f, 1f / 6f, 2f / 4f);
        DrawInspector(4684, scrollY: 0f);   // +84 ms later -> frame 7 (col 1, row 1)
        AssertUv(DrawnImages[0], 1f / 6f, 1f / 4f, 2f / 6f, 2f / 4f);

        // Reduced motion enabled mid-playback: immediately locks to frame 0
        DrawInspector(4800, reducedMotion: true);
        AssertUv(DrawnImages[0], 0f / 6f, 0f / 4f, 1f / 6f, 1f / 4f);
        DrawInspector(5500, reducedMotion: true);
        AssertUv(DrawnImages[0], 0f / 6f, 0f / 4f, 1f / 6f, 1f / 4f);

        // Reduced motion disabled mid-playback: resumes smoothly from frame 0 with no jump
        DrawInspector(5600, reducedMotion: false);
        AssertUv(DrawnImages[0], 0f / 6f, 0f / 4f, 1f / 6f, 1f / 4f);
        DrawInspector(6100, reducedMotion: false); // +500 ms -> frame 6
        AssertUv(DrawnImages[0], 0f / 6f, 1f / 4f, 1f / 6f, 2f / 4f);

        // Incomplete final row: 6x4 sheet with FrameCount = 20 @ 10 fps skips cells 20..23 and wraps 19 -> 0
        var partial = new ConfigPreview("previews/stacked-pins.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 20, FramesPerSecond = 10 };
        Assert.True(SettingPreviewSheet.TryCreate(partial, 2880, 1080, out var partialSheet, out _));
        var pb = new SettingPreviewPlayback();
        Assert.Equal(0, pb.Frame(owner, "p", partial, partialSheet, 0, true, false));
        Assert.Equal(19, pb.Frame(owner, "p", partial, partialSheet, 1900, true, false));
        var uv19 = partialSheet.FrameUv(19); // col = 1, row = 3
        Assert.Equal(1f / 6f, uv19.U0, 4);
        Assert.Equal(3f / 4f, uv19.V0, 4);
        Assert.Equal(0, pb.Frame(owner, "p", partial, partialSheet, 2000, true, false)); // skips cells 20..23

        Assert.Empty(warnings);
        inspector.ReleasePreviews();
        Assert.Equal(0, inspector.Previews.ActiveHandleCount);
        Assert.Empty(LiveImages);
    }

    private static void AssertUv(DrawnImageCall call, float u0, float v0, float u1, float v1)
    {
        Assert.Equal(u0, call.U0, 4);
        Assert.Equal(v0, call.V0, 4);
        Assert.Equal(u1, call.U1, 4);
        Assert.Equal(v1, call.V1, 4);
    }

    [Fact]
    public void Loading_never_shows_previous_choice_late_async_load_is_discarded_and_LRU_evicts_cleanly()
    {
        var (_, ownerA, dirA, _) = MakeFolderMod("mod-a", "mod-a");
        var (_, ownerB, dirB, _) = MakeFolderMod("mod-b", "mod-b");
        for (var i = 0; i < 20; i++)
            File.WriteAllBytes(Path.Combine(dirA, "previews", $"p{i}.png"), PngSynth.Create(64, 64, (byte)(i + 1)));
        File.WriteAllBytes(Path.Combine(dirB, "previews", "b.png"), PngSynth.Create(64, 64, 0x99));

        var queue = new Queue<Action>();
        var decoded = 0;
        var freed = new List<ulong>();
        ulong next = 500;
        var cache = new SettingPreviewCache(
            decode: bytes =>
            {
                decoded++;
                var (w, h) = ModIcons.PngSize(bytes)!.Value;
                return new UiImage { Handle = ++next, Width = w, Height = h, KilnOwned = true };
            },
            release: img => { freed.Add(img.Handle); img.Handle = 0; },
            schedule: work => queue.Enqueue(work),
            register: false);

        // Start loading p0 (still pending): TryGet returns false
        var p0 = new ConfigPreview("previews/p0.png");
        var p1 = new ConfigPreview("previews/p1.png");
        Assert.False(cache.TryGet(ownerA, "border", p0, out _));
        Assert.Equal(1, cache.InFlightCount);
        queue.Dequeue()();
        Assert.True(cache.TryGet(ownerA, "border", p0, out var ready0));
        var h0 = ready0.Image.Handle;
        Assert.Equal(1, decoded);

        // Switch to p1 while p1 is loading: MUST return false (never return p0's image!)
        Assert.False(cache.TryGet(ownerA, "border", p1, out _));
        Assert.Equal(1, cache.InFlightCount);

        // Switch to ownerB BEFORE p1 finishes, then pump p1's worker: stale p1 is discarded without uploading!
        cache.ReleaseAll();
        Assert.Single(freed, h0);
        Assert.Equal(0, cache.ActiveHandleCount);
        queue.Dequeue()(); // stale p1 finishes after owner switch
        Assert.Equal(1, decoded); // never uploaded!
        Assert.Equal(0, cache.ActiveHandleCount);

        // Bounded MaxInFlight (2) and LRU eviction past MaxCachedImages (16)
        for (var i = 0; i < 18; i++)
        {
            var pi = new ConfigPreview($"previews/p{i}.png");
            Assert.False(cache.TryGet(ownerA, "f", pi, out _));
            queue.Dequeue()();
            Assert.True(cache.TryGet(ownerA, "f", pi, out _));
        }
        Assert.Equal(SettingPreviewCache.MaxCachedImages, cache.ActiveHandleCount);
        Assert.True(freed.Count >= 3); // ready0 + 2 LRU evictions

        cache.ReleaseAll();
        Assert.Equal(0, cache.ActiveHandleCount);
        Assert.Equal(decoded, freed.Count); // every single decoded handle freed
    }

    [Fact]
    public void Same_id_mod_reload_frees_old_handles_and_loads_fresh_assets_without_stale_cache()
    {
        var (mod1, owner1, dir, warnings1) = MakeFolderMod("reload-mod", "mod-reload");
        var assetPath = Path.Combine(dir, "previews", "map.png");
        File.WriteAllBytes(assetPath, PngSynth.Create(64, 64, 0x10));

        var cache = new SettingPreviewCache(schedule: work => work()); // synchronous for deterministic reload check
        var preview = new ConfigPreview("previews/map.png");
        var missingInitially = new ConfigPreview("previews/added-in-v2.png");

        // v1: loads 64x64 map.png, and added-in-v2.png fails once
        Assert.False(cache.TryGet(owner1, "map", preview, out _));
        Assert.True(cache.TryGet(owner1, "map", preview, out var r1));
        Assert.Equal((64, 64), (r1.Image.Width, r1.Image.Height));
        var oldHandle = r1.Image.Handle;
        Assert.False(cache.TryGet(owner1, "v2", missingInitially, out _));
        Assert.Single(warnings1);

        // Hot-reload same mod ID: UiEngine.Retire(mod1) frees old handle and clears failure memory
        UiEngine.Retire(mod1);
        Assert.Equal(0, cache.ActiveHandleCount);
        Assert.Contains(oldHandle, FreedHandles);

        // Replace map.png with 128x64 and add added-in-v2.png under a fresh ModContext with the SAME mod ID
        File.WriteAllBytes(assetPath, PngSynth.Create(128, 64, 0x20));
        File.WriteAllBytes(Path.Combine(dir, "previews", "added-in-v2.png"), PngSynth.Create(96, 48, 0x30));
        var warnings2 = new List<string>();
        var mod2 = new ModContext(new ModInfo("reload-mod", "reload-mod", "1.1.0", dir), new Logger(2), dir);
        var owner2 = new SettingPreviewOwner(mod2, "reload-mod", mod2.Files, msg => warnings2.Add(msg));

        Assert.False(cache.TryGet(owner2, "map", preview, out _));
        Assert.True(cache.TryGet(owner2, "map", preview, out var r2));
        Assert.NotEqual(oldHandle, r2.Image.Handle);
        Assert.Equal((128, 64), (r2.Image.Width, r2.Image.Height));

        Assert.False(cache.TryGet(owner2, "v2", missingInitially, out _));
        Assert.True(cache.TryGet(owner2, "v2", missingInitially, out var r3));
        Assert.Equal((96, 48), (r3.Image.Width, r3.Image.Height));
        Assert.Empty(warnings2);

        UiEngine.Retire(mod2);
        Assert.Equal(0, cache.ActiveHandleCount);
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Malformed_missing_corrupt_oversized_zlib_bomb_and_mismatched_sheet_assets_fail_once_with_unchanged_layout()
    {
        var (_, owner, dir, warnings) = MakeFolderMod("bad-assets", "mod-bad-assets");
        File.WriteAllBytes(Path.Combine(dir, "previews", "corrupt.png"), "not a real png file at all!"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "previews", "oversized.png"), PngSynth.Create(4097, 32));
        File.WriteAllBytes(Path.Combine(dir, "previews", "bomb.png"), PngSynth.CreateZlibBomb(8, 8, 256 * 1024));
        File.WriteAllBytes(Path.Combine(dir, "previews", "small.png"), PngSynth.Create(128, 64));

        var cache = new SettingPreviewCache(schedule: work => work(), register: false);
        var cases = new (string Key, ConfigPreview Preview)[]
        {
            ("missing", new("previews/missing.png")),
            ("corrupt", new("previews/corrupt.png")),
            ("oversized", new("previews/oversized.png")),
            ("bomb", new("previews/bomb.png")),
            ("badSheet", new("previews/small.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 24, FramesPerSecond = 12 }),
            ("traversal", new("../escape.png")),
        };

        foreach (var (key, preview) in cases)
        {
            var before = warnings.Count;
            // Call multiple frames: must fail cleanly with zero handles and EXACTLY ONE diagnostic
            for (var frame = 0; frame < 5; frame++)
                Assert.False(cache.TryGet(owner, key, preview, out _));
            Assert.Equal(before + 1, warnings.Count);
        }
        Assert.Equal(0, cache.ActiveHandleCount);
        Assert.Empty(LiveImages);

        // Inspector layout for a failed preview matches an untagged setting exactly
        var inspector = new SettingsInspector(cache);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var untagged = new SettingField { Key = "u", Label = "Region names", Description = "Show region names.", Kind = SettingControl.Toggle, Value = true };
        var broken = untagged with { Key = "missing", Preview = new ConfigPreview("previews/missing.png"), PreviewOwner = owner };
        var ownerModel = new SettingsOwner("bad-assets", "Bad Assets", SettingsOwnerKind.Mod, [untagged, broken], "bad-assets");

        inspector.Draw(_ui, ctx, UiGameLook.Tokens, ownerModel, untagged, true, (_, _) => { }, (_, _) => null, 540, 760);
        var untaggedValueY = _valueDividerY;
        var untaggedEndY = _inspectorEndY;

        DrawnImages.Clear();
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, ownerModel, broken, true, (_, _) => { }, (_, _) => null, 540, 760);
        Assert.Empty(DrawnImages);
        Assert.Equal(untaggedValueY, _valueDividerY);
        Assert.Equal(untaggedEndY, _inspectorEndY);
    }

    [Fact]
    public void Package_ModFiles_loads_non_seekable_preview_streams()
    {
        var png = PngSynth.Create(120, 60, 0x33);
        var files = new ModFiles("", "pkg-mod",
            open: p => p == "previews/pkg.png" ? new NonSeekableMemoryStream(png) : throw new FileNotFoundException(p),
            exists: p => p == "previews/pkg.png",
            names: () => ["previews/pkg.png"]);
        var owner = new SettingPreviewOwner(null, "pkg-mod", files);
        var cache = new SettingPreviewCache(schedule: work => work(), register: false);
        var preview = new ConfigPreview("previews/pkg.png");

        Assert.False(cache.TryGet(owner, "pkg", preview, out _));
        Assert.True(cache.TryGet(owner, "pkg", preview, out var ready));
        Assert.Equal((120, 60), (ready.Image.Width, ready.Image.Height));
        cache.ReleaseAll();
        Assert.Equal(0, cache.ActiveHandleCount);
    }

    [Fact]
    public void High_scale_and_long_translations_keep_all_inspector_sections_reachable_and_bounded()
    {
        var (_, owner, dir, _) = MakeFolderMod("scale-mod", "mod-scale");
        File.WriteAllBytes(Path.Combine(dir, "previews", "wide.png"), PngSynth.Create(960, 540, 0x44));

        var field = new SettingField
        {
            Key = "scale-mod/radius",
            Label = "Sehr lange übersetzte Einstellungsbezeichnung für Kartenbereich",
            Description = "Eine ausführliche Beschreibung auf Deutsch, die mehrere Zeilen im Detailbereich beansprucht, um sicherzustellen, dass Vorschau und Details zusammen funktionieren.",
            Kind = SettingControl.Slider,
            Value = 180.0,
            Default = 160.0,
            Active = 160.0,
            RequiresRestart = true,
            Min = 40,
            Max = 240,
            Step = 10,
            SoftMax = true,
            Error = "Last value was refused.",
            RawId = "scale-mod · map.trackingRadius",
            Preview = new ConfigPreview("previews/wide.png"),
            PreviewOwner = owner,
        };
        var ownerModel = new SettingsOwner("scale-mod", "Scale Mod", SettingsOwnerKind.Mod, [field], "scale-mod");
        var cache = new SettingPreviewCache(schedule: work => work(), register: false);
        var inspector = new SettingsInspector(cache);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1.5f, Content = new PageRect(356, 154, 1492, 804) };
        var tokens = MakeTokens(textScale: 1.35f);

        // Trigger load, then enable "# Show raw ID" and draw again
        _inspectorWindowW = 460f;
        _inspectorWindowH = 540f;
        inspector.Draw(_ui, ctx, tokens, ownerModel, field, 180.0, (_, _) => { }, (_, _) => null, 460 / 1.5f, 540 / 1.5f);
        DrawnImages.Clear();
        DrawnDividers.Clear();
        DrawnValueRows.Clear();
        DrawnBadges.Clear();
        DrawnTextBoxes.Clear();
        DrawnTexts.Clear();
        _toggleRawCheck = true;
        inspector.Draw(_ui, ctx, tokens, ownerModel, field, 180.0, (_, _) => { }, (_, _) => null, 460 / 1.5f, 540 / 1.5f);

        Assert.Single(DrawnImages);
        var img = DrawnImages[0];
        Assert.Equal(960f / 540f, img.Width / img.Height, 3);  // exact aspect ratio
        Assert.True(img.Width <= _inspectorWindowW);           // fits inspector width
        Assert.Contains(KilnText.T("settingspage.inspector.value"), DrawnDividers);
        Assert.Contains(KilnText.T("settingspage.inspector.scope"), DrawnDividers);
        Assert.NotEmpty(DrawnValueRows);
        Assert.Contains(KilnText.T("settingspage.marker.restart"), DrawnBadges);
        Assert.Contains("##exact", DrawnTextBoxes);
        Assert.Contains(DrawnTexts, t => t.Contains("Last value was refused", StringComparison.Ordinal));
        Assert.Contains(DrawnTexts, t => t.Contains("scale-mod · map.trackingRadius", StringComparison.Ordinal));
        Assert.True(_inspectorEndY > _valueDividerY);          // scroll extent includes preview and every section below it

        cache.ReleaseAll();
        Assert.Empty(LiveImages);
    }

    // kiln#340 (Greeneye): an 804 x 420 preview under a toggle's three-line description in a panel 540 wide at scale 1 (a
    // column 470 wide, 456 less the scroll bar's gutter), 900 tall: the width limits the preview, not the height cap.
    private (SettingsInspector Inspector, SettingsOwner Owner, SettingField Field, ShellPageContext Ctx, SettingPreviewCache Cache) AerialMap340()
    {
        var (_, owner, dir, _) = MakeFolderMod("worst-map", "mod-340");
        File.WriteAllBytes(Path.Combine(dir, "previews", "aerial.png"), PngSynth.Create(804, 420, 0x34));
        var field = new SettingField
        {
            Key = "worst-map/aerialMap",
            Label = "Aerial map",
            Description = "Use aerial photos for the world map and minimap. Requires The Worst Map Mod 1.3.73 or newer in a world. Dungeon maps keep their own artwork.",
            Kind = SettingControl.Toggle,
            Value = true,
            Default = false,
            Preview = new ConfigPreview("previews/aerial.png"),
            PreviewOwner = owner,
        };
        var ownerModel = new SettingsOwner("worst-map", "Worst Map Mod", SettingsOwnerKind.Mod, [field], "worst-map");
        var cache = new SettingPreviewCache(schedule: work => work(), register: false);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1f, Content = new PageRect(356, 154, 1492, 804) };
        _inspectorWindowW = 540f;
        _inspectorWindowH = 900f;
        var inspector = new SettingsInspector(cache);
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, ownerModel, field, true, (_, _) => { }, (_, _) => null, 540f, 900f);  // loads it
        return (inspector, ownerModel, field, ctx, cache);
    }

    // One frame of the inspector given last frame's scroll range: the preview drawn and the content's height (End(): the
    // cursor at the content's end, then a 1-unit item).
    private (DrawnImageCall Image, float ContentHeight) InspectorFrame(SettingsInspector inspector, ShellPageContext ctx,
        SettingsOwner owner, SettingField field, float scrollMaxY)
    {
        DrawnImages.Clear();
        _inspectorScrollMaxY = scrollMaxY;
        _inspectorEndY = 0f;
        _ui.Frame.Number++;
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, owner, field, true, (_, _) => { }, (_, _) => null, _inspectorWindowW, _inspectorWindowH);
        Assert.Single(DrawnImages);
        return (DrawnImages[0], _inspectorEndY + 1f);
    }

    [Fact]
    public void Preview_340_keeps_its_size_whether_or_not_the_inspector_scrolls()
    {
        var (inspector, owner, field, ctx, cache) = AerialMap340();

        var still = InspectorFrame(inspector, ctx, owner, field, scrollMaxY: 0f);
        var scrolled = InspectorFrame(inspector, ctx, owner, field, scrollMaxY: 5f);

        // fitted to the column less the scroll bar's gutter (540 - 2 x 35 - 14) either way; the height cap (280) not reached
        Assert.Equal(456f, still.Image.Width, 3);
        Assert.Equal(456f * 420f / 804f, still.Image.Height, 3);
        Assert.Equal(still.Image.Width, scrolled.Image.Width);
        Assert.Equal(still.Image.Height, scrolled.Image.Height);
        // the text narrows with the bar and only gets taller: once the bar shows, the content cannot fall back under the view
        Assert.True(scrolled.ContentHeight >= still.ContentHeight, $"scrolled {scrolled.ContentHeight} < still {still.ContentHeight}");

        // the same at a larger Kiln size: the gutter scales with it
        ctx.Scale = 1.5f;
        var stillBig = InspectorFrame(inspector, ctx, owner, field, scrollMaxY: 0f);
        var scrolledBig = InspectorFrame(inspector, ctx, owner, field, scrollMaxY: 5f);
        Assert.Equal((540f - 70f * 1.5f) - 14f * 1.5f, stillBig.Image.Width, 3);
        Assert.Equal(stillBig.Image.Width, scrolledBig.Image.Width);
        Assert.Equal(stillBig.Image.Height, scrolledBig.Image.Height);
        Assert.True(scrolledBig.ContentHeight >= stillBig.ContentHeight, $"scrolled {scrolledBig.ContentHeight} < still {stillBig.ContentHeight}");

        cache.ReleaseAll();
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Inspector_340_scroll_bar_settles_when_a_preview_overflows_the_panel_by_a_few_pixels()
    {
        var (inspector, owner, field, ctx, cache) = AerialMap340();

        // the panel 3 pixels shorter than its content without a scroll bar ("a few pixels" in the report), still tall enough
        // that the width, not the height cap, limits the preview (with the gutter or without it)
        var calm = InspectorFrame(inspector, ctx, owner, field, scrollMaxY: 0f);
        var viewH = calm.ContentHeight - 3f;
        Assert.Equal(SettingPreviewLayout.Fit(804, 420, 456f, 900f, 1f), SettingPreviewLayout.Fit(804, 420, 456f, viewH, 1f));
        Assert.True(SettingPreviewLayout.Fit(804, 420, 470f, viewH, 1f).Height > SettingPreviewLayout.Fit(804, 420, 456f, viewH, 1f).Height);
        _inspectorWindowH = viewH;

        // as Dear ImGui does: a frame's scroll range is the last frame's content less the view
        var scrollMax = 0f;
        var bars = "";
        var sizes = new HashSet<(float, float)>();
        for (var frame = 0; frame < 12; frame++)
        {
            var (img, contentH) = InspectorFrame(inspector, ctx, owner, field, scrollMax);
            bars += scrollMax > 0f ? '|' : '.';
            sizes.Add((img.Width, img.Height));
            scrollMax = Math.Max(0f, contentH - viewH);
        }

        // the bar comes once and stays (before: on and off every frame, ".|.|.|.|.|.|", about 12 times a second)
        Assert.Equal("." + new string('|', 11), bars);
        Assert.Single(sizes);

        cache.ReleaseAll();
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Filtered_form_315_and_back_history_299_preserve_state_and_release_handles_on_close()
    {
        var (_, owner, dir, _) = MakeFolderMod("hist-mod", "mod-hist");
        File.WriteAllBytes(Path.Combine(dir, "previews", "border-solid.png"), PngSynth.Create(64, 64, 0x11));
        File.WriteAllBytes(Path.Combine(dir, "previews", "border-dotted.png"), PngSynth.Create(64, 64, 0x22));

        var f0 = new SettingField { Key = "hist-mod/alpha", Label = "Alpha toggle", Kind = SettingControl.Toggle, Value = true, Default = true };
        var f1 = new SettingField
        {
            Key = "hist-mod/border",
            Label = "Region border",
            Kind = SettingControl.Choice,
            Value = "Solid",
            Default = "Solid",
            PreviewOwner = owner,
            Choices =
            [
                new("Solid", "Solid") { Preview = new("previews/border-solid.png") },
                new("Dotted", "Dotted") { Preview = new("previews/border-dotted.png") },
            ],
        };
        var src = new FakeSource("hist-mod", "History Mod", () => [f0, f1]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "hist-mod" ? src : null };
        Assert.True(page.Open("owner:hist-mod", ctx));
        DrawPageFrame(page, ctx, 80);  // enter route before typing into the form search box

        // Filter (#315) to "border", open dropdown and highlight Dotted
        page.FormTerm = "border";
        _activeDropdownId = "##" + f1.Key;
        _activeDropdownHighlight = 1;
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var firstPreviewHandle = DrawnImages[0].Handle;
        Assert.Equal("border", page.FormTerm);
        Assert.Equal(f1.Key, page.Inspected);
        Assert.Equal("Dotted", page.HighlightedChoice);

        // Changing the search term clears transient highlight
        _activeDropdownId = null;
        page.FormTerm = "alpha";
        DrawPageFrame(page, ctx, 120);
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(f0.Key, page.Inspected);

        // Back (#299) pops form to Settings directory and releases preview handles
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        DrawPageFrame(page, ctx, 140);
        Assert.Equal("", nav.Route);
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Contains(firstPreviewHandle, FreedHandles);
        Assert.False(LiveImages.ContainsKey(firstPreviewHandle));

        // Reopen form and close/reopen menu repeatedly: never leaks preview handles
        Assert.True(page.Open("owner:hist-mod", ctx));
        _focusFieldId = null;
        DrawPageFrame(page, ctx, 180);  // frame 1 restores saved view
        _focusFieldId = "##" + f1.Key;
        WaitUntil(() => { DrawPageFrame(page, ctx, 200); return DrawnImages.Count == 1; });
        var activeHandle = DrawnImages[0].Handle;
        Assert.Equal(f1.Key, page.Inspected);
        Assert.Equal(1, page.Inspector.Previews.ActiveHandleCount);
        for (var round = 0; round < 3; round++)
        {
            nav.Close(fromBack: false);
            page.Hidden();
            Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
            Assert.Contains(activeHandle, FreedHandles);
            Assert.False(LiveImages.ContainsKey(activeHandle));

            nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
            WaitUntil(() => { DrawPageFrame(page, ctx, 250 + round * 50); return DrawnImages.Count == 1; });
            activeHandle = DrawnImages[0].Handle;
            Assert.Equal(f1.Key, page.Inspected);
            Assert.Equal(1, page.Inspector.Previews.ActiveHandleCount);
        }
        nav.Close(fromBack: false);
        page.Hidden();
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Contains(activeHandle, FreedHandles);
        Assert.False(LiveImages.ContainsKey(activeHandle));
    }

    public enum RealBorderChoice
    {
        [Swatch("#F5C558"), PreviewImage("previews/solid.png")]
        Solid,
        [Swatch("#93CDDB"), PreviewImage("previews/dotted.png")]
        Dotted,
        [Swatch("#BE9CDB")]
        None,
    }

    public sealed class RealPreviewConfig
    {
        [PreviewImage("previews/pins.png", 480, 270, 24, 12)]
        public bool StackedPins { get; set; } = true;

        [PreviewImage("previews/border-fallback.png")]
        public RealBorderChoice Border { get; set; } = RealBorderChoice.Solid;
    }

    [Fact]
    public void Real_config_registration_flows_preview_metadata_through_ConfigFields_and_SettingVisuals()
    {
        var (mod, _, _, _) = MakeFolderMod("real-cfg", "mod-real-cfg");
        var savedMod = ModContext.CurrentMod;
        Config.Reset();
        try
        {
            ModContext.CurrentMod = mod;
            var cfg = Config.Register<RealPreviewConfig>();
            var fields = ConfigFields.Of([cfg]).ToDictionary(f => f.Key);

            var pins = fields["real-cfg/stackedPins"];
            Assert.NotNull(pins.Preview);
            Assert.True(pins.Preview!.IsSpriteSheet);
            Assert.Equal("previews/pins.png", pins.Preview.Path);
            Assert.Equal((480, 270, 24, 12.0), (pins.Preview.FrameWidth, pins.Preview.FrameHeight, pins.Preview.FrameCount, pins.Preview.FramesPerSecond));
            Assert.Same(mod, pins.PreviewOwner?.Mod);

            var border = fields["real-cfg/border"];
            Assert.Equal(SettingVisual.Swatches, border.Visual);
            Assert.Equal("previews/border-fallback.png", border.Preview?.Path);
            Assert.Same(mod, border.PreviewOwner?.Mod);
            Assert.Equal("previews/solid.png", SettingPreviewResolver.Resolve(border, "Solid")?.Path);
            Assert.Equal("previews/dotted.png", SettingPreviewResolver.Resolve(border, "Solid", "Dotted")?.Path);
            Assert.Equal("previews/border-fallback.png", SettingPreviewResolver.Resolve(border, "Solid", "None")?.Path);
        }
        finally
        {
            ModContext.CurrentMod = savedMod;
            Config.Reset();
        }
    }

    private sealed class ThrowingStream(Func<Exception> makeError) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw makeError();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void Corrupt_deflated_or_disposed_package_streams_never_leak_in_flight_slots_and_allow_later_loads()
    {
        var goodPng = PngSynth.Create(64, 64, 0x42);
        var warnings = new List<string>();
        var files = new ModFiles("", "bad-pkg",
            open: p => p switch
            {
                "previews/bad-deflate.png" => new ThrowingStream(() => new InvalidDataException("corrupt deflate block")),
                "previews/disposed.png" => new ThrowingStream(() => new ObjectDisposedException("package")),
                "previews/good.png" => new NonSeekableMemoryStream(goodPng),
                _ => throw new FileNotFoundException(p),
            },
            exists: p => p is "previews/bad-deflate.png" or "previews/disposed.png" or "previews/good.png",
            names: () => ["previews/bad-deflate.png", "previews/disposed.png", "previews/good.png"]);
        var owner = new SettingPreviewOwner(null, "bad-pkg", files, msg => warnings.Add(msg));
        var cache = new SettingPreviewCache(schedule: work => work(), register: false);

        // Two failing package streams (= MaxInFlight): neither may throw unhandled nor leak _inFlight
        Assert.False(cache.TryGet(owner, "f1", new ConfigPreview("previews/bad-deflate.png"), out _));
        Assert.Equal(0, cache.InFlightCount);
        Assert.False(cache.TryGet(owner, "f2", new ConfigPreview("previews/disposed.png"), out _));
        Assert.Equal(0, cache.InFlightCount);
        Assert.Equal(2, warnings.Count);

        // Subsequent valid preview from the same package must still load cleanly (in-flight slots not exhausted)
        Assert.False(cache.TryGet(owner, "f3", new ConfigPreview("previews/good.png"), out _));
        Assert.True(cache.TryGet(owner, "f3", new ConfigPreview("previews/good.png"), out var ready));
        Assert.Equal((64, 64), (ready.Image.Width, ready.Image.Height));
        cache.ReleaseAll();
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Partial_or_invalid_sprite_sheet_ConfigPreview_is_rejected_never_drawn_as_static_image()
    {
        var (_, owner, dir, warnings) = MakeFolderMod("partial-sheet", "mod-partial-sheet");
        File.WriteAllBytes(Path.Combine(dir, "previews", "sheet.png"), PngSynth.Create(480, 270, 0x55));

        var badPreviews = new[]
        {
            new ConfigPreview("previews/sheet.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 0, FramesPerSecond = 12 },
            new ConfigPreview("previews/sheet.png") { FrameWidth = -16, FrameHeight = 270, FrameCount = 4, FramesPerSecond = 12 },
            new ConfigPreview("previews/sheet.png") { FrameWidth = 480, FrameHeight = 270, FrameCount = 1, FramesPerSecond = double.NaN },
            new ConfigPreview("previews/sheet.png") { FrameWidth = 480 },
        };

        var cache = new SettingPreviewCache(schedule: work => work(), register: false);
        for (var i = 0; i < badPreviews.Length; i++)
        {
            Assert.False(SettingPreviewSheet.TryCreate(badPreviews[i], 480, 270, out _, out var err));
            Assert.NotNull(err);
            for (var frame = 0; frame < 3; frame++)
                Assert.False(cache.TryGet(owner, "bad" + i, badPreviews[i], out _));
        }
        Assert.Equal(badPreviews.Length, warnings.Count);
        Assert.Equal(0, cache.ActiveHandleCount);
        Assert.Empty(LiveImages);
    }

    public enum CommitBorderChoice
    {
        [PreviewImage("previews/solid.png")]
        Solid,
        [PreviewImage("previews/dotted.png")]
        Dotted,
    }

    public sealed class CommitDropdownConfig
    {
        public CommitBorderChoice Border { get; set; } = CommitBorderChoice.Solid;
    }

    [Fact]
    public void Confirming_dropdown_choice_updates_inspector_preview_on_same_frame_without_flashing_previous_choice()
    {
        var (mod, _, dir, _) = MakeFolderMod("commit-flash", "mod-commit-flash");
        File.WriteAllBytes(Path.Combine(dir, "previews", "solid.png"), PngSynth.Create(160, 90, 0x11));
        File.WriteAllBytes(Path.Combine(dir, "previews", "dotted.png"), PngSynth.Create(160, 90, 0x22));

        var savedMod = ModContext.CurrentMod;
        Config.Reset();
        try
        {
            ModContext.CurrentMod = mod;
            _ = Config.Register<CommitDropdownConfig>();
            var nav = new ShellNav();
            nav.Open(ShellSection.Settings);
            var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
            var page = new PageSettings();
            Assert.True(page.Open("owner:mod:commit-flash", ctx));

            // Initial closed state shows Solid
            WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
            var solidHandle = DrawnImages[0].Handle;

            // Open dropdown, hover Dotted until Dotted is loaded
            _activeDropdownId = "##commit-flash/border";
            _activeDropdownHighlight = 1;
            WaitUntil(() => { DrawPageFrame(page, ctx, 120); return DrawnImages.Count == 1 && DrawnImages[0].Handle != solidHandle; });
            var dottedHandle = DrawnImages[0].Handle;

            // Confirm Dotted: on the VERY SAME commit frame, inspector MUST keep dottedHandle (never flash back to solidHandle!)
            _commitDropdownIndex = 1;
            DrawPageFrame(page, ctx, 140);
            Assert.Null(page.HighlightedChoice);
            Assert.Single(DrawnImages);
            Assert.Equal(dottedHandle, DrawnImages[0].Handle);
            page.Hidden();
        }
        finally
        {
            ModContext.CurrentMod = savedMod;
            Config.Reset();
        }
    }

    [Fact]
    public void Moving_keyboard_focus_between_tiles_of_swatch_or_item_row_reclaims_inspected_after_hovering_other_row()
    {
        var (_, owner, dir, _) = MakeFolderMod("tile-reclaim", "mod-tile-reclaim");
        File.WriteAllBytes(Path.Combine(dir, "previews", "gold.png"), PngSynth.Create(64, 64, 0x11));
        File.WriteAllBytes(Path.Combine(dir, "previews", "frost.png"), PngSynth.Create(64, 64, 0x22));
        File.WriteAllBytes(Path.Combine(dir, "previews", "other.png"), PngSynth.Create(64, 64, 0x33));

        var swatchField = new SettingField
        {
            Key = "tile-reclaim/colour",
            Label = "Compass colour",
            Kind = SettingControl.Choice,
            Visual = SettingVisual.Swatches,
            Value = "Gold",
            Default = "Gold",
            PreviewOwner = owner,
            Choices =
            [
                new("Gold", "Gold") { Swatch = new Color(0xF5, 0xC5, 0x58), Preview = new("previews/gold.png") },
                new("Frost", "Frost") { Swatch = new Color(0x93, 0xCD, 0xDB), Preview = new("previews/frost.png") },
            ],
        };
        var otherField = new SettingField
        {
            Key = "tile-reclaim/other",
            Label = "Other toggle",
            Kind = SettingControl.Toggle,
            Value = true,
            Default = true,
            Preview = new("previews/other.png"),
            PreviewOwner = owner,
        };
        var src = new FakeSource("tile-reclaim", "Tile Reclaim", () => [swatchField, otherField]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "tile-reclaim" ? src : null };
        Assert.True(page.Open("owner:tile-reclaim", ctx));

        // Focus tile 0 of swatch row
        _tileRowKey = swatchField.Key;
        _focusTileIndex = 0;
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var goldHandle = DrawnImages[0].Handle;
        Assert.Equal(swatchField.Key, page.Inspected);
        Assert.Equal("Gold", page.HighlightedChoice);

        // Hover other row while tile 0 stays focused -> inspector moves to other row
        _hoverFieldId = "##" + otherField.Key;
        WaitUntil(() => { DrawPageFrame(page, ctx, 120); return DrawnImages.Count == 1 && DrawnImages[0].Handle != goldHandle; });
        var otherHandle = DrawnImages[0].Handle;
        Assert.Equal(otherField.Key, page.Inspected);

        // Move keyboard/controller focus from tile 0 to tile 1 inside swatch row -> must reclaim inspected and preview Frost!
        _focusTileIndex = 1;
        WaitUntil(() => { DrawPageFrame(page, ctx, 140); return DrawnImages.Count == 1 && DrawnImages[0].Handle != otherHandle && DrawnImages[0].Handle != goldHandle; });
        Assert.Equal(swatchField.Key, page.Inspected);
        Assert.Equal("Frost", page.HighlightedChoice);
        page.Hidden();
    }

    [Fact]
    public void Extreme_high_scale_small_panel_bounds_preview_within_panel_height_and_owner_unload_releases_handles()
    {
        var (_, ph) = SettingPreviewLayout.Fit(200, 800, maxWidthPx: 400f, panelHeightPx: 240f, scale: 2f);
        Assert.True(ph > 0f && ph <= 240f, $"expected preview height <= panel height 240, got {ph}");

        // Owner unloading mid-session releases preview handles immediately
        var (_, owner, dir, _) = MakeFolderMod("unload-mid", "mod-unload-mid");
        File.WriteAllBytes(Path.Combine(dir, "previews", "pic.png"), PngSynth.Create(120, 60, 0x33));
        var field = new SettingField { Key = "unload-mid/flag", Label = "Flag", Kind = SettingControl.Toggle, Value = true, Preview = new("previews/pic.png"), PreviewOwner = owner };
        var available = true;
        var src = new FakeSource("unload-mid", "Unload Mid", () => [field]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => available && id == "unload-mid" ? src : null };
        Assert.True(page.Open("owner:unload-mid", ctx));
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var previewHandle = DrawnImages[0].Handle;
        Assert.Equal(1, page.Inspector.Previews.ActiveHandleCount);

        // Owner goes away (SourceOf returns null on next frame without prior route change)
        available = false;
        DrawPageFrame(page, ctx, 120);
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Contains(previewHandle, FreedHandles);
        Assert.False(LiveImages.ContainsKey(previewHandle));
    }

    [Fact]
    public void Item_slot_tile_picker_previews_focused_choice_without_committing_and_FormFailed_releases_handles()
    {
        var (_, owner, dir, _) = MakeFolderMod("item-tiles", "mod-item-tiles");
        File.WriteAllBytes(Path.Combine(dir, "previews", "spark.png"), PngSynth.Create(64, 64, 0x61));
        File.WriteAllBytes(Path.Combine(dir, "previews", "resin.png"), PngSynth.Create(64, 64, 0x62));

        var itemField = new SettingField
        {
            Key = "item-tiles/offering",
            Label = "Tracked offering",
            Kind = SettingControl.Choice,
            Visual = SettingVisual.Items,
            Value = "Spark",
            Default = "Spark",
            PreviewOwner = owner,
            Choices =
            [
                new("Spark", "Spark") { Item = new ItemId(0x1111u), Preview = new("previews/spark.png") },
                new("Resin", "Resin") { Item = new ItemId(0x2222u), Preview = new("previews/resin.png") },
            ],
        };
        var shouldThrow = false;
        var src = new FakeSource("item-tiles", "Item Tiles", () => shouldThrow ? throw new InvalidOperationException("boom") : [itemField]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "item-tiles" ? src : null };
        Assert.True(page.Open("owner:item-tiles", ctx));

        // Initial closed/unfocused state shows Spark
        WaitUntil(() => { DrawPageFrame(page, ctx, 100); return DrawnImages.Count == 1; });
        var sparkHandle = DrawnImages[0].Handle;
        Assert.Equal(2, DrawnItemSlots.Count);

        // Focus Resin tile (1) without clicking -> previews Resin, does not commit
        _tileRowKey = itemField.Key;
        _focusTileIndex = 1;
        WaitUntil(() => { DrawPageFrame(page, ctx, 120); return DrawnImages.Count == 1 && DrawnImages[0].Handle != sparkHandle; });
        Assert.Equal("Resin", page.HighlightedChoice);
        Assert.Equal("Spark", page.Editor.Shown("item-tiles", itemField));
        Assert.Equal(0, page.Target.Revision);

        // Form throws on next refresh (> FormRefreshMs): FormFailed must clear transient state and release handles
        shouldThrow = true;
        DrawPageFrame(page, ctx, 500);
        Assert.NotNull(page.Failed);
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Empty(LiveImages);
    }

    [Fact]
    public void Decode_exception_logs_once_and_filtered_form_survives_close_reopen_without_stale_highlight_or_leaks()
    {
        var (_, owner, dir, warnings) = MakeFolderMod("decode-err", "mod-decode-err");
        File.WriteAllBytes(Path.Combine(dir, "previews", "valid.png"), PngSynth.Create(64, 64, 0x31));
        var cache = new SettingPreviewCache(
            decode: _ => throw new InvalidOperationException("decoder boom"),
            schedule: work => work(),
            register: false);
        var preview = new ConfigPreview("previews/valid.png");
        for (var i = 0; i < 4; i++)
            Assert.False(cache.TryGet(owner, "f", preview, out _));
        Assert.Single(warnings);

        // Filtered form closed and reopened via menu close/open keeps filter, clears highlight, reloads cleanly without leaks
        var f0 = new SettingField { Key = "decode-err/alpha", Label = "Alpha", Kind = SettingControl.Toggle, Value = true };
        var f1 = new SettingField
        {
            Key = "decode-err/border",
            Label = "Border",
            Kind = SettingControl.Choice,
            Value = "Solid",
            PreviewOwner = owner,
            Choices =
            [
                new("Solid", "Solid") { Preview = new("previews/valid.png") },
                new("None", "None"),
            ],
        };
        var src = new FakeSource("decode-err", "Decode Err", () => [f0, f1]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == "decode-err" ? src : null };
        Assert.True(page.Open("owner:decode-err", ctx));
        DrawPageFrame(page, ctx, 80);  // enter route before typing into the form search box
        page.FormTerm = "border";
        _activeDropdownId = "##" + f1.Key;
        _activeDropdownHighlight = 1; // None -> no preview
        DrawPageFrame(page, ctx, 100);
        Assert.Equal("border", page.FormTerm);
        Assert.Equal("None", page.HighlightedChoice);
        Assert.Empty(DrawnImages);

        // Close menu while filtered with popup open, then reopen: filter stays, transient highlight cleared, Solid preview loads
        _activeDropdownId = null;
        nav.Close(fromBack: false);
        page.Hidden();
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);

        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        WaitUntil(() => { DrawPageFrame(page, ctx, 200); return DrawnImages.Count == 1; });
        var reopenedHandle = DrawnImages[0].Handle;
        Assert.Equal("border", page.FormTerm);
        Assert.Equal(f1.Key, page.Inspected);
        Assert.Null(page.HighlightedChoice);
        Assert.Equal(1, page.Inspector.Previews.ActiveHandleCount);

        page.Hidden();
        Assert.Equal(0, page.Inspector.Previews.ActiveHandleCount);
        Assert.Contains(reopenedHandle, FreedHandles);
        Assert.False(LiveImages.ContainsKey(reopenedHandle));
    }
}
