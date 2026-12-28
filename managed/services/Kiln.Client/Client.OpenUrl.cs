// SPDX-License-Identifier: MIT
// Client.OpenUrl (mod API 0.2.30, docs/kiln/client.md "Opening a link"): a link in the player's browser, only after the
// player said so in a Kiln dialog that shows the full host. The URL rules here are also the server windows' (Kiln.Blocks
// ServerLinkRow): an absolute https URL (http only for 127.0.0.1, ::1 or localhost), at most 2048 characters, no user info.
// A refused URL is never written to a log (it may be a one-time link): only why it was refused, once per reason. What the
// dialog names, the browser opens and Copy puts on the clipboard is the link's ASCII form (UrlRules.Canonical): the ASCII
// host the dialog shows and the rest percent-escaped, so no quote, space or other character a protocol handler's command
// line could split on ever reaches ShellExecuteW.
// Capability client.open_url: a game client whose overlay can ask.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>What <see cref="Client.OpenUrl"/> did. Since mod API 0.2.30.</summary>
public enum UrlOpenResult
{
    /// <summary>The player chose Open and the system browser was asked to open the link.</summary>
    Opened,
    /// <summary>The player chose Cancel (or Copy: the link went to the clipboard and was not opened).</summary>
    Declined,
    /// <summary>Not opened: a URL that breaks the rules, or the game has no focus (a warn-once log line says why, never the URL).</summary>
    Refused,
    /// <summary>Not opened: no overlay to ask the player (a dedicated server, or a game without Kiln's overlay).</summary>
    Unavailable,
}

public static unsafe partial class Client
{
    /// <summary>The capability row of <see cref="OpenUrl"/>.</summary>
    internal const string OpenUrlCapability = "client.open_url";

    /// <summary>Asks the player (a Kiln dialog showing the full host and "Open" / "Copy" / "Cancel") and opens
    /// <paramref name="url"/> in the system browser (Windows: ShellExecuteW "open"; under Proton that is the host's
    /// browser through winebrowser). Only absolute https URLs (http only for 127.0.0.1, ::1, localhost), at most 2048
    /// characters, no user info. Refused while the game has no focus. Game client only. Since mod API 0.2.30.</summary>
    /// <returns>Opened; Declined (Cancel); Refused (a bad URL, with a warn-once log line); Unavailable (no overlay to ask).</returns>
    [ClientOnly, AnyThread]
    public static Task<UrlOpenResult> OpenUrl(string url) => UrlOpener.Open(url);
}

/// <summary>The player's answer in the link dialog.</summary>
internal enum UrlPromptAnswer
{
    Open,
    Copy,
    Cancel,
    /// <summary>The dialog could not be shown (the overlay went away, too many waiting).</summary>
    Unavailable,
}

/// <summary>The URL rules of <see cref="Client.OpenUrl"/> and of server windows' links.</summary>
internal static class UrlRules
{
    public const int MaxLength = 2048;

    /// <summary>Null when <paramref name="url"/> may be opened, else why not (never quoting it).</summary>
    public static string? Problem(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "no URL";
        if (url.Length > MaxLength) return $"a link is at most {MaxLength} characters";
        foreach (var c in url)
            if (c <= ' ' || c == '\x7f' || c == '\\' || char.IsWhiteSpace(c) || char.IsControl(c)) return "a link has no spaces, backslashes or control characters";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "not an absolute URL";
        var scheme = u.Scheme;
        if (scheme != Uri.UriSchemeHttps && !(scheme == Uri.UriSchemeHttp && ThisPc(u)))
            return "only https links (http only for this PC: 127.0.0.1, ::1 or localhost)";
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return "not an absolute URL";
        var authority = url[(schemeEnd + 3)..];
        var end = authority.IndexOfAny(['/', '?', '#']);
        if (end >= 0) authority = authority[..end];
        if (authority.Contains('@') || u.UserInfo.Length > 0) return "a link with a user name or password in it";
        if (u.Host.Length == 0) return "a link has a host";
        return null;
    }

    private static bool ThisPc(Uri u) =>
        u.HostNameType == UriHostNameType.Dns ? string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        : u.HostNameType == UriHostNameType.IPv4 ? u.Host == "127.0.0.1"
        : u.HostNameType == UriHostNameType.IPv6 && u.Host == "[::1]";

    /// <summary>The host as the dialog shows it: the ASCII (punycode) name, so that look-alike letters cannot pass for
    /// another site, with the port when it is not the scheme's own.</summary>
    public static string HostOf(string url)
    {
        var u = new Uri(url, UriKind.Absolute);
        return AsciiHost(u);
    }

    private static string AsciiHost(Uri u)
    {
        var host = u.HostNameType == UriHostNameType.IPv6 ? u.Host : u.IdnHost;
        return u.IsDefaultPort ? host : $"{host}:{u.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The link as the browser and the clipboard get it: the scheme, the ASCII host the dialog shows (with a port
    /// that is not the scheme's own), and the path, query and fragment percent-escaped. Only printable ASCII without a quote,
    /// a space, angle brackets, a backslash, braces, a bar, a caret or a backtick: ShellExecuteW puts the link into the
    /// protocol handler's registered command line ("%1"), where a quote would end the argument and start another. Null when
    /// <see cref="Problem"/> refuses the link or its ASCII form is longer than <see cref="MaxLength"/>.</summary>
    public static string? Canonical(string? url)
    {
        if (Problem(url) is not null) return null;
        var u = new Uri(url!, UriKind.Absolute);
        var s = u.Scheme + "://" + AsciiHost(u) + u.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.UriEscaped);
        if (s.Length > MaxLength) return null;
        foreach (var c in s)
            if (c is <= ' ' or >= '\x7f' or '"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}') return null;
        return s;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The host the dialog would show for a link given as UTF-8 (a server window's Sensitive link, which becomes a
    /// string only for Show, Open and Copy): only the scheme and the authority are decoded, never the path or the query
    /// that hold the credential. Null when they are not those of a link <see cref="Problem"/> allows.</summary>
    public static string? HostOfUtf8(ReadOnlySpan<byte> url)
    {
        var sep = url.IndexOf("://"u8);
        if (sep is <= 0 or > 16) return null;
        var rest = url[(sep + 3)..];
        var end = rest.IndexOfAny("/?#"u8);
        var head = url[..(sep + 3 + (end < 0 ? rest.Length : end))];
        string origin;
        try { origin = StrictUtf8.GetString(head) + "/"; }
        catch (DecoderFallbackException) { return null; }
        return Problem(origin) is null ? HostOf(origin) : null;
    }
}

/// <summary>Client.OpenUrl's steps, with seams for tests: the prompt (Kiln.Ui draws it), the focus, the launch.</summary>
internal static class UrlOpener
{
    /// <summary>Kiln.Ui's dialog: (url, host) to the player's answer. Null: no overlay can ask.</summary>
    internal static Func<string, string, Task<UrlPromptAnswer>>? Prompt;
    internal static Func<bool> IsGameClient = static () =>
    {
        try { return Client.Available && Client.IsClient; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException) { return false; }
    };
    internal static Func<bool> HasFocus = GameHasFocus;
    internal static Func<string, bool> Launch = ShellOpen;
    internal static Func<string, bool> Copy = ClipboardText.Set;
    internal static Action<string> Warn = static text =>
    {
        try { Backend.Current.Log(0, LogLevel.Warn, text); }
        catch (Exception) { }
    };

    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    private static void WarnOnce(string reason)
    {
        lock (Warned)
            if (!Warned.Add(reason)) return;
        Warn($"Client.OpenUrl: a link was refused: {reason} (the link itself is not logged)");
    }

    internal static void ResetForTests()
    {
        lock (Warned) Warned.Clear();
    }

    public static async Task<UrlOpenResult> Open(string url)
    {
        if (UrlRules.Problem(url) is { } problem)
        {
            WarnOnce(problem);
            return UrlOpenResult.Refused;
        }
        // from here on only the ASCII form: the dialog names its host, the browser and the clipboard get it
        if (UrlRules.Canonical(url) is not { } ascii)
        {
            WarnOnce("a link that has no plain ASCII form of at most 2048 characters");
            return UrlOpenResult.Refused;
        }
        url = ascii;
        if (!IsGameClient() || Prompt is not { } prompt) return UrlOpenResult.Unavailable;
        if (!HasFocus())
        {
            WarnOnce("the game window does not have the focus");
            return UrlOpenResult.Refused;
        }
        UrlPromptAnswer answer;
        try { answer = await prompt(url, UrlRules.HostOf(url)).ConfigureAwait(false); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { return UrlOpenResult.Unavailable; }
        switch (answer)
        {
            case UrlPromptAnswer.Open:
                if (Launch(url)) return UrlOpenResult.Opened;
                WarnOnce("the system could not open the browser");
                return UrlOpenResult.Refused;
            case UrlPromptAnswer.Copy:
                Copy(url);
                return UrlOpenResult.Declined;
            case UrlPromptAnswer.Unavailable:
                return UrlOpenResult.Unavailable;
            default:
                return UrlOpenResult.Declined;
        }
    }

    // ---- Windows (and Wine) ------------------------------------------------------------------------------------------

    internal static bool GameHasFocus()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var w = GetForegroundWindow();
            if (w == 0) return false;
            GetWindowThreadProcessId(w, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    // ShellExecuteW on a thread of its own (it may block, and wants a single-threaded apartment), never the game's
    private static bool ShellOpen(string url)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var ok = false;
        var t = new Thread(() =>
        {
            try { ok = ShellExecuteW(0, "open", url, null, null, 1) > 32; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { ok = false; }
        }) { IsBackground = true, Name = "kiln-open-url" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return t.Join(TimeSpan.FromSeconds(10)) && ok;
    }

    [DllImport("user32")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern nint ShellExecuteW(nint hwnd, string operation, string file, string? parameters, string? directory, int show);
}

/// <summary>Text onto the system clipboard (Windows and Wine: CF_UNICODETEXT), for the dialogs' Copy, and from it for a Paste
/// the player clicked.</summary>
internal static unsafe class ClipboardText
{
    // The platform seam keeps ownership/failure tests off the runner's real clipboard.
    internal class Platform
    {
        internal virtual nint Owner()
        {
            var w = GetForegroundWindow();
            GetWindowThreadProcessId(w, out var pid);
            return pid == (uint)Environment.ProcessId ? w : 0;
        }
        internal virtual bool Open(nint owner) => OpenClipboard(owner);
        internal virtual bool Close() => CloseClipboard();
        internal virtual bool Empty() => EmptyClipboard();
        internal virtual nint Allocate(nuint bytes) => GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, bytes);
        internal virtual nint Lock(nint h) => GlobalLock(h);
        internal virtual bool Unlock(nint h) => GlobalUnlock(h);
        internal virtual nint Free(nint h) => GlobalFree(h);
        internal virtual nint Put(nint h) => SetClipboardData(13 /* CF_UNICODETEXT */, h);
        internal virtual nint Take() => GetClipboardData(13 /* CF_UNICODETEXT */);
        internal virtual nuint Size(nint h) => GlobalSize(h);
    }

    public static bool Set(string text) => OperatingSystem.IsWindows() && SetWithPlatform(text, new Platform());

    internal static bool SetWithPlatform(string text, Platform api)
    {
        try
        {
            // EmptyClipboard after OpenClipboard(NULL) leaves a NULL owner: SetClipboardData then fails. Win32
            // permits this HWND to belong to another thread; no delayed rendering or thread-owned window is used.
            var owner = api.Owner();
            if (owner == 0) return false;
            var bytes = ((nuint)text.Length + 1) * 2;
            var h = api.Allocate(bytes);
            if (h == 0) return false;
            try
            {
                var p = api.Lock(h);
                if (p == 0) return false;
                try
                {
                    fixed (char* s = text) Buffer.MemoryCopy(s, (void*)p, (long)bytes, text.Length * 2);
                    ((char*)p)[text.Length] = '\0';
                }
                finally { api.Unlock(h); }
                // Prepare the allocation before emptying: allocation/lock failures must not erase the old clipboard.
                if (!api.Open(owner)) return false;
                try
                {
                    if (!api.Empty() || api.Put(h) == 0) return false;
                    h = 0;  // only a successful SetClipboardData transfers ownership to Windows
                    return true;
                }
                finally { api.Close(); }
            }
            finally
            {
                if (h != 0) api.Free(h);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>The text on the clipboard, its first <paramref name="max"/> characters; null when there is none, or it cannot be
    /// read. Only for a click of the player's: what is there is theirs.</summary>
    public static string? Get(int max) => OperatingSystem.IsWindows() ? GetWithPlatform(max, new Platform()) : null;

    internal static string? GetWithPlatform(int max, Platform api)
    {
        try
        {
            var owner = api.Owner();
            if (owner == 0 || max <= 0 || !api.Open(owner)) return null;
            try
            {
                var h = api.Take();  // the clipboard's own: never freed here
                if (h == 0) return null;
                var p = api.Lock(h);
                if (p == 0) return null;
                try
                {
                    // another program made it: it need not end in a zero, so never past its size
                    var text = new ReadOnlySpan<char>((void*)p, (int)Math.Min(api.Size(h) / 2, (nuint)max));
                    var end = text.IndexOf('\0');
                    return new string(end < 0 ? text : text[..end]);
                }
                finally { api.Unlock(h); }
            }
            finally { api.Close(); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint h);
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint h);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint h);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint h);
}
