// SPDX-License-Identifier: MIT
// Kiln.Network: mod channels between clients and the server (Forge: SimpleChannel / NetworkRegistry, the FML
// handshake and mod-mismatch rejection). Transport: kiln.net (game channel 12, docs/re/network.md). Protocol and
// usage: docs/kiln/network.md.
using System.Text.Json;

namespace Kiln;

/// <summary>Which way a message travels.</summary>
public enum NetDirection
{
    /// <summary>Client to server (handled on the server's tick thread).</summary>
    ToServer = 1,

    /// <summary>Server to client (handled on the client's main thread).</summary>
    ToClient = 2,

    /// <summary>Both ways: the message is handled on whichever side receives it.</summary>
    Both = ToServer | ToClient,
}

/// <summary>Where a peer stands.</summary>
public enum NetPeerState
{
    /// <summary>The game connection exists; the Kiln handshake has not finished.</summary>
    Connecting = 0,

    /// <summary>Handshake done: channels the peer also has can be used.</summary>
    Ready = 1,

    /// <summary>The peer has no Kiln (a vanilla client, or a server without Kiln.Network).</summary>
    Vanilla = 2,

    /// <summary>The server refused the client (mod mismatch); it is being disconnected.</summary>
    Rejected = 3,

    /// <summary>Gone.</summary>
    Closed = 4,
}

/// <summary>A mod as the other side reported it in the handshake.</summary>
/// <param name="Id">The mod's id.</param>
/// <param name="Version">The mod's version string.</param>
/// <param name="Side">Where the mod runs (<see cref="ModSide"/>). A side the handshake sends that is not known reads as <see cref="ModSide.Server"/>.</param>
public sealed record NetRemoteMod(string Id, string Version, ModSide Side);

/// <summary>A message body type with its own codec (Forge: a message class with encode/decode).</summary>
/// <example><code>
/// public record Ping(int N) : INetMessage&lt;Ping&gt;
/// {
///     public void Encode(NetWriter w) => w.Int32(N);
///     public static Ping Decode(ref NetReader r) => new(r.Int32());
/// }
/// </code></example>
public interface INetMessage<TSelf> where TSelf : INetMessage<TSelf>
{
    /// <summary>Writes this message's body.</summary>
    /// <param name="w">The writer to write to.</param>
    void Encode(NetWriter w);
    /// <summary>Reads a message body and builds the message from it.</summary>
    /// <param name="r">The reader positioned at the start of the body.</param>
    /// <returns>The decoded message.</returns>
    /// <exception cref="NetFormatException">The body is truncated or has a bad value.</exception>
    /// <remarks>The body can carry up to 3 zero bytes after your content: see <see cref="NetChannel.OnRaw"/>.</remarks>
    static abstract TSelf Decode(ref NetReader r);
}

/// <summary>Reads a message of type <typeparamref name="T"/> from a message body.</summary>
/// <typeparam name="T">The message type.</typeparam>
/// <param name="reader">The reader positioned at the start of the body.</param>
/// <returns>The decoded message.</returns>
/// <remarks>The body can carry up to 3 zero bytes after your content: see <see cref="NetChannel.OnRaw"/>.</remarks>
public delegate T NetDecoder<T>(ref NetReader reader);

/// <summary>Handles a message whose id has no registered type, with its body as raw bytes (see <see cref="NetChannel.OnRaw"/>).</summary>
/// <param name="context">Who sent the message and how to answer.</param>
/// <param name="messageId">The message id the sender used.</param>
/// <param name="body">The message body. The span is only valid during the call; copy what you need to keep.</param>
/// <remarks>The body can carry up to 3 zero bytes after your content: see <see cref="NetChannel.OnRaw"/>.</remarks>
public delegate void NetRawHandler(NetContext context, ushort messageId, ReadOnlySpan<byte> body);

/// <summary>A connection: on the server, one client; on a client, the server (<see cref="IsServer"/>).</summary>
public sealed class NetPeer
{
    internal NetPeer(uint id) => Id = id;

    /// <summary>kiln.net's peer id (server side: the game's machine handle).</summary>
    public uint Id { get; }

    /// <summary>This is the server (on a client).</summary>
    public bool IsServer => Id == NetNative.PeerServer;

    /// <summary>A lab test peer (tools/nettest).</summary>
    public bool IsLab => !IsServer && (Id & NetNative.PeerLab) != 0;

    /// <summary>Where this peer stands: connecting, ready (handshake done), vanilla, rejected or closed.</summary>
    public NetPeerState State { get; internal set; }

    /// <summary>The player's platform name (server side; "server" on a client).</summary>
    public string Name { get; internal set; } = "";

    /// <summary>The player's entity (server side), <see cref="EntityId.None"/> before the game created it.</summary>
    public EntityId Player { get; internal set; }

    /// <summary>The game's account id of the player (server side), 0 when unknown.</summary>
    public ulong AccountId { get; internal set; }

    /// <summary>The peer's Kiln version (null until the handshake).</summary>
    public string? KilnVersion { get; internal set; }

    /// <summary>The peer's mods with <c>side</c> both or client (client) / both (server), from the handshake.</summary>
    public IReadOnlyList<NetRemoteMod> Mods { get; internal set; } = [];

    /// <summary>Handshake properties the peer sent (see <see cref="Network.SetHandshakeProperty"/>).</summary>
    public IReadOnlyDictionary<string, string> Properties { get; internal set; } = new Dictionary<string, string>();

    /// <summary>Mismatch notes from the handshake (missing / extra / different mods).</summary>
    public IReadOnlyList<string> Warnings { get; internal set; } = [];

    /// <summary>Last measured round trip (Kiln ping), null before the first.</summary>
    public TimeSpan? RoundTrip { get; internal set; }

    /// <summary>When Kiln.Network first saw this connection (UTC).</summary>
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    /// <summary>Traffic counters for this peer. <c>MessagesIn</c> and <c>BytesIn</c> count whole messages received from it
    /// (after reassembly; the bytes are message body bytes). <c>MessagesOut</c> counts messages sent to it, and
    /// <c>BytesOut</c> the bytes of every frame sent to it (headers and fragments included). <c>Dropped</c> counts frames and
    /// messages Kiln.Network refused from it: over its rate limit, malformed, or over a size limit. Kiln.Network updates
    /// them; mods only read them.</summary>
    public long MessagesIn, MessagesOut, BytesIn, BytesOut, Dropped;

    /// <summary>Channel-12 frames this peer sent us (server side: one client; on a client: the server), every type,
    /// the HELLO and the pings too. 0 for a client without Kiln: its game never writes channel 12.</summary>
    [AnyThread]
    public long FramesIn => Interlocked.Read(ref FramesInCount);

    /// <summary>Channel-12 frames we sent this peer that kiln.net took. A client without Kiln gets none, or the one
    /// REJECT its game discards when it is refused.</summary>
    [AnyThread]
    public long FramesOut => Interlocked.Read(ref FramesOutCount);

    internal long FramesInCount, FramesOutCount;

    /// <summary>Server role, a lab peer: it stands in for <see cref="Player"/>'s game (Network.LabStandIn).</summary>
    internal bool StandsIn;

    /// <summary>Whether the peer has channel <paramref name="name"/> (with a matching version).</summary>
    public bool HasChannel(string name) => Channels.ContainsKey(name);

    internal volatile Dictionary<string, ushort> Channels = new(StringComparer.Ordinal);  // name -> id used on the wire
    internal Dictionary<string, string> Declared = new(StringComparer.Ordinal);            // server role: client's channels (name -> version)
    internal volatile Dictionary<ushort, string> ChannelNames = new();                    // client role: id -> name
    internal readonly Dictionary<uint, Reassembly> Partial = new();
    internal uint NextSeq;
    internal int HelloAttempts;
    internal volatile string HelloChannels = "";  // client role: the channels (name, version) the last HELLO named
    internal uint HelloNonce;          // client role: the last HELLO built, which the server's WELCOME names
    internal string? HelloLanguage;  // client role: the game language the last HELLO named (PlayerLanguage, kiln.language)
    internal bool BootShared;          // server role: its boot content is compared without personal resource patches (BootGate, EMBER #11)
    internal bool OfferLeftOutLogged;  // client role: a HELLO went without that offer (the frame) and the log said so
    internal bool BadHelloLogged;      // server role: its HELLO could not be read, and the log said so (once)
    internal bool BadWelcomeLogged;    // client role: the server's WELCOME could not be read, and the log said so (once)
    internal bool LeftOutLogged;       // the log named what was left out of its handshake (once)
    internal readonly HandshakeParts Parts = new();  // handshakes that do not fit a frame, offered and pulled
    internal bool TooBigLogged;        // this side's HELLO or WELCOME to it was over the frame, and the log said so (once)
    internal DateTime NextHelloAt, LastHelloAt;
    internal DateTime? InGameSince;
    internal DateTime? HeldSince;  // server role: its Gameplay Ready waits in the gate (docs/kiln/network.md)
    internal DateTime? DefinitionsSince;  // server role: Kiln-only entities wait for its content ack
    internal DateTime? DefinitionsDeferred;  // ... when its game first answered "deferred" (still loading): the longer wait counts from it
    internal bool Cleared;                // server role: kiln.net sends it Kiln-only entities (withhold_set off)
    internal uint ClearedTemplates;       // ... of the Kiln-only templates there were at its last clear
    internal DateTime? KickAt;
    internal PendingKick? Kick;   // server role: Players.Kick, a ban or a login refusal on its way (PlayerGate)
    internal bool LoginSeen;      // server role: PlayerLoginEvent was posted for it (or it was banned)
    internal int KickFailures;    // server role: the game's kick call failed this often for it
    internal DateTime? KickRetryAt;  // server role: a failed kick is not tried again by the gate before this
    internal DateTime? BlockedSince; // server role: kiln.net refused it before it was in the world and nothing could end it
    internal bool BlockedLogged;     // ... and Kiln.Network said so (once)
    internal bool Ending;            // server role: the login failure could not reach it, the game's session kick ends it
    internal double TokensMsgs, TokensBytes;
    internal DateTime TokensAt = DateTime.UtcNow;
    internal readonly Queue<DateTime> RecentDrops = new();
    internal uint PingNonce;
    internal DateTime PingSentAt;

    internal sealed class Reassembly(ushort channel, ushort message, int total, int count)
    {
        public readonly ushort Channel = channel, Message = message;
        public readonly byte[] Buffer = new byte[total];
        public readonly bool[] Have = new bool[count];
        public int Received, Filled;
        public readonly DateTime Started = DateTime.UtcNow;
    }

    /// <summary>A short description for logs: <c>server (State)</c> on a client, otherwise the player's name (or the peer id),
    /// its state and its entity.</summary>
    public override string ToString() =>
        IsServer ? $"server ({State})" : $"{(Name.Length > 0 ? Name : $"peer 0x{Id:x}")} ({State}{(Player.IsNone ? "" : $", entity {Player}")})";
}

/// <summary>Who sent a message and how to answer.</summary>
public sealed class NetContext
{
    internal NetContext(NetChannel channel, NetPeer sender, NetDirection direction)
    {
        Channel = channel;
        Sender = sender;
        Direction = direction;
    }

    /// <summary>The channel the message arrived on.</summary>
    public NetChannel Channel { get; }

    /// <summary>The client (server side) or the server (client side).</summary>
    public NetPeer Sender { get; }

    /// <summary>Which way the message travelled: <see cref="NetDirection.ToServer"/> when it is handled on the server,
    /// <see cref="NetDirection.ToClient"/> when it is handled on a client.</summary>
    public NetDirection Direction { get; }

    /// <summary>The sending player's entity (server side; on a client only for a message that came over hidden lines,
    /// <see cref="OverHiddenLines"/>, where it is <see cref="EntityId.None"/> when this game does not know it).</summary>
    public EntityId Player => HiddenSender ?? Sender.Player;

    /// <summary>True when the message came over hidden chat lines (<see cref="NetChannel.UseHiddenLines"/>): another
    /// player's game sent it, not the server, and any program on their PC could have. Trust it as little as anything a
    /// stranger sends. Since 1.0.</summary>
    public bool OverHiddenLines => HiddenSender is not null;

    internal EntityId? HiddenSender { get; init; }

    /// <summary>Sends <paramref name="message"/> back to the sender on the same channel. A reply to a message that came over
    /// hidden lines (<see cref="OverHiddenLines"/>) goes to every player.</summary>
    public bool Reply<T>(T message) where T : notnull => Channel.SendTo(Sender, message);
}

/// <summary>
/// A named, versioned message channel (Forge's SimpleChannel). Create with <see cref="Network.Channel"/>; register
/// message types with <c>Register</c>; send with <c>SendToServer</c> / <c>SendTo</c> / <c>SendToAll</c> /
/// <c>SendNear</c>. The channel belongs to the mod that created it and closes when that mod unloads.
/// </summary>
/// <remarks>
/// <para>Both sides must create the channel with the same name and version; a peer without it (or with another
/// version) gets nothing, and sends to it return false. <see cref="Required"/> channels count in the mod sync check.</para>
/// <para>Threads: server side, handlers run on the tick thread and sends must be made there; client side, handlers
/// run on the main thread (the client world's tick) and <c>SendToServer</c> may be called from any thread.</para>
/// </remarks>
public sealed class NetChannel : IDisposable
{
    internal NetChannel(string name, string version, bool required, ModContext? owner, int maxMessageBytes)
    {
        Name = name;
        Version = version;
        Required = required;
        Owner = owner;
        MaxMessageBytes = maxMessageBytes;
    }

    /// <summary>The channel's name. Both sides must create the channel under the same name.</summary>
    public string Name { get; }
    /// <summary>The channel's version. A peer that has the channel under another version gets nothing on it.</summary>
    public string Version { get; }
    /// <summary>Whether a client lacking this channel counts as lacking the mod in the mod sync check.</summary>
    public bool Required { get; }

    /// <summary>Largest message on this channel (bytes, after encoding); never above the server's limit.</summary>
    public int MaxMessageBytes { get; }

    /// <summary>The mod it closes with (null: Kiln's). Set again only when a shared channel changes hands (<see cref="NetEngine.Open"/>).</summary>
    internal ModContext? Owner { get; set; }
    /// <summary>A live mod opened it with no mod on the thread (its own thread, a timer, the rest of an await), which 33.x filed as
    /// Kiln's: every such call of its name and version shares it, and so does Kiln's own.</summary>
    internal bool FiledAsKilns { get; init; }
    /// <summary>The other mods that share it (<see cref="FiledAsKilns"/>, or Kiln's own), in the order they asked: when the
    /// owner unloads it is the next one's, not closed. Under <see cref="NetEngine.Lock"/>.</summary>
    internal readonly List<ModContext> Sharers = [];
    internal ushort ServerId;  // id the server assigned (server role)
    internal bool LocalOnly;   // its name or version is over the handshake's limit: open here, announced to nobody
    internal bool Closed;
    internal readonly Dictionary<ushort, MessageType> ById = new();
    internal readonly Dictionary<Type, MessageType> ByType = new();
    internal NetRawHandler? Raw;
    internal ModContext? RawOwner;
    private ushort _nextMessage;

    /// <summary>Whose code <paramref name="handler"/> is, to run it as and to drop it with: the channel's owner; on one that mods
    /// share, the mod whose code it (or the message type) is.</summary>
    private ModContext? HandlerOwner(Delegate? handler, Type? message) =>
        (Shared
            ? (handler is null ? null : ModContext.OwnerOf(handler)) ?? (message is null ? null : ModContext.OwnerOfAssembly(message.Assembly))
            : null) ?? Owner;

    // More than one mod may hold it, so one mod's unload does not close it.
    private bool Shared => Owner is null || FiledAsKilns;

    // A mod that unloaded registers on a shared channel, which its unload did not close: nothing is kept (it would run the
    // mod's code, and nothing would take it out again).
    private bool Late(string api, ModContext? owner) => Shared && !Closed && owner is not null && ModContext.LateCall(api, owner);

    /// <summary>A mod that shares the channel unloaded, the channel stays: its message types and its raw handler go. Under
    /// <see cref="NetEngine.Lock"/>.</summary>
    internal void Forget(ModContext mod)
    {
        Sharers.Remove(mod);
        foreach (var mt in ById.Values.Where(m => ReferenceEquals(m.Owner, mod)).ToArray())
        {
            ById.Remove(mt.Id);
            ByType.Remove(mt.Type);
        }
        if (!ReferenceEquals(RawOwner, mod)) return;
        Raw = null;
        RawOwner = null;
    }

    internal sealed class MessageType
    {
        public required ushort Id;
        public required Type Type;
        public required Action<object, NetWriter> Encode;
        public required Func<ReadOnlyMemory<byte>, object> Decode;
        public required Action<object, NetContext>? Handler;
        public required NetDirection Direction;
        /// <summary>The mod the handler runs as; its unload takes the message type out of a shared channel.</summary>
        public required ModContext? Owner;
    }

    /// <summary>Traffic counters for this channel, summed over all peers. <c>MessagesIn</c> and <c>BytesIn</c> count messages
    /// received (the bytes are message body bytes), <c>MessagesOut</c> and <c>BytesOut</c> count messages sent, and
    /// <c>DecodeErrors</c> counts received messages whose decoder threw. Kiln.Network updates them; mods only read them.</summary>
    public long MessagesIn, MessagesOut, BytesIn, BytesOut, DecodeErrors;

    /// <summary>Registers message type <typeparamref name="T"/> under <paramref name="id"/> with explicit codecs.</summary>
    public NetChannel Register<T>(ushort id, Action<T, NetWriter> encode, NetDecoder<T> decode,
        Action<T, NetContext>? handler = null, NetDirection direction = NetDirection.Both) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        lock (NetEngine.Lock)
        {
            var owner = HandlerOwner(handler, typeof(T));
            if (Late("NetChannel.Register", owner)) return this;
            if (ById.ContainsKey(id)) throw new ArgumentException($"channel {Name}: message id {id} is taken");
            if (ByType.ContainsKey(typeof(T))) throw new ArgumentException($"channel {Name}: {typeof(T).Name} is registered");
            var mt = new MessageType
            {
                Id = id,
                Type = typeof(T),
                Encode = (o, w) => encode((T)o, w),
                Decode = m =>
                {
                    var r = new NetReader(m.Span);
                    return decode(ref r);
                },
                Handler = handler is null ? null : (o, c) => handler((T)o, c),
                Direction = direction,
                Owner = owner,
            };
            ById[id] = mt;
            ByType[typeof(T)] = mt;
            if (id >= _nextMessage) _nextMessage = (ushort)(id + 1);
        }
        return this;
    }

    /// <summary>Registers <typeparamref name="T"/> (its own Encode/Decode) under the next free id. Both sides must
    /// register their types in the same order (or pass explicit ids).</summary>
    public NetChannel Register<T>(Action<T, NetContext>? handler = null, NetDirection direction = NetDirection.Both)
        where T : INetMessage<T>
    {
        ushort id;
        lock (NetEngine.Lock) id = _nextMessage;
        return Register(id, handler, direction);
    }

    /// <summary>Registers <typeparamref name="T"/> (its own Encode/Decode) under <paramref name="id"/>.</summary>
    public NetChannel Register<T>(ushort id, Action<T, NetContext>? handler, NetDirection direction = NetDirection.Both)
        where T : INetMessage<T> =>
        Register<T>(id, static (m, w) => m.Encode(w), static (ref NetReader r) => T.Decode(ref r), handler, direction);

    /// <summary>Registers <typeparamref name="T"/> as JSON (System.Text.Json, reflection) under the next free id.
    /// Convenient, larger and slower than a binary codec. After the mod unloads, System.Text.Json's process-wide
    /// accessor cache keeps its types for a second or two (hot reload then reports the context as alive until it
    /// expires); use the <c>JsonTypeInfo</c> overload to avoid that.</summary>
    public NetChannel RegisterJson<T>(Action<T, NetContext>? handler = null, NetDirection direction = NetDirection.Both)
        where T : notnull
    {
        ushort id;
        lock (NetEngine.Lock) id = _nextMessage;
        // Options of its own: System.Text.Json caches type metadata per options instance, and the shared default
        // instance would keep the mod's types (and its load context) alive after the mod unloads.
        var options = new JsonSerializerOptions();
        return Register<T>(id, (m, w) => w.Raw(JsonSerializer.SerializeToUtf8Bytes(m, options)),
            // TrimEnd: kiln.net pads game-transport frames with up to 3 zero bytes; JSON never ends in NUL
            (ref NetReader r) => JsonSerializer.Deserialize<T>(r.Rest().TrimEnd((byte)0), options) ?? throw new NetFormatException("null JSON message"),
            handler, direction);
    }

    /// <summary>Registers <typeparamref name="T"/> as JSON with source-generated metadata (a
    /// <c>JsonSerializerContext</c>'s <c>JsonTypeInfo</c>) under the next free id. Prefer this over the reflection
    /// overload in mods that hot-reload: System.Text.Json's reflection path caches member accessors process-wide for a
    /// moment after use, which keeps an unloaded mod's load context alive until that cache expires.</summary>
    public NetChannel RegisterJson<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        Action<T, NetContext>? handler = null, NetDirection direction = NetDirection.Both) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ushort id;
        lock (NetEngine.Lock) id = _nextMessage;
        return Register<T>(id, (m, w) => w.Raw(JsonSerializer.SerializeToUtf8Bytes(m, typeInfo)),
            (ref NetReader r) => JsonSerializer.Deserialize(r.Rest().TrimEnd((byte)0), typeInfo) ?? throw new NetFormatException("null JSON message"),
            handler, direction);
    }

    /// <summary>
    /// Raised when this channel starts to reach a peer, with that peer: on a client, the server (its WELCOME has the channel
    /// under the same version, or a later channel table adds it); on a server, a client whose game has the channel (its
    /// handshake, or its game opening the channel later). From then on <see cref="SendToServer{T}"/> (client) or
    /// <see cref="SendTo{T}(NetPeer, T)"/> (server) to that peer can deliver, and that peer's messages on this channel reach
    /// its handlers. Raised again after a reconnect. Client: the main thread; server: the tick thread. A handler runs as the
    /// mod that added it and goes when that mod unloads. One added while the channel already reaches a peer is not called for
    /// it: read <see cref="ReachesServer"/> (client) or <see cref="NetPeer.HasChannel"/> (server). One added by a late call
    /// (code of a mod that already unloaded, from its own thread, a timer or an await) is not added (since 1.0). Since
    /// 0.2.0-dev.32.1.
    /// </summary>
    /// <example><code>
    /// var ch = Network.Channel("mymod:main", "1", required: false).Register&lt;Hello&gt;(OnHello, NetDirection.ToServer);
    /// ch.Ready += peer => { if (peer.IsServer) ch.SendToServer(new Hello()); };   // the first send that can arrive
    /// if (ch.ReachesServer) ch.SendToServer(new Hello());                          // already connected
    /// </code></example>
    public event Action<NetPeer>? Ready
    {
        add => NetChannelReady.Add(this, value);
        remove => NetChannelReady.Remove(this, value);
    }

    /// <summary>Client side: this channel reaches the server now (connected to a Kiln server that has it under the same
    /// version, handshake done): <see cref="SendToServer{T}"/> can deliver. Any thread. Since 0.2.0-dev.32.1.</summary>
    [ClientOnly]
    [AnyThread]
    public bool ReachesServer => !Closed && NetEngine.ServerLink is { State: NetPeerState.Ready } link && link.HasChannel(Name);

    /// <summary>Receives every message of this channel whose id has no registered type (raw bytes).</summary>
    /// <remarks>
    /// A body can be longer than what was sent. The game's own transport pads every frame with zeros to a multiple of 4
    /// bytes, and Kiln cuts that off only where a message went in several frames: a message that fits one frame can arrive
    /// with up to 3 zero bytes after your content, in a world the player hosts too. Only the lab transport does not pad, so a
    /// test there does not show it. The same holds for your own decoder (<c>Register</c> with a codec, or
    /// <see cref="INetMessage{TSelf}"/>); <c>RegisterJson</c> cuts it itself.
    /// <para>So: know where your content ends (a fixed size, a length or a count), and take up to 3 zero bytes after it as
    /// padding instead of refusing the body for being longer. For an optional last field, ask whether
    /// <see cref="NetReader.Remaining"/> holds its size, not for <see cref="NetReader.End"/>; a field of 3 bytes or less can
    /// still be read out of the padding, so let zero mean that it is not there.</para>
    /// </remarks>
    public NetChannel OnRaw(NetRawHandler handler)
    {
        lock (NetEngine.Lock)
        {
            var owner = HandlerOwner(handler, null);
            if (Late("NetChannel.OnRaw", owner)) return this;
            Raw = handler;
            RawOwner = owner;
        }
        return this;
    }

    // ---- without the mod on the server ----

    private volatile bool _hiddenLines;

    /// <summary>Asks that this channel reaches the other players' games when the server cannot carry it: a server without
    /// Kiln, or one without this channel. Then <see cref="SendToServer{T}"/> sends to every other player who has the mod,
    /// over hidden chat lines (<c>HiddenLines</c> in Kiln.Chat), and their handlers for messages to a client run
    /// (<see cref="NetDirection.ToClient"/> or <see cref="NetDirection.Both"/>), with <see cref="NetContext.OverHiddenLines"/>
    /// true. No handler written for the server runs anywhere. A <see cref="NetContext.Reply{T}"/> to such a message goes to
    /// every player. On a server that has the channel nothing changes.
    /// <para>Hidden is not secret: every player's game gets these lines and any program on those PCs can read them or send
    /// their own. Send nothing private. A message and its header must fit 4096 bytes, and a game sends only a few lines a
    /// second, so keep such messages small and rare.</para>
    /// <para>Client side; harmless on a server. Since 1.0.</para></summary>
    /// <returns>This channel.</returns>
    /// <example><code>
    /// var ch = Network.Channel("mymod:pings", "1", required: false).UseHiddenLines()
    ///     .Register&lt;Ping&gt;((ping, ctx) => ShowPing(ping, ctx.Player), NetDirection.Both);
    /// ch.SendToServer(new Ping());  // to the server, or to the other players when it has no such mod
    /// </code></example>
    public NetChannel UseHiddenLines()
    {
        _hiddenLines = true;
        NetHiddenFallback.Ask();
        return this;
    }

    /// <summary>Whether <see cref="UseHiddenLines"/> was called on this channel. Any thread. Since 1.0.</summary>
    [AnyThread]
    public bool UsesHiddenLines => _hiddenLines;

    /// <summary>Client side: <see cref="SendToServer{T}"/> goes over hidden lines to the other players now, because the
    /// server cannot carry this channel. False on a server that has it, during the handshake, and out of a game. Whether the
    /// lines leave also depends on <c>HiddenLines.Status</c>. Any thread. Since 1.0.</summary>
    [ClientOnly]
    [AnyThread]
    public bool SendsOverHiddenLines => NetHiddenFallback.Applies(this, NetEngine.ServerLink);

    // ---- sending ----

    /// <summary>Client side: sends to the server. False when not connected to a Kiln server that has this channel (with
    /// <see cref="UseHiddenLines"/> it then goes to the other players, and false means it could not).</summary>
    [ClientOnly]
    [AnyThread]
    public bool SendToServer<T>(T message) where T : notnull => NetEngine.SendToServer(this, Encode(message));

    /// <summary>Sends to one peer (server side: a client; client side: <see cref="Network.Server"/>).</summary>
    public bool SendTo<T>(NetPeer peer, T message) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(peer);
        return peer.IsServer ? SendToServer(message) : NetEngine.SendToPeer(this, peer, Encode(message));
    }

    /// <summary>Server side: sends to the player <paramref name="player"/>. False when they have no Kiln or lack the channel.</summary>
    [ServerOnly]
    public bool SendTo<T>(EntityId player, T message) where T : notnull =>
        Network.PeerOf(player) is { } p && NetEngine.SendToPeer(this, p, Encode(message));

    /// <summary>Server side: sends to every Kiln client that has this channel. Returns how many got it.</summary>
    [ServerOnly]
    public int SendToAll<T>(T message, NetPeer? except = null) where T : notnull
    {
        var e = Encode(message);
        var n = 0;
        foreach (var p in Network.Peers)
            if (p != except && p.State == NetPeerState.Ready && NetEngine.SendToPeer(this, p, e)) n++;
        return n;
    }

    /// <summary>Server side: sends to Kiln clients whose player is within <paramref name="radius"/> metres of
    /// <paramref name="position"/>. Tick thread (reads positions).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public int SendNear<T>(WorldPosition position, double radius, T message, NetPeer? except = null) where T : notnull
    {
        Services.RequireTickThread("NetChannel.SendNear");
        var e = Encode(message);
        var n = 0;
        foreach (var p in Network.Peers)
        {
            if (p == except || p.State != NetPeerState.Ready || p.Player.IsNone) continue;
            WorldPosition? pos;
            try
            {
                pos = Players.PositionOf(p.Player);
            }
            catch (Exception)
            {
                pos = null;
            }
            if (pos is { } at && at.DistanceTo(position) <= radius && NetEngine.SendToPeer(this, p, e)) n++;
        }
        return n;
    }

    /// <summary>Sends raw bytes as message <paramref name="messageId"/> (for peers using <see cref="OnRaw"/>).</summary>
    public bool SendRaw(NetPeer peer, ushort messageId, ReadOnlySpan<byte> body) =>
        peer.IsServer
            ? NetEngine.SendToServer(this, new NetEngine.Encoded(messageId, body.ToArray()))
            : NetEngine.SendToPeer(this, peer, new NetEngine.Encoded(messageId, body.ToArray()));

    internal NetEngine.Encoded Encode<T>(T message) where T : notnull
    {
        MessageType? mt;
        lock (NetEngine.Lock) ByType.TryGetValue(message.GetType(), out mt);
        if (mt is null) throw new ArgumentException($"channel {Name}: {message.GetType().Name} is not registered");
        var w = new NetWriter();
        mt.Encode(message, w);
        if (w.Length > MaxMessageBytes) throw new ArgumentException($"channel {Name}: {message.GetType().Name} is {w.Length} bytes (limit {MaxMessageBytes})");
        return new NetEngine.Encoded(mt.Id, w.ToArray());
    }

    /// <summary>Closes the channel (also done when the owning mod unloads).</summary>
    public void Dispose() => NetEngine.Close(this);

    /// <summary>The channel as <c>name vVersion</c>.</summary>
    public override string ToString() => $"{Name} v{Version}";
}

/// <summary>Counters of Kiln.Network and its transport.</summary>
/// <param name="Available">The kiln.net transport works on this build.</param>
/// <param name="ServerRole">This process has the server half of the transport.</param>
/// <param name="ClientRole">This process has the client half of the transport.</param>
/// <param name="LabTransport">The lab loopback UDP transport is open (tests only).</param>
/// <param name="Peers">Connections now: the clients on a server, plus the server link on a client.</param>
/// <param name="ReadyPeers">How many of <paramref name="Peers"/> have finished the Kiln handshake.</param>
/// <param name="Channels">How many channels are open in this process.</param>
/// <param name="MaxFrame">The largest frame the transport carries, in bytes (0 when the transport is unavailable).</param>
/// <param name="FramesIn">Frames Kiln.Network has received since start.</param>
/// <param name="FramesOut">Frames Kiln.Network has sent since start.</param>
/// <param name="BytesIn">Bytes the transport has received.</param>
/// <param name="BytesOut">Bytes the transport has sent.</param>
/// <param name="Dropped">Inbound frames the transport dropped (queue full, rate limit, oversize).</param>
/// <param name="SendFailures">Outbound frames the game refused (no socket, budget, too big) even after retries.</param>
/// <param name="ConfigError">The last <c>network.json</c> load error, or null when it loaded or is absent.</param>
public readonly record struct NetworkStatus(
    bool Available, bool ServerRole, bool ClientRole, bool LabTransport, int Peers, int ReadyPeers, int Channels,
    uint MaxFrame, long FramesIn, long FramesOut, long BytesIn, long BytesOut, long Dropped, long SendFailures,
    string? ConfigError);

/// <summary>Kiln's mod networking: channels, peers, the join handshake and mod sync.</summary>
public static class Network
{
    /// <summary>The transport (kiln.net) works on this build (capability <c>kiln.net</c>).</summary>
    [AnyThread]
    public static bool Available => NetNative.Available;

    /// <summary>Creates (or returns the same mod's existing) channel <paramref name="name"/>. Use a name prefixed with
    /// your mod id ("mymod:main"). <paramref name="required"/>: a client lacking this channel counts as lacking the
    /// mod in the mod sync check. A late call (code of a mod that already unloaded, from its own thread, a timer or an await
    /// that resumes after the unload) opens nothing: it gets a channel that is closed already (sends answer false, nothing
    /// registered on it is kept), as the mod's own channels were closed at its unload. Since 1.0 (before, with no mod on the
    /// thread, it opened the channel as Kiln's own, which nothing closed). A channel a mod opens from its own thread, a timer or
    /// after an await is that mod's since 1.0; another mod that opens the same name and version that way, or Kiln, still gets the
    /// same channel, and it closes when the last of them unloads.
    /// <para>The handshake carries a name of up to 128 bytes and a version of up to 64 (UTF-8). A longer one opens too, but only inside
    /// this game (single player, and the hosting player's own game): no other game or server learns of it, nobody is refused for
    /// lacking it, and kiln.log says so once.</para></summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly tells Kiln's own services
    public static NetChannel Channel(string name, string version = "1", bool required = true, int maxMessageBytes = 0) =>
        NetEngine.Open(name, version, required, maxMessageBytes, System.Reflection.Assembly.GetCallingAssembly());

    /// <summary>Server side: connected clients (Kiln or vanilla), a snapshot.</summary>
    [ServerOnly]
    public static IReadOnlyList<NetPeer> Peers => NetEngine.ServerPeers();

    /// <summary>Client side: the server connection, null when not in a game.</summary>
    [ClientOnly]
    public static NetPeer? Server => NetEngine.ServerLink;

    /// <summary>Client side: connected to a server that speaks Kiln (handshake done).</summary>
    [ClientOnly]
    public static bool ServerHasKiln => NetEngine.ServerLink is { State: NetPeerState.Ready };

    /// <summary>Server side: the peer of a player (null when not connected). On a lab server, a lab peer that stands in for
    /// the player (<see cref="LabStandIn"/>) is that player's peer.</summary>
    [ServerOnly]
    public static NetPeer? PeerOf(EntityId player) => NetEngine.PeerOfPlayer(player);

    /// <summary>
    /// Lab servers only: a lab peer (tools/nettest or tools/labbot on kiln.net's lab transport, which only a server with
    /// <c>labPort</c> opens, on its own PC's 127.0.0.1) stands in for a player's Kiln game: the server's messages to that
    /// player (<see cref="PeerOf"/>, <see cref="NetChannel.SendTo{T}(EntityId, T)"/>) go to the lab peer, and the lab peer's
    /// messages arrive as that player's (<see cref="NetContext.Player"/>). For a lab bot player (LabBots), whose game speaks
    /// no Kiln: a lab script then checks player-addressed channels on the wire. <see cref="EntityId.None"/> ends it; the
    /// lab peer leaving ends it too, and so does the player's own connection ending (the game gives the player's entity id
    /// to the next player who joins). Since 0.2.0-dev.32.
    /// </summary>
    /// <exception cref="ArgumentNullException">No peer.</exception>
    /// <exception cref="ArgumentException">The peer is not a lab peer, or the entity is not a player.</exception>
    /// <exception cref="InvalidOperationException">The lab peer's handshake is not done, another lab peer stands in for the
    /// player, or not on the tick thread.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [ServerOnly]
    [TickThreadOnly]
    public static void LabStandIn(NetPeer labPeer, EntityId player)
    {
        ArgumentNullException.ThrowIfNull(labPeer);
        Game.AssertTickThread();
        NetEngine.StandIn(labPeer, player);
    }

    /// <summary>Server side: refuses a connection, also one whose player the game has not made yet (from
    /// <see cref="NetClientHandshakeEvent"/>, say). A Kiln client gets <paramref name="reason"/> (its overlay shows it) and,
    /// 1.5 s later, the game's login failure; a vanilla client gets the login failure at once. The task completes when it
    /// went out (or the connection left on the refusal first); <see cref="PlayerKickedEvent"/> is posted then. For a
    /// player, <see cref="Players.Kick"/> does the same. Tick thread.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="peer"/> or <paramref name="reason"/> is null.</exception>
    /// <exception cref="ArgumentException">The peer is the server link, the hosting player's own game, or gone; or the
    /// reason is empty or longer than 200 characters.</exception>
    /// <exception cref="KilnUnavailableException"><c>players.kick</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("players.kick")]
    public static Task<KickResult> Kick(NetPeer peer, string reason)
    {
        ArgumentNullException.ThrowIfNull(peer);
        Game.AssertTickThread();
        PlayerAdmin.CheckReason(reason);
        if (peer.IsServer) throw new ArgumentException("the server link is not a connection of this server", nameof(peer));
        if (!peer.IsLab && (peer.Id & 0x7F) == 0) throw new ArgumentException("the hosting player's own game cannot be kicked", nameof(peer));
        if (peer.State == NetPeerState.Closed) throw new ArgumentException($"peer 0x{peer.Id:x} is gone", nameof(peer));
        PlayerAdmin.RequireKicker();
        var pref = PlayerRef.None;
        try
        {
            if (!peer.Player.IsNone && Players.Find(peer.Player) is { SteamId: not 0 } p) pref = new PlayerRef(p.SteamId, Guid.Empty, EntityRef.None);
        }
        catch (NotSupportedException)
        {
            // kiln.players cannot say who it is: the kick still goes out
        }
        return PlayerGate.Refuse(peer, pref, peer.Name, reason, ModContext.CurrentMod?.Info.Id, false);
    }

    /// <summary>The channels open in this process.</summary>
    public static IReadOnlyList<NetChannel> Channels => NetEngine.AllChannels();

    /// <summary>The settings in use (<c>kiln/config/network.json</c>).</summary>
    public static NetworkConfig Config => NetEngine.Config;

    /// <summary>Effect replay sync (0.2.0-dev.32), on this server: a joining Kiln client opts in every ShroudForge or EML package this
    /// server replays from its recorded effect and the client has a record of, in its own opt-in file, and its player is told a restart
    /// applies it. On when <c>network.json</c> sets <c>replaySync</c> or a mod sets this to true; a mod setting false takes back only its
    /// own request, and a mod's request goes when it unloads. A late set (code of a mod that already unloaded, from its own
    /// thread, a timer or an await that resumes after the unload) changes nothing (since 1.0; before, with no mod on the
    /// thread, it was kept as Kiln's own request). The sync wins over a joining player's own opt-out of such a package
    /// (owner decision).
    /// Default: off (mechanism, not policy: each game keeps its player's own opt-ins). Read it for the state that is in force.</summary>
    public static bool ReplaySync { get => NetEngine.ReplaySyncOn; set => NetEngine.RequestReplaySync(value); }

    /// <summary>Re-reads <c>kiln/config/network.json</c>.</summary>
    public static void ReloadConfig() => NetEngine.ReloadConfig();

    /// <summary>A value exchanged in the handshake (e.g. a content hash); the other side sees it in
    /// <see cref="NetPeer.Properties"/>. The provider runs when the handshake is built. Read back what is kept for a key,
    /// whose it is and (for your own) the provider, with <see cref="HandshakeProperty"/>. A mod's keys go when it unloads,
    /// also a key it sets from its own thread, a timer or an await (since 1.0; before, such a key was kept as Kiln's own,
    /// read back as Kiln's and never removed). A late call (code of a mod that already unloaded, from its own thread, a timer
    /// or an await that resumes after the unload) sets nothing (since 1.0; before, with no mod on the thread, its provider
    /// was kept as Kiln's own and ran in every handshake after the unload).</summary>
    /// <seealso cref="HandshakeProperty"/>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // the calling assembly names the mod
    public static void SetHandshakeProperty(string key, Func<string> provider) =>
        NetEngine.SetProperty(key, provider, System.Reflection.Assembly.GetCallingAssembly());

    /// <summary>
    /// The handshake property <see cref="SetHandshakeProperty"/> keeps for <paramref name="key"/>: the one this side's handshake
    /// sends for that key when it is built (a client's HELLO, a server's WELCOME), or null when there is none. Keys are kept by
    /// key alone, as <see cref="SetHandshakeProperty"/> takes them: the entry is the one set last for the key, by this mod,
    /// another mod or Kiln itself. <see cref="HandshakePropertyInfo.Mod"/> and <see cref="HandshakePropertyInfo.Mine"/> say
    /// whose it is. The provider comes back (<see cref="HandshakePropertyInfo.Provider"/>) only to the mod that set it, as
    /// another mod's code is never handed out, and the read never runs it.
    /// <para>Null: nothing set the key; the mod that set it unloaded (its keys go with it); or a late call (code of a mod that
    /// already unloaded). Kiln's own handshake values that do not go through <see cref="SetHandshakeProperty"/> (its boot
    /// content, world table, animation and language checks, such as <c>kiln.boot</c> and <c>kiln.language</c>) are not in it,
    /// and on the wire they win over a provider with the same key.</para>
    /// <para>Both sides, before a world too. Any thread. Since 1.0.</para>
    /// </summary>
    /// <param name="key">The key as given to <see cref="SetHandshakeProperty"/>.</param>
    /// <returns>A snapshot: read again for a newer one.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <seealso cref="SetHandshakeProperty"/>
    /// <seealso cref="NetPeer.Properties"/>
    /// <example><code>
    /// Network.SetHandshakeProperty("mymod:hash", () =&gt; contentHash);
    /// // false once another mod or Kiln set the key; HandshakeProperty("mymod:hash")?.Mod then says whose it is
    /// bool mine = Network.HandshakeProperty("mymod:hash")?.Mine == true;
    /// </code></example>
    [AnyThread]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that reads (Mine)
    public static HandshakePropertyInfo? HandshakeProperty(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        // the mod whose code reads, as Markers.Get finds it (ModContext.TryReader): its tick frame, else the mod whose load
        // context holds the calling code (its own thread or task); a late call from either reads null
        if (!ModContext.TryReader("Network.HandshakeProperty", System.Reflection.Assembly.GetCallingAssembly(), out var caller) ||
            NetEngine.PropertyOf(key) is not { } kept) return null;
        return HandshakePropertyInfo.Of(key, kept.Provider, kept.Owner, caller);
    }

    /// <summary>The current transport and traffic counters.</summary>
    public static NetworkStatus Status => NetEngine.Status();

    // ---- server modpacks (docs/kiln/network.md "Server modpacks") ----

    /// <summary>Server side: this server's stable id (network.json <c>serverId</c>, else
    /// <c>kiln/data/kiln-network/server-id</c>, generated once).</summary>
    [ServerOnly]
    public static string ServerId => NetAdvertise.ServerId(NetEngine.Config);

    /// <summary>Server side: the name sent to clients (network.json <c>serverName</c>, else enshrouded_server.json).</summary>
    [ServerOnly]
    public static string? ServerName => NetAdvertise.ServerName(NetEngine.Config);

    /// <summary>Server side: what REJECT/WELCOME advertise: id, name, modpack and the mods players need (manifest
    /// <c>clients: "mod"</c>, with the kdh1 of their folders; <see cref="NetServerAdvert.Pending"/> until hashed).</summary>
    [ServerOnly]
    public static NetServerAdvert Advertised => NetEngine.Advertised();

    /// <summary>Server side: hash the required mods again now (they are refreshed when the mod list changes and every
    /// 60 s anyway).</summary>
    [ServerOnly]
    public static void RefreshRequired() => NetAdvertise.Refresh();

    /// <summary>Client side: what the server sent in its REJECT/WELCOME (null before an answer).</summary>
    [ClientOnly]
    public static NetServerAdvert? ServerAdvert => NetEngine.ServerAdvert;

    /// <summary>The last network.json load error (null when it loaded or is absent).</summary>
    public static string? ConfigError => NetEngine.ConfigError;

    // ---- client-side events (main thread). Server-side events are on the event bus (NetClientHandshakeEvent ...). ----

    /// <summary>Client: the server answered the handshake (Kiln channels usable). A handler runs as the mod that added it and
    /// goes when that mod unloads; one added by a late call (code of a mod that already unloaded, from its own thread, a timer
    /// or an await) is not added (since 1.0), as for <see cref="Rejected"/>, <see cref="ServerVanilla"/> and
    /// <see cref="Disconnected"/>.</summary>
    [ClientOnly]
    public static event Action<NetPeer>? ServerReady
    {
        add => NetEngine.ServerReadyHandlers.Add(value, "Network.ServerReady");
        remove => NetEngine.ServerReadyHandlers.Remove(value);
    }

    /// <summary>Client: the server refused this client (reason, details). A late add (code of a mod that already
    /// unloaded: its own thread, a timer or an await) adds nothing (since 1.0).</summary>
    [ClientOnly]
    public static event Action<string, IReadOnlyList<string>>? Rejected
    {
        add => NetEngine.RejectedHandlers.Add(value, "Network.Rejected");
        remove => NetEngine.RejectedHandlers.Remove(value);
    }

    /// <summary>Client: the server has no Kiln (no answer to the handshake). A late add (code of a mod that
    /// already unloaded: its own thread, a timer or an await) adds nothing (since 1.0).</summary>
    [ClientOnly]
    public static event Action<NetPeer>? ServerVanilla
    {
        add => NetEngine.ServerVanillaHandlers.Add(value, "Network.ServerVanilla");
        remove => NetEngine.ServerVanillaHandlers.Remove(value);
    }

    /// <summary>Client: the connection to the server is gone. A late add (code of a mod that already unloaded: its
    /// own thread, a timer or an await) adds nothing (since 1.0).</summary>
    [ClientOnly]
    public static event Action<NetPeer>? Disconnected
    {
        add => NetEngine.DisconnectedHandlers.Add(value, "Network.Disconnected");
        remove => NetEngine.DisconnectedHandlers.Remove(value);
    }
}
