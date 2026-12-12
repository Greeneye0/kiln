// SPDX-License-Identifier: MIT
// Kiln's toasts in the game look (0.2.0-dev.32.2, the approved design's plate 10), drawn by kiln.ui.chrome (kiln_ui_chrome.h
// toasts): the transient stack at the left of the play view (the tone's icon and edge, the kind as a caption, the message's
// first line as its title and the rest wrapped under it, entering one after another with the game's notice sound), and a
// server notice (NoticePlace.TopCenter) under the compass with Kiln's mark. Hud.Toast's text: its first line is the title,
// the lines after it the body. In another look (Kiln's ember, a mod's theme) the toasts stay as they were (UiEngine).
namespace Kiln;

/// <summary>A toast waiting or showing (UiEngine's list): the text, the kind, its place, its time.</summary>
internal sealed class ToastItem
{
    private static long _ids;

    /// <summary>How long a toast the player clicks away takes to leave once dismissed (the fallback look's fade).</summary>
    internal const double LeaveSeconds = 0.5;

    internal ToastItem(string text, ToastKind kind, double seconds, HudAnchor at, DateTime now, bool dismiss = false)
    {
        Text = text;
        Kind = kind;
        At = at;
        Start = now;
        Seconds = seconds;
        Dismiss = dismiss;
        Until = dismiss ? DateTime.MaxValue : now.AddSeconds(seconds);
        Id = Interlocked.Increment(ref _ids);
        (Title, Body) = UiToastsLook.Split(text, UiToastsLook.PlaceOf(at) == ChromeNative.PlaceTopCenter);
    }

    public string Text { get; }
    public ToastKind Kind { get; }
    public HudAnchor At { get; }
    public DateTime Start { get; }
    /// <summary>When it leaves: its timer's end, or (one the player clicks away) never until <see cref="DismissAt"/>.</summary>
    public DateTime Until { get; private set; }
    public double Seconds { get; }
    /// <summary>One the player clicks away (0.2.0-dev.32.11, the mods-did-not-start notice): no timer; a click on it, a click
    /// on a game screen with a free pointer, or the Kiln menu opening dismisses it (UiEngine.DismissToasts). Never input of
    /// its own: the click reaches the game.</summary>
    public bool Dismiss { get; }
    /// <summary>When it was dismissed (null: not yet, or an everyday toast).</summary>
    public DateTime? DismissedAt { get; private set; }

    /// <summary>Dismisses it at <paramref name="now"/> (it leaves from there); false when it is not one the player clicks
    /// away, or was dismissed already.</summary>
    internal bool DismissAt(DateTime now)
    {
        if (!Dismiss || DismissedAt is not null) return false;
        DismissedAt = now;
        Until = now.AddSeconds(LeaveSeconds);
        return true;
    }

    /// <summary>How long kiln.ui.chrome holds it after it entered: its seconds, or (one the player clicks away) until it was
    /// dismissed, otherwise a rolling day ahead of its age (the native timer can never catch it, including on an older
    /// kiln.ui that ignores the flags).</summary>
    internal double HoldMs(DateTime now) => !Dismiss ? Seconds * 1000
        : DismissedAt is { } d ? Math.Max(0, (d - Start).TotalMilliseconds - Math.Max(0, DelayMs))
        : Math.Max(0, (now - Start).TotalMilliseconds) + TimeSpan.FromDays(1).TotalMilliseconds;
    public long Id { get; }
    public string Title { get; }
    public string Body { get; }
    /// <summary>Its stagger, set by kiln.ui.chrome the first frame it is drawn (render thread; -1: not yet).</summary>
    public float DelayMs { get; set; } = -1;
}

internal static unsafe class UiToastsLook
{
    [ThreadStatic] private static byte[]? _text;

    /// <summary>The toasts and HUD lines take the game look: kiln.ui.chrome is here and the player's look is the game's.</summary>
    internal static bool Active => ChromeNative.Available && UiWindowChrome.IsGameLook(null, UiStyle.Player);

    /// <summary>Kiln.ToastKind / HudAnchor -> kiln.ui.chrome's place: the top centre is the server notice, the top corners their
    /// own stacks, every other anchor the design's stack at the left (window_skin.h place_of_anchor).</summary>
    internal static uint PlaceOf(HudAnchor at) => at switch
    {
        HudAnchor.TopCenter => ChromeNative.PlaceTopCenter,
        HudAnchor.TopLeft => ChromeNative.PlaceTopLeft,
        HudAnchor.TopRight => ChromeNative.PlaceTopRight,
        _ => ChromeNative.PlaceStack,
    };

    /// <summary>A toast's title (its first line) and body (the lines after it). A server notice is one message: its lines
    /// joined.</summary>
    internal static (string Title, string Body) Split(string text, bool oneMessage = false)
    {
        text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (oneMessage) return (string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), "");
        var i = text.IndexOf('\n');
        return i < 0 ? (text, "") : (text[..i].TrimEnd(), text[(i + 1)..].Trim());
    }

    /// <summary>The caption over a toast: its kind in words, or "Server notice".</summary>
    internal static string CaptionOf(ToastKind kind, uint place) => place == ChromeNative.PlaceTopCenter
        ? KilnText.T("toast.server_notice")
        : kind switch
        {
            ToastKind.Success => KilnText.T("toast.kind.success"),
            ToastKind.Warning => KilnText.T("toast.kind.warning"),
            ToastKind.Error => KilnText.T("toast.kind.error"),
            _ => KilnText.T("toast.kind.info"),
        };

    /// <summary>Draws <paramref name="items"/> (oldest first; render thread) and keeps each one's stagger. Returns the ones
    /// that are gone (the caller drops them).</summary>
    internal static List<ToastItem> Draw(IReadOnlyList<ToastItem> items, DateTime now, IReadOnlyList<UiRect>? panels = null)
    {
        var done = new List<ToastItem>();
        var t = ChromeNative.T;
        if (t == null || items.Count == 0) return done;
        var n = items.Count;
        var captions = new string[n];
        var places = new uint[n];
        var bytes = 0;
        for (var i = 0; i < n; i++)
        {
            places[i] = PlaceOf(items[i].At);
            captions[i] = CaptionOf(items[i].Kind, places[i]);
            bytes += System.Text.Encoding.UTF8.GetByteCount(captions[i]) + System.Text.Encoding.UTF8.GetByteCount(items[i].Title) +
                     System.Text.Encoding.UTF8.GetByteCount(items[i].Body);
        }
        if (_text == null || _text.Length < bytes) _text = GC.AllocateArray<byte>(Math.Max(1024, bytes * 2), pinned: true);
        var list = stackalloc ChromeNative.Toast[n];
        var text = _text;
        fixed (byte* buf = text)
        {
            var at = 0;
            for (var i = 0; i < n; i++)
            {
                var it = items[i];
                list[i] = new ChromeNative.Toast
                {
                    Size = (uint)sizeof(ChromeNative.Toast),
                    Tone = (uint)it.Kind,
                    Place = places[i],
                    Id = (ulong)it.Id,
                    Caption = Put(captions[i], text, buf, ref at),
                    Title = Put(it.Title, text, buf, ref at),
                    Body = Put(it.Body, text, buf, ref at),
                    AgeMs = (float)Math.Max(0, (now - it.Start).TotalMilliseconds),
                    HoldMs = (float)it.HoldMs(now),
                    DelayMs = it.DelayMs,
                    Flags = it.Dismiss && it.DismissedAt is null ? ChromeNative.ToastDismiss : 0,
                };
            }
            var ext = (ChromeNative.Extended*)t;
            if (panels is { Count: > 0 } && t->Header.Size >= sizeof(ChromeNative.Table) + sizeof(nint) && ext->ToastsAvoiding != null)
            {
                // Borrow this frame's pixels for the call. No registrations or pointers survive a toast pass.
                var boxes = panels as UiRect[] ?? panels.ToArray();
                fixed (UiRect* rects = boxes) ext->ToastsAvoiding(list, (uint)n, rects, (uint)boxes.Length);
            }
            else t->Toasts(list, (uint)n);
        }
        for (var i = 0; i < n; i++)
        {
            items[i].DelayMs = list[i].DelayMs;
            if ((list[i].Flags & ChromeNative.ToastClicked) != 0) items[i].DismissAt(now);  // a click on it (seen, never taken)
            if (list[i].State == ChromeNative.Done) done.Add(items[i]);
        }
        return done;
    }

    // One draw pass, newest notices first, in each of the fallback look's original stacks.
    internal sealed class FallbackStack(IReadOnlyList<UiRect> panels, float viewWidth, float viewHeight, float scale)
    {
        private readonly Dictionary<HudAnchor, float> _edges = [];
        private readonly List<UiRect>? _obstacles = panels.Count == 0 ? null : [.. panels];

        internal (float X, float Y) Place(HudAnchor anchor, float width, float height)
        {
            var top = anchor is HudAnchor.TopLeft or HudAnchor.TopCenter or HudAnchor.TopRight;
            var y = _edges.TryGetValue(anchor, out var edge) ? edge : top ? 90 * scale : viewHeight - 120 * scale;
            var x = anchor switch
            {
                HudAnchor.TopLeft or HudAnchor.BottomLeft => 20 * scale,
                HudAnchor.TopCenter => (viewWidth - width) / 2,
                _ => viewWidth - 20 * scale - width,
            };
            var gap = 8 * scale;
            // Advance the original stack, not the displaced one. Older notices can slide beside a
            // blocked column even when the first one has moved all the way to the opposite edge.
            _edges[anchor] = top ? y + height + gap : y - height - gap;
            if (_obstacles == null) return (x, top ? y : y - height);
            (x, y) = ClearPanels(_obstacles, x, y, width, height, gap, top, viewWidth, viewHeight);
            if (!top) y -= height;
            _obstacles.Add(new(x, y, width, height));
            return (x, y);
        }
    }

    // Fallback stacks grow down from y (top) or up from y (bottom). Try the stack direction first, then slide
    // sideways along the same edge if a panel blocks the column. A completely occupied view still shows the notice.
    internal static (float X, float Y) ClearPanels(IReadOnlyList<UiRect> panels, float x, float y, float width, float height,
        float gap, bool top, float viewWidth, float viewHeight)
    {
        if (panels.Count == 0) return (x, y);
        x = Math.Clamp(x, 0, Math.Max(0, viewWidth - width));
        var origin = Math.Clamp(top ? y : y - height, 0, Math.Max(0, viewHeight - height));
        y = top ? origin : origin + height;
        float Find(bool vertical, bool positive)
        {
            var at = vertical ? origin : x;
            var end = vertical ? viewHeight - height : viewWidth - width;
            // Each move clears at least one obstacle permanently in this direction.
            for (var pass = 0; pass <= panels.Count && at >= 0 && at <= end; ++pass)
            {
                var next = at;
                var left = vertical ? x : at;
                var upper = vertical ? at : origin;
                for (var i = 0; i < panels.Count; ++i)
                {
                    var b = panels[i];
                    var right = b.X + b.Width;
                    var bottom = b.Y + b.Height;
                    if (!(b.Width > 0 && b.Height > 0 && float.IsFinite(right) && float.IsFinite(bottom)) ||
                        right <= left || b.X >= left + width || bottom <= upper || b.Y >= upper + height) continue;
                    next = positive ? Math.Max(next, (vertical ? bottom : right) + gap)
                        : Math.Min(next, (vertical ? b.Y - height : b.X - width) - gap);
                }
                if (next == at) return at;
                at = next;
            }
            return float.NaN;
        }

        var shifted = Find(true, top);
        if (float.IsFinite(shifted)) return (x, top ? shifted : shifted + height);
        var right = Find(false, true);
        var left = Find(false, false);
        if (float.IsFinite(left) && (!float.IsFinite(right) || x - left < right - x)) return (left, y);
        return (float.IsFinite(right) ? right : x, y);
    }

    // `s` as UTF-8 at `at` in the pinned `text` (`buf` its address), moving `at` past it
    private static NativeStr Put(string s, byte[] text, byte* buf, ref int at)
    {
        var len = System.Text.Encoding.UTF8.GetBytes(s, 0, s.Length, text, at);
        var r = new NativeStr { Ptr = buf + at, Len = (nuint)len };
        at += len;
        return r;
    }
}
