// SPDX-License-Identifier: MIT
// A Lua mod's window in the game's look (kiln#417). kiln-emf owns the window (one at a time, its events on the world's
// thread, its lines in kiln.log) and offers the one that asked for `look = "game"` through its private service
// "kiln.emf.window" v1 (native/plugins/emf/src/window_service.h has the table, the consumer rule and the limits). From the
// UI tick this holds kiln-emf's claim (renewed every second or so, it lasts five seconds there), copies the window when
// its generation moved and keeps one game screen open for it: the rows as a list on the left, the detail rows as a card
// on the right, the actions as buttons pinned to the card's bottom. What the player does (a click, a text box's confirmed text, closing it) goes back through the service's
// `event`; the mod's callback runs later, on its world's thread. Without the service (an older kiln-emf, no EMF mods) or
// with Kiln's drawing off nothing happens here and kiln-emf draws every window the plain way, as it always did.
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;

namespace Kiln;

/// <summary>One widget of the window, as the service gives it (EmfUiWidget and what kiln.emf.window adds).</summary>
internal sealed record EmfWindowRow(uint Type, uint Flags, string Key, string Text, string Tooltip, string Subtitle, string Trailing,
    string Badge, string Hint, uint Count, float Value, uint Rgba, uint Icon, uint Fps, int Max, float Height)
{
    internal const uint Text_ = 0, Heading = 1, Button = 2, Row = 3, Slot = 4, Bar = 5, Separator = 6, Image = 7;
    // kiln-game-value: not a game value: EmfUiWidget and kiln.emf.window ABI flag bits (emf_api.h, window_service.h).
    internal const uint SameLineFlag = 0x01, DisabledFlag = 0x02, SelectedFlag = 0x04, DimFlag = 0x08, EmptyFlag = 0x10, LockedFlag = 0x20, InputFlag = 0x100;

    internal bool SameLine => (Flags & SameLineFlag) != 0;
    internal bool Disabled => (Flags & DisabledFlag) != 0;
    internal bool Selected => (Flags & SelectedFlag) != 0;
    internal bool Dim => (Flags & DimFlag) != 0;
    internal bool Input => (Flags & InputFlag) != 0;
    /// <summary>A widget whose click is the mod's (a button, row, slot or picture with a key that is not disabled).</summary>
    internal bool Clickable => Key.Length > 0 && !Input && (Flags & DisabledFlag) == 0 && Type is Button or Row or Slot or Image;
}

/// <summary>The open window: which opening it is, its two panes and the buttons pinned under the right one (under the
/// list when there is no detail).</summary>
internal sealed record EmfWindowModel(uint Serial, string Id, string Title, string Counter, IReadOnlyList<EmfWindowRow> Rows,
    IReadOnlyList<EmfWindowRow> Detail, IReadOnlyList<EmfWindowRow> Actions, uint CloseVk = 0);

/// <summary>What the drawer needs of kiln-emf's window, as one seam (tests have a fake; <see cref="EmfWindowNative"/> is the table).</summary>
internal interface IEmfWindowService
{
    /// <summary>Goes up whenever the window opens, changes or closes. Cheap, no lock: every tick may ask.</summary>
    uint Generation { get; }

    /// <summary>The window in the game's look that is open now (null: none) and the generation of exactly that; false when it
    /// could not be read (asked again at the next tick).</summary>
    bool TryRead(out uint generation, out EmfWindowModel? window);

    /// <summary>Holds (true) or gives up (false) kiln-emf's claim: while it holds, kiln-emf leaves such a window to Kiln.Ui.</summary>
    void Claim(bool on);

    /// <summary>What the player did in the opening <paramref name="serial"/>; false when it no longer applies.</summary>
    bool Event(uint serial, uint kind, string key, string text);

    /// <summary>A picture's frame as an image of Kiln's own, or null when there is none (yet).</summary>
    UiImage? Image(uint icon, uint frame);
}

/// <summary>The table of kiln.emf.window v1 and its structs (window_service.h).</summary>
internal static unsafe class EmfWindowNative
{
    internal const int Ok = 0, BufferTooSmall = 5;
    internal const uint MaxItems = 528, Click = 1, RightClick = 2, Closed = 3, InputEvent = 4;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Text
    {
        public uint Offset, Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Item
    {
        public uint Type, Flags, Count, Value, Rgba, Icon, Fps, Max;
        public float Height;
        public uint Pane;
        public Text Key, Label, Tooltip, Subtitle, Trailing, Badge, Hint;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        public uint Size, Generation, Open, Serial, CloseVk, Reserved;
        public Text Id, Title, Counter;
        public Item* Items;
        public uint ItemCapacity, ItemCount;
        public byte* Texts;
        public uint TextCapacity, TextUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Generation;
        public delegate* unmanaged[Cdecl]<Snapshot*, int> Snapshot;
        public delegate* unmanaged[Cdecl]<uint, void> Claim;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeStr, NativeStr, int> Event;
        public delegate* unmanaged[Cdecl]<uint, uint, ulong*, uint*, uint*, uint> Image;
    }

    /// <summary>The table's functions, or null when the table is missing, older or has a slot empty.</summary>
    internal static IEmfWindowService? Of(Table* table) =>
        table is null || table->Header.Size < (uint)sizeof(Table) || table->Header.Version < 1 || table->Generation == null
        || table->Snapshot == null || table->Claim == null || table->Event == null || table->Image == null ? null : new Native(table);

    /// <summary>A kiln-emf that registered the service, else null. A table found is kept (it lives as long as the process); a
    /// miss is asked again after a few seconds (kiln-emf may start after Kiln.Ui does), not every tick.</summary>
    internal static IEmfWindowService? Find()
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (_found is not null) return _found;
            if (_missAt != long.MinValue && now - _missAt < RetryMs) return null;
            _missAt = now;
            try { _found = Of(Services.Get<Table>("kiln.emf.window", 1)); }
            catch (Exception) { _found = null; }  // no backend: no service
            return _found;
        }
    }

    internal const long RetryMs = 5000;
    private static readonly object Gate = new();
    private static IEmfWindowService? _found;
    private static long _missAt = long.MinValue;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _found = null;
            _missAt = long.MinValue;
        }
    }

    private sealed class Native(Table* table) : IEmfWindowService
    {
        private readonly Table* _t = table;
        private Item[] _items = new Item[64];
        private byte[] _texts = new byte[8192];
        private readonly Dictionary<ulong, UiImage> _images = [];

        public uint Generation => _t->Generation();

        public void Claim(bool on) => _t->Claim(on ? 1u : 0u);

        public bool TryRead(out uint generation, out EmfWindowModel? window)
        {
            generation = 0;
            window = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                fixed (Item* items = _items)
                fixed (byte* texts = _texts)
                {
                    var s = new Snapshot
                    {
                        Size = (uint)sizeof(Snapshot), Items = items, ItemCapacity = (uint)_items.Length, Texts = texts,
                        TextCapacity = (uint)_texts.Length,
                    };
                    var r = _t->Snapshot(&s);
                    if (r == BufferTooSmall)
                    {
                        if (s.ItemCount > MaxItems || s.TextUsed > 1 << 20) return false;
                        if (s.ItemCount > _items.Length) _items = new Item[s.ItemCount];
                        if (s.TextUsed > _texts.Length) _texts = new byte[s.TextUsed];
                        continue;
                    }
                    if (r != Ok || s.ItemCount > s.ItemCapacity || s.TextUsed > s.TextCapacity) return false;
                    generation = s.Generation;
                    if (s.Open == 0) return true;
                    var all = _texts;
                    var used = s.TextUsed;
                    string Str(Text t) => t.Length == 0 || t.Offset > used || t.Length > used - t.Offset ? "" : Encoding.UTF8.GetString(all, (int)t.Offset, (int)t.Length);
                    List<EmfWindowRow> rows = [], detail = [], actions = [];
                    for (var i = 0; i < (int)s.ItemCount; i++)
                    {
                        ref readonly var it = ref items[i];
                        (it.Pane == 2 ? actions : it.Pane == 1 ? detail : rows).Add(new EmfWindowRow(it.Type, it.Flags, Str(it.Key), Str(it.Label), Str(it.Tooltip),
                            Str(it.Subtitle), Str(it.Trailing), Str(it.Badge), Str(it.Hint), it.Count, Math.Clamp(it.Value / 1000f, 0, 1), it.Rgba,
                            it.Icon, it.Fps, (int)Math.Clamp(it.Max, 0, 256), float.IsFinite(it.Height) ? it.Height : 0));
                    }
                    window = new EmfWindowModel(s.Serial, Str(s.Id), Str(s.Title), Str(s.Counter), rows, detail, actions, s.CloseVk);
                    return true;
                }
            }
            return false;
        }

        public bool Event(uint serial, uint kind, string key, string text)
        {
            return _t->Event(serial, kind, Utf8.Of(key), Utf8.Of(text)) == Ok;
        }

        // The frames stay kiln-emf's (KilnOwned: disposing one frees nothing). Asking counts as drawing it: kiln-emf keeps the
        // picture while it is asked for, and loads one again that it let go. Render thread only.
        public UiImage? Image(uint icon, uint frame)
        {
            if (icon == 0) return null;
            ulong handle = 0;
            uint w = 0, h = 0;
            if (_t->Image(icon, frame, &handle, &w, &h) == 0 || handle == 0) return null;
            if (_images.TryGetValue(handle, out var image) && image.Width == (int)w && image.Height == (int)h) return image;
            if (_images.Count >= 4096) _images.Clear();
            image = new UiImage { Handle = handle, Width = (int)w, Height = (int)h, KilnOwned = true };
            _images[handle] = image;
            return image;
        }
    }
}

/// <summary>The screen the window is drawn on, as one seam (tests have a fake).</summary>
internal interface IEmfWindowSurface : IDisposable
{
    bool IsOpen { get; }
    bool Owns(UiScreen screen) => false;
    void Open(string title, bool twoPanes);
    void Close();
    void IDisposable.Dispose() { }
}

/// <summary>The window's keeper: the claim, the copy and the screen. <see cref="Tick"/> on the UI tick thread, the drawing on
/// the render thread.</summary>
internal static class EmfWindows
{
    /// <summary>How often the claim is renewed (kiln-emf's lasts five seconds).</summary>
    internal const long ClaimEveryMs = 1000;

    /// <summary>How long kiln-emf holds a claim without renewal (KILN_EMF_WINDOW_CLAIM_MS).</summary>
    internal const long ClaimTimeoutMs = 5000;

    /// <summary>Finds the service (a test gives its fake).</summary>
    internal static Func<IEmfWindowService?> Finder = EmfWindowNative.Find;

    /// <summary>The clock of the claim, in milliseconds (tests give their own).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    /// <summary>Whether Kiln's overlay draws (tests give their own); when false, Kiln.Ui does not claim kiln-emf's windows.</summary>
    internal static Func<bool> DrawingEnabled = static () => UiNative.DrawingOffReason == null;

    /// <summary>Makes the screen (a test gives its fake): <c>draw</c> for its frames, <c>closed</c> when it closed for any reason.</summary>
    internal static Func<Action<UiDraw>, Action, IEmfWindowSurface> MakeSurface = static (draw, closed) => new ScreenSurface(draw, closed);

    // One atomic pair for the render thread so it never pairs a new window with a released service.
    private sealed record Held(IEmfWindowService Service, EmfWindowModel Window);

    private static readonly object Gate = new();
    private static IEmfWindowService? _service;
    private static IEmfWindowSurface? _surface;
    private static uint _generation;
    private static uint _closedSerial;  // the opening the player closed, so a racing update of it does not reopen the screen
    private static bool _synced, _claimed;
    private static long _claimedAt;
    private static int _unloadHooked;
    private static bool _closing;  // this side is closing the screen: its Closed is not the player's
    private static Held? _held;    // the open window and its service (Volatile: the render thread reads it)
    private static readonly EmfWindowView View = new();

    /// <summary>The window shown now (tests).</summary>
    internal static EmfWindowModel? Shown => Volatile.Read(ref _held)?.Window;

    /// <summary>Every game UI frame: holds and renews the claim, copies the window when kiln-emf's generation moved and opens,
    /// retitles or closes the screen to match. Nothing happens when there is no service or Kiln's overlay drawing is off.</summary>
    internal static void Tick()
    {
        lock (Gate)
        {
            if (!DrawingEnabled())
            {
                ReleaseLocked(releaseClaim: true);
                return;
            }
            var service = Finder();
            if (service is null)
            {
                ReleaseLocked(releaseClaim: false);
                return;
            }
            if (!ReferenceEquals(service, _service))
            {
                ReleaseLocked(releaseClaim: true);
                _service = service;
            }
            var now = Clock();
            var claimedAt = Volatile.Read(ref _claimedAt);
            if (!_claimed || now - claimedAt >= ClaimEveryMs || now < claimedAt)
            {
                service.Claim(true);
                _claimed = true;
                Volatile.Write(ref _claimedAt, now);
                HookUnload();
            }
            var generation = service.Generation;
            if (_synced && generation == _generation) return;
            if (!service.TryRead(out var read, out var window)) return;  // asked again at the next tick
            _generation = read;
            _synced = true;
            ShowLocked(window);
        }
    }

    private static void ShowLocked(EmfWindowModel? window)
    {
        if (window is null)
        {
            _closedSerial = 0;
            Volatile.Write(ref _held, null);
            CloseSurfaceLocked();
            return;
        }
        if (window.Serial == _closedSerial)
        {
            Volatile.Write(ref _held, null);
            return;
        }
        _closedSerial = 0;
        var before = Volatile.Read(ref _held)?.Window;
        _surface ??= MakeSurface(Draw, OnSurfaceClosed);
        // another opening, or the same one with a pane more or less: the screen opens anew at its size
        var again = before is not null && (before.Serial != window.Serial || (before.Detail.Count > 0) != (window.Detail.Count > 0));
        if (again) CloseSurfaceLocked();
        Volatile.Write(ref _held, new Held(_service!, window));
        _surface.Open(window.Title.Length > 0 ? window.Title : window.Id, window.Detail.Count > 0);
    }

    private static void CloseSurfaceLocked()
    {
        if (_surface is not { IsOpen: true }) return;
        _closing = true;
        try { _surface.Close(); }
        finally { _closing = false; }
    }

    private static void DisposeSurfaceLocked()
    {
        if (_surface is null) return;
        _closing = true;
        try
        {
            _surface.Close();
            _surface.Dispose();
        }
        finally
        {
            _closing = false;
            _surface = null;
        }
    }

    // The screen closed: by the player (its X, Esc, B, or close_key) unless this side did it. kiln-emf then tells the mod.
    private static void OnSurfaceClosed()
    {
        Held? held;
        lock (Gate)
        {
            if (_closing) return;
            held = Volatile.Read(ref _held);
            Volatile.Write(ref _held, null);
            if (held is not null) _closedSerial = held.Window.Serial;
        }
        if (held is not null) held.Service.Event(held.Window.Serial, EmfWindowNative.Closed, "", "");
    }

    /// <summary>The window's own close_key on the window thread (UiEngine.Key, after Escape/Back and when no modal covers it):
    /// closes the screen when it is the top open screen and <paramref name="vk"/> matches its close_key without modifiers.</summary>
    internal static bool TryCloseKey(uint vk, KeyMods mods, UiScreen? topScreen)
    {
        if (vk == 0 || mods != KeyMods.None) return false;
        IEmfWindowSurface? surface;
        lock (Gate)
        {
            if (Volatile.Read(ref _held) is not { Window.CloseVk: var closeVk } || closeVk == 0 || closeVk != vk) return false;
            surface = _surface;
            if (surface is not { IsOpen: true }) return false;
            if (topScreen is not null ? !surface.Owns(topScreen) : surface is ScreenSurface) return false;
        }
        surface.Close();
        return true;
    }

    /// <summary>Checks whether the render thread may draw the current window now: skips if the claim expired (kiln-emf may
    /// already be drawing the plain window this frame), and renews non-blockingly if only the UI tick stalled.</summary>
    internal static bool DrawReady(out IEmfWindowService? service, out EmfWindowModel? window)
    {
        var held = Volatile.Read(ref _held);
        if (held is null || !DrawingEnabled())
        {
            service = null;
            window = null;
            return false;
        }
        var now = Clock();
        var elapsed = now - Volatile.Read(ref _claimedAt);
        if (elapsed >= ClaimTimeoutMs)
        {
            service = null;
            window = null;
            return false;
        }
        if ((elapsed >= ClaimEveryMs || elapsed < 0) && Monitor.TryEnter(Gate))
        {
            try
            {
                if (_claimed && DrawingEnabled() && ReferenceEquals(_service, held.Service))
                {
                    var again = Clock() - Volatile.Read(ref _claimedAt);
                    if (again >= ClaimEveryMs || again < 0)
                    {
                        held.Service.Claim(true);
                        Volatile.Write(ref _claimedAt, Clock());
                    }
                }
            }
            finally { Monitor.Exit(Gate); }
        }
        service = held.Service;
        window = held.Window;
        return true;
    }

    private static void Draw(UiDraw ui)
    {
        if (!DrawReady(out var service, out var window)) return;
        View.Draw(ui, window!, service!);
    }

    // The claim and the screen belong to this Kiln.Ui load: hand the window back to kiln-emf immediately on unload.
    private static void HookUnload()
    {
        if (Interlocked.Exchange(ref _unloadHooked, 1) != 0) return;
        try
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(EmfWindows).Assembly);
            if (context != null) context.Unloading += static _ => Shutdown();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>Kiln.Ui stops: gives up kiln-emf's claim immediately (kiln-emf draws the window again) and disposes the screen.</summary>
    internal static void Shutdown()
    {
        lock (Gate)
        {
            ReleaseLocked(releaseClaim: true);
            DisposeSurfaceLocked();
        }
    }

    private static void ReleaseLocked(bool releaseClaim)
    {
        if (releaseClaim && _claimed && _service is not null) _service.Claim(false);
        Volatile.Write(ref _held, null);
        CloseSurfaceLocked();
        _service = null;
        _generation = 0;
        _closedSerial = 0;
        _synced = false;
        _claimed = false;
        Volatile.Write(ref _claimedAt, 0);
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            ReleaseLocked(releaseClaim: false);
            DisposeSurfaceLocked();
        }
        Finder = EmfWindowNative.Find;
        Clock = static () => Environment.TickCount64;
        DrawingEnabled = static () => UiNative.DrawingOffReason == null;
        MakeSurface = static (draw, closed) => new ScreenSurface(draw, closed);
    }

    /// <summary>The game screen: Kiln's own (no mod's), wide for two panes and narrow for one.</summary>
    private sealed class ScreenSurface(Action<UiDraw> draw, Action closed) : IEmfWindowSurface
    {
        internal const float Wide = 1560, Narrow = 940, High = 940;
        private UiScreen? _screen;

        public bool IsOpen => _screen is { IsOpen: true };

        public bool Owns(UiScreen screen) => ReferenceEquals(_screen, screen);

        public void Open(string title, bool twoPanes)
        {
            var safe = TextFit.NoId(title) + "###kiln.emf.window";
            if (_screen is null)
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;  // Kiln's own screen, not the mod whose tick happened to start it
                try
                {
                    using var noModFlow = ModAttribution.WithoutModFlow();
                    _screen = Ui.Screen(safe, draw, new UiScreenOptions { Width = twoPanes ? Wide : Narrow, Height = High });
                }
                finally
                {
                    ModContext.CurrentMod = outer;
                }
                _screen.Closed += closed;
            }
            _screen.Title = safe;
            if (_screen.IsOpen) return;
            _screen.Resize(twoPanes ? Wide : Narrow, High);
            _screen.Open();
        }

        public void Close() => _screen?.Close();

        public void Dispose()
        {
            if (_screen is null) return;
            _screen.Closed -= closed;
            _screen.Dispose();
            _screen = null;
        }
    }
}

/// <summary>Draws the window with the kit: the rows as a list in a book pane, the detail rows as a card, the actions as
/// the card's buttons. Render thread only.</summary>
internal sealed class EmfWindowView
{
    private readonly UiKit _kit = new();
    private readonly UiScrollList _list = new() { Selected = -1 };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Dictionary<string, Box> _boxes = [];
    private readonly Dictionary<string, int> _seenBoxKeys = [];
    private readonly Dictionary<string, int> _seenRowKeys = [];
    private bool _toCard;  // Right on a list row this frame: the card's first control in view takes the focus
    private bool _toCardAny;  // none in view took it: this frame its first one, scrolled away above or not
    private bool _toLast;  // Up on a foot button: the last list row takes the focus when it is drawn
    private int _toRow = -1;  // Left out of the card: this list row takes the focus when it is drawn
    private bool _wasOnLast, _wasOnFoot, _wasOnEdge;  // last frame: the focus was on the last row, a foot button, the card's left edge
    private bool _pushedLeft;  // the left stick went to the left this frame
    private int _tiltWas;  // the left stick's direction last frame (KeysModel.StickTilt)
    private readonly EmfWindowBoard _board = new();
    private bool _pressedA;  // the controller's A went down this frame
    private readonly List<EmfWindowRow> _listRows = [], _footButtons = [];
    private readonly List<int> _captionRows = [];
    private bool _pictures;  // some list row has a picture: every row keeps the slot for one
    private bool _detailReset;
    private double _stickAt;  // when the right stick last moved the card, in the clock's seconds
    private uint _serial;
    private EmfWindowModel? _laidOut;
    private string? _focusKey, _selectedRowKey;
    private string? _hintChoose, _hintBack;
    private UiHint[]? _hints;

    /// <summary>A text box's text while the player has it: the mod's text is taken again only when they are not typing.</summary>
    private sealed class Box
    {
        public string Text = "", From = "";
        public bool Typing;
    }

    /// <summary>What a text box shows after the mod sent <paramref name="incoming"/>: the player's own text while they type,
    /// else the mod's when it changed (the rule of window_update: it never replaces what is being typed).</summary>
    internal static string BoxText(string shown, string from, string incoming, bool typing) =>
        typing || incoming == from ? shown : incoming;

    /// <summary>The text the mod gives text box <paramref name="key"/> now, as the box takes it.</summary>
    internal static string BoxIncoming(EmfWindowModel window, string key)
    {
        foreach (var r in window.Detail)
            if (r.Type == EmfWindowRow.Text_ && r.Input && r.Key == key) return Sanitize(r.Text, r.Max > 0 ? r.Max : 64);
        return "";
    }

    /// <summary>A text cut to <paramref name="max"/> characters (not bytes; a surrogate pair is one), 0 = no limit.</summary>
    internal static string Cut(string text, int max)
    {
        if (max <= 0) return text;
        var info = new System.Globalization.StringInfo(text);
        return info.LengthInTextElements <= max ? text : info.SubstringByTextElements(0, max);
    }

    /// <summary>Strips control characters and line/paragraph separators (matching kiln-emf's input_text, and keeping NUL out of
    /// UiDraw.TextBox) and cuts to <paramref name="max"/> characters.</summary>
    internal static string Sanitize(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F) || c == '\u2028' || c == '\u2029')
                sb ??= new StringBuilder(text.Length).Append(text, 0, i);
            else sb?.Append(c);
        }
        return Cut(sb is null ? text : sb.ToString(), max);
    }

    /// <summary>Stable, key-based ImGui id for a detail text box (immune to row insertions above it and to ### in keys).</summary>
    internal static string BoxId(string key, int occurrence) => KeyId("##kemf.in.", key, occurrence);

    /// <summary>The same for a card's other rows with a key: a controller's focus stays on a button when an update puts a row
    /// above it (a note after the first of two clicks), so its next press is the same button's.</summary>
    internal static string RowId(string key, int occurrence) => KeyId("##kemf.key.", key, occurrence);

    /// <summary>A button's label with its id: the key alone behind "###", so that a button which asks again ("Retrain", then
    /// "Really?") keeps the controller's focus too; without a key its number among its neighbours.</summary>
    internal static string ButtonId(string text, string key, int occurrence, string unkeyed) =>
        TextFit.NoId(text) + (key.Length > 0 ? "#" + RowId(key, occurrence) : unkeyed);

    private int Occurrence(string key)
    {
        if (key.Length == 0) return 0;
        _seenRowKeys.TryGetValue(key, out var nth);
        _seenRowKeys[key] = nth + 1;
        return nth;
    }

    private static string KeyId(string prefix, string key, int occurrence)
    {
        var safe = key.Replace("%", "%25", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal);
        return occurrence == 0 ? prefix + safe : prefix + safe + "." + occurrence;
    }

    /// <summary>UTF-8 buffer size for <see cref="UiDraw.TextBox"/>: enough for the current text plus room to edit, so multi-codepoint
    /// graphemes never exceed the buffer and disable the box.</summary>
    internal static int BoxMaxBytes(string text, int max)
    {
        var limit = max > 0 ? max : 64;
        return Math.Clamp(Math.Max(limit * 4, Encoding.UTF8.GetByteCount(text) + 64), 2, 4096);
    }

    /// <summary>Which list row should hold focus across an update: the remembered non-empty key, else the mod's selected row.</summary>
    internal static int ResolveFocus(IReadOnlyList<EmfWindowRow> rows, string? focusKey)
    {
        if (!string.IsNullOrEmpty(focusKey))
            for (var i = 0; i < rows.Count; i++)
                if (rows[i].Key == focusKey) return i;
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Selected) return i;
        return -1;
    }

    /// <summary>Geometry of the detail scrolling body: extends by <paramref name="pad"/> on top, bottom and left so focus
    /// rings stay unclipped while a card ending at or above <paramref name="flowBottom"/> keeps zero scroll and identical
    /// coordinates. False when there is not enough vertical room for a body region.</summary>
    internal static bool DetailBodyBox(float x0, float x1, float y, float flowBottom, float scale,
        out float childX0, out float childX1, out float childTop, out float childBottom, out float pad)
    {
        pad = 5f * scale;
        if (flowBottom - y < 30f * scale)  // plus 2 * pad = 40 units, matching UiKit.BeginBody's minimum height
        {
            childX0 = childX1 = childTop = childBottom = 0;
            return false;
        }
        childX0 = x0 - pad;
        childX1 = x1;
        childTop = y - pad;
        childBottom = flowBottom + pad;
        return true;
    }

    /// <summary>End coordinate passed to <see cref="UiKit.EndBody"/> so its 1-pixel spacer reaches exact <paramref name="pad"/>
    /// below <paramref name="contentBottom"/> (a card ending at flowBottom then produces ScrollMaxY == 0).</summary>
    internal static float DetailBodyEnd(float contentBottom, float pad) => contentBottom + Math.Max(0f, pad - 1f);

    /// <summary>Footer hints in the current language (refreshes automatically when <see cref="KilnText"/> changes).</summary>
    internal UiHint[] Hints()
    {
        var choose = KilnText.T("shell.hints.choose");
        var back = KilnText.T("shell.hints.back");
        if (_hints is null || choose != _hintChoose || back != _hintBack)
        {
            _hintChoose = choose;
            _hintBack = back;
            _hints = [new(UiHintAction.Confirm, choose), new(UiHintAction.Back, back)];
        }
        return _hints;
    }

    private UiImage? Picture(IEmfWindowService service, EmfWindowRow row) =>
        row.Icon == 0 ? null : service.Image(row.Icon, row.Fps > 0 ? (uint)(_clock.Elapsed.TotalSeconds * row.Fps) : 0);

    private static void Click(IEmfWindowService service, EmfWindowModel window, EmfWindowRow row)
    {
        if (row.Clickable) service.Event(window.Serial, EmfWindowNative.Click, row.Key, "");
    }

    private static void RightClick(UiDraw ui, IEmfWindowService service, EmfWindowModel window, EmfWindowRow row)
    {
        if (row.Clickable && ui.ItemClicked(UiMouseButton.Right))
            service.Event(window.Serial, EmfWindowNative.RightClick, row.Key, "");
    }

    internal void Draw(UiDraw ui, EmfWindowModel window, IEmfWindowService service)
    {
        if (window.Serial != _serial)  // another opening: nothing of the last one's typing, focus or scroll is kept
        {
            _serial = window.Serial;
            _boxes.Clear();
            _board.Close();
            _board.PressedA(UiWidgets.Input);  // an A held since before this window is no press in it
            _focusKey = null;
            _selectedRowKey = null;
            _list.Selected = -1;
            _list.ScrollToTop();
            _toCard = _toCardAny = _toLast = _wasOnLast = _wasOnFoot = _wasOnEdge = false;
            _toRow = -1;
            _detailReset = true;
            _laidOut = null;
        }
        if (!ReferenceEquals(window, _laidOut))
        {
            _laidOut = window;
            _listRows.Clear();
            _footButtons.Clear();
            _captionRows.Clear();
            string? selectedKey = null;
            foreach (var r in window.Rows)
            {
                (r.Type == EmfWindowRow.Button ? _footButtons : _listRows).Add(r);
                if (selectedKey is null && r.Selected && r.Key.Length > 0) selectedKey = r.Key;
            }
            if (window.Detail.Count == 0) _footButtons.AddRange(window.Actions);  // one pane: its foot has them
            for (var i = 0; i < _listRows.Count; i++)
                if (_listRows[i].Type is EmfWindowRow.Heading or EmfWindowRow.Separator) _captionRows.Add(i);
            _list.SetCaptions(_captionRows);
            _pictures = _listRows.Exists(r => r.Icon != 0);
            if (selectedKey is not null && _selectedRowKey is not null && selectedKey != _selectedRowKey) _detailReset = true;
            _selectedRowKey = selectedKey;
            // prune text box state for keys removed by an update
            if (_boxes.Count > 0)
            {
                HashSet<string>? live = null;
                foreach (var r in window.Detail)
                    if (r.Type == EmfWindowRow.Text_ && r.Input) (live ??= []).Add(r.Key);
                if (live is null) _boxes.Clear();
                else foreach (var key in _boxes.Keys.ToArray()) if (!live.Contains(key)) _boxes.Remove(key);
            }
            _board.Follow(window);
            // the controller's place stays on its row when rows come and go: by key, else on the row the mod marks
            var was = _list.Selected;
            var at = ResolveFocus(_listRows, _focusKey);
            _list.Selected = at;
            if (at >= 0 && at != was) _list.Reveal();
        }
        var k = _kit.Begin(ui);
        var area = k.ContentArea;
        var hints = Hints();
        var hintH = k.U(k.Tokens.Metric(UiMetric.FooterHeight) * 0.7f);
        var body = new UiRect(area.X, area.Y, area.Width, area.Height - hintH - k.U(10));
        _pressedA = _board.PressedA(UiWidgets.Input);  // every frame, so the A that ends the board does not open it again
        if (_board.Key is not null)
        {
            DrawBoard(ui, k, body, window, service);  // over the whole window: nothing under it takes the controller
            return;
        }
        var twoPanes = window.Detail.Count > 0;
        var (book, info) = twoPanes ? k.Split(body) : (body, default);

        // the card first when the focus goes from it to the list (DrawList says why)
        if (_toRow >= 0) _toRow = twoPanes ? RowFor(_listRows, _toRow) : -1;  // the list may have changed since
        var cardFirst = _toRow >= 0;
        if (cardFirst) DrawInfo();
        k.At(book.X, book.Y);
        if (ui.BeginGamePanel("##kemf.book", UiPanelStyle.Book, book.Width / k.Scale, book.Height / k.Scale))
        {
            try { DrawList(ui, k, book, window, service); }
            finally { ui.EndGamePanel(); }
        }
        if (twoPanes && !cardFirst) DrawInfo();
        void DrawInfo()
        {
            k.At(info.X, info.Y);
            if (ui.BeginGamePanel("##kemf.info", UiPanelStyle.Framed, info.Width / k.Scale, info.Height / k.Scale))
            {
                try { DrawDetail(ui, k, info, window, service); }
                finally { ui.EndGamePanel(); }
            }
        }
        var (barW, _) = ui.MeasureHintBar(hints);
        ui.PlaceNextWidget(area.X + area.Width - barW, area.Y + area.Height - hintH, area.X + area.Width, area.Y + area.Height);
        ui.HintBar(hints);
    }

    // The letter board in a pane of its own, in the middle of the window, under what its text box asks for.
    private void DrawBoard(UiDraw ui, UiKit k, UiRect body, EmfWindowModel window, IEmfWindowService service)
    {
        var width = Math.Min(body.Width, k.U(860));
        var pane = new UiRect(body.X + (body.Width - width) / 2, body.Y, width, body.Height);
        k.At(pane.X, pane.Y);
        if (!ui.BeginGamePanel("##kemf.board", UiPanelStyle.Framed, pane.Width / k.Scale, pane.Height / k.Scale)) return;
        try
        {
            float x0 = pane.X + k.U(35), x1 = pane.X + pane.Width - k.U(35), y = pane.Y + k.U(30);
            y = k.Divider(x0, x1, y, _board.Hint.Length > 0 ? _board.Hint : window.Title, null) + k.U(12);
            k.At(x0, y);
            if (ui.BeginChild("##kemf.letters", x1 - x0, Math.Max(k.U(40), pane.Y + pane.Height - k.U(30) - y), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground))
            {
                var key = _board.Key!;
                if (_board.Draw(ui) is { } text)
                {
                    // shown until the mod answers, as after Enter: also when an update gave the box a text meanwhile
                    if (_boxes.TryGetValue(key, out var box)) (box.Text, box.From) = (text, BoxIncoming(window, key));
                    service.Event(window.Serial, EmfWindowNative.InputEvent, key, text);
                }
            }
            ui.EndChild();
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    /// <summary>Whether a card's row is a widget that takes the focus. A bar, a picture and a text with a tip leave the widget
    /// before them the last one; for the card's first row that is one of the list's.</summary>
    internal static bool IsStop(EmfWindowRow row) =>
        row.Type is EmfWindowRow.Button or EmfWindowRow.Row or EmfWindowRow.Slot || (row.Type == EmfWindowRow.Text_ && row.Input);

    /// <summary>Whether Right on a list row can put the focus on <paramref name="row"/> of the card. Not on a text box: the
    /// focus set from code starts typing in one.</summary>
    internal static bool TakesFocus(EmfWindowRow row) => row.Clickable && IsStop(row);

    /// <summary>Whether the card has a control that Right on a list row can go to; else Right stays Dear ImGui's.</summary>
    internal static bool HasCardStop(EmfWindowModel window)
    {
        if (window.Detail.Count == 0) return false;  // one pane: its actions are in the list's foot
        foreach (var r in window.Detail) if (TakesFocus(r)) return true;
        foreach (var r in window.Actions) if (TakesFocus(r)) return true;
        return false;
    }

    // Dear ImGui moves right only to a control level with the row, and a card often has none there. Right on a list row goes to
    // the card's first control in view instead. The keys are claimed, so ImGui does not move on them too.
    private void RightToCard(UiDraw ui, EmfWindowModel window)
    {
        // a card scrolled past its last control has none in view: the frame after, its first one takes the focus and scrolls back in
        _toCardAny = _toCard && !_toCardAny && _list.Focused && HasCardStop(window);
        _toCard = _toCardAny;
        var tilt = 0;
        if (UiWidgets.Input.Device == UiInputDevice.Gamepad)
            for (var i = 0; i < PadInput.Controllers && tilt == 0; i++)
                if (PadInput.Read(i) is { Connected: true } st) tilt = KeysModel.StickTilt(st.LeftStick);
        var pushed = tilt > 0 && _tiltWas <= 0;
        _pushedLeft = tilt < 0 && _tiltWas >= 0;
        _tiltWas = tilt;
        if (!_list.Focused || !HasCardStop(window)) return;
        _toCard |= ui.KeyPressed(UiKey.GamepadDpadRight, claim: true) | ui.KeyPressed(UiKey.Right, claim: true) | pushed;
    }

    /// <summary>The list row that Left out of the card goes to: <paramref name="at"/>, the one the focus was on last, else the
    /// next one that can be pressed, else the nearest before it; -1 without one. The list's own arrows also stop on a row that
    /// can not be pressed (a line of text), but a focus set from code skips it and would land on whatever comes after.</summary>
    internal static int RowFor(IReadOnlyList<EmfWindowRow> rows, int at)
    {
        var from = at >= 0 && at < rows.Count ? at : 0;
        for (var i = from; i < rows.Count; i++) if (rows[i].Clickable) return i;
        for (var i = from - 1; i >= 0; i--) if (rows[i].Clickable) return i;
        return -1;
    }

    // Left on a control of the card with none that takes the focus before it on its line (a disabled one does not) goes back to
    // the list. Else it stays Dear ImGui's: to the control beside it. Like Right, Dear ImGui alone finds a row only when one is level with the control.
    private void LeftToList(UiDraw ui, bool onEdge)
    {
        var to = onEdge ? RowFor(_listRows, _list.Selected) : -1;
        onEdge = to >= 0;  // no row to go to: Left stays Dear ImGui's, for the buttons under the list
        var held = onEdge && _wasOnEdge;
        var pressed = PressedOn(ui, onEdge, ref _wasOnEdge, UiKey.GamepadDpadLeft, UiKey.Left);
        if (!pressed && !(held && _pushedLeft)) return;
        _toRow = to;  // the next frame draws the row, in view by then
        _list.Selected = to;
        _focusKey = _listRows[to].Key;
        _list.Reveal();
    }

    /// <summary>The last list row the list's own arrows reach (also one that can not be pressed), -1 without one.</summary>
    internal static int LastStop(IReadOnlyList<EmfWindowRow> rows)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
            if (rows[i].Type is not (EmfWindowRow.Heading or EmfWindowRow.Separator)) return i;
        return -1;
    }

    /// <summary>The last list row that can be pressed: where Up from a foot button goes (<see cref="RowFor"/> says why not to
    /// the last one of all); -1 without one.</summary>
    internal static int LastPress(IReadOnlyList<EmfWindowRow> rows)
    {
        for (var i = rows.Count - 1; i >= 0; i--) if (rows[i].Clickable) return i;
        return -1;
    }

    /// <summary>The foot's first button that can be pressed, -1 without one.</summary>
    internal static int FirstStop(IReadOnlyList<EmfWindowRow> buttons)
    {
        for (var i = 0; i < buttons.Count; i++) if (TakesFocus(buttons[i])) return i;
        return -1;
    }

    // Down on the last row goes to whatever is nearest, often the card, and the foot's buttons were hard to reach. It goes to
    // the first of them, and Up from a foot button to the last row. The press that brought the focus there does not count:
    // it moved the focus at the start of this same frame, so the row or button must have had it in the frame before too.
    private bool PressedOn(UiDraw ui, bool focused, ref bool was, UiKey pad, UiKey key)
    {
        var held = focused && was;
        was = focused;
        return focused && (ui.KeyPressed(pad, claim: true) | ui.KeyPressed(key, claim: true)) && held;
    }

    private void FocusFromList(UiDraw ui, EmfWindowRow row)
    {
        if (!_toCard || !TakesFocus(row)) return;
        _toCard = false;
        ui.FocusKeyboardHere();
    }

    /// <summary>Whether the right stick scrolls the card: not while the focus is on the card (Dear ImGui does it then), nor
    /// while it is in a list that scrolls itself.</summary>
    internal static bool StickMoves(bool cardFocus, bool listFocus, bool listFits) => !cardFocus && (!listFocus || listFits);

    /// <summary>How far the card scrolls, in pixels (down positive), for the stick's tilt (up positive) over
    /// <paramref name="seconds"/>: the square of the tilt, 1100 units a second at full tilt; a long frame counts as 0.1 s.</summary>
    internal static float StickScroll(float tilt, float seconds, float unit) =>
        float.IsFinite(tilt) ? -tilt * Math.Abs(tilt) * 1100f * unit * Math.Clamp(seconds, 0f, 0.1f) : 0f;

    // The left pane: every row but the buttons as a list row, the buttons in the pane's foot.
    private void DrawList(UiDraw ui, UiKit k, UiRect book, EmfWindowModel window, IEmfWindowService service)
    {
        k.BookHead(book, window.Title.Length > 0 ? window.Title : window.Id, window.Counter.Length > 0 ? window.Counter : null);
        var (search, list, foot) = k.BookLayout(book);
        var top = search.Y;  // no search box: the list starts where it would be
        var footStop = FirstStop(_footButtons);
        var toFoot = false;
        var lastPress = LastPress(_listRows);
        _toLast &= lastPress >= 0;  // the list may have changed since
        // Where the focus leaves is drawn before where it goes: Dear ImGui goes back to the focused item's region when it comes
        // to that item, and a focus request made before it is lost.
        var footFirst = _toLast;
        if (footFirst) DrawFoot();
        k.At(list.X, top);
        if (ui.BeginChild("##kemf.rows", list.Width, list.Y + list.Height - top, UiChildFlags.NavFlattened,
                UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
        {
            if (_list.Begin(ui, "kemf.list", _listRows.Count, k.Tokens.Metric(UiMetric.LibraryRow)))
            {
                var last = LastStop(_listRows);
                var onLast = false;
                foreach (var i in _list.Visible)
                {
                    var r = _listRows[i];
                    if (_list.IsCaption(i))
                    {
                        var capTrail = r.Trailing.Length > 0 ? r.Trailing : r.Subtitle.Length > 0 ? r.Subtitle : null;
                        ui.ListCaption(r.Text, capTrail);
                        continue;
                    }
                    var title = r.Type == EmfWindowRow.Slot && (r.Flags & EmfWindowRow.EmptyFlag) != 0 && r.Text.Length == 0 ? "-" : r.Text;
                    var trailing = r.Trailing.Length > 0 ? r.Trailing : r.Count > 0 ? "x" + UiKit.CountText(r.Count) : null;
                    // no row has a picture: no empty slot for one. The list's one-line row then, with the two lines
                    // drawn over it when the row has a second one (as Kiln's own log list does)
                    var twoLines = !_pictures && r.Subtitle.Length > 0;
                    var row = new UiRowContent
                    {
                        Title = twoLines ? null : title, Subtitle = _pictures && r.Subtitle.Length > 0 ? r.Subtitle : null, Trailing = trailing,
                        Badge = r.Badge.Length > 0 ? r.Badge : null, Icon = Picture(service, r), SmallIcon = !_pictures,
                    };
                    var off = r.Disabled || !r.Clickable;
                    if ((_toLast && i == lastPress) || _toRow == i)
                    {
                        _toLast = false;
                        _toRow = -1;
                        ui.FocusKeyboardHere();
                    }
                    if (ui.ListRow("##kemf.row" + i, row, new UiWidgetOptions { Selected = r.Selected, Disabled = off }))
                    {
                        if (r.Key.Length > 0) _focusKey = r.Key;
                        Click(service, window, r);
                    }
                    onLast |= i == last && ui.LastWidget.Focused;
                    RightClick(ui, service, window, r);
                    if (twoLines)
                    {
                        var st = ui.LastWidget;
                        if (st.Width > 0)
                        {
                            var fill = st.Focused && k.NavVisible;
                            var (_, nh) = k.Measure("Ag", GameTextStyle.UiListName, 23);
                            var (_, sh) = k.Measure("Ag", GameTextStyle.UiSecondary, 18);
                            float tx = st.MinX + k.U(11), room = st.Width * 0.55f, ty = (st.MinY + st.MaxY) / 2 - (nh + k.U(4) + sh) / 2;
                            k.Text(tx, ty, k.Fit(title, GameTextStyle.UiListName, 23, room), GameTextStyle.UiListName, 23,
                                off ? UiToken.Sub : fill ? UiToken.FocusInk : UiToken.Ink);
                            k.Text(tx, ty + nh + k.U(4), k.Fit(r.Subtitle, GameTextStyle.UiSecondary, 18, room), GameTextStyle.UiSecondary, 18,
                                fill ? UiToken.FocusSub : UiToken.Sub);
                        }
                    }
                    if (r.Tooltip.Length > 0) ui.InfoTip(r.Tooltip);
                }
                if (_list.SelectionMoved && _list.Selected >= 0 && _list.Selected < _listRows.Count)
                {
                    var movedKey = _listRows[_list.Selected].Key;
                    _focusKey = movedKey.Length > 0 ? movedKey : null;
                }
                _list.End();
                RightToCard(ui, window);
                if (footStop >= 0) toFoot = PressedOn(ui, onLast, ref _wasOnLast, UiKey.GamepadDpadDown, UiKey.Down);
            }
        }
        ui.EndChild();
        if (!footFirst) DrawFoot();

        void DrawFoot()
        {
            var mid = k.BookFoot(foot, _listRows.Count == 0 ? null : k.RangeText(_list));
            var right = foot.X + foot.Width;
            _seenRowKeys.Clear();
            var onFoot = false;
            for (var i = _footButtons.Count - 1; i >= 0; i--)  // from the right, in the mod's order
            {
                if (toFoot && i == footStop) ui.FocusKeyboardHere();
                var b = _footButtons[i];
                var label = TextFit.NoId(b.Text);
                var (w, h) = k.ButtonSize(label, compact: true);
                if (k.ButtonAt(right - w, mid - h / 2, ButtonId(b.Text, b.Key, Occurrence(b.Key), "##kemf.foot" + i), UiButtonKind.Secondary,
                        new UiWidgetOptions { Compact = true, Disabled = b.Disabled, Selected = b.Selected }))
                    Click(service, window, b);
                onFoot |= ui.LastWidget.Focused;
                RightClick(ui, service, window, b);
                if (b.Tooltip.Length > 0) ui.InfoTip(b.Tooltip);
                right -= w + k.U(10);
            }
            if (lastPress >= 0 && PressedOn(ui, onFoot, ref _wasOnFoot, UiKey.GamepadDpadUp, UiKey.Up))
            {
                _toLast = true;  // the next frame draws the row, in view by then
                _list.Selected = lastPress;
                _focusKey = _listRows[lastPress].Key;
                _list.Reveal();
            }
        }
    }

    // The right pane: a heading first is the card's top (picture, caption, name); the rows scroll in the body below; the
    // window's actions are pinned to the bottom.
    private void DrawDetail(UiDraw ui, UiKit k, UiRect info, EmfWindowModel window, IEmfWindowService service)
    {
        var rows = window.Detail;
        var onEdge = false;  // the focus is on its line's first control that can take it, and not typing in it
        var lineStop = false;  // the line has such a control already
        float x0 = info.X + k.U(35), x1 = info.X + info.Width - k.U(35);
        var bottom = k.InspectorFootBottom(info);
        var gap = k.U(10);
        var first = 0;
        float y;
        if (rows[0].Type == EmfWindowRow.Heading)
        {
            y = k.InspectorTop(info, Picture(service, rows[0]), rows[0].Subtitle, rows[0].Text);
            first = 1;
        }
        else
        {
            y = info.Y + k.U(30);
        }
        var pinned = rows.Count;
        var bh = k.ButtonHeight();
        var n = window.Actions.Count;
        var lines = (n + 3) / 4;
        var flowBottom = bottom - lines * (bh + gap);

        // a button with a sign for a label ("+") is a small square one
        float ButtonW(EmfWindowRow b)
        {
            var shown = TextFit.NoId(b.Text);
            return shown.Length <= 2 ? bh : k.ButtonSize(shown).Width;
        }
        // the room the buttons standing beside row i take
        float Reserve(int i)
        {
            float sum = 0;
            for (var j = i + 1; j < pinned && rows[j].SameLine && rows[j].Type == EmfWindowRow.Button; j++) sum += ButtonW(rows[j]) + gap;
            return sum;
        }

        // the scrolling flow: a row under the last one, or beside it with same_line; uses the game look's thin rail
        // when the card is longer than the pane, and draws no rail or scroll when it fits
        if (first < pinned && DetailBodyBox(x0, x1, y, flowBottom, k.Scale, out var cx0, out var cx1, out var ctop, out var cbot, out var pad))
        {
            _seenBoxKeys.Clear();
            _seenRowKeys.Clear();
            var body = k.BeginBody("kemf.detail", cx0, cx1, ctop, cbot);
            float bx0 = body.X0 + pad, bx1 = body.X1;
            float lineX = bx0, lineY = body.Top + pad, lineH = 0;
            var cardFocus = false;  // the focus is on one of the card's own controls
            for (var i = first; i < pinned; i++)
            {
                var r = rows[i];
                var beside = r.SameLine && i > first;
                float x = beside ? lineX : bx0, top = beside ? lineY : lineY + lineH + (i > first ? k.U(8) : 0);
                float w = 0, h = 0;
                var hasWidget = false;
                if (!beside) lineStop = false;
                var nth = r.Input ? 0 : Occurrence(r.Key);
                var id = r.Key.Length > 0 && !r.Input ? RowId(r.Key, nth) : "##kemf.d" + i;
                if (_toCardAny || top + 1 >= ctop) FocusFromList(ui, r);  // not one that is scrolled away above, unless all are
                switch (r.Type)
                {
                    case EmfWindowRow.Text_ when r.Input:
                    {
                        hasWidget = true;
                        // the box takes the line up to a button that stands beside it
                        w = Math.Max(k.U(120), bx1 - x - Reserve(i));
                        h = bh;
                        var limit = r.Max > 0 ? r.Max : 64;
                        var incoming = Sanitize(r.Text, limit);
                        if (!_boxes.TryGetValue(r.Key, out var box)) _boxes[r.Key] = box = new Box { Text = incoming, From = incoming };
                        box.Text = BoxText(box.Text, box.From, incoming, box.Typing);
                        if (!box.Typing) box.From = incoming;
                        _seenBoxKeys.TryGetValue(r.Key, out var occ);
                        _seenBoxKeys[r.Key] = occ + 1;
                        ui.PlaceNextWidget(x, top, x + w, top + h);
                        if (ui.TextBox(BoxId(r.Key, occ), ref box.Text, r.Hint, BoxMaxBytes(box.Text, limit),
                                new UiWidgetOptions { Disabled = r.Disabled }))
                            box.Text = Sanitize(box.Text, limit);
                        var state = ui.LastWidget;
                        if (!r.Disabled && EmfWindowBoard.Chosen(state, UiWidgets.Input.Device, _pressedA))
                        {
                            box.Typing = false;  // from the next frame the letter board has the text
                            _board.Open(r, box.Text);
                        }
                        else if (state.Submitted)
                        {
                            box.Typing = false;
                            box.From = incoming;
                            service.Event(window.Serial, EmfWindowNative.InputEvent, r.Key, box.Text);
                        }
                        else if (state.Cancelled || state.GestureEnd || r.Disabled)
                        {
                            box.Typing = false;  // left without confirming: nothing is sent
                        }
                        else
                        {
                            box.Typing = state.Active;
                        }
                        break;
                    }
                    case EmfWindowRow.Text_:
                    {
                        // the text leaves room for the buttons that stand beside it and for trailing text, centred on buttons
                        var reserve = Reserve(i);
                        w = Math.Max(k.U(40), bx1 - x - reserve);
                        var ty = reserve > 0 ? top + Math.Max(0, (bh - k.LineHeight(GameTextStyle.UiBody, 21)) / 2) : top;
                        var trailW = r.Trailing.Length > 0 ? k.Measure(r.Trailing, GameTextStyle.UiBody, 21).Width + k.U(12) : 0;
                        var textW = Math.Max(k.U(40), w - trailW);
                        h = k.Paragraph(x, ty, textW, r.Text, GameTextStyle.UiBody, 21, r.Dim || r.Disabled ? UiToken.Sub : UiToken.Ink, maxLines: 6,
                            lineGap: 1.3f);
                        if (r.Trailing.Length > 0)
                        {
                            k.Text(x + w, ty, r.Trailing, GameTextStyle.UiBody, 21, UiToken.Sub, TextAlign.Right);
                            h = Math.Max(h, k.LineHeight(GameTextStyle.UiBody, 21));
                        }
                        if (reserve > 0) h = Math.Max(h + (ty - top), bh);
                        if (r.Tooltip.Length > 0 && h > 0)
                        {
                            k.At(x, top);
                            ui.Space(w, h);
                            hasWidget = true;
                        }
                        break;
                    }
                    case EmfWindowRow.Heading:
                    case EmfWindowRow.Separator:
                        if (r.Text.Length > 0 || r.Trailing.Length > 0 || r.Subtitle.Length > 0)
                        {
                            var end = k.Divider(bx0, bx1, top, r.Text, r.Trailing.Length > 0 ? r.Trailing : r.Subtitle.Length > 0 ? r.Subtitle : null);
                            h = end - top;
                        }
                        else
                        {
                            k.Rule(bx0, bx1, top + k.U(6));
                            h = k.U(12);
                        }
                        x = bx0;
                        w = bx1 - bx0;
                        break;
                    case EmfWindowRow.Button:
                    {
                        hasWidget = true;
                        w = Math.Min(ButtonW(r), bx1 - x);
                        h = bh;
                        if (k.ButtonAt(x, top, ButtonId(r.Text, r.Key, nth, id), UiButtonKind.Secondary,
                                new UiWidgetOptions { Disabled = r.Disabled, Selected = r.Selected, Width = w / k.Scale }, bx1 - x))
                            Click(service, window, r);
                        RightClick(ui, service, window, r);
                        break;
                    }
                    case EmfWindowRow.Row:
                    case EmfWindowRow.Slot:
                    {
                        hasWidget = true;
                        w = bx1 - x;
                        h = k.U(64);
                        var title = r.Type == EmfWindowRow.Slot && (r.Flags & EmfWindowRow.EmptyFlag) != 0 && r.Text.Length == 0 ? "-" : r.Text;
                        ui.PlaceNextWidget(x, top, x + w, top + h);
                        var content = new UiRowContent
                        {
                            Title = title, Subtitle = r.Subtitle.Length > 0 ? r.Subtitle : null,
                            Trailing = r.Trailing.Length > 0 ? r.Trailing : r.Count > 0 ? "x" + UiKit.CountText(r.Count) : null,
                            Badge = r.Badge.Length > 0 ? r.Badge : null, Icon = Picture(service, r), SmallIcon = true, Height = 64,
                        };
                        if (ui.ListRow(id, content, new UiWidgetOptions { Selected = r.Selected, Disabled = r.Disabled || !r.Clickable }))
                            Click(service, window, r);
                        RightClick(ui, service, window, r);
                        break;
                    }
                    case EmfWindowRow.Bar:
                        hasWidget = true;
                        w = bx1 - x;
                        h = k.U(30);
                        ui.PlaceNextWidget(x, top, x + w, top + k.U(26));
                        ui.Meter(id, r.Value, r.Text.Length > 0 ? r.Text : null,
                            new UiWidgetOptions { Width = w / Math.Max(0.01f, UiWindowChrome.WidgetScale) });  // it takes its width in units, not from its place
                        break;
                    case EmfWindowRow.Image:
                    {
                        h = k.U((r.Height > 0 ? r.Height : 6) * 24);
                        var picture = Picture(service, r);
                        w = picture is { Height: > 0 } ? Math.Min(bx1 - x, h * picture.Width / picture.Height) : h;
                        if (picture is not null)
                        {
                            hasWidget = true;
                            k.At(x, top);
                            ui.Image(picture, w, h);
                            if (r.Clickable)
                            {
                                if (k.Hit(id, x, top, x + w, top + h).Clicked) Click(service, window, r);
                                RightClick(ui, service, window, r);
                            }
                        }
                        break;
                    }
                }
                if (hasWidget)
                {
                    if (IsStop(r)) cardFocus |= ui.LastWidget.Focused;
                    if (IsStop(r) && !r.Disabled)
                    {
                        if (!lineStop) onEdge |= ui.LastWidget is { Focused: true, Active: false };
                        lineStop = true;
                    }
                    if (r.Tooltip.Length > 0) ui.InfoTip(r.Tooltip);
                }
                lineH = beside ? Math.Max(lineH, h) : h;
                lineY = top;
                lineX = x + w + gap;
            }
            if (_detailReset)
            {
                _detailReset = false;
                k.ScrollTo(0);
            }
            else
            {
                // Dear ImGui scrolls what has the focus. With the focus elsewhere in the window the stick moves the card, or
                // a controller player could not read past its fold, nor reach a text box there
                var now = _clock.Elapsed.TotalSeconds;
                var move = StickMoves(cardFocus, _list.Focused, _list.Fits)
                    ? StickScroll(UiWidgets.Input.RightStick.Y, (float)(now - _stickAt), k.U(1)) : 0;
                _stickAt = now;
                if (move != 0 && ui.HasLayout) k.ScrollTo(ui.Cursor.ScrollY + move);
            }
            k.EndBody(DetailBodyEnd(lineY + lineH, pad));
        }

        // the actions, in lines of up to four pinned at the bottom (after the body for natural Tab/d-pad order)
        _seenRowKeys.Clear();
        for (var i = 0; i < n; i++)
        {
            var b = window.Actions[i];
            int line = i / 4, inLine = Math.Min(4, n - line * 4), col = i % 4;
            var w = (x1 - x0 - gap * (inLine - 1)) / inLine;
            float bx = x0 + col * (w + gap), by = bottom - (lines - line) * (bh + gap) + gap;
            FocusFromList(ui, b);
            ui.PlaceNextWidget(bx, by, bx + w, by + bh);
            if (ui.ActionButton(ButtonId(b.Text, b.Key, Occurrence(b.Key), "##kemf.pin" + i), i == 0 ? UiButtonKind.Primary : UiButtonKind.Secondary,
                    new UiWidgetOptions { Disabled = b.Disabled, Selected = b.Selected }))
                Click(service, window, b);
            if (col == 0) lineStop = false;
            if (!b.Disabled)
            {
                if (!lineStop) onEdge |= ui.LastWidget.Focused;
                lineStop = true;
            }
            RightClick(ui, service, window, b);
            if (b.Tooltip.Length > 0) ui.InfoTip(b.Tooltip);
        }
        LeftToList(ui, onEdge);
    }
}
