// SPDX-License-Identifier: MIT
// kiln:bodies (char-1b-body): the body shapes of the look layer, server -> Kiln clients. The server (a dedicated server or a
// host) holds one shape per character that isn't the game's size (AppearanceRuntime draws them here); a Kiln client gets a
// full snapshot when the channel is ready, then a frame per change, and hands every shape to native kiln.visuals, which
// draws it (body_scale.cpp). A host's own client world reads the same native table, so the host writes it directly and gets
// no frames. Players without Kiln (no channel) get nothing: the game's bytes and transform never carry the shape.
//
// Frames (little-endian; strictly server -> client): u8 format (1), u8 flags, u16 count, then the rows.
//   1 Snapshot: rows of 28 bytes (entity u32, height f32, then width, labels, colliders, step, camera f32: NaN = follows the
//     height). Flags bit 0 (Reset): the first frame of a snapshot; the client's table becomes exactly the snapshot's rows.
//   2 Set: rows as Snapshot (each replaces that entity's shape).
//   3 Clear: entity u32 each (back to the game's size).
// Every decode checks the length, format, flags, count, ids and factors before it returns; a bad frame changes nothing.
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A body shape as kiln:bodies sends it and native kiln.visuals takes it.</summary>
internal readonly record struct BodyShapeRow(uint Entity, BodyShape Shape);

internal static class BodyShapeWire
{
    public const string Channel = "kiln:bodies";
    public const string ChannelVersion = "1";
    public const byte Format = 1;
    public const ushort MsgSnapshot = 1;
    public const ushort MsgSet = 2;
    public const ushort MsgClear = 3;
    public const byte FlagReset = 1;
    public const int HeaderBytes = 4;
    public const int RowBytes = 28;
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>The rows a frame of <paramref name="limit"/> bytes holds.</summary>
    public static int RowsPer(int limit, int rowBytes) => Math.Max(1, (Math.Min(limit, MaxMessageBytes) - HeaderBytes) / rowBytes);

    /// <summary>A snapshot in frames: the first has <see cref="FlagReset"/> (an empty snapshot is one empty reset frame).</summary>
    public static List<byte[]> EncodeSnapshot(IReadOnlyList<BodyShapeRow> rows, int limit)
    {
        var per = RowsPer(limit, RowBytes);
        var frames = new List<byte[]>();
        var at = 0;
        do
        {
            var n = Math.Min(per, rows.Count - at);
            frames.Add(EncodeRows(rows, at, n, at == 0 ? FlagReset : (byte)0));
            at += n;
        } while (at < rows.Count);
        return frames;
    }

    /// <summary>Set frames for <paramref name="rows"/>.</summary>
    public static List<byte[]> EncodeSet(IReadOnlyList<BodyShapeRow> rows, int limit)
    {
        var per = RowsPer(limit, RowBytes);
        var frames = new List<byte[]>();
        for (var at = 0; at < rows.Count; at += per) frames.Add(EncodeRows(rows, at, Math.Min(per, rows.Count - at), 0));
        return frames;
    }

    /// <summary>Clear frames for <paramref name="entities"/>.</summary>
    public static List<byte[]> EncodeClear(IReadOnlyList<uint> entities, int limit)
    {
        var per = RowsPer(limit, 4);
        var frames = new List<byte[]>();
        for (var at = 0; at < entities.Count; at += per)
        {
            var n = Math.Min(per, entities.Count - at);
            var b = new byte[HeaderBytes + n * 4];
            Header(b, 0, n);
            for (var i = 0; i < n; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(HeaderBytes + i * 4), entities[at + i]);
            frames.Add(b);
        }
        return frames;
    }

    private static byte[] EncodeRows(IReadOnlyList<BodyShapeRow> rows, int at, int n, byte flags)
    {
        var b = new byte[HeaderBytes + n * RowBytes];
        Header(b, flags, n);
        for (var i = 0; i < n; i++)
        {
            var r = rows[at + i];
            var s = b.AsSpan(HeaderBytes + i * RowBytes, RowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(s, r.Entity);
            BinaryPrimitives.WriteSingleLittleEndian(s[4..], r.Shape.Height);
            BinaryPrimitives.WriteSingleLittleEndian(s[8..], r.Shape.Width ?? float.NaN);
            BinaryPrimitives.WriteSingleLittleEndian(s[12..], r.Shape.Labels ?? float.NaN);
            BinaryPrimitives.WriteSingleLittleEndian(s[16..], r.Shape.Colliders ?? float.NaN);
            BinaryPrimitives.WriteSingleLittleEndian(s[20..], r.Shape.Step ?? float.NaN);
            BinaryPrimitives.WriteSingleLittleEndian(s[24..], r.Shape.Camera ?? float.NaN);
        }
        return b;
    }

    private static void Header(Span<byte> b, byte flags, int count)
    {
        b[0] = Format;
        b[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], (ushort)count);
    }

    /// <summary>Reads a Snapshot or Set frame. False (and nothing out) when anything is off.</summary>
    public static bool TryDecodeRows(ReadOnlySpan<byte> body, bool snapshot, out bool reset, out BodyShapeRow[] rows)
    {
        reset = false;
        rows = [];
        if (!TryHeader(body, out var flags, out var count)) return false;
        if (flags != 0 && !(snapshot && flags == FlagReset)) return false;
        if (count == 0 && !(snapshot && flags == FlagReset)) return false;
        var end = HeaderBytes + count * RowBytes;
        if (!VisualsWire.EndsAt(body, end)) return false;
        var list = new BodyShapeRow[count];
        for (var i = 0; i < count; i++)
        {
            var s = body.Slice(HeaderBytes + i * RowBytes, RowBytes);
            var entity = BinaryPrimitives.ReadUInt32LittleEndian(s);
            var height = BinaryPrimitives.ReadSingleLittleEndian(s[4..]);
            if (entity == 0 || !BodyShape.Valid(height)) return false;
            if (!Opt(s[8..], out var width) || !Opt(s[12..], out var labels) || !Opt(s[16..], out var colliders) ||
                !Opt(s[20..], out var step) || !Opt(s[24..], out var camera))
                return false;
            list[i] = new BodyShapeRow(entity, new BodyShape
            {
                Height = height, Width = width, Labels = labels, Colliders = colliders, Step = step, Camera = camera,
            });
        }
        reset = flags == FlagReset;
        rows = list;
        return true;

        static bool Opt(ReadOnlySpan<byte> b, out float? v)
        {
            var f = BinaryPrimitives.ReadSingleLittleEndian(b);
            v = float.IsNaN(f) ? null : f;
            return float.IsNaN(f) || BodyShape.Valid(f);
        }
    }

    /// <summary>Reads a Clear frame.</summary>
    public static bool TryDecodeClear(ReadOnlySpan<byte> body, out uint[] entities)
    {
        entities = [];
        if (!TryHeader(body, out var flags, out var count) || flags != 0 || count == 0) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * 4)) return false;
        var list = new uint[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(HeaderBytes + i * 4)..]);
            if (list[i] == 0) return false;
        }
        entities = list;
        return true;
    }

    private static bool TryHeader(ReadOnlySpan<byte> body, out byte flags, out int count)
    {
        flags = 0;
        count = 0;
        if (body.Length < HeaderBytes || body.Length > MaxMessageBytes || body[0] != Format) return false;
        flags = body[1];
        count = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        return true;
    }
}

/// <summary>The game and the network behind <see cref="BodyShapeSync"/> (live: <see cref="BodyShapeSync.LiveHost"/>; tests: a
/// fake).</summary>
internal interface IBodyShapeHost
{
    /// <summary>This game holds the shapes and sends them: a dedicated server, or a host.</summary>
    bool IsServer { get; }

    /// <summary>This game has a client world that draws them: a host or a joined client.</summary>
    bool IsClient { get; }

    /// <summary>A joined client's world session while in game, else 0.</summary>
    uint ClientWorldSession { get; }

    /// <summary>The largest frame a peer takes.</summary>
    int MaxMessageBytes { get; }

    /// <summary>Sends a frame to every ready Kiln client with kiln:bodies (a host's own player excluded).</summary>
    void Broadcast(ushort message, byte[] body);

    /// <summary>Sends a frame to one peer.</summary>
    void Send(object peer, ushort message, byte[] body);

    /// <summary>Hands shapes to this game's native draw table (<paramref name="replace"/>: the table becomes exactly these).
    /// A normal shape removes its entity. False when native kiln.visuals can't take them.</summary>
    bool Native(IReadOnlyList<BodyShapeRow> rows, bool replace);

    /// <summary>Hands physics/camera factors to this game's native body physics table (<paramref name="scope"/>: server or
    /// client). A normal shape removes its entity. False when native kiln.internal.body_physics can't take them.</summary>
    bool NativePhysics(uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace);

    void Log(LogLevel level, string text);
}

/// <summary>The body shapes of the look layer on the wire and in the native table (kiln:bodies).</summary>
internal static unsafe class BodyShapeSync
{
    private static readonly object Gate = new();
    private static IBodyShapeHost _host = LiveHost.Instance;
    /// <summary>Server: every character's shape that isn't the game's size, by entity.</summary>
    private static readonly Dictionary<uint, BodyShape> Shapes = new();
    /// <summary>Joined client: what the server sent, by entity (what the native table holds).</summary>
    private static readonly Dictionary<uint, BodyShape> Received = new();
    private static uint _clientSession;
    private static int _badFrames;
    private static int _nativeFaults;
    private static int _physicsFaults;
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static bool _clientHooked;

    internal static void Reset(IBodyShapeHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? LiveHost.Instance;
            Shapes.Clear();
            Received.Clear();
            _clientSession = 0;
            _badFrames = 0;
            _nativeFaults = 0;
            _physicsFaults = 0;
            _started = false;
            _startGeneration = -1;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
    }

    /// <summary>The shapes the server holds now (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, BodyShape> Held
    {
        get { lock (Gate) return new Dictionary<uint, BodyShape>(Shapes); }
    }

    /// <summary>What a joined client received (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, BodyShape> ClientShapes
    {
        get { lock (Gate) return new Dictionary<uint, BodyShape>(Received); }
    }

    /// <summary>Joined client, any thread: the shape the server sent of one character, without its proportions (null: none).</summary>
    internal static BodyShape? ClientShapeOf(EntityId entity)
    {
        lock (Gate) return Received.GetValueOrDefault(entity.Value);
    }

    /// <summary>Server (tick thread): the entity's shape (null or normal: the game's size). Sent to Kiln clients when it
    /// changed; a host's own client world draws it at once.</summary>
    internal static void Set(EntityId entity, BodyShape? shape)
    {
        if (entity.IsNone) return;
        EnsureStarted();
        // kiln:bodies carries the factors alone; the proportions go on kiln:body-proportions (ProportionSync.cs)
        if (shape?.Proportions is not null) shape = shape with { Proportions = null };
        var normal = shape is null || shape.IsNormal;
        lock (Gate)
        {
            if (normal ? !Shapes.Remove(entity.Value) : Shapes.TryGetValue(entity.Value, out var was) && was == shape) return;
            if (!normal) Shapes[entity.Value] = shape!;
        }
        CharacterEditorShape.OwnMayHaveChanged(any: true);
        var row = new BodyShapeRow(entity.Value, normal ? BodyShape.Normal : shape!);
        if (_host.IsClient) NativeClient([row], replace: false);   // a host draws and predicts its own world from the same rows
        var limit = _host.MaxMessageBytes;
        var frames = normal ? BodyShapeWire.EncodeClear([entity.Value], limit) : BodyShapeWire.EncodeSet([row], limit);
        foreach (var f in frames) _host.Broadcast(normal ? BodyShapeWire.MsgClear : BodyShapeWire.MsgSet, f);
    }

    /// <summary>Server (tick thread): applies or removes one entity's server-world physics factors (colliders and step
    /// height) in native kiln.internal.body_physics.</summary>
    internal static void SetServerPhysics(EntityId entity, BodyShape? shape)
    {
        if (entity.IsNone) return;
        var row = new BodyShapeRow(entity.Value, shape is null || shape.IsNormal ? BodyShape.Normal : shape);
        NativePhysics(BodyPhysicsNative.ScopeServer, [row], replace: false);
    }

    /// <summary>Server: drops every server-world physics row (world change or teardown).</summary>
    internal static void ClearServerPhysics() =>
        NativePhysics(BodyPhysicsNative.ScopeServer, [], replace: true);

    /// <summary>Server: a new server world (or none): every shape goes. Clients drop theirs with their own world.</summary>
    internal static void ClearAll()
    {
        List<BodyShapeRow>? drop = null;
        lock (Gate)
        {
            if (Shapes.Count == 0) return;
            drop = [.. Shapes.Keys.Select(e => new BodyShapeRow(e, BodyShape.Normal))];
            Shapes.Clear();
            // The new server's snapshot can arrive before we notice that hosting ended.
            if (!_host.IsServer && Received.Count != 0) return;
        }
        if (_host.IsClient) NativeClient([], replace: true);
        if (!_host.IsServer) return;
        var frames = BodyShapeWire.EncodeClear([.. drop.Select(r => r.Entity)], _host.MaxMessageBytes);
        foreach (var f in frames) _host.Broadcast(BodyShapeWire.MsgClear, f);
    }

    /// <summary>Server: a Kiln client's kiln:bodies is ready: it gets every shape held.</summary>
    internal static void SendSnapshot(object peer)
    {
        List<BodyShapeRow> rows;
        lock (Gate) rows = [.. Shapes.Select(p => new BodyShapeRow(p.Key, p.Value)).OrderBy(r => r.Entity)];
        foreach (var f in BodyShapeWire.EncodeSnapshot(rows, _host.MaxMessageBytes)) _host.Send(peer, BodyShapeWire.MsgSnapshot, f);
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
        if (!fromServer || _host.IsServer) return false;   // strictly server -> client; a host draws from its own table
        switch (message)
        {
            case BodyShapeWire.MsgSnapshot or BodyShapeWire.MsgSet:
            {
                if (!BodyShapeWire.TryDecodeRows(body, message == BodyShapeWire.MsgSnapshot, out var reset, out var rows))
                    return Bad("a malformed body shape frame");
                lock (Gate)
                {
                    // A fresh snapshot can beat the tick that observes the new world (including its loading state).
                    if (reset)
                    {
                        _clientSession = _host.ClientWorldSession;
                        Received.Clear();
                    }
                    else AdoptSessionLocked();
                    foreach (var r in rows)
                    {
                        if (r.Shape.IsNormal) Received.Remove(r.Entity);
                        else Received[r.Entity] = r.Shape;
                    }
                }
                NativeClient(rows, reset);
                return true;
            }
            case BodyShapeWire.MsgClear:
            {
                if (!BodyShapeWire.TryDecodeClear(body, out var entities)) return Bad("a malformed body shape clear");
                lock (Gate)
                {
                    AdoptSessionLocked();
                    foreach (var e in entities) Received.Remove(e);
                }
                NativeClient([.. entities.Select(e => new BodyShapeRow(e, BodyShape.Normal))], replace: false);
                return true;
            }
            default:
                return Bad($"an unknown body shape message {message}");
        }
    }

    /// <summary>A joined client: a new client world or a disconnect drops what the server sent (the next server sends its own).
    /// Frames that came before the client world was in game (the snapshot at join) belong to the first world it enters, as
    /// kiln:visuals' client pump takes them.</summary>
    internal static void ClientTick()
    {
        bool drop;
        lock (Gate)
        {
            if (Received.Count == 0 && _clientSession == 0) return;
            var now = _host.ClientWorldSession;
            if (_clientSession == 0)
            {
                if (now != 0) _clientSession = now;
                return;
            }
            drop = now != _clientSession;
            if (drop)
            {
                Received.Clear();
                _clientSession = 0;
            }
        }
        if (!drop) return;
        NativeClient([], replace: true);
        CharacterEditorShape.OwnMayHaveChanged(any: false);
    }

    private static void OnClientTick(in TickInfo _)
    {
        ClientTick();
        CharacterEditorShape.StartIfWanted();
    }

    /// <summary>A joined client left its server: what it sent goes.</summary>
    internal static void Disconnected()
    {
        lock (Gate)
        {
            Received.Clear();
            _clientSession = 0;
        }
        if (!_host.IsServer) NativeClient([], replace: true);
        CharacterEditorShape.OwnMayHaveChanged(any: false);
    }

    private static void AdoptSessionLocked()
    {
        if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
    }

    private static void NativeClient(IReadOnlyList<BodyShapeRow> rows, bool replace)
    {
        Native(rows, replace);
        NativePhysics(BodyPhysicsNative.ScopeClient, rows, replace);
    }

    private static void Native(IReadOnlyList<BodyShapeRow> rows, bool replace)
    {
        if (_host.Native(rows, replace) || Interlocked.Increment(ref _nativeFaults) > 3) return;
        _host.Log(LogLevel.Info, "some body shapes are not drawn here: native kiln.visuals has no body shape table (an older " +
                                 "core) or holds more than 1024 shaped entities");
    }

    private static void NativePhysics(uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace)
    {
        if (_host.NativePhysics(scope, rows, replace) || Interlocked.Increment(ref _physicsFaults) > 3) return;
        _host.Log(LogLevel.Info, "some body physics/camera factors are not applied here: native kiln.internal.body_physics is " +
                                 "missing (an older core) or holds more than 1024 shaped entities");
    }

    private static bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"kiln:bodies dropped {what}");
        return false;
    }

    // ---- the live host ----

    /// <summary>Opens kiln:bodies (once per service generation) and follows the client's world and connection.</summary>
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
                var ch = Network.Channel(BodyShapeWire.Channel, BodyShapeWire.ChannelVersion, required: false,
                    maxMessageBytes: BodyShapeWire.MaxMessageBytes);
                ch.OnRaw(static (ctx, id, body) =>
                    OnFrame(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer, id, body));
                ch.Ready += static peer =>
                {
                    if (!_host.IsServer || peer.IsServer) return;
                    if (VisualsRuntime.IsLocalHostPeer(peer, Client.Available && Client.IsHosting, LiveHost.LocalPlayer)) return;
                    SendSnapshot(peer);
                };
                lock (Gate) _channel = ch;
            }
            if (Client.Available && Client.IsClient && !_clientHooked)
            {
                _clientHooked = true;   // once per process (as kiln:visuals' client tick)
                Client.Tick += OnClientTick;
                if (Network.Available) Network.Disconnected += _ => Disconnected();
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            _host.Log(LogLevel.Warn, $"kiln:bodies is unavailable ({e.Message}): Kiln clients draw the game's size");
        }
    }

    internal sealed class LiveHost : IBodyShapeHost
    {
        public static readonly LiveHost Instance = new();
        private ulong _owner;

        internal static EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

        public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
        public int MaxMessageBytes => _channel is { } ch ? Math.Min(ch.MaxMessageBytes, BodyShapeWire.MaxMessageBytes) : BodyShapeWire.MaxMessageBytes;

        public void Broadcast(ushort message, byte[] body)
        {
            if (_channel is not { } ch || !Network.Available) return;
            var hosting = Client.Available && Client.IsHosting;
            var local = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(BodyShapeWire.Channel)) continue;
                if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
                ch.SendRaw(p, message, body);
            }
        }

        public void Send(object peer, ushort message, byte[] body)
        {
            if (_channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
        }

        public bool Native(IReadOnlyList<BodyShapeRow> rows, bool replace)
        {
            var t = VisualsNative.TBodies;
            if (t == null) return false;
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.bodies");
            var native = new VisualsNative.BodyRow[rows.Count];
            for (var i = 0; i < rows.Count; i++) native[i] = VisualsNative.BodyRow.Of(rows[i]);
            fixed (VisualsNative.BodyRow* p = native)
                return t->BodyShapes(_owner, p, (uint)native.Length, (uint)sizeof(VisualsNative.BodyRow),
                    replace ? VisualsNative.BodyReplace : 0u) == VisualsNative.Ok;
        }

        public bool NativePhysics(uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace)
        {
            if (BodyPhysicsNative.T == null) return false;
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.bodies");
            return BodyPhysicsNative.SetShapes(_owner, scope, rows, replace);
        }

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);
    }
}
