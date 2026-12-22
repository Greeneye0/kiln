// SPDX-License-Identifier: MIT
// The server's side of Kiln's server windows (docs/kiln/services/server-ui.md "Every message is checked"). Tick thread only
// (a server's network handlers run there, and so does the end-of-dispatch drain), except the completion of a mod's async
// Submit, which only queues itself for the next drain.
//  - Identity: a connection's player is the one the game gave the connection, never a message field. Each association
//    (connection, player) gets a fresh 16-byte nonce in a Hello with the server's key, said again until the game answers
//    (a Hello at the join can be lost); a message under another nonce is refused and never runs.
//  - Replay: per nonce a high-water submit id. A new id above it advances it before any other check; an id at or below it is
//    refused and never runs. Secrets' AAD binds nonce, id, revision, key id and the player's SteamID64.
//  - Each submit is checked twice: on arrival (window open and registered, Visible now, the latest revision sent to this
//    player, the button on that revision, exactly its Sends, each value fitting its row) and again right before the mod's
//    Submit runs (the association, Visible, the revision; every secret opens).
//  - Limits per player: 2 submits a second (burst 2), 8 queued, 1 running per window (also across a close and an open
//    again); a submit that waited 5 s is dropped. At most 4 windows open per player and 16 starts per drain. Opens (each
//    builds, seals and sends a page) and the list a hello answer asks for: 2 a second (burst 4), so a flood of messages
//    from one game never becomes a flood of pages.
//  - The window list: what the game holds is recorded only when a list went out. A list that could not be sent goes again
//    at the next list check (2 s). A game that says v 2 in its HelloAck (Kiln 0.2.0-dev.33.4 or later) confirms each list
//    with a ListAck, and until it does the same list goes again, 2 s after, doubling to every 30 s (a list can be lost on
//    the way, as a Hello can: kiln#284). An older game confirms nothing and gets a list when it changes, as before.
//  - A page that could not be sent goes again as it was 2 s later (Visible first), unless a newer page goes first.
//  - A Reply to a submit: a game that says v 2 confirms each with a ReplyAck of the submit's id (a Reply can be lost on the
//    way, and the window shows "Sending…" until it comes: kiln#284 review). Until it does, the same Reply goes again, 2 s
//    after it went out (or could not be sent), doubling to every 30 s. At most 32 wait at once (the oldest is let go: a
//    game that never confirms does not grow this). An older game confirms nothing and is sent each Reply once, as before.
//  - Logs: counts only. A Secret's value or a Sensitive link is never logged, never put in a reply.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal sealed class ServerUiHost
{
    // ---- limits (fields so that tests can shrink them; the game uses these) ----
    internal int SubmitsPerSecond = 2, SubmitBurst = 2, MaxQueuedPerPeer = 8, MaxOpenPerPeer = 4, MaxStartsPerDrain = 16;
    internal int OpensPerSecond = 2, OpenBurst = 4;
    internal long QueueMs = 5_000, ListEveryMs = 2_000, HintEveryMs = 60_000;
    /// <summary>A Hello the game has not answered is said again (same nonce): this long after the first, doubling up to the
    /// most. A Hello sent at the join can be lost before the player's game takes it (0.2.0-dev.31.35, a real client on a
    /// dedicated server), and a game with server windows off never answers.</summary>
    internal long HelloAgainMs = 2_000, HelloAgainMaxMs = 30_000;
    /// <summary>A list a game that confirms lists (v 2) has not confirmed is said again: this long after it went out,
    /// doubling up to the most (kiln#284: the first list of a join was lost, and the game showed none until the player
    /// turned server windows off and on). The same pace as the Hello's.</summary>
    internal long ListAgainMs = 2_000, ListAgainMaxMs = 30_000;
    /// <summary>A page that could not be sent is sent again (as it was) this long after.</summary>
    internal long PageAgainMs = 2_000;
    /// <summary>A Reply a game that confirms replies (v 2) has not confirmed is said again: this long after it went out (or
    /// could not be sent), doubling up to the most; and at most this many wait at once per game. The list's pace.</summary>
    internal long ReplyAgainMs = 2_000, ReplyAgainMaxMs = 30_000;
    internal int MaxUnconfirmedReplies = 32;

    // ---- seams ----
    internal Func<long> Clock = static () => Environment.TickCount64;
    /// <summary>Sends a message to a connection; false when it did not go out.</summary>
    internal Func<object, object, bool> Send = static (_, _) => false;
    /// <summary>The player a connection has now (EntityId.None: none, or the connection is gone).</summary>
    internal Func<object, EntityId> CurrentPlayer = static _ => EntityId.None;
    /// <summary>The viewer for a connection's player: name, SteamID64 and account from the server's records, never a message.</summary>
    internal Func<object, EntityId, ServerUiViewer> ViewerOf = static (_, p) => new ServerUiViewer(p, "", 0, 0, false);
    internal Action<LogLevel, string> Log = static (_, _) => { };

    private readonly byte[] _serverPrivate;
    private readonly byte[] _serverPublic;
    private readonly byte[] _keyId;
    private readonly string _serverKeyHex, _keyIdHex;

    public ServerUiHost(ReadOnlySpan<byte> serverPrivateKey)
    {
        if (serverPrivateKey.Length != X25519.KeySize) throw new ArgumentException("the server key is 32 bytes");
        _serverPrivate = GC.AllocateArray<byte>(32, pinned: true);
        serverPrivateKey.CopyTo(_serverPrivate);
        _serverPublic = new byte[32];
        X25519.PublicKey(_serverPrivate, _serverPublic);
        _keyId = ServerUiWire.KeyId(_serverPublic);
        _serverKeyHex = Convert.ToHexStringLower(_serverPublic);
        _keyIdHex = Convert.ToHexStringLower(_keyId);
    }

    internal ReadOnlySpan<byte> ServerPublicKey => _serverPublic;
    internal ReadOnlySpan<byte> KeyIdBytes => _keyId;

    // ---- the windows -------------------------------------------------------------------------------------------------

    internal sealed class Entry(string modId, ModContext? mod, ServerWindow window)
    {
        public readonly string ModId = modId;
        public readonly ModContext? Mod = mod;
        public readonly ServerWindow Window = window;
        public readonly string Key = ServerUiWire.WindowKey(modId, window.Id);
        public bool Withdrawn;
    }

    private readonly List<Entry> _entries = new();
    private bool _listDirty;

    /// <summary>Offers a window (checked by ServerUi.Register). Throws for a repeated id of the same mod.</summary>
    internal Entry Add(string modId, ModContext? mod, ServerWindow window)
    {
        RequireFree(modId, window);
        var e = new Entry(modId, mod, window);
        _entries.Add(e);
        _listDirty = true;
        return e;
    }

    /// <summary>Throws when the mod already offers a window of that id.</summary>
    internal void RequireFree(string modId, ServerWindow window)
    {
        if (_entries.Any(e => e.ModId == modId && e.Window.Id == window.Id))
            throw new ArgumentException($"the mod '{modId}' already offers a server window '{window.Id}'", nameof(window));
    }

    /// <summary>Withdraws a window: its open copies close with a notice, its queued submits end unrun.</summary>
    internal void Remove(Entry e)
    {
        if (!_entries.Remove(e)) return;
        e.Withdrawn = true;
        foreach (var p in _order)
        {
            if (p.Open.Remove(e.Key, out _))
                SendTo(p, new ServerUiWire.Page(p.NonceHex, e.Key, null, null, true, "This window was withdrawn by the server."));
            DropQueued(p, q => q.Entry == e, "the window was withdrawn: nothing was done");
        }
        _listDirty = true;
    }

    internal IReadOnlyList<Entry> Entries => _entries;

    // ---- connections -------------------------------------------------------------------------------------------------

    private sealed class OpenWindow(Entry entry)
    {
        public readonly Entry Entry = entry;
        public ulong Revision;
        public ServerUiPagePlan? Plan;
        public long NextRefreshAt = long.MaxValue;
        /// <summary>What the last page sent said (rows before sealing, notice, sensitive URLs): a timed refresh that
        /// builds the same page sends nothing and keeps the revision, so a press racing it is not refused.</summary>
        public string? Signature;
        /// <summary>The page that could not be sent (null: the last one went out), sent again at <see cref="UnsentAt"/>.</summary>
        public ServerUiWire.Page? Unsent;
        public long UnsentAt;
    }

    private sealed class Pending
    {
        public required Peer Owner;
        public required Entry Entry;
        public required ulong Id, Revision;
        public required string Button;
        public required Dictionary<string, string> Texts;
        public required Dictionary<string, bool> Toggles;
        public required Dictionary<string, string> Sealed;
        public required long ReceivedMs;
        public ServerUiSubmit? Submit;
    }

    private sealed class Bucket(int perSecond, int burst, long now)
    {
        private double _tokens = burst;
        private long _at = now;

        public bool Take(long now)
        {
            if (now > _at)
            {
                _tokens = Math.Min(burst, _tokens + (now - _at) * perSecond / 1000.0);
                _at = now;
            }
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
        }
    }

    /// <summary>A Reply the game has not confirmed: it goes again at <see cref="At"/>, then after twice as long.</summary>
    private sealed class UnconfirmedReply(ServerUiWire.Reply message, long at, long every)
    {
        public readonly ServerUiWire.Reply Message = message;
        public long At = at, Every = every;
    }

    private sealed class Peer(object connection, EntityId player, byte[] nonce, Bucket submits, Bucket opens)
    {
        public readonly object Connection = connection;
        public readonly EntityId Player = player;
        public readonly byte[] Nonce = nonce;
        public readonly string NonceHex = Convert.ToHexStringLower(nonce);
        public readonly Bucket Submits = submits;
        /// <summary>Opens and asked-for lists: each builds (and seals) pages.</summary>
        public readonly Bucket Opens = opens;
        /// <summary>The windows (keys) with a submit running: kept here, not on the open copy, so that closing the window
        /// and opening it again never lets a second submit start beside the first.</summary>
        public readonly HashSet<string> Running = new(StringComparer.Ordinal);
        public byte[]? ClientKey, ClientKeyId;
        public bool HelloSent, Acked, Off, Retired;
        public long HelloAt, HelloEvery;
        public ulong HighWater;
        /// <summary>The list that last went out (null: none yet, or the last one could not be sent).</summary>
        public string? ListSignature;
        public long ListAt;
        /// <summary>The game confirms lists and replies (v 2 in its HelloAck): it is sent the same list, or the same Reply,
        /// again until it does.</summary>
        public bool Confirms;
        /// <summary>The Replies it has not confirmed, by the submit id they answer (only for a game that confirms).</summary>
        public readonly Dictionary<ulong, UnconfirmedReply> Replies = new();
        public bool ReplyAgainNoted;
        /// <summary>The seq of the list that last went out, the last seq given out (also to a list that could not be sent),
        /// and the seq the game confirmed (0: none).</summary>
        public ulong ListSeq, ListIds, ListHeld;
        public long ListAgainAt, ListEvery;
        public bool ListFailNoted, ListAgainNoted, PageFailNoted;
        public readonly Dictionary<string, OpenWindow> Open = new(StringComparer.Ordinal);
        public readonly LinkedList<Pending> Queue = new();
        public readonly Dictionary<string, long> Hints = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<object, Peer> _peers = new(ReferenceEqualityComparer.Instance);
    private readonly List<Peer> _order = new();
    private readonly ConcurrentQueue<(Pending P, ServerUiReply? Reply, string? Failure)> _completions = new();
    private int _noted, _helloNoted, _deliveryNoted;

    private void Note(string text)
    {
        if (_noted < 50 && ++_noted > 0) Log(LogLevel.Info, text);
    }

    // The hello lines (one or two per join) have a budget of their own: they never use up the notes above, which say why
    // a message was refused for the server's whole life.
    private void HelloNote(string text)
    {
        if (_helloNoted < 100 && ++_helloNoted > 0) Log(LogLevel.Info, text);
    }

    // A list or page that did not go out, or was not confirmed: at most one line of each per connection, and a budget of
    // their own, so that they never use up the hello lines or the notes of refused messages.
    private void DeliveryNote(string text)
    {
        if (_deliveryNoted < 100 && ++_deliveryNoted > 0) Log(LogLevel.Info, text);
    }

    /// <summary>Tests: a connection's nonce (hex), or null.</summary>
    internal string? NonceOf(object connection) => _peers.TryGetValue(connection, out var p) ? p.NonceHex : null;

    /// <summary>Tests: how many Replies a connection's game has not confirmed.</summary>
    internal int UnconfirmedReplies(object connection) => _peers.TryGetValue(connection, out var p) ? p.Replies.Count : 0;

    /// <summary>The connections that have the channel now, with the player each has (EntityId.None: none yet). A connection
    /// that is new, or whose player changed, gets a fresh nonce in a Hello; one that is gone loses everything (its queued
    /// submits end unrun; a running one's result is dropped).</summary>
    public void Sync(IReadOnlyList<(object Connection, EntityId Player)> live)
    {
        HashSet<object>? seen = null;
        foreach (var (conn, player) in live)
        {
            if (player.IsNone) continue;
            (seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(conn);
            Associate(conn, player);
        }
        if (_peers.Count == (seen?.Count ?? 0)) return;
        foreach (var conn in _peers.Keys.Where(c => seen is null || !seen.Contains(c)).ToList()) Retire(conn);
    }

    /// <summary>A connection with a player: its nonce (hex), made (and said in a Hello) when the association is new, and said
    /// again while the game has not answered it (<see cref="HelloAgainMs"/>).</summary>
    public string Associate(object connection, EntityId player)
    {
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        if (_peers.TryGetValue(connection, out var p))
        {
            if (p.Player == player)
            {
                if (!p.Acked) SayHello(p);
                return p.NonceHex;
            }
            Retire(connection);
        }
        p = new Peer(connection, player, RandomNumberGenerator.GetBytes(16), new Bucket(SubmitsPerSecond, SubmitBurst, Clock()), new Bucket(OpensPerSecond, OpenBurst, Clock()));
        _peers[connection] = p;
        _order.Add(p);
        SayHello(p);
        return p.NonceHex;
    }

    // Until it went out once: every call (each server step). After: again while unanswered, 2 s after the first, doubling
    // to every 30 s. The game keeps its key for a Hello it has (same nonce) and answers it again.
    private void SayHello(Peer p)
    {
        var now = Clock();
        if (p.HelloSent && now - p.HelloAt < p.HelloEvery) return;
        if (!Send(p.Connection, new ServerUiWire.Hello(p.NonceHex, _serverKeyHex, _keyIdHex))) return;
        if (p.HelloSent && p.HelloEvery == HelloAgainMs)
            HelloNote($"server-ui: the game of {p.Player} did not answer its hello in {HelloAgainMs / 1000} s: said again (until it answers, at most every {HelloAgainMaxMs / 1000} s)");
        p.HelloEvery = p.HelloSent ? Math.Min(p.HelloEvery * 2, HelloAgainMaxMs) : HelloAgainMs;
        p.HelloSent = true;
        p.HelloAt = now;
    }

    /// <summary>The connection is gone, or its player is.</summary>
    public void Gone(object connection) => Retire(connection);

    private void Retire(object connection)
    {
        if (!_peers.Remove(connection, out var p)) return;
        p.Retired = true;
        _order.Remove(p);
        foreach (var q in p.Queue) q.Submit?.DisposeSecrets();
        p.Queue.Clear();
        p.Open.Clear();
        if (p.ClientKey is { } k) CryptographicOperations.ZeroMemory(k);
    }

    private Peer? PeerOf(EntityId player)
    {
        foreach (var p in _order)
            if (p.Player == player) return p;
        return null;
    }

    private bool SendTo(Peer p, object message) => !p.Retired && Send(p.Connection, message);

    // ---- messages (tick thread; no mod code runs from here but Visible and Page) ---------------------------------------

    public void OnHelloAck(object connection, ServerUiWire.HelloAck m)
    {
        if (!_peers.TryGetValue(connection, out var p) || m.Nonce != p.NonceHex) return;
        if (!p.Acked)
        {
            if (!ServerUiWire.HexOk(m.ClientKey, 32))
            {
                Note($"server-ui: a hello answer with a bad key from {p.Player}: ignored");
                return;
            }
            p.ClientKey = Convert.FromHexString(m.ClientKey!);
            p.ClientKeyId = ServerUiWire.KeyId(p.ClientKey);
            p.Confirms = m.V >= ServerUiWire.ListAckRevision;
            p.Acked = true;
            HelloNote($"server-ui: the game of {p.Player} answered its hello: server windows {(m.Off ? "off" : "on")} there");
        }
        else if (m.ClientKey is { Length: > 0 } && !string.Equals(m.ClientKey, Convert.ToHexStringLower(p.ClientKey!), StringComparison.Ordinal))
        {
            Note($"server-ui: a second hello answer with another key from {p.Player}: ignored (one key per connection)");
            return;
        }
        var wasOff = p.Off;
        p.Off = m.Off;
        if (p.Off)
        {
            p.Open.Clear();
            DropQueued(p, _ => true, "server windows are off on your game: nothing was done");
            p.ListSignature = null;
            p.ListHeld = 0;
            p.Replies.Clear();  // nothing waits for them: its windows are closed
            return;
        }
        // A game that confirms lists answers when it holds none: its first answer, or on again after off (it forgot its list
        // then, also when its "off" never arrived here). It gets the list now, as one that was off does. The same answer
        // said again (its first was lost) gets one too, which it takes as the latest.
        if (p.Confirms) p.ListHeld = 0;
        if (wasOff || p.ListSignature is null || p.Confirms)
        {
            if (p.Opens.Take(Clock())) SendList(p, force: true);
            else p.ListSignature = null;  // the drain's next list goes out instead
        }
    }

    /// <summary>The game holds the list with this seq. Only the latest list's seq counts: until it comes, that list goes
    /// again (<see cref="ListAgainMs"/>). Sends nothing, so a flood of these is a flood of nothing.</summary>
    public void OnListAck(object connection, ServerUiWire.ListAck m)
    {
        if (!Ready(connection, m.Nonce, out var p) || !ServerUiWire.TryParseId(m.Seq, out var seq)) return;
        if (seq == p.ListSeq) p.ListHeld = seq;
    }

    /// <summary>The game holds the Reply to the submit with this id: it is not said again. Sends nothing; an id with no Reply
    /// waiting (a repeat, or none) changes nothing.</summary>
    public void OnReplyAck(object connection, ServerUiWire.ReplyAck m)
    {
        if (!Ready(connection, m.Nonce, out var p) || !ServerUiWire.TryParseId(m.Id, out var id)) return;
        p.Replies.Remove(id);
    }

    public void OnOpen(object connection, ServerUiWire.Open m)
    {
        if (!Ready(connection, m.Nonce, out var p)) return;
        if (!p.Opens.Take(Clock()))
        {
            // a page is built, sealed and sent per open: a flood of opens gets one short answer each, never a page
            Note($"server-ui: opens from {p.Player} faster than {OpensPerSecond} a second: refused");
            SendTo(p, new ServerUiWire.Page(p.NonceHex, Clip(m.Window), null, null, true, "Too many windows opened at once: wait a moment, then open it again."));
            return;
        }
        var entry = Find(m.Window);
        if (entry is null || !IsVisible(entry, p, out var viewer))
        {
            SendTo(p, new ServerUiWire.Page(p.NonceHex, Clip(m.Window), null, null, true, "This window is not available to you."));
            return;
        }
        if (!p.Open.TryGetValue(entry.Key, out var open))
        {
            if (p.Open.Count >= MaxOpenPerPeer)
            {
                SendTo(p, new ServerUiWire.Page(p.NonceHex, entry.Key, null, null, true, $"At most {MaxOpenPerPeer} server windows can be open at once: close one first."));
                return;
            }
            p.Open[entry.Key] = open = new OpenWindow(entry);
        }
        Build(p, open, viewer, null, null);
    }

    public void OnClose(object connection, ServerUiWire.Close m)
    {
        if (!Ready(connection, m.Nonce, out var p) || m.Window is null) return;
        if (!p.Open.Remove(m.Window)) return;
        DropQueued(p, q => q.Entry.Key == m.Window, "the window was closed: nothing was done");
    }

    public void OnSubmit(object connection, ServerUiWire.Submit m)
    {
        if (!_peers.TryGetValue(connection, out var p))
        {
            Note("server-ui: a submit from a connection without a player (or before its hello): dropped");
            return;
        }
        if (!ServerUiWire.TryParseId(m.Id, out var id))
        {
            Note($"server-ui: a submit with a bad id from {p.Player}: dropped");
            return;
        }
        if (m.Nonce != p.NonceHex)
        {
            // echo it only when it has a nonce's form (the client matches replies on it); never up to 32 KiB of anything
            if (p.Submits.Take(Clock())) Send(p.Connection, new ServerUiWire.Reply(ServerUiWire.NonceOk(m.Nonce) ? m.Nonce! : "", m.Id!, false, "Not this connection's current hello: nothing was done."));
            return;
        }
        if (id <= p.HighWater)
        {
            Refuse(p, id, "This request id was used before: nothing was done.");
            return;
        }
        p.HighWater = id;  // first: a refused id can never run later
        if (!p.Acked || p.Off) { Refuse(p, id, "Server windows are off on your game: nothing was done."); return; }
        if (!p.Submits.Take(Clock())) { Refuse(p, id, "Too many submits: wait a moment and try again."); return; }
        if (p.Queue.Count >= MaxQueuedPerPeer) { Refuse(p, id, "Too many submits are waiting: try again."); return; }
        var entry = Find(m.Window);
        if (entry is null || !p.Open.TryGetValue(entry.Key, out var open) || open.Plan is null) { Refuse(p, id, "This window is not open: nothing was done."); return; }
        if (!IsVisible(entry, p, out _))
        {
            p.Open.Remove(entry.Key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, entry.Key, null, null, true, "This window is not available to you."));
            Refuse(p, id, "This window is not available to you: nothing was done.");
            return;
        }
        if (!ServerUiWire.TryParseId(m.Revision, out var revision) || revision != open.Revision)
        {
            Refuse(p, id, "The page changed: look at it again, then try again.");
            Rebuild(p, open, "The page changed: look at it again, then try again.");
            return;
        }
        if (Shape(open.Plan, m, out var texts, out var toggles, out var sealedValues) is { } problem)
        {
            Note($"server-ui: {entry.Key}: a submit from {p.Player} refused: {problem}");
            Refuse(p, id, "The submit does not match the page: nothing was done.");
            return;
        }
        p.Queue.AddLast(new Pending
        {
            Owner = p, Entry = entry, Id = id, Revision = revision, Button = m.Button!, Texts = texts, Toggles = toggles, Sealed = sealedValues,
            ReceivedMs = Clock(),
        });
    }

    /// <summary>The submit's button and values against the page as it was sent: the button is a button row of that
    /// revision; the values and secrets are exactly its Sends, each of its row's kind and size, a choice among its options.</summary>
    private static string? Shape(ServerUiPagePlan plan, ServerUiWire.Submit m, out Dictionary<string, string> texts, out Dictionary<string, bool> toggles,
        out Dictionary<string, string> sealedValues)
    {
        texts = new(StringComparer.Ordinal);
        toggles = new(StringComparer.Ordinal);
        sealedValues = new(StringComparer.Ordinal);
        if (m.Button is null || !plan.Buttons.TryGetValue(m.Button, out var sends)) return "no such button on that page";
        var values = m.Values ?? new Dictionary<string, JsonElement>();
        var secrets = m.Secrets ?? new Dictionary<string, string>();
        if (values.Count + secrets.Count != sends.Count) return "the values are not exactly the ones the button sends";
        foreach (var id in sends)
        {
            var input = plan.Inputs[id];
            if (input.Kind == ServerUiInput.Secret)
            {
                if (values.ContainsKey(id) || !secrets.TryGetValue(id, out var s) || s is null) return $"'{id}' is a secret field: it is sealed";
                if (s.Length > (ServerUiWire.MaxSealedSize(input.MaxBytes) + 2) / 3 * 4) return $"'{id}' is longer than its field";
                sealedValues[id] = s;
                continue;
            }
            if (secrets.ContainsKey(id) || !values.TryGetValue(id, out var v)) return $"'{id}' is missing";
            switch (input.Kind)
            {
                case ServerUiInput.Toggle:
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return $"'{id}' is a toggle";
                    toggles[id] = v.GetBoolean();
                    break;
                default:
                    if (v.ValueKind != JsonValueKind.String) return $"'{id}' is text";
                    var text = v.GetString()!;
                    if (input.Kind == ServerUiInput.Choice)
                    {
                        if (!input.Choices!.Contains(text)) return $"'{id}' is not one of its options";
                    }
                    else
                    {
                        if (ServerUiWire.FieldProblem(text, input.MaxBytes) is { } bad) return $"'{id}': {bad}";
                        if (input.Kind == ServerUiInput.Number && text.Length > 0 && !ServerUiWire.NumberOk(text)) return $"'{id}' is a whole number";
                    }
                    texts[id] = text;
                    break;
            }
        }
        return null;
    }

    // ---- the drain (tick thread, after a step's messages were all handled) -------------------------------------------

    public void Drain()
    {
        var now = Clock();
        while (_completions.TryDequeue(out var c)) Completed(c.P, c.Reply, c.Failure);
        var starts = 0;
        foreach (var p in _order.ToList())
        {
            if (p.Retired) continue;
            for (var node = p.Queue.First; node is not null;)
            {
                var next = node.Next;
                var q = node.Value;
                if (now - q.ReceivedMs >= QueueMs)
                {
                    p.Queue.Remove(node);
                    Refuse(p, q.Id, "The submit waited too long and was dropped: nothing was done.");
                }
                else if (starts < MaxStartsPerDrain && p.Open.TryGetValue(q.Entry.Key, out var open) && !p.Running.Contains(q.Entry.Key))
                {
                    p.Queue.Remove(node);
                    starts++;
                    Start(q, open);
                }
                node = next;
            }
            if (p.Acked && !p.Off && (_listDirty || now - p.ListAt >= ListEveryMs || ListAgainDue(p, now))) SendList(p, force: false);
            if (p.Replies.Count > 0 && !p.Off) SayRepliesAgain(p, now);
            foreach (var open in p.Open.Values.ToList())
            {
                if (open.Unsent is { } unsent && now >= open.UnsentAt && !p.Retired && p.Open.ContainsKey(open.Entry.Key)) SendAgain(p, open, unsent, now);
                if (!p.Running.Contains(open.Entry.Key) && now >= open.NextRefreshAt && !p.Retired && p.Open.ContainsKey(open.Entry.Key)) Rebuild(p, open, null, timer: true);
            }
        }
        _listDirty = false;
    }

    private void Start(Pending q, OpenWindow open)
    {
        var p = q.Owner;
        var e = q.Entry;
        // the exact association, again: a reused slot or a new character never inherits a queued submit
        if (CurrentPlayer(p.Connection) != p.Player || e.Withdrawn) { Refuse(p, q.Id, "The connection's player changed: nothing was done."); return; }
        if (!IsVisible(e, p, out var viewer))
        {
            p.Open.Remove(e.Key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, e.Key, null, null, true, "This window is not available to you."));
            Refuse(p, q.Id, "This window is not available to you: nothing was done.");
            return;
        }
        if (q.Revision != open.Revision) { Refuse(p, q.Id, "The page changed: look at it again, then try again."); return; }
        using var admission = ModAttribution.Admit(e.Mod);
        if (admission.Refused) { Refuse(p, q.Id, "This window is no longer available."); return; }
        var secrets = new Dictionary<string, ServerUiSecret?>(StringComparer.Ordinal);
        if (q.Sealed.Count > 0 && viewer.SteamId == 0)
        {
            Refuse(p, q.Id, "This server cannot tell your Steam id, so it cannot read a secret field: nothing was done.");
            return;
        }
        foreach (var (row, sealedValue) in q.Sealed)
        {
            var input = open.Plan!.Inputs[row];
            var plain = ServerUiWire.Unseal(_serverPrivate, ServerUiWire.SecretInfo(e.ModId, e.Window.Id, row),
                ServerUiWire.SecretAad(p.Nonce, q.Id, q.Revision, _keyId, viewer.SteamId), sealedValue, input.MaxBytes, out var length, _serverPublic);
            if (plain is null)
            {
                foreach (var s in secrets.Values) s?.Dispose();
                Refuse(p, q.Id, "Could not read the secret: nothing was done.");
                Note($"server-ui: {e.Key}: a secret from {viewer.Name} (steam {viewer.SteamId}) did not open: the submit was refused");
                return;
            }
            try { secrets[row] = length == 0 ? null : new ServerUiSecret(plain, length); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        var submit = q.Submit = new ServerUiSubmit(viewer, e.Window.Id, q.Button, q.Texts, q.Toggles, secrets);
        Log(LogLevel.Info, $"server-ui: {e.ModId}/{e.Window.Id}/{q.Button} from {viewer.Name} (steam {viewer.SteamId}): " +
                           $"{q.Texts.Count + q.Toggles.Count} value(s), {q.Sealed.Count} secret(s)");
        p.Running.Add(e.Key);
        ValueTask<ServerUiReply> task;
        var outer = ModAttribution.Capture();
        outer.SwitchTo(e.Mod);
        try
        {
            task = e.Window.Submit(submit);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Completed(q, null, ex.Message);
            return;
        }
        finally
        {
            outer.Restore();
        }
        if (task.IsCompleted)
        {
            ServerUiReply? reply = null;
            string? failure = null;
            try { reply = task.Result; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex.Message; }
            Completed(q, reply, failure);
            return;
        }
        task.AsTask().ContinueWith(static (t, state) =>
        {
            var (self, pending) = ((ServerUiHost, Pending))state!;
            self._completions.Enqueue((pending, t.IsCompletedSuccessfully ? t.Result : null,
                t.IsCompletedSuccessfully ? null : t.IsCanceled ? "it was canceled" : t.Exception?.InnerException?.Message ?? "it failed"));
        }, (this, q), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Completed(Pending q, ServerUiReply? reply, string? failure)
    {
        q.Submit?.DisposeSecrets();  // used or not: cleared now
        var p = q.Owner;
        p.Running.Remove(q.Entry.Key);
        p.Open.TryGetValue(q.Entry.Key, out var open);
        if (p.Retired || q.Entry.Withdrawn) return;
        if (reply is null)
        {
            Log(LogLevel.Warn, $"server-ui: {q.Entry.Key}/{q.Button}: the mod's Submit failed: {failure}");
            reply = ServerUiReply.Refuse("The server could not do that (its mod failed): nothing may have been done.");
        }
        var message = reply.Message is null ? null : ServerUiWire.Clip(reply.Message, ServerUiWire.MaxMessage);
        SendReply(p, q.Id, reply.Ok, message);
        if (open is null || !p.Open.ContainsKey(q.Entry.Key)) return;
        if (!IsVisible(q.Entry, p, out var viewer))
        {
            p.Open.Remove(q.Entry.Key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, q.Entry.Key, null, null, true, message ?? "This window is not available to you."));
            return;
        }
        Build(p, open, viewer, reply.Page, message);
    }

    // ---- pages -------------------------------------------------------------------------------------------------------

    private void Rebuild(Peer p, OpenWindow open, string? notice, bool timer = false)
    {
        if (!IsVisible(open.Entry, p, out var viewer))
        {
            p.Open.Remove(open.Entry.Key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, open.Entry.Key, null, null, true, "This window is not available to you."));
            return;
        }
        Build(p, open, viewer, null, notice, timer);
    }

    /// <summary>Builds (or takes) the page, checks it, seals its Sensitive links to this viewer's key and sends it under a new
    /// revision. A page the mod got wrong is shown as a short error, and the window's buttons do nothing until it is right.</summary>
    private void Build(Peer p, OpenWindow open, ServerUiViewer viewer, ServerPage? given, string? notice, bool timer = false)
    {
        var e = open.Entry;
        ServerUiPagePlan plan;
        try
        {
            var page = given ?? CallMod(e, () => e.Window.Page(viewer));
            plan = ServerUiPagePlan.Of(page);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log(LogLevel.Warn, $"server-ui: {e.Key}: the page could not be shown: {ex.Message}");
            plan = ServerUiPagePlan.Of(new ServerPage([new ServerTextRow { Id = "kiln-error", Text = "This window's page could not be shown (the server's log says why).", Style = ServerTextStyle.Error }]));
        }
        var signature = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ServerUiWire.Encode(new object[]
        {
            plan.Rows, notice ?? plan.Notice ?? "", plan.SensitiveUrls.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToArray(),
        })));
        if (timer && signature == open.Signature)
        {
            open.NextRefreshAt = e.Window.RefreshEvery is { } again ? Clock() + (long)Math.Clamp(again.TotalMilliseconds, 1000, 60_000) : long.MaxValue;
            return;  // the same page: nothing to send, the revision stays
        }
        open.Signature = signature;
        var revision = ++open.Revision;
        var rows = plan.Rows;
        if (plan.SensitiveUrls.Count > 0)
        {
            rows = (ServerUiWire.Row[])rows.Clone();
            foreach (var (index, url) in plan.SensitiveUrls)
            {
                string? sealedUrl = null;
                var bytes = Encoding.UTF8.GetBytes(url);
                try
                {
                    sealedUrl = ServerUiWire.Seal(p.ClientKey!, ServerUiWire.LinkInfo(e.ModId, e.Window.Id, rows[index].Id),
                        ServerUiWire.LinkAad(p.Nonce, revision, p.ClientKeyId!), bytes);
                }
                catch (CryptographicException)
                {
                    Note($"server-ui: {e.Key}: the client key of {viewer.Name} is not usable: a sensitive link was left out");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
                rows[index] = rows[index] with { Sealed = sealedUrl ?? "" };
            }
        }
        var body = new ServerUiWire.PageBody(notice ?? plan.Notice, rows);
        var message = new ServerUiWire.Page(p.NonceHex, e.Key, ServerUiWire.IdText(revision), body, false, null);
        if (ServerUiWire.Encode(message).Length > ServerUiWire.MaxChannelBytes - 64)
        {
            Log(LogLevel.Warn, $"server-ui: {e.Key}: the page is more than 32 KiB on the wire: shown as an error");
            plan = ServerUiPagePlan.Of(new ServerPage([new ServerTextRow { Id = "kiln-error", Text = "This window's page is too big to show.", Style = ServerTextStyle.Error }]));
            message = new ServerUiWire.Page(p.NonceHex, e.Key, ServerUiWire.IdText(revision), new ServerUiWire.PageBody(notice, plan.Rows), false, null);
        }
        open.Plan = plan;
        open.NextRefreshAt = e.Window.RefreshEvery is { } every ? Clock() + (long)Math.Clamp(every.TotalMilliseconds, 1000, 60_000) : long.MaxValue;
        if (SendTo(p, message))
        {
            open.Unsent = null;
            return;
        }
        if (p.Retired) return;
        // not sent: the game still shows the page before (or none). The same message goes again as it is (its revision,
        // notice and a reply's own page), unless a newer page goes first; a submit against the page the game has meanwhile
        // is refused "the page changed" and answered with a page, as before
        open.Unsent = message;
        open.UnsentAt = Clock() + PageAgainMs;
        if (!p.PageFailNoted)
        {
            p.PageFailNoted = true;
            DeliveryNote($"server-ui: {e.Key}: a page for {p.Player} could not be sent: sent again in {PageAgainMs / 1000} s (said once per connection)");
        }
    }

    // a page that could not be sent, again as it was: Visible first, as before any page
    private void SendAgain(Peer p, OpenWindow open, ServerUiWire.Page page, long now)
    {
        if (!IsVisible(open.Entry, p, out _))
        {
            p.Open.Remove(open.Entry.Key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, open.Entry.Key, null, null, true, "This window is not available to you."));
            DropQueued(p, q => q.Entry.Key == open.Entry.Key, "This window is not available to you: nothing was done.");
            return;
        }
        if (SendTo(p, page)) open.Unsent = null;
        else open.UnsentAt = now + PageAgainMs;
    }

    private static bool ListAgainDue(Peer p, long now) => p.Confirms && p.ListSeq != 0 && p.ListHeld != p.ListSeq && now >= p.ListAgainAt;

    // The list Visible gives this player now. A new list (or a forced one: a hello answer) goes out under a new seq; the same
    // list goes again under its seq while a game that confirms lists has not confirmed it, 2 s after, doubling to every 30 s.
    // What went out is recorded only when it did: one that could not be sent goes at the next check (ListEveryMs).
    private void SendList(Peer p, bool force)
    {
        var now = Clock();
        p.ListAt = now;
        var windows = new List<ServerUiWire.ListEntry>();
        foreach (var e in _entries)
            if (IsVisible(e, p, out _)) windows.Add(new ServerUiWire.ListEntry(e.Window.Id, e.ModId, e.Window.Title));
        var signature = string.Join("\n", windows.Select(w => $"{w.Mod}/{w.Id}\t{w.Title}"));
        var fresh = force || signature != p.ListSignature;
        var again = !fresh && ListAgainDue(p, now);
        if (fresh || again)
        {
            var seq = fresh ? ++p.ListIds : p.ListSeq;
            if (SendTo(p, new ServerUiWire.List(p.NonceHex, [.. windows], ServerUiWire.IdText(seq))))
            {
                if (again && !p.ListAgainNoted)
                {
                    p.ListAgainNoted = true;
                    DeliveryNote($"server-ui: the game of {p.Player} did not confirm its window list in {p.ListEvery / 1000} s: sent again (until it does, at most every {ListAgainMaxMs / 1000} s)");
                }
                p.ListEvery = again ? Math.Min(p.ListEvery * 2, ListAgainMaxMs) : ListAgainMs;
                p.ListAgainAt = now + p.ListEvery;
                p.ListSignature = signature;
                p.ListSeq = seq;
            }
            else if (!p.Retired)
            {
                p.ListSignature = null;  // nothing went out: the next check sends it
                if (!p.ListFailNoted)
                {
                    p.ListFailNoted = true;
                    DeliveryNote($"server-ui: the window list for {p.Player} could not be sent: sent again in {ListEveryMs / 1000} s (said once per connection)");
                }
            }
        }
        if (!fresh) return;  // the same list as before: no window left it
        // a window that is no longer visible to this player closes now
        foreach (var key in p.Open.Keys.Where(k => !windows.Any(w => ServerUiWire.WindowKey(w.Mod, w.Id) == k)).ToList())
        {
            p.Open.Remove(key);
            SendTo(p, new ServerUiWire.Page(p.NonceHex, key, null, null, true, "This window is not available to you."));
            DropQueued(p, q => q.Entry.Key == key, "This window is not available to you: nothing was done.");
        }
    }

    // ---- what ServerUi asks ------------------------------------------------------------------------------------------

    internal void Refresh(Entry e, EntityId? player)
    {
        foreach (var p in _order.ToList())
        {
            if (player is { } only && p.Player != only) continue;
            if (p.Open.TryGetValue(e.Key, out var open) && !p.Running.Contains(e.Key)) Rebuild(p, open, null);
        }
    }

    internal bool CanShow(EntityId player) => PeerOf(player) is { Acked: true, Off: false } p && CurrentPlayer(p.Connection) == player;

    internal bool Hint(Entry e, EntityId player, string text)
    {
        if (PeerOf(player) is not { Acked: true, Off: false } p || !IsVisible(e, p, out _)) return false;
        var now = Clock();
        if (p.Hints.TryGetValue(e.Key, out var last) && now - last < HintEveryMs) return false;
        if (!SendTo(p, new ServerUiWire.Hint(p.NonceHex, e.Key, ServerUiWire.Clip(text, ServerUiWire.MaxHint)))) return false;
        p.Hints[e.Key] = now;
        return true;
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private bool Ready(object connection, string? nonce, out Peer p)
    {
        if (!_peers.TryGetValue(connection, out p!) || nonce != p.NonceHex || !p.Acked || p.Off) return false;
        return true;
    }

    private Entry? Find(string? key) => key is null ? null : _entries.FirstOrDefault(e => e.Key == key);

    private static string Clip(string? s) => s is null ? "" : ServerUiWire.Clip(s, 160);

    /// <summary>Visible(viewer) now, for this connection's own player (a mod that throws refuses).</summary>
    private bool IsVisible(Entry e, Peer p, out ServerUiViewer viewer)
    {
        viewer = ViewerOf(p.Connection, p.Player);
        if (e.Withdrawn) return false;
        var v = viewer;
        try { return CallMod(e, () => e.Window.Visible(v)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Note($"server-ui: {e.Key}: Visible threw ({ex.Message}): refused");
            return false;
        }
    }

    private static T CallMod<T>(Entry e, Func<T> f)
    {
        using var admission = ModAttribution.Admit(e.Mod);
        if (admission.Refused) throw new InvalidOperationException("The window owner is unavailable.");
        var outer = ModAttribution.Capture();
        outer.SwitchTo(e.Mod);
        try { return f(); }
        finally { outer.Restore(); }
    }

    private void Refuse(Peer p, ulong id, string message) => SendReply(p, id, ok: false, message);

    // The answer to a submit. A game that confirms replies has it said again until it does (a Reply can be lost on the way,
    // as a list can: the window would show "Sending…" until it was closed), also when it could not be sent at all.
    private void SendReply(Peer p, ulong id, bool ok, string? message)
    {
        var reply = new ServerUiWire.Reply(p.NonceHex, ServerUiWire.IdText(id), ok, message);
        // recorded before it is sent, so that a link that confirms inside the send finds it
        // (a submit has one answer: a replayed id's refusal never replaces the one waiting)
        if (p.Confirms && !p.Retired && !p.Off && !p.Replies.ContainsKey(id))
        {
            if (p.Replies.Count >= MaxUnconfirmedReplies) p.Replies.Remove(p.Replies.Keys.Min());  // a game that never confirms: the oldest is let go
            p.Replies.Add(id, new UnconfirmedReply(reply, Clock() + ReplyAgainMs, ReplyAgainMs));
        }
        SendTo(p, reply);
    }

    // The Replies a game has not confirmed, again: 2 s after they went out, doubling to every 30 s. A send that did not go
    // out waits the same way, so a full queue is not asked every tick. Runs every tick while one waits: nothing is
    // allocated until one is due.
    private void SayRepliesAgain(Peer p, long now)
    {
        List<ulong>? due = null;
        foreach (var (id, waiting) in p.Replies)
            if (now >= waiting.At) (due ??= []).Add(id);
        if (due is null) return;
        due.Sort();  // oldest submit first
        foreach (var id in due)
        {
            if (p.Retired || !p.Replies.TryGetValue(id, out var r)) continue;  // a send may have confirmed or retired it
            if (!p.ReplyAgainNoted)
            {
                p.ReplyAgainNoted = true;
                DeliveryNote($"server-ui: the game of {p.Player} did not confirm a reply in {r.Every / 1000} s: sent again (until it does, at most every {ReplyAgainMaxMs / 1000} s; said once per connection)");
            }
            SendTo(p, r.Message);
            r.Every = Math.Min(r.Every * 2, ReplyAgainMaxMs);
            r.At = now + r.Every;
        }
    }

    private void DropQueued(Peer p, Func<Pending, bool> which, string message)
    {
        for (var node = p.Queue.First; node is not null;)
        {
            var next = node.Next;
            if (which(node.Value))
            {
                p.Queue.Remove(node);
                node.Value.Submit?.DisposeSecrets();
                Refuse(p, node.Value.Id, message);
            }
            node = next;
        }
    }
}
