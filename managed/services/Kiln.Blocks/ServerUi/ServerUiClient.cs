// SPDX-License-Identifier: MIT
// The client's side of Kiln's server windows (docs/kiln/services/server-ui.md). It keeps only what is on screen:
//  - A Hello (the server's key, a nonce) gets a fresh X25519 key pair for this connection and a HelloAck; a new Hello or
//    the link's loss forgets everything (keys, pages, links). The same Hello again (the server had no answer: ours was lost)
//    gets the same answer again.
//  - A page is taken only for a window the player opened here (a server can never pop one up), and only under the current
//    nonce. A Sensitive link is opened with this connection's private key into a pinned buffer kept while the window is
//    open; it is never logged and never put in a string until the player opens or copies it.
//  - A submit seals each Secret field's UTF-8 to the server's key (ServerUiWire.Seal) right away and clears the plaintext;
//    ids go out strictly increasing per nonce.
//  - Off (for every server or this one): no HelloAck is sent at all, or HelloAck {off: true} when it is turned off later.
//  - The HelloAck says v 2 (0.2.0-dev.33.4): a List with a seq is confirmed with a ListAck, also when the same list comes
//    again (our confirmation was lost); an older list arriving after a newer one is dropped (kiln#284). A List that comes
//    while off means our "off" was lost: it is said again.
//  - A Reply is confirmed with a ReplyAck of its submit id (to a server whose lists carry a seq: one that knows the message),
//    also when the same Reply comes again (our confirmation was lost), and takes effect once: a Reply for a submit no longer
//    waited for changes nothing (kiln#284 review: a Reply lost on the way left "Sending…" until the window closed).
//  - What is recorded before a send is undone when the send fails: a HelloAck that did not go out is said again at the next
//    pump, a window whose Open did not go out closes with a notice, a submit that did not go out is no longer waited for.
//  - A window the player picked that has no page 2 s later (its page was lost on the way) sends the same Open again,
//    doubling to every 30 s, until a page or a closed notice comes.
// Messages arrive on the client's main thread; the renderer (ServerUiView, render thread) reads snapshots under the lock.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal sealed class ServerUiClient
{
    /// <summary>The game's client (ServerUiChannel sets its seams); tests make their own.</summary>
    internal static ServerUiClient Shared = new();

    // ---- seams ----
    internal Func<long> Clock = static () => Environment.TickCount64;
    /// <summary>Sends a message to the server; false when it did not go out. Called from <see cref="Pump"/> only.</summary>
    internal Func<object, bool> Send = static _ => false;
    /// <summary>This game's own SteamID64 (0 when unknown): it is bound into every secret's seal.</summary>
    internal Func<ulong> OwnSteamId = static () => 0;
    /// <summary>Whether the player allows server windows for this server now.</summary>
    internal Func<bool> Allowed = static () => true;
    internal Action<string> Toast = static _ => { };
    /// <summary>kiln.log (the channel sets it): a send that failed, or a page asked for again, once per connection.</summary>
    internal Action<string> Log = static _ => { };

    /// <summary>A window the player picked that has no page yet asks for it again (the same Open): this long after, doubling
    /// up to the most. The server's page can be lost on the way, as its list can (kiln#284); every server answers an Open
    /// of a window it has open with the page again.</summary>
    internal long PageAgainMs = 2_000, PageAgainMaxMs = 30_000;

    /// <summary>A window closed right after a button of it: its Close waits for the button's Reply, this long at most (the
    /// server lets go of a closed window's waiting submits).</summary>
    internal long CloseWaitMs = 10_000;

    internal sealed record WindowEntry(string Key, string Id, string Mod, string Title);

    /// <summary>One open window as the renderer sees it.</summary>
    internal sealed class Shown
    {
        public required string Key;
        public required string Title;
        public ulong Revision;
        public ServerUiWire.Row[] Rows = [];
        public string? Notice;
        public string? Closed;  // set when the server closed it: the notice why
        public string? LastReply;
        public bool LastOk;
        public bool Waiting;  // a submit is out
        public int Version;
        /// <summary>While no page came (Revision 0): when the Open goes again, and the wait before that.</summary>
        public long AskAt, AskEvery;
        /// <summary>When the player opened it (or the Open first went out), and pressed its last button (or the Submit went
        /// out): what "no answer yet" counts from. A pump late by a paused world does not count.</summary>
        public long AskedAt, PressedAt;
        /// <summary>An Open for it waits in the outbox; one went out.</summary>
        public bool AskQueued, Asked;
        /// <summary>Row id → the Sensitive link's URL (UTF-8, pinned), cleared when the window closes or the page changes.</summary>
        public readonly Dictionary<string, byte[]> Links = new(StringComparer.Ordinal);
        /// <summary>Row id → the Sensitive link's host as the dialog shows it, read from its scheme and authority alone when
        /// the page arrived (the rest of the URL is not decoded for it).</summary>
        public readonly Dictionary<string, string> LinkHosts = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private string? _nonceHex;
    private byte[]? _nonce, _serverKey, _keyId, _clientPrivate, _clientPublic, _clientKeyId;
    private bool _acked, _sentOff, _answerAgain, _failNoted, _askNoted;
    /// <summary>The server of this connection sent a list with a seq (Kiln 0.2.0-dev.33.4 or later): it takes a ReplyAck and
    /// says a Reply again until it has one. An older server is sent none.</summary>
    private bool _serverConfirms;
    private ulong _nextId = 1;
    /// <summary>The seq of the list held now (0: none, or one from a server before 0.2.0-dev.33.4, which sends none).</summary>
    private ulong _listSeq;
    private WindowEntry[] _windows = [];
    private readonly Dictionary<string, Shown> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> _pending = new();  // submit id → window key
    private readonly ConcurrentQueue<object> _outbox = new();
    private readonly Dictionary<string, long> _lateCloses = new(StringComparer.Ordinal);  // window key → when its Close goes at the latest
    private readonly Dictionary<string, long> _hints = new(StringComparer.Ordinal);
    private int _listVersion;

    /// <summary>The server said hello on this connection and this game answered (server windows are on).</summary>
    public bool Available
    {
        get { lock (_gate) return _acked && !_sentOff; }
    }

    /// <summary>The server has kiln:server-ui (it said hello), whether or not the player allows its windows.</summary>
    public bool ServerOffers
    {
        get { lock (_gate) return _nonceHex is not null; }
    }

    public int ListVersion
    {
        get { lock (_gate) return _listVersion; }
    }

    public IReadOnlyList<WindowEntry> Windows
    {
        get { lock (_gate) return _windows; }
    }

    // ---- from the server (main thread) -----------------------------------------------------------------------------

    public void OnHello(ServerUiWire.Hello m)
    {
        if (!ServerUiWire.NonceOk(m.Nonce) || !ServerUiWire.HexOk(m.ServerKey, 32) || !ServerUiWire.HexOk(m.KeyId, 8)) return;
        var key = Convert.FromHexString(m.ServerKey!);
        if (!CryptographicOperations.FixedTimeEquals(ServerUiWire.KeyId(key), Convert.FromHexString(m.KeyId!))) return;
        lock (_gate)
        {
            if (m.Nonce == _nonceHex)
            {
                // the same hello again: keep the key and the ids. The server says it again only while it has no answer
                // from this game (ours was lost on the way): the pump gives the same answer again. The same nonce with
                // another key is not that hello: nothing changes and nothing is answered (as before the resend)
                if (CryptographicOperations.FixedTimeEquals(key, _serverKey)) _answerAgain = _acked;
            }
            else
            {
                ForgetLocked();
                _nonceHex = m.Nonce;
                _nonce = Convert.FromHexString(m.Nonce!);
                _serverKey = key;
                _keyId = ServerUiWire.KeyId(key);
                _clientPrivate = GC.AllocateArray<byte>(32, pinned: true);
                X25519.NewPrivateKey(_clientPrivate);
                _clientPublic = new byte[32];
                X25519.PublicKey(_clientPrivate, _clientPublic);
                _clientKeyId = ServerUiWire.KeyId(_clientPublic);
                _nextId = 1;
            }
        }
        Pump();
    }

    public void OnList(ServerUiWire.List m)
    {
        lock (_gate)
        {
            if (m.Nonce != _nonceHex || !_acked) return;
            if (ServerUiWire.TryParseId(m.Seq, out _)) _serverConfirms = true;
            if (_sentOff)
            {
                _answerAgain = true;  // a list while off: our "off" never arrived. The pump says it again
                return;
            }
            if (ServerUiWire.TryParseId(m.Seq, out var seq))
            {
                if (seq < _listSeq) return;  // an older list that came after a newer one: the newer one stays
                _outbox.Enqueue(new ServerUiWire.ListAck(_nonceHex, m.Seq));  // confirmed: until then the server says it again
                if (seq == _listSeq) return;  // the same list again (our confirmation was lost): taken once
                _listSeq = seq;
            }
            var list = new List<WindowEntry>();
            foreach (var w in m.Windows ?? [])
            {
                if (w is null || !ServerUiWire.IsWindowId(w.Id) || string.IsNullOrEmpty(w.Mod) || w.Mod.Length > 64 || w.Title is not { Length: >= 1 }) continue;
                if (list.Count >= 64) break;
                list.Add(new WindowEntry(ServerUiWire.WindowKey(w.Mod, w.Id), w.Id, w.Mod, ServerUiWire.Clip(w.Title, ServerUiWire.MaxTitle)));
            }
            _windows = [.. list];
            _listVersion++;
            foreach (var key in _open.Keys.Where(k => !list.Any(w => w.Key == k)).ToList()) CloseLocked(key, "This window is no longer offered.");
        }
    }

    public void OnPage(ServerUiWire.Page m)
    {
        lock (_gate)
        {
            if (m.Nonce != _nonceHex || m.Window is null || !_open.TryGetValue(m.Window, out var shown)) return;  // only a window opened here
            if (m.Closed)
            {
                CloseLocked(m.Window, ServerUiWire.Clip(m.Notice ?? "The server closed this window.", ServerUiWire.MaxNotice));
                return;
            }
            if (!ServerUiWire.TryParseId(m.Revision, out var revision) || revision <= shown.Revision || m.Body?.Rows is not { } rows) return;
            ClearLinks(shown);
            var kept = new List<ServerUiWire.Row>(Math.Min(rows.Length, ServerUiWire.MaxRows));
            foreach (var r in rows.Take(ServerUiWire.MaxRows))
            {
                if (r is null || !ServerUiWire.IsRowId(r.Id)) continue;
                if (r is { Type: "link", Url: null })
                {
                    // a Sensitive link: open it with this connection's key, keep it pinned, never as a string
                    var plain = ServerUiWire.Unseal(_clientPrivate!, ServerUiWire.LinkInfo(ModOf(m.Window), IdOf(m.Window), r.Id),
                        ServerUiWire.LinkAad(_nonce!, revision, _clientKeyId!), r.Sealed, UrlRules.MaxLength * 4, out var length, _clientPublic);
                    if (plain is null) continue;
                    // the host the row shows, from the link's scheme and authority only; a link the rules refuse is not shown
                    var host = UrlRules.HostOfUtf8(plain.AsSpan(0, length));
                    if (host is null)
                    {
                        CryptographicOperations.ZeroMemory(plain);
                        continue;
                    }
                    var url = GC.AllocateArray<byte>(length, pinned: true);
                    plain.AsSpan(0, length).CopyTo(url);
                    CryptographicOperations.ZeroMemory(plain);
                    shown.Links[r.Id] = url;
                    shown.LinkHosts[r.Id] = host;
                    kept.Add(r with { Sealed = null });
                    continue;
                }
                kept.Add(r);
            }
            shown.Rows = [.. kept];
            shown.Revision = revision;
            shown.Notice = m.Body.Notice is null ? null : ServerUiWire.Clip(m.Body.Notice, ServerUiWire.MaxNotice);
            shown.Version++;
        }
    }

    public void OnReply(ServerUiWire.Reply m)
    {
        lock (_gate)
        {
            if (m.Nonce != _nonceHex || !ServerUiWire.TryParseId(m.Id, out var id)) return;
            // confirmed until the server stops saying it: also a Reply again (our confirmation was lost) and one for a window
            // that has closed. Each Reply is taken once, below
            if (_serverConfirms && _acked && !_sentOff) _outbox.Enqueue(new ServerUiWire.ReplyAck(_nonceHex, m.Id));
            if (!_pending.Remove(id, out var key)) return;  // not waited for (taken before, or the submit was never sent): nothing changes
            if (!_open.TryGetValue(key, out var shown)) return;
            shown.Waiting = _pending.ContainsValue(key);
            shown.LastOk = m.Ok;
            shown.LastReply = m.Message is null ? null : ServerUiWire.Clip(m.Message, ServerUiWire.MaxMessage);
            shown.Version++;
        }
    }

    public void OnHint(ServerUiWire.Hint m)
    {
        string? text = null;
        lock (_gate)
        {
            if (m.Nonce != _nonceHex || !_acked || _sentOff || m.Window is null || !_windows.Any(w => w.Key == m.Window) || string.IsNullOrWhiteSpace(m.Text)) return;
            var now = Clock();
            if (_hints.TryGetValue(m.Window, out var last) && now - last < 60_000) return;
            _hints[m.Window] = now;
            text = ServerUiWire.Clip(m.Text!, ServerUiWire.MaxHint);
        }
        Toast(text + " (Kiln menu > Server)");
    }

    /// <summary>The connection to the server is gone: everything is forgotten.</summary>
    public void OnLinkLost()
    {
        lock (_gate)
        {
            ForgetLocked();
            _nonceHex = null;
        }
    }

    // ---- from the player (render thread) -----------------------------------------------------------------------------

    public void Open(string key)
    {
        lock (_gate)
        {
            if (!_acked || _sentOff || _windows.FirstOrDefault(w => w.Key == key) is not { } w) return;
            if (!_open.TryGetValue(key, out var shown) || shown.Closed is not null)
            {
                if (shown is not null) ClearLinks(shown);
                _open[key] = shown = new Shown { Key = key, Title = w.Title };
            }
            shown.AskEvery = PageAgainMs;
            shown.AskedAt = Clock();
            shown.AskAt = shown.AskedAt + PageAgainMs;
            shown.Asked = false;
            shown.AskQueued = true;
            _outbox.Enqueue(new ServerUiWire.Open(_nonceHex, key));
        }
    }

    public void Close(string key)
    {
        lock (_gate)
        {
            if (!_open.Remove(key, out var shown)) return;
            ClearLinks(shown);
            if (_acked) _outbox.Enqueue(new ServerUiWire.Close(_nonceHex, key));
        }
    }

    /// <summary>A snapshot of an open window for the renderer (null when it is not open). Its Links are the live pinned
    /// buffers: read them under <see cref="WithLink"/> only.</summary>
    public Shown? Get(string key)
    {
        lock (_gate) return _open.TryGetValue(key, out var s) ? s : null;
    }

    /// <summary>A Sensitive link's host as the row shows it (null when the window has no such link).</summary>
    public string? LinkHost(string key, string row)
    {
        lock (_gate) return _open.TryGetValue(key, out var s) && s.LinkHosts.TryGetValue(row, out var h) ? h : null;
    }

    /// <summary>Runs <paramref name="use"/> over a Sensitive link's UTF-8 while the window still has it.</summary>
    public bool WithLink(string key, string row, Action<ReadOnlySpan<byte>> use)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(key, out var s) || !s.Links.TryGetValue(row, out var url)) return false;
            use(url);
            return true;
        }
    }

    /// <summary>A button: texts and toggles as typed, each secret's UTF-8 sealed now. The caller clears its secret buffers
    /// right after (this clears nothing of the caller's). False when it could not be sent (the reason in
    /// <paramref name="problem"/>).</summary>
    public bool Submit(string key, string button, IReadOnlyDictionary<string, string> texts, IReadOnlyDictionary<string, bool> toggles,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> secrets, out string? problem)
    {
        problem = null;
        lock (_gate)
        {
            if (!_acked || _sentOff || !_open.TryGetValue(key, out var shown) || shown.Closed is not null) { problem = "the window is not open"; return false; }
            var steam = secrets.Count > 0 ? OwnSteamId() : 0;
            if (secrets.Count > 0 && steam == 0) { problem = "this game cannot tell its own Steam id, so it cannot seal a secret field"; return false; }
            var id = _nextId++;
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (row, text) in texts) values[row] = JsonSerializer.SerializeToElement(text);
            foreach (var (row, on) in toggles) values[row] = JsonSerializer.SerializeToElement(on);
            var sealedValues = new Dictionary<string, string>(StringComparer.Ordinal);
            var aad = ServerUiWire.SecretAad(_nonce!, id, shown.Revision, _keyId!, steam);
            foreach (var (row, bytes) in secrets)
                sealedValues[row] = ServerUiWire.Seal(_serverKey!, ServerUiWire.SecretInfo(ModOf(key), IdOf(key), row), aad, bytes.Span);
            _pending[id] = key;
            shown.Waiting = true;
            shown.PressedAt = Clock();
            shown.LastReply = null;
            shown.Version++;
            _outbox.Enqueue(new ServerUiWire.Submit(_nonceHex, ServerUiWire.IdText(id), key, ServerUiWire.IdText(shown.Revision), button, values, sealedValues));
        }
        return true;
    }

    // ---- the main thread's pump (Client.Tick) ------------------------------------------------------------------------

    /// <summary>Answers a Hello (or says off) as the player's setting says, then sends what the renderer queued.</summary>
    public void Pump()
    {
        object? ack = null;
        string? nonce;
        lock (_gate)
        {
            nonce = _nonceHex;
            if (_nonceHex is not null)
            {
                var allowed = Allowed();
                if (allowed && (!_acked || _sentOff))
                {
                    ack = new ServerUiWire.HelloAck(_nonceHex, Convert.ToHexStringLower(_clientPublic!), false, ServerUiWire.Revision);
                    _acked = true;
                    _sentOff = false;
                }
                else if (!allowed && _acked && !_sentOff)
                {
                    ack = new ServerUiWire.HelloAck(_nonceHex, Convert.ToHexStringLower(_clientPublic!), true, ServerUiWire.Revision);
                    _sentOff = true;
                    foreach (var k in _open.Keys.ToList()) CloseLocked(k, null);
                    _lateCloses.Clear();
                    _windows = [];
                    _listSeq = 0;
                    _listVersion++;
                }
                else if (_answerAgain && _acked)
                    ack = new ServerUiWire.HelloAck(_nonceHex, Convert.ToHexStringLower(_clientPublic!), _sentOff, ServerUiWire.Revision);  // the same answer
                _answerAgain = false;
                if (_acked && !_sentOff)
                {
                    AskAgainLocked();
                    CloseLateLocked();
                }
            }
        }
        // an answer that did not go out is said again at the next pump (the state it set stays: it is what we answer)
        if (ack is not null && !Send(ack)) NotSent(nonce, ack);
        List<object>? again = null;
        HashSet<string>? pressed = null;  // windows whose button goes out in this pump
        while (_outbox.TryDequeue(out var m))
        {
            if (m is ServerUiWire.Close c && (IsOpen(c.Window) || pressed?.Contains(c.Window!) == true && CloseLater(c.Window!))) continue;  // opened here again since: the open goes, not the close
            if (m is ServerUiWire.Open o && !TakeOpen(o.Window)) continue;
            if (m is ServerUiWire.Submit { Window: { } key }) (pressed ??= new(StringComparer.Ordinal)).Add(Pressed(key));
            if (!Send(m) && NotSent(nonce, m)) (again ??= []).Add(m);
        }
        if (again is not null)
            lock (_gate)
                if (nonce == _nonceHex) foreach (var m in again) _outbox.Enqueue(m);
    }

    // An Open goes out once however often it was asked for since the last pump (a paused world makes none: the pause menu of
    // a world hosted offline), and not at all for a window that was closed again meanwhile.
    private bool TakeOpen(string? key)
    {
        lock (_gate)
        {
            if (key is null || !_open.TryGetValue(key, out var s) || s.Closed is not null || !s.AskQueued) return false;
            s.AskQueued = false;
            if (s.Asked) return true;
            s.Asked = true;
            s.AskedAt = Clock();
            s.AskAt = s.AskedAt + s.AskEvery;
            return true;
        }
    }

    private string Pressed(string key)
    {
        lock (_gate)
            if (_open.TryGetValue(key, out var s)) s.PressedAt = Clock();
        return key;
    }

    // A window closed before its button went out (pressed while the world was paused, then the menu closed): the server
    // would let go of the submit with the window, so the Close goes after the Reply (CloseLateLocked).
    private bool CloseLater(string key)
    {
        lock (_gate)
        {
            if (!_pending.ContainsValue(key)) return false;
            _lateCloses[key] = Clock() + CloseWaitMs;
            return true;
        }
    }

    private void CloseLateLocked()
    {
        if (_lateCloses.Count == 0) return;
        var now = Clock();
        foreach (var (key, due) in _lateCloses.ToList())
        {
            var open = _open.ContainsKey(key);  // opened again: it stays
            if (!open && _pending.ContainsValue(key) && now < due) continue;
            _lateCloses.Remove(key);
            if (!open) _outbox.Enqueue(new ServerUiWire.Close(_nonceHex, key));
        }
    }

    // A window the player picked that still has no page: its page was lost on the way (a frame the game would not take for
    // 2 s is dropped, and the server is not told), or the server has not answered yet. The same Open goes again, 2 s after,
    // doubling to every 30 s, until a page or a closed notice comes; the server builds the page again (any server: OnOpen of
    // a window it has open is unchanged since 0.2.0-dev.31.33), at most 2 opens a second there.
    private void AskAgainLocked()
    {
        if (_open.Count == 0) return;
        var now = Clock();
        foreach (var s in _open.Values)
        {
            if (s.Revision != 0 || s.Closed is not null || s.AskQueued || now < s.AskAt) continue;
            if (!_askNoted)
            {
                _askNoted = true;
                Log($"server-ui: no page came for {s.Key} in {s.AskEvery / 1000} s: asked again (until one comes, at most every {PageAgainMaxMs / 1000} s; said once per connection)");
            }
            s.AskEvery = Math.Min(s.AskEvery * 2, PageAgainMaxMs);
            s.AskAt = now + s.AskEvery;
            s.AskQueued = true;
            _outbox.Enqueue(new ServerUiWire.Open(_nonceHex, s.Key));
        }
    }

    private bool IsOpen(string? key)
    {
        lock (_gate) return key is not null && _open.ContainsKey(key);
    }

    // A message the link did not take: whatever was recorded for it is undone, so nothing waits for an answer that cannot
    // come. True: send it again at the next pump (a Close: the server would keep the window open, and count it).
    private bool NotSent(string? nonce, object message)
    {
        lock (_gate)
        {
            if (nonce is null || nonce != _nonceHex) return false;  // another hello (or none) since: all of it is forgotten anyway
            if (!_failNoted)
            {
                _failNoted = true;
                Log($"server-ui: a {message.GetType().Name} to the server could not be sent: undone, or said again (said once per connection)");
            }
            switch (message)
            {
                case ServerUiWire.HelloAck:
                    _answerAgain = true;
                    return false;
                case ServerUiWire.Open o when o.Window is { } key && _open.TryGetValue(key, out var shown) && shown.Revision == 0 && shown.Closed is null:
                    CloseLocked(key, "The server could not be reached: open the window again.");
                    return false;
                case ServerUiWire.Submit sub when ServerUiWire.TryParseId(sub.Id, out var id) && _pending.Remove(id, out var key):
                    if (_open.TryGetValue(key, out var w))
                    {
                        w.Waiting = _pending.ContainsValue(key);
                        w.LastOk = false;
                        w.LastReply = "Not sent: the server could not be reached. Try again.";
                        w.Version++;
                    }
                    return false;
                case ServerUiWire.Close c:
                    return c.Window is not null && !_open.ContainsKey(c.Window);
                default:
                    return false;  // a ListAck or a ReplyAck: the server says it again until one arrives
            }
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static string ModOf(string key) => key[..key.IndexOf('/')];
    private static string IdOf(string key) => key[(key.IndexOf('/') + 1)..];

    private void CloseLocked(string key, string? notice)
    {
        if (!_open.TryGetValue(key, out var shown)) return;
        ClearLinks(shown);
        if (notice is null) _open.Remove(key);
        else
        {
            shown.Closed = notice;
            shown.Rows = [];
            shown.Version++;
        }
    }

    private static void ClearLinks(Shown s)
    {
        foreach (var b in s.Links.Values) CryptographicOperations.ZeroMemory(b);
        s.Links.Clear();
        s.LinkHosts.Clear();
    }

    private void ForgetLocked()
    {
        foreach (var s in _open.Values) ClearLinks(s);
        _open.Clear();
        _pending.Clear();
        _lateCloses.Clear();
        _windows = [];
        _listVersion++;
        _hints.Clear();
        while (_outbox.TryDequeue(out _)) { }
        if (_clientPrivate is not null) CryptographicOperations.ZeroMemory(_clientPrivate);
        _clientPrivate = _clientPublic = _clientKeyId = _serverKey = _keyId = _nonce = null;
        _acked = _sentOff = _answerAgain = _failNoted = _askNoted = _serverConfirms = false;
        _listSeq = 0;
    }

    /// <summary>Tests: what this client would bind into a secret's seal (nonce bytes, key id).</summary>
    internal (byte[] Nonce, byte[] KeyId)? Binding()
    {
        lock (_gate) return _nonce is null ? null : (_nonce, _keyId!);
    }

    internal static string Utf8(ReadOnlySpan<byte> b) => Encoding.UTF8.GetString(b);
}
