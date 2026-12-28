// SPDX-License-Identifier: MIT
// kiln:body-proportions (since 0.2.0-dev.33.34): the bones of a shaped character that aren't the game's size, server -> Kiln
// clients. BodyShape.Proportions and BodyShape.Width are resolved to one row per bone on the server (BodyProportions.Rows);
// a Kiln client only hands the rows to BoneSinks.Proportions (native bone_layer), which draws them. A host hands its own
// world's rows over directly and gets no frames. The body's other factors stay on kiln:bodies (BodyShapeSync.cs), which an
// older Kiln knows: it has no channel here and draws the height alone. Players without Kiln get nothing.
//
// Frames (little-endian; strictly server -> client): u8 format (1), u8 flags, u16 count, then count entries.
//   1 Snapshot: entries of u32 entity, u16 rows, u16 0, then rows of 12 bytes (u16 joint, u16 0, f32 length,
//     f32 thickness), joints ascending. Flags bit 0 (Reset): the first frame of a snapshot; the client's table becomes
//     exactly the snapshot's entries.
//   2 Set: entries as Snapshot (each replaces that entity's rows).
//   3 Clear: entity u32 each (every bone the game's again), as kiln:bodies'.
// Every decode checks the whole frame before it returns; a bad frame changes nothing.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>One character's bones that aren't the game's size, as kiln:body-proportions sends them.</summary>
internal readonly record struct ProportionEntry(uint Entity, BoneSizeRow[] Rows);

internal static class ProportionWire
{
    public const string Channel = "kiln:body-proportions";
    public const string ChannelVersion = "1";
    public const byte Format = 1;
    public const ushort MsgSnapshot = 1;
    public const ushort MsgSet = 2;
    public const ushort MsgClear = 3;
    public const byte FlagReset = 1;
    public const int HeaderBytes = 4;
    public const int EntryBytes = 8;
    public const int RowBytes = 12;
    public const int MaxMessageBytes = 64 * 1024;

    private static int Size(in ProportionEntry e) => EntryBytes + e.Rows.Length * RowBytes;

    /// <summary>A snapshot in frames: the first has <see cref="FlagReset"/> (an empty snapshot is one empty reset frame). A
    /// frame holds whole entries, and always at least one.</summary>
    public static List<byte[]> EncodeSnapshot(IReadOnlyList<ProportionEntry> entries, int limit) =>
        entries.Count == 0 ? [Encode(entries, 0, 0, FlagReset)] : EncodeAll(entries, limit, FlagReset);

    /// <summary>Set frames for <paramref name="entries"/>.</summary>
    public static List<byte[]> EncodeSet(IReadOnlyList<ProportionEntry> entries, int limit) => EncodeAll(entries, limit, 0);

    private static List<byte[]> EncodeAll(IReadOnlyList<ProportionEntry> entries, int limit, byte firstFlags)
    {
        limit = Math.Min(limit, MaxMessageBytes);
        var frames = new List<byte[]>();
        var at = 0;
        while (at < entries.Count)
        {
            var n = 0;
            var bytes = HeaderBytes;
            while (at + n < entries.Count && (n == 0 || bytes + Size(entries[at + n]) <= limit)) bytes += Size(entries[at + n++]);
            frames.Add(Encode(entries, at, n, at == 0 ? firstFlags : (byte)0));
            at += n;
        }
        return frames;
    }

    private static byte[] Encode(IReadOnlyList<ProportionEntry> entries, int at, int n, byte flags)
    {
        var bytes = HeaderBytes;
        for (var i = 0; i < n; i++) bytes += Size(entries[at + i]);
        var b = new byte[bytes];
        b[0] = Format;
        b[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)n);
        var o = HeaderBytes;
        for (var i = 0; i < n; i++)
        {
            var e = entries[at + i];
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), e.Entity);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o + 4), (ushort)e.Rows.Length);
            o += EntryBytes;
            foreach (var r in e.Rows)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), r.Joint);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o + 4), r.Length);
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o + 8), r.Thickness);
                o += RowBytes;
            }
        }
        return b;
    }

    /// <summary>Reads a Snapshot or Set frame. False (and nothing out) when anything is off.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> body, bool snapshot, out bool reset, out ProportionEntry[] entries)
    {
        reset = false;
        entries = [];
        if (body.Length < HeaderBytes || body.Length > MaxMessageBytes || body[0] != Format) return false;
        var flags = body[1];
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        if (flags != 0 && !(snapshot && flags == FlagReset)) return false;
        if (count == 0 && !(snapshot && flags == FlagReset)) return false;
        if (count > (body.Length - HeaderBytes) / (EntryBytes + RowBytes)) return false;   // each has a row or more
        var list = new ProportionEntry[count];
        var o = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - o < EntryBytes) return false;
            var entity = BinaryPrimitives.ReadUInt32LittleEndian(body[o..]);
            int rows = BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 4)..]);
            if (entity == 0 || rows == 0 || rows > BodyBoneNames.Joints || BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 6)..]) != 0)
                return false;
            o += EntryBytes;
            if (body.Length - o < rows * RowBytes) return false;
            var sizes = new BoneSizeRow[rows];
            var last = -1;
            for (var k = 0; k < rows; k++, o += RowBytes)
            {
                var joint = BinaryPrimitives.ReadUInt16LittleEndian(body[o..]);
                var length = BinaryPrimitives.ReadSingleLittleEndian(body[(o + 4)..]);
                var thickness = BinaryPrimitives.ReadSingleLittleEndian(body[(o + 8)..]);
                if (joint <= last || joint >= BodyBoneNames.Joints || BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 2)..]) != 0 ||
                    !BodyShape.Valid(length) || !BodyShape.Valid(thickness))
                    return false;
                last = joint;
                sizes[k] = new BoneSizeRow(joint, length, thickness);
            }
            list[i] = new ProportionEntry(entity, sizes);
        }
        if (!VisualsWire.EndsAt(body, o)) return false;
        reset = flags == FlagReset;
        entries = list;
        return true;
    }
}

/// <summary>The game and the network behind <see cref="ProportionSync"/> (live: <see cref="ProportionSync.LiveHost"/>; tests:
/// a fake).</summary>
internal interface IProportionHost
{
    /// <summary>This game holds the shapes and sends them: a dedicated server, or a host.</summary>
    bool IsServer { get; }

    /// <summary>This game has a client world that draws them: a host or a joined client.</summary>
    bool IsClient { get; }

    /// <summary>A joined client's world session while in game, else 0.</summary>
    uint ClientWorldSession { get; }

    /// <summary>The largest frame a peer takes.</summary>
    int MaxMessageBytes { get; }

    /// <summary>Sends a frame to every ready Kiln client with kiln:body-proportions (a host's own player excluded).</summary>
    void Broadcast(ushort message, byte[] body);

    /// <summary>Sends a frame to one peer.</summary>
    void Send(object peer, ushort message, byte[] body);

    /// <summary>What draws the sizes here (null: nothing yet, or never).</summary>
    IProportionSink? Sink { get; }

    void Log(LogLevel level, string text);
}

/// <summary>The bones that aren't the game's size, on the wire and handed to native.</summary>
internal static class ProportionSync
{
    private static readonly object Gate = new();
    private static IProportionHost _host = LiveHost.Instance;
    /// <summary>Server: every character's rows, by entity; only characters that have some.</summary>
    private static readonly Dictionary<uint, BoneSizeRow[]> Shapes = new();
    /// <summary>Joined client: what the server sent, by entity.</summary>
    private static readonly Dictionary<uint, BoneSizeRow[]> Received = new();
    /// <summary>The entities the sink holds rows of.</summary>
    private static readonly HashSet<uint> Given = [];
    private static IProportionSink? _sink;
    private static uint _clientSession;
    private static int _badFrames;
    private static int _sinkFaults;
    private static readonly HashSet<string> IdleTold = new(StringComparer.Ordinal);
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static bool _clientHooked;

    internal static void Reset(IProportionHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? LiveHost.Instance;
            Shapes.Clear();
            Received.Clear();
            Given.Clear();
            _sink = null;
            _clientSession = 0;
            _badFrames = 0;
            _sinkFaults = 0;
            IdleTold.Clear();
            _started = false;
            _startGeneration = -1;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
    }

    /// <summary>The rows the server holds now (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, BoneSizeRow[]> Held
    {
        get { lock (Gate) return new Dictionary<uint, BoneSizeRow[]>(Shapes); }
    }

    /// <summary>What a joined client received (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, BoneSizeRow[]> ClientRows
    {
        get { lock (Gate) return new Dictionary<uint, BoneSizeRow[]>(Received); }
    }

    /// <summary>Joined client, any thread: the rows the server sent of one character (empty: none).</summary>
    internal static BoneSizeRow[] ClientRowsOf(EntityId entity)
    {
        lock (Gate) return Received.GetValueOrDefault(entity.Value) ?? [];
    }

    /// <summary>Server (tick thread): the entity's shape (null or without any bone sized: the game's). Sent to Kiln clients
    /// when a bone's size changed; a host's own client world draws it at once.</summary>
    internal static void Set(EntityId entity, BodyShape? shape)
    {
        if (entity.IsNone) return;
        EnsureStarted();
        var rows = shape is null ? [] : BodyProportions.Rows(shape);
        if (shape?.Proportions is { } given)
            foreach (var (name, why) in given.Idle())
            {
                lock (Gate)
                    if (!IdleTold.Add(name)) continue;
                _host.Log(LogLevel.Warn, $"proportions: the size of {name} does not do all it says: {why}");
            }
        lock (Gate)
        {
            if (rows.Length == 0 ? !Shapes.ContainsKey(entity.Value)
                                 : Shapes.TryGetValue(entity.Value, out var was) && was.AsSpan().SequenceEqual(rows))
                return;
            FollowSinkLocked();
            if (rows.Length == 0) Shapes.Remove(entity.Value);
            else Shapes[entity.Value] = rows;
            if (_host.IsClient) GiveLocked(entity.Value, rows);
        }
        CharacterEditorShape.OwnMayHaveChanged(any: true);
        var limit = _host.MaxMessageBytes;
        var clear = rows.Length == 0;
        var frames = clear ? BodyShapeWire.EncodeClear([entity.Value], limit)
            : ProportionWire.EncodeSet([new ProportionEntry(entity.Value, rows)], limit);
        foreach (var f in frames) _host.Broadcast(clear ? ProportionWire.MsgClear : ProportionWire.MsgSet, f);
    }

    /// <summary>Server: a new server world (or none): every character's rows go.</summary>
    internal static void ClearAll()
    {
        uint[] drop;
        lock (Gate)
        {
            if (Shapes.Count == 0) return;
            drop = [.. Shapes.Keys];
            FollowSinkLocked();
            Shapes.Clear();
            // The new server's snapshot can arrive before we notice that hosting ended.
            if (!_host.IsServer && Received.Count != 0) return;
            if (_host.IsClient)
                foreach (var e in drop) GiveLocked(e, []);
        }
        if (!_host.IsServer) return;
        foreach (var f in BodyShapeWire.EncodeClear(drop, _host.MaxMessageBytes)) _host.Broadcast(ProportionWire.MsgClear, f);
    }

    /// <summary>Server: a Kiln client's channel is ready: it gets every character's rows, and nothing when there are none (what
    /// an earlier server sent went with the client's leaving it).</summary>
    internal static void SendSnapshot(object peer)
    {
        List<ProportionEntry> entries;
        lock (Gate)
        {
            if (Shapes.Count == 0) return;
            entries = [.. Shapes.OrderBy(p => p.Key).Select(p => new ProportionEntry(p.Key, p.Value))];
        }
        foreach (var f in ProportionWire.EncodeSnapshot(entries, _host.MaxMessageBytes)) _host.Send(peer, ProportionWire.MsgSnapshot, f);
    }

    /// <summary>A joined client: a frame from the server. False when it was dropped (malformed, or sent to the server).</summary>
    internal static bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!Take(fromServer, message, body)) return false;
        bool any;
        lock (Gate) any = Received.Count != 0;
        CharacterEditorShape.OwnMayHaveChanged(any);
        return true;
    }

    private static bool Take(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!fromServer || _host.IsServer) return false;   // strictly server -> client; a host has its own table
        switch (message)
        {
            case ProportionWire.MsgSnapshot or ProportionWire.MsgSet:
            {
                if (!ProportionWire.TryDecode(body, message == ProportionWire.MsgSnapshot, out var reset, out var entries))
                    return Bad("a malformed frame");
                lock (Gate)
                {
                    FollowSinkLocked();
                    // A fresh snapshot can beat the tick that observes the new world (including its loading state).
                    if (reset)
                    {
                        _clientSession = _host.ClientWorldSession;
                        Received.Clear();
                        var stay = entries.Select(e => e.Entity).ToHashSet();
                        foreach (var e in Given.Where(e => !stay.Contains(e)).ToArray()) GiveLocked(e, []);
                    }
                    else if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
                    foreach (var e in entries)
                    {
                        Received[e.Entity] = e.Rows;
                        GiveLocked(e.Entity, e.Rows);
                    }
                }
                return true;
            }
            case ProportionWire.MsgClear:
            {
                if (!BodyShapeWire.TryDecodeClear(body, out var entities)) return Bad("a malformed clear");
                lock (Gate)
                {
                    FollowSinkLocked();
                    if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
                    foreach (var e in entities)
                    {
                        Received.Remove(e);
                        GiveLocked(e, []);
                    }
                }
                return true;
            }
            default:
                return Bad($"an unknown message {message}");
        }
    }

    /// <summary>Each client frame: a joined client in a new world drops what the last server sent (frames that came before
    /// the client world was in game belong to the first world it enters, as kiln:bodies'), and native gets everything once
    /// its sink is there.</summary>
    internal static void ClientTick()
    {
        lock (Gate)
        {
            if (Received.Count != 0 || _clientSession != 0)
            {
                var now = _host.ClientWorldSession;
                if (_clientSession == 0) _clientSession = now;
                else if (now != _clientSession) DropReceivedLocked();
            }
            FollowSinkLocked();
        }
    }

    private static void OnClientTick(in TickInfo _) => ClientTick();

    /// <summary>A joined client left its server: what it sent goes.</summary>
    internal static void Disconnected()
    {
        lock (Gate) DropReceivedLocked();
    }

    private static void DropReceivedLocked()
    {
        Received.Clear();
        _clientSession = 0;
        CharacterEditorShape.OwnMayHaveChanged(any: false);
        FollowSinkLocked();
        foreach (var e in Given.Where(e => !Shapes.ContainsKey(e)).ToArray()) GiveLocked(e, []);   // a host's own stay
    }

    // Native sets its sink when kiln.visuals starts, which can be after the first rows came: a new sink gets every row held.
    private static void FollowSinkLocked()
    {
        var sink = _host.Sink;
        if (ReferenceEquals(sink, _sink)) return;
        _sink = sink;
        Given.Clear();
        if (!_host.IsClient) return;
        foreach (var (entity, rows) in _host.IsServer ? Shapes : Received) GiveLocked(entity, rows);
    }

    private static void GiveLocked(uint entity, BoneSizeRow[] rows)
    {
        if (_sink is not { } sink) return;
        if (rows.Length != 0) Given.Add(entity);
        else if (!Given.Remove(entity)) return;
        try
        {
            sink.Proportions(entity, rows);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (Interlocked.Increment(ref _sinkFaults) <= 3)
                _host.Log(LogLevel.Info, $"a character's proportions aren't drawn here ({e.Message})");
        }
    }

    private static bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"{ProportionWire.Channel} dropped {what}");
        return false;
    }

    // ---- the live host ----

    /// <summary>Opens kiln:body-proportions (once per service generation) and follows the client's world and connection.</summary>
    internal static void EnsureStarted()
    {
        if (!ReferenceEquals(_host, LiveHost.Instance)) return;
        var gen = ServiceTick.Generation;
        lock (Gate)
        {
            if (_started && _startGeneration == gen) return;
            _started = true;
            _startGeneration = gen;
        }
        try
        {
            if (Network.Available && _channel is null)
            {
                var ch = Network.Channel(ProportionWire.Channel, ProportionWire.ChannelVersion, required: false,
                    maxMessageBytes: ProportionWire.MaxMessageBytes);
                ch.OnRaw(static (ctx, id, body) =>
                    OnFrame(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer, id, body));
                ch.Ready += static peer =>
                {
                    if (!_host.IsServer || peer.IsServer) return;
                    if (VisualsRuntime.IsLocalHostPeer(peer, Client.Available && Client.IsHosting, BodyShapeSync.LiveHost.LocalPlayer))
                        return;
                    SendSnapshot(peer);
                };
                lock (Gate) _channel = ch;
            }
            if (Client.Available && Client.IsClient && !_clientHooked)
            {
                _clientHooked = true;   // once per process (as kiln:bodies' client tick)
                Client.Tick += OnClientTick;
                if (Network.Available) Network.Disconnected += _ => Disconnected();
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            _host.Log(LogLevel.Warn, $"{ProportionWire.Channel} is unavailable ({e.Message}): Kiln clients draw the game's proportions");
        }
    }

    internal sealed class LiveHost : IProportionHost
    {
        public static readonly LiveHost Instance = new();

        public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
        public int MaxMessageBytes =>
            _channel is { } ch ? Math.Min(ch.MaxMessageBytes, ProportionWire.MaxMessageBytes) : ProportionWire.MaxMessageBytes;

        public void Broadcast(ushort message, byte[] body)
        {
            if (_channel is not { } ch || !Network.Available) return;
            var hosting = Client.Available && Client.IsHosting;
            var local = hosting ? BodyShapeSync.LiveHost.LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(ProportionWire.Channel)) continue;
                if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
                ch.SendRaw(p, message, body);
            }
        }

        public void Send(object peer, ushort message, byte[] body)
        {
            if (_channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
        }

        public IProportionSink? Sink => BoneSinks.Proportions;

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);
    }
}
