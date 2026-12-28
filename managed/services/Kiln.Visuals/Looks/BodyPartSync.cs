// SPDX-License-Identifier: MIT
// kiln:body-parts (0.2.0-dev.33.34, experimental): the parts in mods' places and the hidden regions of each character,
// server -> Kiln clients. The server (a dedicated server or a host) holds one list per character that has any
// (AppearanceRuntime hands them over here); a Kiln client gets a full snapshot when the channel is ready, then a frame per
// change, and writes each list into native kiln.visuals, which draws it (body_places.cpp). A host gets no frames: it writes
// its own lists on its client tick. Between the two stands BodyPlacesClient (this PC's TryOn lies over the server's list).
// Players without Kiln (no channel) get nothing: nothing of this is in the game's bytes.
//
// Frames (little-endian; strictly server -> client): u8 format (1), u8 flags, u16 count, then `count` entries.
//   1 Snapshot: entries. Flags bit 0 (Reset): the first frame of a snapshot; what the client had before is dropped.
//   2 Set: entries (each replaces that character's whole list).
//   3 Clear: entity u32 each (nothing in any place, no region hidden).
// An entry: u32 entity, u8 parts, u8 regions, u16 0, then parts x 24 bytes {u32 place, item, flags, color0, color1, color2
// (0xRRGGBB)} and regions x 16 bytes (a shape's GUID in the game's byte order). An entry is never split over two frames.
// Every decode checks the length, format, flags, counts and ids before it returns; a bad frame changes nothing.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>One character's list as kiln:body-parts sends it.</summary>
internal readonly record struct BodyPartEntry(uint Entity, PlacedDraw Draw);

internal static class BodyPartWire
{
    public const string Channel = "kiln:body-parts";
    public const string ChannelVersion = "1";
    public const byte Format = 1;
    public const ushort MsgSnapshot = 1;
    public const ushort MsgSet = 2;
    public const ushort MsgClear = 3;
    public const byte FlagReset = 1;
    public const int HeaderBytes = 4;
    public const int EntryBytes = 8;
    public const int RowBytes = 24;
    public const int ShapeBytes = 16;
    public const int MaxList = BodyPartNative.MaxList;
    public const int MaxMessageBytes = 64 * 1024;

    private static int Bytes(PlacedDraw d) => EntryBytes + d.Parts.Count * RowBytes + d.Regions.Count * ShapeBytes;

    /// <summary>A snapshot in frames: the first has <see cref="FlagReset"/> (an empty snapshot is one empty reset frame).</summary>
    public static List<byte[]> EncodeSnapshot(IReadOnlyList<BodyPartEntry> entries, int limit)
    {
        var frames = EncodeSet(entries, limit);
        if (frames.Count == 0) frames.Add(new byte[] { Format, 0, 0, 0 });
        frames[0][1] = FlagReset;
        return frames;
    }

    /// <summary>Set frames for <paramref name="entries"/> (lists of at most <see cref="MaxList"/> rows and regions): as many
    /// whole entries in a frame as <paramref name="limit"/> bytes hold, one entry at least.</summary>
    public static List<byte[]> EncodeSet(IReadOnlyList<BodyPartEntry> entries, int limit)
    {
        var room = Math.Min(limit, MaxMessageBytes);
        var frames = new List<byte[]>();
        for (var at = 0; at < entries.Count;)
        {
            var size = HeaderBytes + Bytes(entries[at].Draw);
            var end = at + 1;
            while (end < entries.Count && end - at < ushort.MaxValue && size + Bytes(entries[end].Draw) <= room)
                size += Bytes(entries[end++].Draw);
            var b = new byte[size];
            Header(b, 0, end - at);
            var o = HeaderBytes;
            for (; at < end; at++) o = Write(b, o, entries[at]);
            frames.Add(b);
        }
        return frames;
    }

    /// <summary>Clear frames for <paramref name="entities"/>.</summary>
    public static List<byte[]> EncodeClear(IReadOnlyList<uint> entities, int limit)
    {
        var per = Math.Max(1, (Math.Min(limit, MaxMessageBytes) - HeaderBytes) / 4);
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

    private static int Write(byte[] b, int o, in BodyPartEntry e)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), e.Entity);
        b[o + 4] = (byte)e.Draw.Parts.Count;
        b[o + 5] = (byte)e.Draw.Regions.Count;
        o += EntryBytes;
        foreach (var r in e.Draw.Parts)
        {
            var s = b.AsSpan(o, RowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(s, r.Place);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], r.Item);
            BinaryPrimitives.WriteUInt32LittleEndian(s[8..], r.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(s[12..], r.Color0);
            BinaryPrimitives.WriteUInt32LittleEndian(s[16..], r.Color1);
            BinaryPrimitives.WriteUInt32LittleEndian(s[20..], r.Color2);
            o += RowBytes;
        }
        foreach (var shape in e.Draw.Regions)
        {
            shape.TryWriteBytes(b.AsSpan(o, ShapeBytes));
            o += ShapeBytes;
        }
        return o;
    }

    private static void Header(Span<byte> b, byte flags, int count)
    {
        b[0] = Format;
        b[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], (ushort)count);
    }

    /// <summary>Reads a Snapshot or Set frame. False (and nothing out) when anything is off.</summary>
    public static bool TryDecodeEntries(ReadOnlySpan<byte> body, bool snapshot, out bool reset, out BodyPartEntry[] entries)
    {
        reset = false;
        entries = [];
        if (!TryHeader(body, out var flags, out var count)) return false;
        if (flags != 0 && !(snapshot && flags == FlagReset)) return false;
        if (count == 0 && !(snapshot && flags == FlagReset)) return false;
        // an entry has one row or region at least: a count the frame can't hold is refused before anything is allocated
        if (count > (body.Length - HeaderBytes) / (EntryBytes + ShapeBytes)) return false;
        var list = new BodyPartEntry[count];
        var o = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - o < EntryBytes) return false;
            var entity = BinaryPrimitives.ReadUInt32LittleEndian(body[o..]);
            int parts = body[o + 4], regions = body[o + 5];
            if (entity == 0 || parts + regions == 0 || BinaryPrimitives.ReadUInt16LittleEndian(body[(o + 6)..]) != 0) return false;
            o += EntryBytes;
            if (body.Length - o < parts * RowBytes + regions * ShapeBytes) return false;
            var rows = new PlacedRow[parts];
            for (var p = 0; p < parts; p++, o += RowBytes)
            {
                var s = body.Slice(o, RowBytes);
                var row = new PlacedRow(BinaryPrimitives.ReadUInt32LittleEndian(s), BinaryPrimitives.ReadUInt32LittleEndian(s[4..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[8..]), BinaryPrimitives.ReadUInt32LittleEndian(s[12..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(s[16..]), BinaryPrimitives.ReadUInt32LittleEndian(s[20..]));
                if (row.Place == 0 || row.Item == 0 || row.Flags > 7) return false;
                for (var q = 0; q < p; q++)
                    if (rows[q].Place == row.Place) return false;   // one part in a place
                rows[p] = row;
            }
            var shapes = new Guid[regions];
            for (var r = 0; r < regions; r++, o += ShapeBytes) shapes[r] = new Guid(body.Slice(o, ShapeBytes));
            list[i] = new BodyPartEntry(entity, new PlacedDraw(rows, shapes));
        }
        if (!VisualsWire.EndsAt(body, o)) return false;
        reset = flags == FlagReset;
        entries = list;
        return true;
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

/// <summary>The game and the network behind <see cref="BodyPartSync"/> (live: <see cref="BodyPartSync.LiveHost"/>; tests: a
/// fake).</summary>
internal interface IBodyPartHost
{
    /// <summary>This game holds the lists and sends them: a dedicated server, or a host.</summary>
    bool IsServer { get; }

    /// <summary>This game has a client world that draws them: a host or a joined client.</summary>
    bool IsClient { get; }

    /// <summary>The client world's session while in game, else 0.</summary>
    uint ClientWorldSession { get; }

    /// <summary>The largest frame a peer takes.</summary>
    int MaxMessageBytes { get; }

    /// <summary>Sends a frame to every ready Kiln client with kiln:body-parts (a host's own player excluded).</summary>
    void Broadcast(ushort message, byte[] body);

    /// <summary>Sends a frame to one peer.</summary>
    void Send(object peer, ushort message, byte[] body);

    /// <summary>Writes a character's list into this game's native table (null: none). False when native can't take it.</summary>
    bool Native(uint entity, PlacedDraw? draw);

    /// <summary>Writes a character's list into this game's native table, supplying a plain-words reason on failure.</summary>
    bool Native(uint entity, PlacedDraw? draw, out string? failure)
    {
        failure = null;
        return Native(entity, draw);
    }

    /// <summary>What native says about the part in a place.</summary>
    PlacedPartState State(uint entity, uint place);

    void Log(LogLevel level, string text);
}

/// <summary>The parts in mods' places and the hidden regions on the wire and in the native table (kiln:body-parts).</summary>
internal static class BodyPartSync
{
    private static readonly object Gate = new();
    private static IBodyPartHost _host = LiveHost.Instance;
    /// <summary>Server: every character's list, by entity.</summary>
    private static readonly Dictionary<uint, PlacedDraw> Lists = new();
    /// <summary>Server: the parts of <see cref="Lists"/> that come from the characters' looks, for those with a cloak too.</summary>
    private static readonly Dictionary<uint, PlacedDraw> Looks = new();
    /// <summary>Server: the cloak each player is seen with (VisualSlot.Cloak). It is no part of the look, and wins over one in
    /// the same place.</summary>
    private static readonly Dictionary<uint, CloakDraw> Cloaks = new();
    /// <summary>A host: lists its own client world writes at its next tick (null: none).</summary>
    private static readonly Dictionary<uint, PlacedDraw?> Pending = new();
    /// <summary>A joined client: the entities the server sent a list for.</summary>
    private static readonly HashSet<uint> Received = new();
    /// <summary>This client: the entities with a list in native's table.</summary>
    private static readonly HashSet<uint> Written = new();
    private static uint _clientSession;
    /// <summary>This client holds something that belongs to one world (also a TryOn that emptied a place).</summary>
    private static bool _held;
    private static int _badFrames;
    private static int _nativeFaults;
    private static bool _cutLogged;
    private static bool _started;
    private static int _startGeneration = -1;
    private static NetChannel? _channel;
    private static bool _clientHooked;

    internal static void Reset(IBodyPartHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? LiveHost.Instance;
            Lists.Clear();
            Looks.Clear();
            Cloaks.Clear();
            Pending.Clear();
            Received.Clear();
            Written.Clear();
            _clientSession = 0;
            _held = false;
            _badFrames = 0;
            _nativeFaults = 0;
            _cutLogged = false;
            _started = false;
            _startGeneration = -1;
            try { _channel?.Dispose(); } catch { /* closing on reset */ }
            _channel = null;
        }
        BodyPlacesClient.Write = null;
        BodyPlacesClient.State = null;
        if (host is { IsClient: true }) Hook();
    }

    /// <summary>The lists the server holds now (tests and diagnostics).</summary>
    internal static IReadOnlyDictionary<uint, PlacedDraw> Held
    {
        get { lock (Gate) return new Dictionary<uint, PlacedDraw>(Lists); }
    }

    /// <summary>Server (tick thread): the character's whole list (null or empty: none). Sent to Kiln clients when it changed;
    /// a host's own client world writes it at its next tick.</summary>
    internal static void Set(EntityId entity, PlacedDraw? draw)
    {
        if (entity.IsNone) return;
        lock (Gate)
        {
            if (Cloaks.Count != 0 && Cloaks.TryGetValue(entity.Value, out var cloak))
            {
                if (draw is null) Looks.Remove(entity.Value);
                else Looks[entity.Value] = draw;
                draw = With(draw, cloak);
            }
        }
        Put(entity, draw);
    }

    /// <summary>Server (tick thread): the cloak a player is seen with, over the parts of the look; null: the look's own.</summary>
    internal static void SetCloak(EntityId entity, CloakDraw? cloak)
    {
        if (entity.IsNone) return;
        PlacedDraw? look;
        lock (Gate)
        {
            if (Cloaks.TryGetValue(entity.Value, out var was) ? was == cloak : cloak is null) return;
            look = was is null ? Lists.GetValueOrDefault(entity.Value) : Looks.GetValueOrDefault(entity.Value);
            if (cloak is null)
            {
                Cloaks.Remove(entity.Value);
                Looks.Remove(entity.Value);
            }
            else
            {
                Cloaks[entity.Value] = cloak;
                if (look is not null) Looks[entity.Value] = look;
            }
        }
        Put(entity, With(look, cloak));
    }

    /// <summary>Drops every cloak without a word to anyone (the service starts over).</summary>
    internal static void ForgetCloaks()
    {
        lock (Gate)
        {
            Cloaks.Clear();
            Looks.Clear();
        }
    }

    private static PlacedDraw? With(PlacedDraw? look, CloakDraw? cloak)
    {
        if (cloak is null) return look;
        // first, so that a character with more parts than Kiln sends still has the cloak
        PlacedRow[] rows = [.. cloak.Row is { } r ? [r] : Array.Empty<PlacedRow>(), .. (look?.Parts ?? []).Where(static p => p.Place != CloakSlots.Number)];
        return rows.Length == 0 && look is not { Regions.Count: > 0 } ? null : new PlacedDraw(rows, look?.Regions ?? []);
    }

    private static void Put(EntityId entity, PlacedDraw? draw)
    {
        EnsureStarted();
        var list = Cut(entity, draw);
        lock (Gate)
        {
            if (list is null)
            {
                if (!Lists.Remove(entity.Value)) return;
            }
            else
            {
                if (Lists.TryGetValue(entity.Value, out var was) && PlacedDraws.Same(was, list)) return;
                Lists[entity.Value] = list;
            }
            if (_host.IsClient) Pending[entity.Value] = list;
        }
        var limit = _host.MaxMessageBytes;
        var frames = list is null
            ? BodyPartWire.EncodeClear([entity.Value], limit)
            : BodyPartWire.EncodeSet([new BodyPartEntry(entity.Value, list)], limit);
        foreach (var f in frames) _host.Broadcast(list is null ? BodyPartWire.MsgClear : BodyPartWire.MsgSet, f);
    }

    private static PlacedDraw? Cut(EntityId entity, PlacedDraw? draw)
    {
        if (draw is null || (draw.Parts.Count == 0 && draw.Regions.Count == 0)) return null;
        if (draw.Parts.Count <= BodyPartWire.MaxList && draw.Regions.Count <= BodyPartWire.MaxList) return draw;
        if (!_cutLogged)
        {
            _cutLogged = true;
            // the places' names decide which go, as native draws them
            string[] left =
            [
                .. draw.Parts.Skip(BodyPartWire.MaxList).Select(r =>
                    BodyPlaceCatalog.PartByItem(r.Item) is { } p ? $"{p.Mod}:{p.Block}" : $"item {r.Item}"),
                .. draw.Regions.Skip(BodyPartWire.MaxList).Select(s => BodyPlaceCatalog.RegionByShape(s)?.Key ?? $"region {s}"),
            ];
            _host.Log(LogLevel.Warn, $"character {entity.Value} has more than {BodyPartWire.MaxList} parts or hidden regions in mods' " +
                                     $"places, the most Kiln sends for one; not drawn: {string.Join(", ", left.Take(8))}" +
                                     (left.Length > 8 ? $" and {left.Length - 8} more" : ""));
        }
        return new PlacedDraw([.. draw.Parts.Take(BodyPartWire.MaxList)], [.. draw.Regions.Take(BodyPartWire.MaxList)]);
    }

    /// <summary>Server: a new server world (or none): every look's list goes. Clients drop theirs with their own world. The
    /// cloaks of the old world went with their entities (VisualsRuntime), so those held now belong to the new one.</summary>
    internal static void ClearAll()
    {
        uint[] had;
        bool mine;
        KeyValuePair<uint, CloakDraw>[] cloaks;
        lock (Gate)
        {
            had = [.. Lists.Keys];
            cloaks = [.. Cloaks];
            Lists.Clear();
            Looks.Clear();
            Pending.Clear();
            // the new server's snapshot can arrive before we notice that hosting ended
            mine = _host.IsClient && (_host.IsServer || Received.Count == 0);
        }
        if (mine) DropClient();
        if (_host.IsServer && had.Length != 0)
            foreach (var f in BodyPartWire.EncodeClear(had, _host.MaxMessageBytes)) _host.Broadcast(BodyPartWire.MsgClear, f);
        foreach (var (entity, cloak) in cloaks) Put(new EntityId(entity), With(null, cloak));
    }

    /// <summary>Server: a Kiln client's kiln:body-parts is ready: it gets every list held, and nothing while nobody has one (a
    /// client drops an earlier server's lists when it leaves it or its world changes).</summary>
    internal static void SendSnapshot(object peer)
    {
        List<BodyPartEntry> entries;
        lock (Gate) entries = [.. Lists.Select(p => new BodyPartEntry(p.Key, p.Value)).OrderBy(e => e.Entity)];
        if (entries.Count == 0) return;
        foreach (var f in BodyPartWire.EncodeSnapshot(entries, _host.MaxMessageBytes))
            _host.Send(peer, BodyPartWire.MsgSnapshot, f);
    }

    /// <summary>A joined client: a frame from the server. False when it was dropped (malformed, or sent to the server).</summary>
    internal static bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body)
    {
        if (!fromServer || _host.IsServer) return false;   // strictly server -> client; a host writes its own lists
        switch (message)
        {
            case BodyPartWire.MsgSnapshot or BodyPartWire.MsgSet:
            {
                if (!BodyPartWire.TryDecodeEntries(body, message == BodyPartWire.MsgSnapshot, out var reset, out var entries))
                    return Bad("a malformed frame");
                uint[] gone = [];
                lock (Gate)
                {
                    // a fresh snapshot can beat the tick that observes the new world (including its loading state)
                    if (reset)
                    {
                        _clientSession = _host.ClientWorldSession;
                        var kept = entries.Select(e => e.Entity).ToHashSet();
                        gone = [.. Received.Where(e => !kept.Contains(e))];
                        Received.Clear();
                    }
                    else AdoptSessionLocked();
                    _held = true;
                    foreach (var e in entries) Received.Add(e.Entity);
                }
                foreach (var e in gone) BodyPlacesClient.Received(e, null);
                foreach (var e in entries) BodyPlacesClient.Received(e.Entity, e.Draw);
                return true;
            }
            case BodyPartWire.MsgClear:
            {
                if (!BodyPartWire.TryDecodeClear(body, out var entities)) return Bad("a malformed clear");
                lock (Gate)
                {
                    AdoptSessionLocked();
                    foreach (var e in entities) Received.Remove(e);
                }
                foreach (var e in entities) BodyPlacesClient.Received(e, null);
                return true;
            }
            default:
                return Bad($"an unknown message {message}");
        }
    }

    /// <summary>Writes this client's list into native's table after applying its try-ons.</summary>
    internal static void Write(uint entity, PlacedDraw? draw)
    {
        var ok = _host.Native(entity, draw, out var failure);
        lock (Gate)
        {
            _held = true;
            if (draw is null) Written.Remove(entity);
            else if (ok) Written.Add(entity);
        }
        if (ok || draw is null || Interlocked.Increment(ref _nativeFaults) > 3) return;
        _host.Log(LogLevel.Info, failure ?? "some parts in mods' places are not drawn here: native kiln.visuals could not take the character's list");
    }

    /// <summary>A client, every tick: a new world drops what was in the old one (frames that came before the client world was
    /// in game belong to the first world it enters; a loading screen inside a world drops nothing, as the server sends a list
    /// once), and a host writes the lists that changed.</summary>
    internal static void ClientTick()
    {
        bool drop = false;
        lock (Gate)
        {
            if (!_held && Pending.Count == 0) return;
            var now = _host.ClientWorldSession;
            if (_clientSession == 0) _clientSession = now;
            else drop = now != 0 && now != _clientSession;
        }
        if (drop)
        {
            DropClient();
            // a host's server keeps its lists (ClearAll drops them with its world): the new client world gets them
            lock (Gate)
                if (_host.IsServer)
                    foreach (var (entity, list) in Lists) Pending[entity] = list;
        }
        BodyPlacesClient.FlushRedraws();
        BodyPlacesClient.FollowStandIns();
        KeyValuePair<uint, PlacedDraw?>[] pending;
        lock (Gate)
        {
            if (Pending.Count == 0 || _host.ClientWorldSession == 0) return;   // not in game: keep them
            _clientSession = _host.ClientWorldSession;
            pending = [.. Pending];
            Pending.Clear();
        }
        foreach (var (entity, list) in pending) BodyPlacesClient.Received(entity, list);
    }

    private static void OnClientTick(in TickInfo _)
    {
        ClientTick();
        CharacterEditorParts.StartIfWanted();
        PlayerModels.ClientPump(); // after a world change has dropped the old lists, on the thread that reads the hand
    }

    /// <summary>A joined client left its server: what it sent goes.</summary>
    internal static void Disconnected()
    {
        if (!_host.IsServer) DropClient();
    }

    private static void DropClient()
    {
        uint[] written;
        lock (Gate)
        {
            written = [.. Written];
            Written.Clear();
            Received.Clear();
            _clientSession = 0;
            _held = false;
        }
        BodyPlacesClient.Reset();
        foreach (var e in written) _host.Native(e, null);
        CharacterEditorParts.WornMayHaveChanged(any: false);
    }

    private static void AdoptSessionLocked()
    {
        if (_clientSession == 0) _clientSession = _host.ClientWorldSession;
    }

    private static bool Bad(string what)
    {
        if (Interlocked.Increment(ref _badFrames) <= 8) _host.Log(LogLevel.Warn, $"kiln:body-parts dropped {what}");
        return false;
    }

    // BodyPlacesClient writes the combined list through Write and asks native for StateOf.
    private static void Hook()
    {
        BodyPlacesClient.Write = Write;
        BodyPlacesClient.State = static (entity, place) => _host.State(entity, place);
    }

    // ---- the live host ----

    /// <summary>Opens kiln:body-parts (once per service generation) and follows the client's world and connection.</summary>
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
                var ch = Network.Channel(BodyPartWire.Channel, BodyPartWire.ChannelVersion, required: false,
                    maxMessageBytes: BodyPartWire.MaxMessageBytes);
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
            if (Client.Available && Client.IsClient)
            {
                Hook();
                if (!_clientHooked)
                {
                    _clientHooked = true;   // once per process (as kiln:visuals' client tick)
                    Client.Tick += OnClientTick;
                    if (Network.Available) Network.Disconnected += _ => Disconnected();
                }
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            _host.Log(LogLevel.Warn, $"kiln:body-parts is unavailable ({e.Message}): Kiln clients don't see parts in mods' places");
        }
    }

    internal sealed class LiveHost : IBodyPartHost
    {
        public static readonly LiveHost Instance = new();

        internal static EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

        public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
        public bool IsClient => Client.Available && Client.IsClient;
        public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
        public int MaxMessageBytes => _channel is { } ch ? Math.Min(ch.MaxMessageBytes, BodyPartWire.MaxMessageBytes) : BodyPartWire.MaxMessageBytes;

        public void Broadcast(ushort message, byte[] body)
        {
            if (_channel is not { } ch || !Network.Available) return;
            var hosting = Client.Available && Client.IsHosting;
            var local = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Network.Peers)
            {
                if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(BodyPartWire.Channel)) continue;
                if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
                ch.SendRaw(p, message, body);
            }
        }

        public void Send(object peer, ushort message, byte[] body)
        {
            if (_channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
        }

        public bool Native(uint entity, PlacedDraw? draw) => BodyPartNative.Write(entity, draw);

        public bool Native(uint entity, PlacedDraw? draw, out string? failure) => BodyPartNative.Write(entity, draw, out failure);

        public PlacedPartState State(uint entity, uint place) => BodyPartNative.State(entity, place);

        public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);
    }
}
