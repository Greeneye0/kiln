// SPDX-License-Identifier: MIT
// What NetEngine does with a handshake in parts (HandshakeParts.cs): the offers, pulls and parts of both sides, the wait and the hold of a
// join, and the deadline (docs/kiln/network.md "A handshake in parts"). The server side runs on the tick thread, the client side on the
// client's main thread, as the rest of the engine does; what another thread changes there waits for its next step (UpdateHello).
namespace Kiln;

internal static partial class NetEngine
{
    /// <summary>Tests: the clock of handshakes in parts.</summary>
    internal static Func<DateTime>? TestPartsClock;

    private static DateTime PartsNow => TestPartsClock?.Invoke() ?? DateTime.UtcNow;

    private static TimeSpan PartsTimeout => TimeSpan.FromSeconds(Math.Min(_config.HandshakeTimeoutSeconds, HandshakeParts.MaxSeconds));

    // ------------------------------------------------------------------------------------------------------------
    // Both sides (p: a server's peer, or the client's link)

    private static HandshakeParts.Outgoing Offer(NetPeer p, Wire.Type what, byte[] whole, byte[]? shortForm = null)
    {
        var now = PartsNow;
        var o = p.Parts.Start(what, whole, now);
        o.Short = shortForm;
        StartDeadline(p, now);
        SendOffer(p, o);
        return o;
    }

    private static void SendOffer(NetPeer p, HandshakeParts.Outgoing o) =>
        SendFrame(p.Id, HandshakeParts.Encode(new HandshakeParts.Offer(o.What, o.Id, (uint)o.Whole.Length, o.Short is not null)), p);

    // For the server a join's two ways (the HELLO, then the WELCOME) and everything offered again share one deadline; each update of a
    // joined peer has its own.
    private static void StartDeadline(NetPeer p, DateTime now)
    {
        var parts = p.Parts;
        if (p.State != NetPeerState.Connecting) parts.Deadline = now + PartsTimeout;
        else if (p.IsServer) parts.Deadline ??= now + PartsTimeout;
        else
        {
            parts.JoinDeadline ??= now + PartsTimeout;  // once a connection: offering again buys no more time
            parts.Deadline = now < parts.JoinDeadline ? parts.JoinDeadline : now + PartsTimeout;
        }
    }

    private static void SendPull(NetPeer p, HandshakeParts.Incoming i, DateTime now)
    {
        if (i.Have == 0) p.Parts.NextIncomingAt = now.AddSeconds(HandshakeParts.IncomingSeconds);
        i.PullAt = null;
        i.InWindow = 0;
        i.ProgressAt = now;
        SendFrame(p.Id, HandshakeParts.Encode(new HandshakeParts.Pull(i.What, i.Id, (uint)i.Have)), p);
    }

    // The whole is in: the sender hears it before anything this side does with it, so what it sends next comes after.
    private static void SendGot(NetPeer p, HandshakeParts.Incoming i) =>
        SendFrame(p.Id, HandshakeParts.Encode(new HandshakeParts.Pull(i.What, i.Id, (uint)i.Length)), p);

    private static bool IsFrameOf(byte[] whole, Wire.Type what) => Wire.TryHeader(whole, out var type) && type == what;

    // A deferred Pull, a Pull again when no part came, and an offer nobody pulled (a client's join offers again with its HELLO's retries).
    private static void RetryParts(NetPeer p, DateTime now)
    {
        if (p.Parts.In is { } i)
        {
            if (i.PullAt is { } at)
            {
                if (now >= at) SendPull(p, i, now);
            }
            else if ((now - i.ProgressAt).TotalSeconds >= HandshakeParts.RetrySeconds) SendPull(p, i, now);
        }
        if (p.IsServer && p.State == NetPeerState.Connecting) return;
        foreach (var o in p.Parts.Out.Values)
            if (!o.Pulled && o.Offers < HandshakeParts.MaxOffers && (now - o.OfferedAt).TotalSeconds >= HandshakeParts.OfferRetrySeconds)
            {
                o.Offers++;
                o.OfferedAt = now;
                SendOffer(p, o);
            }
    }

    // The line about a deadline: which way the open transfer went, and how far it got.
    private static string NotWhole(HandshakeParts parts, string incoming, string outgoing)
    {
        var (have, length) = parts.In is { } i ? (i.Have, i.Length) : parts.Out.Values.Select(o => (o.SentTo, o.Whole.Length)).FirstOrDefault();
        return $"{(parts.In is null ? outgoing : incoming)} whole in {PartsTimeout.TotalSeconds:0.#} s ({have} of {length} bytes)";
    }

    private static Dictionary<string, string> WithMark(IReadOnlyDictionary<string, string> properties) =>
        new(properties, StringComparer.Ordinal) { [HandshakeParts.Mark] = HandshakeParts.MarkValue };

    // ------------------------------------------------------------------------------------------------------------
    // Server role

    private static void ServerOffer(NetPeer p, ReadOnlySpan<byte> frame)
    {
        if (p.State is NetPeerState.Rejected or NetPeerState.Closed || p.KickAt != null) return;
        var offer = HandshakeParts.DecodeOffer(frame);
        if (offer.What != Wire.Type.Hello || offer.Length is < Wire.HeaderSize or > HandshakeParts.MaxWhole)
        {
            CountDrop(p, "bad handshake offer");
            return;
        }
        var parts = p.Parts;
        parts.TheyTake = true;
        if (offer.ShortFollows) parts.IgnorePlainHello = true;
        var now = PartsNow;
        if (parts.In is { } open && open.Id == offer.Id && open.Length == offer.Length)
        {
            if (open.PullAt is null) SendPull(p, open, now);  // offered again: go on from what is held
            return;
        }
        var incoming = new HandshakeParts.Incoming(offer.What, offer.Id, (int)offer.Length) { ProgressAt = now };
        parts.In = incoming;  // a newer one replaces what was open
        StartDeadline(p, now);
        HoldForParts(p);
        if (now < parts.NextIncomingAt) incoming.PullAt = parts.NextIncomingAt;
        else SendPull(p, incoming, now);
    }

    private static void ServerPart(NetPeer p, ReadOnlySpan<byte> frame)
    {
        if (p.State is NetPeerState.Rejected or NetPeerState.Closed || p.KickAt != null) return;
        var part = HandshakeParts.DecodePart(frame, out var bytes);
        var parts = p.Parts;
        var now = PartsNow;
        switch (parts.Take(part, bytes, now))
        {
            case HandshakeParts.Taken.Bad:
                parts.In = null;
                CountDrop(p, "bad handshake part");
                break;
            case HandshakeParts.Taken.More:
                SendPull(p, parts.In!, now);
                break;
            case HandshakeParts.Taken.Whole:
                var whole = parts.In!;
                parts.In = null;
                SendGot(p, whole);
                parts.IgnorePlainHello = false;
                if (IsFrameOf(whole.Buffer, Wire.Type.Hello)) HandleHello(p, whole.Buffer, whole: true);
                else BadHello(p, "its parts are no hello");
                break;
        }
        AfterParts(p);
    }

    private static void ServerPull(NetPeer p, ReadOnlySpan<byte> frame)
    {
        if (p.State is NetPeerState.Rejected or NetPeerState.Closed || p.KickAt != null) return;
        var pull = HandshakeParts.DecodePull(frame);
        var parts = p.Parts;
        var send = new List<byte[]>();
        if (parts.Serve(pull, PartsNow, MaxFrameBytes, send, out var done) is not { } o) return;
        foreach (var part in send) SendFrame(p.Id, part, p);
        if (!done) return;
        if (o.Table is { } table) parts.Delivered = table;
        // A table that waited goes first: what follows may send on its channels.
        if (parts.TableQueued && !parts.TableOpen)
        {
            parts.TableQueued = false;
            var (channels, newer) = TableFrame();
            SendTable(p, channels, newer);
        }
        o.Done?.Invoke();
        AfterParts(p);
    }

    /// <summary>Nothing is open with <paramref name="p"/> any more: no deadline, and no hold of ours.</summary>
    private static void AfterParts(NetPeer p)
    {
        if (p.Parts.Open) return;
        p.Parts.Deadline = null;
        EndHold(p);
    }

    /// <summary>A joining peer waits outside the world while its handshake arrives, where this server can hold a Kiln client.</summary>
    private static void HoldForParts(NetPeer p)
    {
        if (p.Parts.Hold is not null || p.State != NetPeerState.Connecting || PartsNow >= p.Parts.JoinDeadline || NetAdmission.IsLocalMachine(p) ||
            NetAdmission.InWorld(p) || !NetAdmission.CanHoldKilnPeers) return;
        // the longest a hold may last: this side's own deadline is shorter and ends it first
        p.Parts.Hold = NetAdmission.HoldPeer(p, NetAdmission.Me, "its Kiln handshake is still arriving", NetAdmission.MaxDeadline);
    }

    private static void EndHold(NetPeer p)
    {
        p.Parts.Hold?.End();
        p.Parts.Hold = null;
    }

    /// <summary>Every server step: what waits, and the deadline.</summary>
    private static void ServerPartsTick()
    {
        var now = PartsNow;
        foreach (var p in ServerPeers())
        {
            var parts = p.Parts;
            if (p.State is NetPeerState.Rejected or NetPeerState.Closed || p.KickAt != null) parts.Drop();
            else if (parts.Open && now >= parts.Deadline)
            {
                LogPeer(LogLevel.Warn, $"{p.Name} (0x{p.Id:x}): " +
                    NotWhole(parts, "its Kiln handshake did not arrive", "it did not take this server's Kiln handshake") + ": dropped");
                parts.Drop();
            }
            else if (parts.Open) RetryParts(p, now);
            if (p.State == NetPeerState.Ready && p.KickAt is null && parts.Unanswered is { } nonce && MayAnswer(parts, now) && Answer(p, nonce)) Reach(p);
            AfterParts(p);
        }
    }

    // A WELCOME is this server's whole pack: one is on its way at a time, and one goes a second. One in a single frame goes at once, as ever.
    private static bool MayAnswer(HandshakeParts parts, DateTime now) => !parts.Out.ContainsKey(Wire.Type.Welcome) && now >= parts.NextAnswerAt;

    /// <summary>The WELCOME for a joined client's new HELLO. True when it went in one frame; false when it goes in parts, and the routes to
    /// what only it tells the client are set once the client has it.</summary>
    private static bool Answer(NetPeer p, uint nonce)
    {
        p.Parts.Unanswered = null;
        return SendWelcome(p, nonce, p.Warnings, delivered: () => Reach(p));
    }

    /// <summary>A joining peer whose handshake is on its way is not called a client without Kiln.</summary>
    private static bool HandshakeArriving(NetPeer p) => p.State == NetPeerState.Connecting && p.Parts.Open && PartsNow < p.Parts.JoinDeadline;

    private static (List<Wire.ChannelEntry> Table, byte[] Frame) TableFrame()
    {
        var table = ChannelTable();
        var w = Wire.Begin(Wire.Type.Channels, 256);
        Wire.WriteChannels(w, table);
        return (table, w.ToArray());
    }

    /// <summary>The channel table to one peer: in one frame, or offered in parts when it is over it and the peer takes them.</summary>
    private static void SendTable(NetPeer p, List<Wire.ChannelEntry> table, byte[] frame)
    {
        var channels = table.Select(c => (c.Name, c.Id)).ToHashSet();
        if (frame.Length > MaxFrameBytes && p.Parts.TheyTake == true && frame.Length <= HandshakeParts.MaxWhole)
        {
            var o = Offer(p, Wire.Type.Channels, frame);
            o.Table = channels;
            o.Done = () => Reach(p);
            return;
        }
        if (frame.Length > MaxFrameBytes)
            HandshakeFit.Warn("channel table", $"the table of this server's {table.Count} channels is {frame.Length} bytes, over the transport's {MaxFrameBytes}-byte frame, " +
                "and cannot be sent: players in the game do not learn of a channel opened now");
        SendFrame(p.Id, frame, p);
        p.Parts.Delivered = channels;
    }

    /// <summary>The peer has a table that went in parts: the routes to the channels new in it.</summary>
    private static void Reach(NetPeer p)
    {
        var added = RemapServerChannels(p);
        if (p.State == NetPeerState.Ready) NetChannelReady.Raise(p, added);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Client role

    private static void ClientOffer(NetPeer link, ReadOnlySpan<byte> frame)
    {
        var offer = HandshakeParts.DecodeOffer(frame);
        if (offer.What is not (Wire.Type.Welcome or Wire.Type.Channels) || offer.Length is < Wire.HeaderSize or > HandshakeParts.MaxWhole)
        {
            Log(LogLevel.Warn, "the server offered a part of its handshake that this Kiln cannot take");
            return;
        }
        var parts = link.Parts;
        parts.TheyTake = true;
        var now = PartsNow;
        if (parts.In is { } open && open.Id == offer.Id && open.Length == offer.Length)
        {
            SendPull(link, open, now);
            return;
        }
        parts.In = new HandshakeParts.Incoming(offer.What, offer.Id, (int)offer.Length);
        StartDeadline(link, now);
        SendPull(link, parts.In, now);
        NoRetryYet(link);
    }

    private static void ClientPart(NetPeer link, ReadOnlySpan<byte> frame)
    {
        var part = HandshakeParts.DecodePart(frame, out var bytes);
        var parts = link.Parts;
        var now = PartsNow;
        switch (parts.Take(part, bytes, now))
        {
            case HandshakeParts.Taken.Bad:
                parts.In = null;
                Log(LogLevel.Warn, "a part of the server's handshake cannot be read: dropped");
                break;
            case HandshakeParts.Taken.More:
                SendPull(link, parts.In!, now);
                NoRetryYet(link);
                break;
            case HandshakeParts.Taken.Waiting:
                NoRetryYet(link);
                break;
            case HandshakeParts.Taken.Whole:
                var whole = parts.In!;
                parts.In = null;
                SendGot(link, whole);
                if (!parts.Open) parts.Deadline = null;
                if (IsFrameOf(whole.Buffer, whole.What)) ClientFrame(whole.What, whole.Buffer, whole: true);
                else Log(LogLevel.Warn, "the server's handshake arrived as something else: dropped");
                break;
        }
    }

    private static void ClientPull(NetPeer link, ReadOnlySpan<byte> frame)
    {
        var pull = HandshakeParts.DecodePull(frame);
        var parts = link.Parts;
        var send = new List<byte[]>();
        if (parts.Serve(pull, PartsNow, MaxFrameBytes, send, out var done) is not { } o) return;
        parts.TheyTake = true;
        parts.HeldNotes = null;  // the server gets the whole: nothing is left out
        foreach (var part in send) SendFrame(link.Id, part, link);
        NoRetryYet(link);
        if (!done) return;
        if (!parts.Open) parts.Deadline = null;
        if (o.Channels is { } channels) parts.Acked = channels;
        // the channels held back until the server had this HELLO
        if (link.State == NetPeerState.Ready) NetChannelReady.Later(link, RemapClientChannels(link));
    }

    // While the handshake moves, the HELLO's own retries wait.
    private static void NoRetryYet(NetPeer link)
    {
        var now = DateTime.UtcNow;
        link.LastHelloAt = now;
        link.NextHelloAt = now.AddSeconds(3);
    }

    /// <summary>The client's link waits for the rest of a handshake that is on its way.</summary>
    private static bool ClientWaits(NetPeer link) =>
        link.Parts.In is not null || link.Parts.Out.TryGetValue(Wire.Type.Hello, out var hello) && hello.Pulled;

    private static void ClientPartsTick(NetPeer link)
    {
        var parts = link.Parts;
        var now = PartsNow;
        // (a joining client's offer nobody pulled is the HELLO's retries' to end)
        if (now >= parts.Deadline && (link.State != NetPeerState.Connecting || ClientWaits(link)))
        {
            var joining = link.State == NetPeerState.Connecting;
            var line = joining
                ? "the server has Kiln, but " + NotWhole(parts, "its handshake did not arrive", "it did not take this game's handshake") + ": Kiln and its mods stay off here"
                : NotWhole(parts, "an update of the server's Kiln handshake did not arrive", "the server did not take an update of this game's Kiln handshake") +
                  ": dropped (a channel opened since the last one stays unused)";
            parts.Drop();
            if (joining) DeclareVanilla(link, line);
            else Log(LogLevel.Warn, line);
            return;
        }
        RetryParts(link, now);
    }

    // The thread the client role runs on: whichever brought the last frame, connection event or step of the client.
    private static volatile int _clientThread;

    private static void OnClientSide() => _clientThread = Environment.CurrentManagedThreadId;

    /// <summary>The server hears what changed here (channels, language, a service's property). On the client's own thread at once; from
    /// any other (a mod's own thread, a hosted world's tick thread), and while a HELLO is on its way in parts, at the client's next step:
    /// only the client's thread touches a handshake in parts, and many changes in a row are one HELLO.</summary>
    private static void UpdateHello(NetPeer link)
    {
        var parts = link.Parts;
        if (_clientThread != Environment.CurrentManagedThreadId || parts.Out.ContainsKey(Wire.Type.Hello))
        {
            parts.HelloDue = true;
            return;
        }
        parts.HelloDue = false;  // before the HELLO is built: what changes from here on asks again
        SendHello(link, update: true);
    }

    /// <summary>The client's step: the HELLO that <see cref="UpdateHello"/> left for it, then the channels it names.</summary>
    private static void SendDueHello(NetPeer link)
    {
        if (!link.Parts.HelloDue || link.State != NetPeerState.Ready || link.Parts.Out.ContainsKey(Wire.Type.Hello)) return;
        UpdateHello(link);
        NetChannelReady.Later(link, RemapClientChannels(link));
    }
}
