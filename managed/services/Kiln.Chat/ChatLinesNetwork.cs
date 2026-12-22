// SPDX-License-Identifier: MIT
// kiln:chatlines v1 (GitHub issue 44 phase 2, DESIGN 4.1 / 7): the optional channel that carries a rich line's pieces to a
// Kiln client that draws them (RichLine), and what each client says it can draw (Caps). kiln:chat v1 (Tab completion) stays
// as shipped. The send decision per recipient is ChatRichSend below; the codec is ChatLinesProtocol.cs.
using System.Collections.Concurrent;
using System.Text;

namespace Kiln;

/// <summary>RichLine's body on the wire (the bytes ChatLinesCodec writes; the client hands them to ChatLinesClient as they are).</summary>
internal sealed record ChatRichLineBody(byte[] Body)
{
    internal const ushort MessageId = ChatRichLine.MessageId;
    internal static void Encode(ChatRichLineBody m, NetWriter w) => w.Raw(m.Body);
    internal static ChatRichLineBody Decode(ref NetReader r) => new(r.Rest().ToArray());
}

internal static class ChatLinesNetwork
{
    internal const string ChannelName = ChatLinesCodec.ChannelName;
    private static readonly object Gate = new();
    private static NetChannel? _channel;
    private static bool _started, _ticking;
    private static readonly Dictionary<NetPeer, ChatClientFeatures> PeerFeatures = new();  // server: this connection's latest Caps
    private static uint _lastChanges = uint.MaxValue;  // client: the ChatLinesClient change count Caps last reported
    private static ChatClientFeatures _lastFeatures;
    private static int _seq;

    /// <summary>The channel once open (tests).</summary>
    internal static NetChannel? Channel => _channel;

    /// <summary>A hosted world's own player: (the game hosts its world, that player's entity). Tests replace it.</summary>
    internal static Func<(bool Hosting, EntityId Local)> LocalState = ReadLocalState;

    /// <summary>The hosted world's epoch (entity ids may repeat in another world). Tests replace it.</summary>
    internal static Func<uint> LocalWorld = ReadLocalWorld;

    private static uint ReadLocalWorld()
    {
        try { return Client.ClientWorldSession; }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException) { return 0; }
    }

    /// <summary>What this process's own client draws (the hosted player's features). Tests replace it.</summary>
    internal static Func<ChatClientFeatures> LocalFeatures = static () => ChatLinesClient.Features(out _);

    /// <summary>Hands a RichLine body to this process's own client (the hosted player). Tests replace it.</summary>
    internal static Func<byte[], bool> LocalDeliver = static body => ChatLinesClient.Deliver(ChatLinesClient.Hosted, body);

    private static (bool, EntityId) ReadLocalState()
    {
        try
        {
            return Client.IsHosting && Client.HasLocalPlayer ? (true, Client.LocalPlayer) : (false, EntityId.None);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return (false, EntityId.None);
        }
    }

    /// <summary>Opens the channel (server and client; idempotent). Opened where kiln:chat is (the console's start).</summary>
    internal static void Start()
    {
        if (_channel is not null || !Network.Available) return;
        lock (Gate)
        {
            if (_channel is not null) return;
            var original = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                var ch = Network.Channel(ChannelName, "1", required: false, maxMessageBytes: ChatLinesCodec.ChannelMaxBytes)
                    .Register<ChatLinesCaps>(ChatLinesCaps.MessageId,
                        static (m, w) => ChatLinesCaps.Encode(m, w),
                        static (ref NetReader r) => ChatLinesCaps.Decode(ref r),
                        static (m, ctx) => OnCaps(ctx.Sender, m), NetDirection.ToServer)
                    .Register<ChatRichLineBody>(ChatRichLineBody.MessageId,
                        static (m, w) => ChatRichLineBody.Encode(m, w),
                        static (ref NetReader r) => ChatRichLineBody.Decode(ref r),
                        static (m, ctx) => ChatLinesClient.Deliver(ctx.Sender, m.Body), NetDirection.ToClient)
                    .Register<ChatLinesClick>(ChatLinesClick.MessageId,
                        static (m, w) => ChatLinesClick.Encode(m, w),
                        static (ref NetReader r) => ChatLinesClick.Decode(ref r),
                        static (m, ctx) => ChatClickServer.OnClick(ctx.Sender, ctx.Player, m), NetDirection.ToServer)
                    .Register<ChatNameColors>(ChatNameColors.MessageId,
                        static (m, w) => ChatNameColors.Encode(m, w),
                        static (ref NetReader r) => ChatNameColors.Decode(ref r),
                        static (m, _) => ChatLinesClient.NameColors(m.Body), NetDirection.ToClient);
                ch.Ready += static peer =>
                {
                    if (peer.IsServer) SendCaps(force: true);
                };
                if (!_started)
                {
                    _started = true;
                    // Disconnected is client-only. The server's event carries the actual connection, so a delayed
                    // departure cannot remove Caps belonging to a new connection that reused the same numeric id.
                    Events.On<NetPeerLeftEvent>(static e =>
                    {
                        lock (Gate) PeerFeatures.Remove(e.Peer);
                        ChatClickServer.Forget(e.Peer);  // its clickable lines (#44 phase 3)
                    });
                }
                _channel = ch;
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, "kiln:chatlines channel unavailable: " + e.GetType().Name);
            }
            finally { ModContext.CurrentMod = original; }
        }
    }

    /// <summary>The channel and its tick (both sides): the client sends Caps when its features change.</summary>
    internal static void StartTick()
    {
        if (_ticking) return;
        _ticking = true;
        ServiceTick.Add("kiln chatlines", static (in TickInfo _) =>
        {
            if (_channel is null) Start();
            SendCaps(force: false);
            DrainLocalClicks();
            ChatNameColorsServer.Tick(Environment.TickCount64);  // phase 5: name colour tables to the clients that draw them
        });
        Start();
    }

    // client: Caps to the server when the channel just became ready, or when ChatLinesClient's features moved
    private static void SendCaps(bool force)
    {
        var features = ChatLinesClient.Features(out var changes) & ChatLinesCaps.Known;
        // Flags and their epoch are sampled separately in the renderer. A fault between those reads must not make
        // stale flags stick until another fault: also compare the flags on the following service tick.
        if (!force && changes == _lastChanges && features == _lastFeatures) return;
        _lastChanges = changes;
        _lastFeatures = features;
        var ch = _channel;
        if (ch is null) return;
        try
        {
            if (ch.ReachesServer) ch.SendToServer(new ChatLinesCaps(1, features & ChatLinesCaps.Known));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            // not connected after all: the next Ready sends it
        }
    }

    // server, tick thread: a client's Caps; its player's id is the connection's, never anything in the message
    internal static void OnCaps(NetPeer peer, ChatLinesCaps caps)
    {
        lock (Gate) PeerFeatures[peer] = caps.Features;
    }

    /// <summary>What <paramref name="player"/>'s client draws, by its latest Caps (the hosted player: this process's own
    /// client). None for a vanilla client, a Kiln without the channel, and before its first Caps.</summary>
    internal static ChatClientFeatures FeaturesOf(EntityId player)
    {
        if (player.IsNone) return ChatClientFeatures.None;
        var (hosting, local) = LocalState();
        if (hosting && player == local) return LocalFeatures() & ChatLinesCaps.Known;
        if (Network.PeerOf(player) is not { State: NetPeerState.Ready } peer || !peer.HasChannel(ChannelName)) return ChatClientFeatures.None;
        lock (Gate) return PeerFeatures.TryGetValue(peer, out var f) ? f : ChatClientFeatures.None;
    }

    /// <summary>Sends a RichLine body to <paramref name="player"/>'s client (in-process for the hosted player). False when
    /// it cannot reach it: the line then goes plain.</summary>
    internal static bool Deliver(EntityId player, byte[] body)
    {
        var (hosting, local) = LocalState();
        if (hosting && player == local)
        {
            try
            {
                return LocalDeliver(body);
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, "kiln:chatlines: the local client refused a rich line: " + e.GetType().Name);
                return false;
            }
        }
        if (_channel is not { } ch || Network.PeerOf(player) is not { } peer) return false;
        try
        {
            return ch.SendTo(peer, new ChatRichLineBody(body));
        }
        catch (ArgumentException)
        {
            return false;  // over the channel's limit (never: the codec caps a line at 16 KiB)
        }
    }

    // ---- Click (#44 phase 3) ----

    private static readonly ConcurrentQueue<(ChatLinesClick Click, uint World)> LocalClicks = new();
    private static (bool Hosting, EntityId Player, uint World)? _localSession;
    internal const int MaxLocalClicks = 16;

    // The hosted player has no NetPeerLeftEvent. Retire its grants on leave, player change or world change (entity ids
    // can repeat), even on a tick with no clicks. Issue and drain keep this ordered with grants under Gate.
    private static void LocalSession(bool hosting, EntityId player, uint world)
    {
        var session = (hosting, player, world);
        if (_localSession == session) return;
        _localSession = session;
        ChatClickServer.Forget(ChatClickTokens.Local);
        while (LocalClicks.TryDequeue(out _)) { }
    }

    /// <summary>Client: the player clicked a run or callback action of line <paramref name="id"/>, which came over
    /// <paramref name="link"/> (the server <see cref="NetPeer"/>, or <see cref="ChatLinesClient.Hosted"/> for a world this
    /// process hosts: then the server's own handler takes it on the next service tick). False: not sent (no channel, the
    /// link is gone, too many waiting). Any thread.</summary>
    internal static bool SendClick(object? link, uint id, byte index)
    {
        var click = new ChatLinesClick(id, index);
        if (ReferenceEquals(link, ChatLinesClient.Hosted))
        {
            if (LocalClicks.Count >= MaxLocalClicks) return false;
            LocalClicks.Enqueue((click, LocalWorld()));
            return true;
        }
        if (link is not NetPeer peer || !ReferenceEquals(Network.Server, peer) || _channel is not { } ch) return false;
        try { return ch.SendToServer(click); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return false; }
    }

    /// <summary>Server tick: the hosted player's own clicks, through the same handler as a remote one's.</summary>
    internal static void DrainLocalClicks()
    {
        var (hosting, local) = LocalState();
        var world = LocalWorld();
        lock (Gate) LocalSession(hosting, local, world);
        // No transport lock around a mod's callback.
        while (LocalClicks.TryDequeue(out var pending))
            if (hosting && !local.IsNone && pending.World == world)
                ChatClickServer.OnClick(ChatClickTokens.Local, local, pending.Click);
    }

    /// <summary>A rich line went to <paramref name="player"/>: remember its run and callback actions for that reader's
    /// connection (the hosted player: <see cref="ChatClickTokens.Local"/>).</summary>
    internal static void Issued(EntityId player, uint id, IReadOnlyList<ClickAction> actions)
    {
        if (actions.Count == 0) return;
        var (hosting, local) = LocalState();
        lock (Gate)
        {
            LocalSession(hosting, local, LocalWorld());
            object? key = hosting && player == local ? ChatClickTokens.Local : Network.PeerOf(player);
            if (key is not null) ChatClickTokens.Issue(key, id, actions);
        }
    }

    /// <summary>Sends a name colour table (message 5) to <paramref name="peer"/>. False when it cannot.</summary>
    internal static bool SendNameColors(NetPeer peer, byte[] body)
    {
        if (_channel is not { } ch) return false;
        try
        {
            return ch.SendTo(peer, new ChatNameColors(body));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The next rich line id: <c>0x80000000 | n</c>, never 0, unique per line and so per recipient.</summary>
    internal static uint NextId()
    {
        var n = (uint)Interlocked.Increment(ref _seq) & 0x7FFFFFFF;
        if (n == 0) n = (uint)Interlocked.Increment(ref _seq) & 0x7FFFFFFF;
        return 0x80000000u | n;
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            PeerFeatures.Clear();
            // a test's loopback engine: the next test opens its own channel (as CommandIndexNetwork), so a peer that
            // joins before Start really lacks it whatever ran before
            _channel?.Dispose();
            _channel = null;
            _started = false;
            _localSession = null;
            ChatClickServer.Forget(ChatClickTokens.Local);
        }
        while (LocalClicks.TryDequeue(out _)) { }
        _lastChanges = uint.MaxValue;
        _lastFeatures = ChatClientFeatures.None;
        LocalState = ReadLocalState;
        LocalWorld = ReadLocalWorld;
        LocalFeatures = static () => ChatLinesClient.Features(out _);
        LocalDeliver = static body => ChatLinesClient.Deliver(ChatLinesClient.Hosted, body);
    }
}

/// <summary>The per-recipient decision of a rich line (DESIGN 4.1 "Send path"): a recipient whose client draws rich lines
/// gets the RichLine on kiln:chatlines, then the line itself with tag2 = its id; anyone else gets exactly the line
/// <see cref="Chat.Tell(EntityId, string)"/> would send for <see cref="ChatText.Plain"/> (tag2 0).</summary>
internal static class ChatRichSend
{
    /// <summary>The native calls (kiln.chat; a fake in tests).</summary>
    internal interface ILineOut
    {
        /// <summary>send_tagged_by is there.</summary>
        bool CanTag { get; }
        /// <summary>Today's server line (send_by): the notice with tag2 0.</summary>
        int Send(uint to, string line, out uint delivered);
        /// <summary>The same notice with tag2.</summary>
        int SendTagged(uint to, string line, uint tag2, out uint delivered);
    }

    /// <summary>Where a rich line's pieces go (the channel; a fake in tests).</summary>
    internal interface IRichOut
    {
        ChatClientFeatures Features(EntityId player);
        bool Deliver(EntityId player, byte[] body);
        uint NextId();
        /// <summary>The line <paramref name="id"/> with these actions (wire order) reached <paramref name="player"/>'s client.</summary>
        void Issued(EntityId player, uint id, IReadOnlyList<ClickAction> actions) { }
    }

    internal sealed class NetRichOut : IRichOut
    {
        internal static readonly NetRichOut Instance = new();
        public ChatClientFeatures Features(EntityId player) => ChatLinesNetwork.FeaturesOf(player);
        public bool Deliver(EntityId player, byte[] body) => ChatLinesNetwork.Deliver(player, body);
        public uint NextId() => ChatLinesNetwork.NextId();
        public void Issued(EntityId player, uint id, IReadOnlyList<ClickAction> actions) => ChatLinesNetwork.Issued(player, id, actions);
    }

    /// <summary>One line as sent: who, the bytes' text, tag2 (0 = plain).</summary>
    internal readonly record struct Sent(uint To, string Line, uint Tag2, int Rc, uint Delivered);

    /// <summary>The whole line: the server prefix, the mod's prefix, the text; and its plain form with the click hints.</summary>
    internal static (ChatText? Rich, string Plain) Compose(ChatText text, string? ownerId, bool serverPrefix = true)
    {
        var server = serverPrefix ? Chat.ServerPrefix : "";
        var prefix = Chat.PrefixOf(ownerId);
        ChatText? rich = text;
        try
        {
            if (server.Length > 0 || prefix is not null)
            {
                // The caller's root colour is the whole line's exact colour, not a span alias after prefixing.
                rich = ChatText.Empty.Color(text.Style.Color);
                if (server.Length > 0) rich = rich.Append(server);
                if (prefix is not null) rich = rich.Append(prefix);
                rich = rich.Append(text);
            }
        }
        catch (ArgumentException e)
        {
            // A valid text and valid prefixes can together exceed the model caps. Never lose the plain send for that.
            rich = null;
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: a rich line was sent plain ({e.Message})");
        }
        var plain = new StringBuilder(text.Plain);
        List<string> runs = (ChatConfig.PlainClickHints ?? true) ? Runs(text).Distinct().ToList() : [];
        if (runs.Count > 0)
        {
            // "click me <img>" ends in a space: one space before the hints, not two (lab run2)
            plain.Clear().Append(text.Plain.TrimEnd());
            foreach (var run in runs) plain.Append(" (").Append(run).Append(')');
        }
        // the server prefix is put in front by Chat.Lines, as for a string line
        var modPrefix = prefix?.Plain ?? "";
        return (rich, modPrefix + plain);
    }

    private static IEnumerable<string> Runs(ChatText t)
    {
        if (t.Click is { Kind: ClickKind.Run } c) yield return c.Value;
        foreach (var child in t.Children)
            foreach (var r in Runs(child)) yield return r;
    }

    /// <summary>The plain line(s) of <paramref name="plain"/> exactly as <see cref="Chat.Tell(EntityId, string)"/> cuts them.</summary>
    internal static IEnumerable<string> PlainLines(string plain, bool serverPrefix = true) =>
        Chat.Lines(serverPrefix ? Chat.ServerPrefix : "", plain);

    /// <summary>Sends <paramref name="text"/> to one player. Returns the lines sent (empty when there was nothing to send).
    /// <paramref name="rich"/>: may this line go rich at all (server setting, line style, a send_tagged_by).</summary>
    internal static List<Sent> Tell(ILineOut o, IRichOut net, EntityId player, ChatText text, ChatLineCategory category, string? ownerId,
        bool rich, bool serverPrefix = true)
    {
        var (full, plain) = Compose(text, ownerId, serverPrefix);
        var sent = new List<Sent>();
        var lines = PlainLines(plain, serverPrefix).ToList();
        if (lines.Count == 0) return sent;
        if (rich && full is not null && lines.Count == 1 && o.CanTag && (net.Features(player) & ChatClientFeatures.Rich) != 0)
        {
            var id = net.NextId();
            byte[]? body = null;
            List<ClickAction> actions = [];
            try
            {
                body = ChatLinesCodec.Write(new ChatRichLine(id, category, ownerId ?? "kiln", full), out actions);
            }
            catch (NetFormatException e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: a rich line was sent plain ({e.Message})");
            }
            // the pieces first, in the same tick: they leave before the game's chat send step at the end of the frame
            if (body is not null && net.Deliver(player, body))
            {
                var rc = o.SendTagged(player.Value, lines[0], id, out var d);
                sent.Add(new Sent(player.Value, lines[0], id, rc, d));
                // the reader may click it from now on (#44 phase 3): its run and callback actions, for this reader only
                if (rc == 0) net.Issued(player, id, actions);
                return sent;
            }
        }
        foreach (var line in lines)
        {
            var rc = o.Send(player.Value, line, out var d);
            sent.Add(new Sent(player.Value, line, 0, rc, d));
            if (rc != 0) break;
        }
        return sent;
    }
}
