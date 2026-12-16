// SPDX-License-Identifier: MIT
// The owner's read-only copy of their player storages on their own game (0.2.0-dev.30.7, GitHub issue 128):
// PlayerStorage.Client.Rows, PlayerStorageClientChangedEvent and the two halves of PlayerStorage.Client.ProvideAmmo.
//
// Kiln's channel "kiln:storage" v1, opened by Kiln itself on both sides (not by a mod), not required: a game without it,
// or without Kiln, joins as before and gets nothing. The server is the authority: no message from a game ever changes a
// storage directly. About four times a second the server builds each player's rows (every ready storage of that player, any
// mod's) and, when they differ from what it sent, sends that player the whole set; never another player's.
//
//   server -> client  Update  v1: [view, seq] [storages: key, slots, rows: slot, item, count, level, flags]
//                     flags: the item's AmmoKinds by the server's item catalog (1 arrows, 2 a spell, 0 anything else); a
//                     game that joined another's world has no catalog of its own to tell
//   client -> server  Ack     v1: [view, seq] the update the game applied
//   client -> server  Pick    v1: [key, kind, item] a pick of a row ProvideAmmo showed: a wish the server checks
//   server -> client  Cells   v1 (since 0.2.0-dev.32.37, GitHub #186): [view, seq] [cells: equipment slot, slot, item]
//                     the player's equipment slots (ranged weapon, arrows, spell, bait) that select a cell of one of
//                     their storages (Items.Equip with EquipOptions.InPlace), and what lies there. A storage page is a
//                     server entity the player's game never holds, so the game's own lookup of the selected arrow or
//                     spell finds nothing there and its cast takes no charge or draw time; kiln.items.client fills that
//                     lookup from these cells (native/services/items/storage_ammo.cpp). Sent on a change, again every
//                     5 s while there are cells and once more 5 s after they went (no ack: the latest set wins); a game
//                     without it ignores message 4.
//
//   server -> client  Sheet   v1 (5): extra equipment and the matching backpack choices for this revision
//   client -> server  Pick    v1 (6): view, revision and two indices. -1 returns to the backpack.
//   client -> server  Ack     v1 (7): view and revision of the sheet the owner applied.
//   server -> client  Chunk   v1 (8): [view, seq, index, count, len, bytes] one slice of an encoded StorageMirrorUpdate
//                     that exceeded StorageMirrorChunk.WireLimit (or a tighter channel limit); small updates still use
//                     unchunked message 1 for backward compatibility.
//
// Delivery: kiln.net can accept an update and lose it later, so the server sends the latest set again when the game has
// not acknowledged it after 5 s, each wait twice the one before up to 60 s (a game that never answers costs one update
// a minute). A view is one player's session on the server (a random nonzero id): the game drops an update of its view
// older than the one it applied, and starts over when the view changes.
//
// Limits (the game drops an update that breaks them, whole): 128 storages, 64 slots each, 1,024 rows in all (Kiln's
// page budget per player), keys as Items.RegisterPlayerStorage makes them (128 bytes at most), item 0 or a count of 0
// never. A pick is read only for a storage whose own mod called ProvideAmmo on the server, at most 4 a second per
// player (8 at once), and checked like any request from a game: the storage is the sender's, the item is in it, it
// is ammunition of the kind picked.
//
// A hosting game is the server and the client in one process: its own player's rows go into the copy directly, and its
// picks are handed to the server tick through a queue, never over the network. Docs: docs/kiln/services/player-storage.md
// "The client copy and the HUD's ammunition lists".
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Kiln;

// ---- the wire ----

/// <summary>One slot of a storage on the wire.</summary>
internal readonly record struct StorageMirrorRow(byte Slot, uint Item, uint Count, ushort Level, uint Flags);

/// <summary>One storage on the wire: its key, its slots and its non-empty slots.</summary>
internal sealed record StorageMirrorEntry(string Key, byte Slots, StorageMirrorRow[] Rows)
{
    public bool SameAs(StorageMirrorEntry o) => Key == o.Key && Slots == o.Slots && Rows.AsSpan().SequenceEqual(o.Rows);
}

/// <summary>Server to client: every ready storage of the player, whole.</summary>
internal sealed record StorageMirrorUpdate(uint View, uint Seq, StorageMirrorEntry[] Storages)
{
    public const ushort Id = 1;
    public const int MaxStorages = StorageNative.MaxStorages, MaxSlots = StorageNative.MaxSlots, MaxRows = StorageNative.MaxSlotsPlayer,
        MaxKeyBytes = StorageNative.KeyMax;

    /// <summary>The largest update in bytes: what the channel is opened for.</summary>
    public const int MaxBytes = 4 + 4 + 1 + MaxStorages * (5 + MaxKeyBytes + 1 + 1) + MaxRows * (1 + 4 + 4 + 2 + 4) + 16;

    public static void Encode(StorageMirrorUpdate m, NetWriter w)
    {
        w.UInt32(m.View).UInt32(m.Seq).Byte((byte)m.Storages.Length);
        foreach (var s in m.Storages)
        {
            w.String(s.Key).Byte(s.Slots).Byte((byte)s.Rows.Length);
            foreach (var r in s.Rows) w.Byte(r.Slot).UInt32(r.Item).UInt32(r.Count).UInt16(r.Level).UInt32(r.Flags);
        }
    }

    /// <summary>Reads an update and checks every limit; a broken one throws <see cref="NetFormatException"/> (the channel
    /// drops it, whole).</summary>
    public static StorageMirrorUpdate Decode(ref NetReader r)
    {
        var view = r.UInt32();
        var seq = r.UInt32();
        if (view == 0 || seq == 0) throw new NetFormatException("kiln:storage update without a view or number");
        int n = r.Byte(), rows = 0;
        if (n > MaxStorages) throw new NetFormatException($"kiln:storage update with {n} storages (limit {MaxStorages})");
        var list = new StorageMirrorEntry[n];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            var key = r.String(MaxKeyBytes);
            if (!PlayerStorage.FullKeyRule.IsMatch(key) || !keys.Add(key)) throw new NetFormatException("kiln:storage update with a bad or repeated key");
            int slots = r.Byte(), k = r.Byte();
            if (slots is < 1 or > MaxSlots || k > slots) throw new NetFormatException($"kiln:storage update: {key} has {k} rows in {slots} slots");
            rows += k;
            if (rows > MaxRows) throw new NetFormatException($"kiln:storage update with more than {MaxRows} rows");
            var items = new StorageMirrorRow[k];
            var last = -1;
            for (var j = 0; j < k; j++)
            {
                var row = new StorageMirrorRow(r.Byte(), r.UInt32(), r.UInt32(), r.UInt16(), r.UInt32());
                if (row.Slot >= slots || row.Slot <= last || row.Item == 0 || row.Count == 0 || row.Count > int.MaxValue)
                    throw new NetFormatException($"kiln:storage update: a bad row in {key}");
                last = row.Slot;
                items[j] = row;
            }
            list[i] = new StorageMirrorEntry(key, (byte)slots, items);
        }
        Padding(ref r);
        return new StorageMirrorUpdate(view, seq, list);
    }

    // kiln.net may pad a frame by up to 3 zero bytes; anything else after the message is a broken message
    internal static void Padding(ref NetReader r)
    {
        if (r.Remaining > 3) throw new NetFormatException("kiln:storage message with trailing bytes");
        foreach (var b in r.Rest())
            if (b != 0) throw new NetFormatException("kiln:storage message with trailing bytes");
    }
}

/// <summary>Client to server: the game applied this update.</summary>
internal readonly record struct StorageMirrorAck(uint View, uint Seq)
{
    public const ushort Id = 2;
    public static void Encode(StorageMirrorAck m, NetWriter w) => w.UInt32(m.View).UInt32(m.Seq);

    public static StorageMirrorAck Decode(ref NetReader r)
    {
        var m = new StorageMirrorAck(r.UInt32(), r.UInt32());
        StorageMirrorUpdate.Padding(ref r);
        return m;
    }
}

/// <summary>Client to server: the player picked a row ProvideAmmo showed (kind 1 arrow, 2 spell). A wish.</summary>
internal sealed record StorageAmmoPick(string Key, byte Kind, uint Item)
{
    public const ushort Id = 3;
    public static void Encode(StorageAmmoPick m, NetWriter w) => w.String(m.Key).Byte(m.Kind).UInt32(m.Item);

    public static StorageAmmoPick Decode(ref NetReader r)
    {
        var key = r.String(StorageMirrorUpdate.MaxKeyBytes);
        var m = new StorageAmmoPick(key, r.Byte(), r.UInt32());
        if (!PlayerStorage.FullKeyRule.IsMatch(key) || m.Kind is not ((byte)AmmoKinds.Arrow or (byte)AmmoKinds.Spell) || m.Item == 0)
            throw new NetFormatException("kiln:storage pick with a bad key, kind or item");
        StorageMirrorUpdate.Padding(ref r);
        return m;
    }
}

/// <summary>One equipment slot selected in a storage cell: the game's equipment slot (12 ranged weapon, 14 arrow, 15 spell,
/// 16 bait), the cell (page entity and index) and the item in it.</summary>
internal readonly record struct StorageMirrorCell(byte EquipmentSlot, ulong Slot, uint Item);

/// <summary>Server to client: the player's equipment slots that select a storage cell (GitHub #186). The latest wins.</summary>
internal sealed record StorageMirrorCells(uint View, uint Seq, StorageMirrorCell[] Cells)
{
    public const ushort Id = 4;
    public const int MaxCells = ClientItemsNative.MaxStorageCells;

    public static void Encode(StorageMirrorCells m, NetWriter w)
    {
        w.UInt32(m.View).UInt32(m.Seq).Byte((byte)m.Cells.Length);
        foreach (var c in m.Cells) w.Byte(c.EquipmentSlot).UInt64(c.Slot).UInt32(c.Item);
    }

    /// <summary>The equipment slots whose item the game selects where it lies (EquipLocationKind 4).</summary>
    public static bool InPlaceSlot(byte slot) => slot is 12 or 14 or 15 or 16;

    public static StorageMirrorCells Decode(ref NetReader r)
    {
        var view = r.UInt32();
        var seq = r.UInt32();
        if (view == 0 || seq == 0) throw new NetFormatException("kiln:storage cells without a view or number");
        int n = r.Byte();
        if (n > MaxCells) throw new NetFormatException($"kiln:storage cells: {n} cells (limit {MaxCells})");
        var cells = new StorageMirrorCell[n];
        for (var i = 0; i < n; i++)
        {
            var c = new StorageMirrorCell(r.Byte(), r.UInt64(), r.UInt32());
            if (!InPlaceSlot(c.EquipmentSlot) || (uint)c.Slot == 0 || (byte)(c.Slot >> 32) > 7 || c.Item == 0)
                throw new NetFormatException("kiln:storage cells: a bad cell");
            for (var j = 0; j < i; j++)
                if (cells[j].EquipmentSlot == c.EquipmentSlot) throw new NetFormatException("kiln:storage cells: one equipment slot twice");
            cells[i] = c;
        }
        StorageMirrorUpdate.Padding(ref r);
        return new StorageMirrorCells(view, seq, cells);
    }
}

/// <summary>Server to client: one slice of an encoded <see cref="StorageMirrorUpdate"/> whose wire size exceeds
/// <see cref="WireLimit"/> (or a server's tighter channel limit). Small updates continue to travel unchunked as message 1.</summary>
internal sealed record StorageMirrorChunk(uint View, uint Seq, ushort Index, ushort Count, byte[] Data)
{
    public const ushort Id = 8;
    // Fixed header: View(4) + Seq(4) + Index(2) + Count(2) + Length(2) = 14 bytes.
    public const int HeaderBytes = 4 + 4 + 2 + 2 + 2;
    // 4-byte aligned below the legacy 8,185-byte update ceiling so kiln.net's 0..3 byte frame padding never pushes a
    // chunk past any receiver's channel limit.
    public const int WireLimit = 8184;
    public const int MaxPayloadBytes = WireLimit - HeaderBytes;
    public const int MaxChunks = 64;

    /// <summary>Rounds a wire message limit down to a 4-byte boundary so kiln.net's 0..3 byte padding never exceeds it.</summary>
    public static int AlignLimit(int limit) => limit > 0 ? limit & ~3 : 0;

    public static StorageMirrorChunk[] Split(StorageMirrorUpdate update, int wireLimit = WireLimit)
    {
        var w = new NetWriter();
        StorageMirrorUpdate.Encode(update, w);
        return Split(update.View, update.Seq, w.WrittenSpan, wireLimit);
    }

    public static StorageMirrorChunk[] Split(uint view, uint seq, ReadOnlySpan<byte> encoded, int wireLimit = WireLimit)
    {
        if (view == 0 || seq == 0) throw new ArgumentOutOfRangeException(nameof(view), "kiln:storage chunk requires nonzero view and seq");
        if (encoded.Length == 0 || encoded.Length > StorageMirrorUpdate.MaxBytes)
            throw new ArgumentOutOfRangeException(nameof(encoded), $"kiln:storage update length {encoded.Length} outside 1..{StorageMirrorUpdate.MaxBytes}");
        var aligned = AlignLimit(Math.Min(wireLimit, WireLimit));
        var perChunk = aligned - HeaderBytes;
        if (perChunk <= 0)
            throw new ArgumentOutOfRangeException(nameof(wireLimit), $"kiln:storage chunk wire limit {wireLimit} is too small");
        var count = (encoded.Length + perChunk - 1) / perChunk;
        if (count > MaxChunks)
            throw new ArgumentOutOfRangeException(nameof(wireLimit), $"kiln:storage update of {encoded.Length} bytes needs {count} chunks (limit {MaxChunks})");
        var chunks = new StorageMirrorChunk[count];
        for (var i = 0; i < count; i++)
        {
            var start = i * perChunk;
            var len = Math.Min(perChunk, encoded.Length - start);
            chunks[i] = new StorageMirrorChunk(view, seq, (ushort)i, (ushort)count, encoded.Slice(start, len).ToArray());
        }
        return chunks;
    }

    public static void Encode(StorageMirrorChunk m, NetWriter w)
    {
        if (m.View == 0 || m.Seq == 0 || m.Count == 0 || m.Count > MaxChunks || m.Index >= m.Count ||
            m.Data is null || m.Data.Length == 0 || m.Data.Length > MaxPayloadBytes)
            throw new ArgumentException("invalid kiln:storage chunk", nameof(m));
        w.UInt32(m.View).UInt32(m.Seq).UInt16(m.Index).UInt16(m.Count).UInt16((ushort)m.Data.Length).Raw(m.Data);
    }

    public static StorageMirrorChunk Decode(ref NetReader r)
    {
        var view = r.UInt32();
        var seq = r.UInt32();
        var index = r.UInt16();
        var count = r.UInt16();
        var len = r.UInt16();
        if (view == 0 || seq == 0 || count == 0 || count > MaxChunks || index >= count || len == 0 || len > MaxPayloadBytes)
            throw new NetFormatException("kiln:storage chunk with invalid header");
        var data = r.Raw(len).ToArray();
        StorageMirrorUpdate.Padding(ref r);
        return new StorageMirrorChunk(view, seq, index, count, data);
    }
}

/// <summary>Reassembles <see cref="StorageMirrorChunk"/> slices for one active <c>(View, Seq)</c> on the client. Any thread.</summary>
internal sealed class StorageMirrorChunkAssembler
{
    private readonly object _gate = new();
    private uint _view, _seq;
    private ushort _count;
    private byte[]?[]? _parts;
    private int _received, _totalBytes;

    /// <summary>Adds one chunk. Returns the decoded update once every slice of <c>(View, Seq)</c> has arrived and verified,
    /// or null while incomplete, stale, duplicate, or invalid.</summary>
    public StorageMirrorUpdate? Add(StorageMirrorChunk chunk)
    {
        if (chunk.View == 0 || chunk.Seq == 0 || chunk.Count == 0 || chunk.Count > StorageMirrorChunk.MaxChunks ||
            chunk.Index >= chunk.Count || chunk.Data is null || chunk.Data.Length == 0 || chunk.Data.Length > StorageMirrorChunk.MaxPayloadBytes)
            return null;
        byte[]? assembled = null;
        lock (_gate)
        {
            if (chunk.View == _view && chunk.Seq < _seq) return null;
            if (chunk.View != _view || chunk.Seq != _seq)
            {
                _view = chunk.View;
                _seq = chunk.Seq;
                _count = chunk.Count;
                _parts = new byte[chunk.Count][];
                _received = 0;
                _totalBytes = 0;
            }
            else
            {
                if (_parts is null) return null; // already completed or aborted this (view, seq)
                if (chunk.Count != _count)
                {
                    AbortLocked();
                    return null;
                }
                if (_parts[chunk.Index] is not null) return null;
            }
            if (_totalBytes + chunk.Data.Length > StorageMirrorUpdate.MaxBytes)
            {
                AbortLocked();
                return null;
            }
            _parts[chunk.Index] = chunk.Data;
            _received++;
            _totalBytes += chunk.Data.Length;
            if (_received < _count) return null;
            assembled = new byte[_totalBytes];
            var at = 0;
            for (var i = 0; i < _count; i++)
            {
                var part = _parts[i]!;
                part.CopyTo(assembled, at);
                at += part.Length;
            }
            AbortLocked();
        }
        try
        {
            var r = new NetReader(assembled);
            var update = StorageMirrorUpdate.Decode(ref r);
            return update.View == chunk.View && update.Seq == chunk.Seq ? update : null;
        }
        catch (NetFormatException)
        {
            return null;
        }
    }

    /// <summary>Drops any partial assembly superseded by an unchunked update.</summary>
    public void DiscardOlder(uint view, uint seq)
    {
        lock (_gate)
        {
            if (view != _view || seq >= _seq)
            {
                _view = view;
                _seq = seq;
                AbortLocked();
            }
        }
    }

    /// <summary>Forgets all partial chunks and sequence tracking (disconnect, world stop, tests).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _view = 0;
            _seq = 0;
            AbortLocked();
        }
    }

    internal bool HasPending
    {
        get { lock (_gate) return _parts is not null; }
    }

    private void AbortLocked()
    {
        _count = 0;
        _parts = null;
        _received = 0;
        _totalBytes = 0;
    }
}

// ---- the copy on the player's game ----

/// <summary>What a game holds of its player's storages: the rows of the last update it applied, by key. Any thread.</summary>
internal sealed class StorageMirrorStore
{
    private readonly object _gate = new();
    private uint _view, _seq;
    private Dictionary<string, PlayerStorageRow[]> _rows = new(StringComparer.Ordinal);

    /// <summary>The rows of <paramref name="key"/> by slot; empty when the copy has none.</summary>
    public IReadOnlyList<PlayerStorageRow> Rows(string key)
    {
        lock (_gate) return _rows.TryGetValue(key, out var rows) ? rows : [];
    }

    /// <summary>The keys the copy holds rows of.</summary>
    public IReadOnlyList<string> Keys()
    {
        lock (_gate) return [.. _rows.Keys.Order(StringComparer.Ordinal)];
    }

    /// <summary>Applies an update. Null when it is older than the one applied in its view (dropped, nothing changes);
    /// otherwise the keys whose rows changed, with their rows now (empty: gone).</summary>
    public List<(string Key, PlayerStorageRow[] Rows)>? Apply(StorageMirrorUpdate u)
    {
        var next = new Dictionary<string, PlayerStorageRow[]>(StringComparer.Ordinal);
        foreach (var s in u.Storages)
            next[s.Key] = [.. s.Rows.Select(r => new PlayerStorageRow(s.Key, r.Slot, new ItemId(r.Item), (int)r.Count, r.Level, r.Flags))];
        lock (_gate)
        {
            if (u.View == _view && u.Seq <= _seq) return null;
            _view = u.View;
            _seq = u.Seq;
            return Swap(next);
        }
    }

    /// <summary>Forgets everything (the game left the world); the keys that had rows, now empty.</summary>
    public List<(string Key, PlayerStorageRow[] Rows)> Clear()
    {
        lock (_gate)
        {
            _view = 0;
            _seq = 0;
            return Swap(new Dictionary<string, PlayerStorageRow[]>(StringComparer.Ordinal));
        }
    }

    private List<(string Key, PlayerStorageRow[] Rows)> Swap(Dictionary<string, PlayerStorageRow[]> next)
    {
        var changed = new List<(string, PlayerStorageRow[])>();
        foreach (var (key, rows) in next)
            if (!_rows.TryGetValue(key, out var before) || !before.AsSpan().SequenceEqual(rows)) changed.Add((key, rows));
        foreach (var key in _rows.Keys)
            if (!next.ContainsKey(key)) changed.Add((key, []));
        _rows = next;
        changed.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return changed;
    }
}

// ---- the seam to kiln.net, kiln.players and kiln.client (tests put a loopback in its place) ----

/// <summary>A player the server sends rows to: <paramref name="Local"/> is this machine's own player of a hosted
/// game (rows go into this process's copy).</summary>
internal readonly record struct StorageMirrorViewer(EntityId Player, ulong Account, bool Local, uint Handle = 0, ulong Joined = 0);

internal interface IStorageMirrorLink
{
    /// <summary>Server: the players in game.</summary>
    IReadOnlyList<StorageMirrorViewer> Viewers();
    /// <summary>Server: the player's game has Kiln with this channel (a vanilla game is never sent rows).</summary>
    bool CanSend(EntityId player);
    /// <summary>Server: sends an update to a player's game; false when it has no Kiln with this channel.</summary>
    bool Send(EntityId player, StorageMirrorUpdate update);
    /// <summary>Server: sends a player's game the storage cells its equipment slots select; false when it has no Kiln with
    /// this channel.</summary>
    bool SendCells(EntityId player, StorageMirrorCells cells) => false;
    /// <summary>Client: sends a pick to the server; false without a Kiln server that has this channel.</summary>
    bool SendPick(StorageAmmoPick pick);
    bool SendSheet(EntityId player, EquipmentSheet sheet) => false;
    bool SendEquipmentPick(EquipmentPick pick) => false;
    /// <summary>Client: this game hosts the world it plays in.</summary>
    bool Hosting { get; }
    /// <summary>Client: the local player (a hosted game's own player).</summary>
    EntityId LocalPlayer { get; }
}

/// <summary>The real link: kiln.net's channel, kiln.players' list, kiln.client's session.</summary>
internal sealed class NetStorageMirrorLink(NetChannel? channel) : IStorageMirrorLink
{
    public IReadOnlyList<StorageMirrorViewer> Viewers()
    {
        var list = new List<StorageMirrorViewer>();
        try
        {
            if (!Players.Available) return list;
            var hosting = Hosting;
            var local = hosting ? LocalPlayer : EntityId.None;
            foreach (var p in Players.All)
                if (p.InGame && !p.Entity.IsNone)
                    list.Add(new StorageMirrorViewer(p.Entity, p.AccountId, hosting && (p.Entity == local || (local.IsNone && p.Slot == 0)), p.Handle, p.JoinedStep));
        }
        catch (KilnUnavailableException)
        {
            // no server world (any more): nobody is in game, and a hosting game's own copy empties
        }
        return list;
    }

    public bool CanSend(EntityId player) =>
        channel != null && Network.PeerOf(player) is { State: NetPeerState.Ready } peer && peer.HasChannel(PlayerStorageMirror.ChannelName);

    public bool Send(EntityId player, StorageMirrorUpdate update)
    {
        if (channel == null || Network.PeerOf(player) is not { State: NetPeerState.Ready } peer ||
            !peer.HasChannel(PlayerStorageMirror.ChannelName)) return false;
        var w = new NetWriter();
        StorageMirrorUpdate.Encode(update, w);
        var wireLimit = StorageMirrorChunk.AlignLimit(Math.Min(channel.MaxMessageBytes, StorageMirrorChunk.WireLimit));
        if (w.Length <= wireLimit) return channel.SendTo(peer, update);
        if (wireLimit <= StorageMirrorChunk.HeaderBytes) return false;
        var perChunk = wireLimit - StorageMirrorChunk.HeaderBytes;
        if ((w.Length + perChunk - 1) / perChunk > StorageMirrorChunk.MaxChunks) return false;
        foreach (var chunk in StorageMirrorChunk.Split(update.View, update.Seq, w.WrittenSpan, wireLimit))
            if (!channel.SendTo(peer, chunk)) return false;
        return true;
    }

    public bool SendCells(EntityId player, StorageMirrorCells cells) =>
        channel != null && Network.PeerOf(player) is { State: NetPeerState.Ready } peer && peer.HasChannel(PlayerStorageMirror.ChannelName) &&
        channel.SendTo(peer, cells);

    public bool SendPick(StorageAmmoPick pick) => channel?.SendToServer(pick) == true;
    public bool SendSheet(EntityId player, EquipmentSheet sheet)
    {
        if (channel == null || Network.PeerOf(player) is not { State: NetPeerState.Ready } peer ||
            !peer.HasChannel(PlayerStorageMirror.ChannelName)) return false;
        // A server can configure a smaller message limit. An oversized sheet must not stop other storage updates.
        if (channel.MaxMessageBytes < EquipmentSheet.MaxBytes)
        {
            var w = new NetWriter();
            EquipmentSheet.Encode(sheet, w);
            if (w.Length > channel.MaxMessageBytes) return false;
        }
        return channel.SendTo(peer, sheet);
    }
    public bool SendEquipmentPick(EquipmentPick pick) => channel?.SendToServer(pick) == true;

    public bool Hosting
    {
        get
        {
            try { return Client.Available && Client.IsHosting; }
            catch (Exception) { return false; }  // no kiln.client
        }
    }

    public EntityId LocalPlayer
    {
        get
        {
            try { return Client.Available ? Client.LocalPlayer : EntityId.None; }
            catch (Exception) { return EntityId.None; }
        }
    }
}

// ---- the server half of ProvideAmmo ----

/// <summary>A storage whose mod takes its players' picks of the rows <see cref="PlayerStorage.Client.ProvideAmmo"/>
/// showed (one per key, on the server).</summary>
internal sealed class StorageAmmoAcceptor(string key, AmmoKinds kinds, bool activate, bool inPlace, ModContext? mod)
{
    public readonly string Key = key;
    public readonly AmmoKinds Kinds = kinds;
    public readonly bool Activate = activate;
    public readonly bool InPlace = inPlace;
    public readonly ModContext? Mod = mod;

    // the picks under way, by player and item (lock it): a repeat of one is ignored. Kept with the provider, so a pick
    // its mod's unload dropped holds back no pick of the next provider.
    public readonly HashSet<(uint Player, uint Item)> Pending = [];
}

/// <summary>Both halves of the client copy: the server's sender and pick check, the game's copy and its picks.</summary>
internal static partial class PlayerStorageMirror
{
    public const string ChannelName = "kiln:storage";
    public const string ChannelVersion = "1";
    internal const long PassMs = 250, FirstWaitMs = 5000, MaxWaitMs = 60000;
    internal const double PicksPerSecond = 4, PickBurst = 8;
    internal const int MaxLocalPicks = 64;

    private static readonly object Gate = new();
    private static NetChannel? _channel;
    private static IStorageMirrorLink? _link;
    private static bool _started;
    private static IDisposable? _tick;
    private static long _lastPass = long.MinValue;
    private static long _picksRefused, _sent;

    /// <summary>This process's copy (a game client's, or a hosting game's own player's).</summary>
    internal static readonly StorageMirrorStore Store = new();

    /// <summary>Reassembly buffer for chunked mirror updates (message 8).</summary>
    internal static readonly StorageMirrorChunkAssembler Chunks = new();

    /// <summary>Real time in ms; tests set their own.</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    /// <summary>Test hook: the equip a pick runs (player, storage slot, equipment slot, options, item entity); null: Items.Equip.</summary>
    internal static Func<EntityId, SlotId, EquipmentSlot, EquipOptions, EntityId, Task<EquipResult>>? EquipHook;

    private sealed class View
    {
        public uint Id, Seq, SentSeq, Handle;
        public ulong Joined;
        public SheetState Equipment = new();
        public ulong Account;
        public bool Local, Acked = true;
        public long SentMs, WaitMs = FirstWaitMs;
        public StorageMirrorEntry[] Built = [];
        public uint CellSeq;
        public long CellsSentMs;
        public StorageMirrorCell[] Cells = [];
        public bool CellsClearAgain;  // the set just went empty: sent once more after CellsRefreshMs (kiln.net may lose it)
        public bool LocalPushed = true;  // a hosting game's own cells reached its lookup
        // The game may still hold rows or cells this view no longer tracks (a channel or roster gap, or a refused send):
        // the next pass sends the current set even when it is empty.
        public bool RowsStale, CellsStale;

        public bool MayHoldRows => Built.Length != 0 || !Acked || RowsStale;
        public bool MayHoldCells => Cells.Length != 0 || CellsClearAgain || CellsStale;

        public bool Matches(StorageMirrorViewer viewer) =>
            Account == viewer.Account && Local == viewer.Local && Handle == viewer.Handle && Joined == viewer.Joined;
    }

    // a player's pick rate (a token bucket), by player entity (a slot + 1: bounded), kept apart from the views so that a
    // view started over never refills the bucket
    private sealed class PickState(long now)
    {
        public double Tokens = PickBurst;
        public long TokensMs = now;
    }

    private static readonly Dictionary<uint, View> Views = new();
    // A missing roster entry need not mean the transport disconnected. Keep only the account
    // per player slot until its remote sheet is cleared, even if its server view is retired.
    private static readonly Dictionary<uint, ulong> RemoteSheets = new();
    // The same for rows and cells: a remote game whose copy may still hold them when its view is retired.
    private static readonly Dictionary<uint, ulong> RemoteRows = new();
    private static readonly Dictionary<uint, PickState> PickStates = new();
    private static readonly Dictionary<string, StorageAmmoAcceptor> Acceptors = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<(EntityId Player, StorageAmmoPick Pick)> LocalPicks = new();

    /// <summary>The channel is open here (or a test's link stands in): <c>items.storage.client</c> is available.</summary>
    internal static bool Open
    {
        get { lock (Gate) return _link is not null; }
    }

    /// <summary>Kiln.Items' start (both sides), or the first use of the client copy (a mod's OnLoad runs before Kiln.Items'
    /// start): the channel, the service tick, the capability row.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }
        try
        {
            if (Network.Available) OpenChannel();
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or TypeInitializationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: the channel {ChannelName} needs Kiln.Network: {e.Message}");
        }
        lock (Gate) _tick ??= ServiceTickAccess.Add("kiln.items storage copy", static _ => Pass());
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own subscription, not the mod's whose first use started the copy
        try
        {
            Events.On<ServerStoppingEvent>(static _ => WorldStopping());
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        ReportCapability();
    }

    private static void OpenChannel()
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own channel, not a mod's
        try
        {
            var channelLimit = (Math.Max(StorageMirrorUpdate.MaxBytes, EquipmentSheet.MaxBytes) + 3) & ~3;
            var ch = Network.Channel(ChannelName, ChannelVersion, required: false, maxMessageBytes: channelLimit)
                .Register<StorageMirrorUpdate>(StorageMirrorUpdate.Id, static (m, w) => StorageMirrorUpdate.Encode(m, w),
                    static (ref NetReader r) => StorageMirrorUpdate.Decode(ref r), static (m, _) => OnUpdate(m), NetDirection.ToClient)
                .Register<StorageMirrorAck>(StorageMirrorAck.Id, static (m, w) => StorageMirrorAck.Encode(m, w),
                    static (ref NetReader r) => StorageMirrorAck.Decode(ref r), static (m, c) => OnAck(c.Player, m), NetDirection.ToServer)
                .Register<StorageAmmoPick>(StorageAmmoPick.Id, static (m, w) => StorageAmmoPick.Encode(m, w),
                    static (ref NetReader r) => StorageAmmoPick.Decode(ref r), static (m, c) => OnPick(c.Player, m), NetDirection.ToServer)
                .Register<StorageMirrorCells>(StorageMirrorCells.Id, static (m, w) => StorageMirrorCells.Encode(m, w),
                    static (ref NetReader r) => StorageMirrorCells.Decode(ref r), static (m, _) => OnCells(m), NetDirection.ToClient)
                .Register<EquipmentSheet>(EquipmentSheet.Id, EquipmentSheet.Encode, EquipmentSheet.Decode,
                    static (m, _) => ReceiveSheet(m), NetDirection.ToClient)
                .Register<EquipmentPick>(EquipmentPick.Id, EquipmentPick.Encode,
                    EquipmentPick.Decode, static (m, c) => HandleEquipment(c.Player, m), NetDirection.ToServer)
                .Register<EquipmentAck>(EquipmentAck.Id, static (m, w) => w.UInt32(m.View).UInt32(m.Seq),
                    EquipmentAck.Decode, static (m, c) => AckSheet(c.Player, m), NetDirection.ToServer)
                .Register<StorageMirrorChunk>(StorageMirrorChunk.Id, static (m, w) => StorageMirrorChunk.Encode(m, w),
                    static (ref NetReader r) => StorageMirrorChunk.Decode(ref r), static (m, _) => OnChunk(m), NetDirection.ToClient);
            Network.Disconnected += static _ => ClientGone();
            lock (Gate)
            {
                _channel = ch;
                _link = new NetStorageMirrorLink(ch);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: the channel {ChannelName} is unavailable: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>The row <c>items.storage.client</c>: available where the channel is open (both sides: the server sends,
    /// the game holds the copy); without kiln.net unavailable.</summary>
    internal static void ReportCapability()
    {
        if (Open)
            ServiceCaps.Report(PlayerStorage.Client.Capability, CapabilityState.Available, CapabilityReason.None, $"{ChannelName} v{ChannelVersion}");
        else
            ServiceCaps.Report(PlayerStorage.Client.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
                $"the {ChannelName} channel needs kiln.net, which is not here");
    }

    // ================================================================ the game ====

    private static void OnUpdate(StorageMirrorUpdate m)
    {
        try
        {
            if (_link is { Hosting: true }) return;  // a hosting game fills its copy itself
        }
        catch (Exception)
        {
        }
        Chunks.DiscardOlder(m.View, m.Seq);
        var changed = Store.Apply(m);
        _channel?.SendToServer(new StorageMirrorAck(m.View, m.Seq));
        if (changed is not null) Changed(changed);
    }

    internal static void OnChunk(StorageMirrorChunk m)
    {
        try
        {
            if (_link is { Hosting: true }) return;  // a hosting game fills its copy itself
        }
        catch (Exception)
        {
        }
        if (Chunks.Add(m) is { } update) OnUpdate(update);
    }

    // ---- the game's storage cells (GitHub #186) ----

    private static readonly object CellsGate = new();
    private static uint _cellView, _cellSeq;
    private static StorageMirrorCell[] _clientCells = [];
    private static bool _pushed = true;  // _clientCells reached the lookup (false: kiln.items said UNAVAILABLE; tried again)
    private static int _cellsWarned;

    /// <summary>Test hook: what goes to kiln.items.client's storage_cells (null: the native table).</summary>
    internal static Func<StorageMirrorCell[], int>? PushCellsHook;

    /// <summary>The cells this game's lookup is filled from now.</summary>
    internal static StorageMirrorCell[] ClientCells
    {
        get { lock (CellsGate) return _clientCells; }
    }

    private static void OnCells(StorageMirrorCells m)
    {
        try
        {
            if (_link is { Hosting: true }) return;  // a hosting game fills its lookup itself
        }
        catch (Exception)
        {
        }
        ApplyCells(m);
    }

    /// <summary>The game: the server's cells. Dropped when older than the last applied of its view.</summary>
    internal static bool ApplyCells(StorageMirrorCells m)
    {
        lock (CellsGate)
        {
            if (m.View == _cellView && m.Seq <= _cellSeq) return false;
            _cellView = m.View;
            _cellSeq = m.Seq;
            if (_pushed && m.Cells.AsSpan().SequenceEqual(_clientCells)) return true;
            _clientCells = m.Cells;
            _pushed = PushCells(m.Cells);
        }
        return true;
    }

    // A hosting game's own player: straight from its server tick. False while kiln.items could not take them yet.
    private static bool SetLocalCells(StorageMirrorCell[] cells)
    {
        lock (CellsGate)
        {
            if (_pushed && cells.AsSpan().SequenceEqual(_clientCells)) return true;
            _clientCells = cells;
            return _pushed = PushCells(cells);
        }
    }

    internal static void ClearClientCells()
    {
        lock (CellsGate)
        {
            _cellView = 0;
            _cellSeq = 0;
            if (_clientCells.Length == 0 && _pushed) return;
            _clientCells = [];
            _pushed = PushCells([]);
        }
    }

    // Under CellsGate. False only for UNAVAILABLE (kiln.items may take them later: kiln.types not loaded yet); a refusal
    // that cannot change, or no v3 table, is not tried again.
    private static unsafe bool PushCells(StorageMirrorCell[] cells)
    {
        int rc;
        if (PushCellsHook is { } hook) rc = hook(cells);
        else
        {
            var t = ClientItemsNative.T3;
            if (t == null)
            {
                if (cells.Length > 0 && Interlocked.Exchange(ref _cellsWarned, 1) == 0)
                    Backend.Current.Log(0, LogLevel.Warn, "kiln.items: this kiln-items.dll has no storage_cells (kiln.items.client v3): " +
                                                          "arrows and spells selected in a player storage take no charge time on this game");
                return true;
            }
            var buf = stackalloc ClientItemsNative.StorageCell[ClientItemsNative.MaxStorageCells];
            var n = Math.Min(cells.Length, ClientItemsNative.MaxStorageCells);
            for (var i = 0; i < n; i++) buf[i] = new ClientItemsNative.StorageCell { Slot = cells[i].Slot, Item = cells[i].Item, EquipmentSlot = cells[i].EquipmentSlot };
            rc = t->StorageCells(buf, (uint)n);
        }
        // UNAVAILABLE (a build without items.storage.ammo_lookup) is logged once by kiln.items itself
        if (rc != ClientItemsNative.Ok && rc != ClientItemsNative.Unavailable && Interlocked.Exchange(ref _cellsWarned, 1) == 0)
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: storage_cells refused the server's cells ({rc})");
        return rc != ClientItemsNative.Unavailable;
    }

    private static void ClientGone()
    {
        Chunks.Clear();
        ApplySheet(null);
        ClearClientCells();
        try
        {
            Changed(Store.Clear());
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: clearing the storage copy failed: {e.Message}");
        }
    }

    private static void Changed(List<(string Key, PlayerStorageRow[] Rows)> changed)
    {
        foreach (var (key, rows) in changed)
        {
            PlayerStorageAmmo.Changed(key);
            if (Events.HasSubscribers<PlayerStorageClientChangedEvent>()) Events.Post(new PlayerStorageClientChangedEvent(key, rows));
        }
    }

    /// <summary>The game: the rows of <paramref name="fullKey"/> whose item is ammunition of <paramref name="kind"/>, one
    /// per item (counts added up), in slot order. For the HUD's list (any thread). The kind is the server's mark
    /// (<see cref="PlayerStorageRow.Flags"/>): a game that joined another's world has no item catalog.</summary>
    internal static List<(ItemId Item, int Count)> AmmoRows(string fullKey, AmmoKinds kind)
    {
        var list = new List<(ItemId Item, int Count)>();
        foreach (var r in Store.Rows(fullKey))
        {
            if ((r.Flags & (uint)kind) == 0) continue;
            var i = list.FindIndex(x => x.Item == r.Item);
            if (i < 0) list.Add((r.Item, r.Count));
            else list[i] = (r.Item, (int)Math.Min(int.MaxValue, (long)list[i].Count + r.Count));
        }
        return list;
    }

    /// <summary>The game: the player picked a row of <paramref name="fullKey"/> (the UI thread): to the server, or on a
    /// hosting game to its own server tick. False when nothing could take it.</summary>
    internal static bool Pick(string fullKey, AmmoKinds kind, ItemId item)
    {
        var link = _link;
        if (link is null || item.IsNone) return false;
        var pick = new StorageAmmoPick(fullKey, (byte)kind, item.Value);
        if (link.Hosting)
        {
            var player = link.LocalPlayer;
            if (player.IsNone || LocalPicks.Count >= MaxLocalPicks) return false;  // the server tick takes them every step
            LocalPicks.Enqueue((player, pick));
            return true;
        }
        return link.SendPick(pick);
    }

    /// <summary>The game's equipment slot type of ammunition (the item's <see cref="ItemInfo.EquipSlot"/>): 6 arrows, 7
    /// spells (docs/re/items.md, 0x936c30). The server's catalog (a game that joined another's world has none: 0).</summary>
    internal static AmmoKinds KindOf(ItemId item) => Items.Get(item)?.EquipSlot switch
    {
        6 => AmmoKinds.Arrow,
        7 => AmmoKinds.Spell,
        _ => 0,
    };

    // ================================================================ server ====

    /// <summary>The service tick (both sides; does work only where players are in game): local picks, then about four
    /// times a second every player's rows. Nothing in the game's menu (Kiln's service tick runs there off the tick thread,
    /// with no world): a queued pick waits for the world, or goes with it.</summary>
    internal static void Pass()
    {
        IStorageMirrorLink? link;
        lock (Gate) link = _link;
        if (!Game.IsTickThread) return;
        if (link == null)
        {
            if (!LocalSheet.Hosting || (Sheet == null && !PlayerStorageRuntime.HasEquipmentSlots)) return;
            link = LocalSheet;
        }
        while (LocalPicks.TryDequeue(out var p)) HandlePick(p.Player, p.Pick);
        while (SheetPicks.TryDequeue(out var request)) HandleEquipment(request.Player, request.Pick);
        var now = Clock();
        if (_lastPass != long.MinValue && now - _lastPass < PassMs) return;
        _lastPass = now;
        PruneRates(now);
        try
        {
            if (!Capabilities.Is(PlayerStorage.Capability) && Views.Count == 0 && RemoteSheets.Count == 0 && RemoteRows.Count == 0) return;
            Send(link, now);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            // no server world, or kiln.players is not here: nothing to send this pass
        }
    }

    private static void Send(IStorageMirrorLink link, long now)
    {
        var present = new HashSet<uint>();
        var slots = PlayerStorageRuntime.EquipmentSlots();
        var viewers = link.Viewers();
        // Retire the previous local copy before publishing any replacement. Clearing it during
        // pruning could erase the new host's already acknowledged sheet, rows and cells.
        foreach (var (entity, previous) in Views)
        {
            if (!previous.Local) continue;
            var local = viewers.FirstOrDefault(static v => v.Local);
            if (entity != local.Player.Value || !previous.Matches(local)) ClientGone();
            break;
        }
        foreach (var v in viewers)
        {
            present.Add(v.Player.Value);
            if (!Views.TryGetValue(v.Player.Value, out var view) || !view.Matches(v))
            {
                if (view != null) Retire(v.Player.Value, view);
                Views[v.Player.Value] = view = new View { Id = NewViewId(), Account = v.Account, Local = v.Local, Handle = v.Handle, Joined = v.Joined };
                if (RemoteSheets.TryGetValue(v.Player.Value, out var account))
                {
                    if (!v.Local && account == v.Account) view.Equipment.NeedsRefresh = true;
                    else RemoteSheets.Remove(v.Player.Value);
                }
                if (RemoteRows.Remove(v.Player.Value, out var rowsAccount) && !v.Local && rowsAccount == v.Account)
                    view.RowsStale = view.CellsStale = true;
            }
            if (!v.Local && !link.CanSend(v.Player))
            {
                view.RowsStale = view.MayHoldRows;
                view.CellsStale = view.MayHoldCells;
                if (view.Equipment.Sent != null)
                {
                    // Invalidate picks, but remember the remote copy even if the last slot
                    // disappears during the gap. Keep any in-flight move until it settles.
                    view.Id = NewViewId();
                    view.Equipment = new() { NeedsRefresh = true, Pending = view.Equipment.Pending, Owner = view.Equipment.Owner };
                }
                view.Built = [];  // no Kiln game with the channel (yet): nothing is built for it; sent once it has one
                view.Acked = true;
                view.Cells = [];
                view.CellsClearAgain = false;
                continue;
            }
            if (slots.Length != 0 || view.Equipment.Sent != null || view.Equipment.NeedsRefresh)
                SendSheet(link, v, view, now, slots);
            if (link == LocalSheet) continue;
            var storageSlots = new List<InventorySlot>();
            var built = Build(v.Player, storageSlots);
            SendCells(link, v, view, now, storageSlots);  // from the same reads as the rows
            var same = !view.RowsStale && built.Length == view.Built.Length && built.Zip(view.Built).All(x => x.First.SameAs(x.Second));
            if (same && (view.Acked || now - view.SentMs < view.WaitMs)) continue;
            if (same) view.WaitMs = Math.Min(MaxWaitMs, view.WaitMs * 2);  // the game did not acknowledge: again, later each time
            else view.WaitMs = FirstWaitMs;
            var mayHold = view.MayHoldRows;
            view.Built = built;
            view.RowsStale = false;
            var update = new StorageMirrorUpdate(view.Id, ++view.Seq, built);
            if (view.Local)
            {
                if (Store.Apply(update) is { } changed) Changed(changed);
                view.Acked = true;
                continue;
            }
            if (!link.Send(v.Player, update))
            {
                view.Built = [];  // no Kiln game with the channel (yet): try again when it has one
                view.Acked = true;
                view.RowsStale = mayHold;  // what it held before stays until a later set arrives, even an empty one
                continue;
            }
            Interlocked.Increment(ref _sent);
            view.SentSeq = update.Seq;
            view.SentMs = now;
            view.Acked = false;
        }
        foreach (var gone in Views.Keys.Where(k => !present.Contains(k)).ToList())
        {
            Retire(gone, Views[gone]);
            Views.Remove(gone);
            PlayerStorageRuntime.ForgetActivations(gone);  // the player's session ended
        }
    }

    // A remote game keeps its copy until it disconnects or applies a later set. Remember it by player and account.
    private static void Retire(uint player, View view)
    {
        if (!view.Local && (view.MayHoldRows || view.MayHoldCells)) RemoteRows[player] = view.Account;
    }

    private static uint NewViewId()
    {
        uint id;
        do id = (uint)Random.Shared.NextInt64(1, uint.MaxValue); while (id == 0);
        return id;
    }

    /// <summary>The rows of every ready storage of <paramref name="player"/> (tick thread), sorted by key. With
    /// <paramref name="slotsRead"/>, also the slots of every storage of the player that has a holder (as
    /// <see cref="Items.PlayerStorageSlots"/>), from the same reads.</summary>
    internal static StorageMirrorEntry[] Build(EntityId player, List<InventorySlot>? slotsRead = null)
    {
        IReadOnlyList<PlayerStorageInfo> infos;
        try
        {
            infos = PlayerStorageRuntime.Of(player);
        }
        catch (KilnUnavailableException)
        {
            return [];
        }
        var list = new List<StorageMirrorEntry>();
        var total = 0;
        var full = false;  // the rows reached StorageMirrorUpdate.MaxRows: no further storage is mirrored
        foreach (var info in infos)
        {
            if (info.Holder.IsNone) continue;
            // Equipment has its own update. Older readers of message 1 do not recognise the reserved storage key.
            var mirrored = !info.FullKey.Contains(":_e1.", StringComparison.Ordinal) && !full &&
                           info.Status.State == PlayerStorageState.Ready && info.Slots is >= 1 and <= StorageMirrorUpdate.MaxSlots &&
                           list.Count < StorageMirrorUpdate.MaxStorages && Encoding.UTF8.GetByteCount(info.FullKey) <= StorageMirrorUpdate.MaxKeyBytes;
            if (!mirrored && slotsRead is null) continue;
            if (Items.Read(info.Holder) is not { } contents) continue;
            slotsRead?.AddRange(contents.Slots);
            if (!mirrored) continue;
            var pages = new Dictionary<uint, int>();
            for (var i = 0; i < contents.Inventories.Count; i++) pages[contents.Inventories[i].Inventory.Value] = i;
            var rows = new List<StorageMirrorRow>();
            foreach (var s in contents.Slots)
            {
                if (s.IsEmpty || s.Count <= 0 || !pages.TryGetValue(s.Slot.Inventory.Value, out var page)) continue;
                var index = page * 8 + s.Slot.Index;
                if (index >= info.Slots) continue;
                rows.Add(new StorageMirrorRow((byte)index, s.Item.Value, (uint)s.Count, (ushort)Math.Clamp(s.Level, 0, ushort.MaxValue),
                    (uint)KindOf(s.Item)));
            }
            rows.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            if (total + rows.Count > StorageMirrorUpdate.MaxRows)
            {
                full = true;
                continue;
            }
            total += rows.Count;
            list.Add(new StorageMirrorEntry(info.FullKey, (byte)info.Slots, [.. rows]));
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return [.. list];
    }

    // ---- the storage cells the equipment slots select (GitHub #186) ----

    internal const long CellsRefreshMs = 5000;
    private static readonly EquipmentSlot[] InPlaceSlots = [EquipmentSlot.RangedWeapon, EquipmentSlot.Arrow, EquipmentSlot.Spell, EquipmentSlot.FishingBait];

    /// <summary>Test hook: the cells a player's equipment slots select (null: read from the game).</summary>
    internal static Func<EntityId, StorageMirrorCell[]>? CellsHook;

    /// <summary>The player's equipment slots that select a non-empty cell of one of their own storages, with the item
    /// there (tick thread); empty where the selection or player storage cannot be read. <paramref name="storage"/>: the
    /// player's storage slots when the caller has read them already (null: read them here).</summary>
    internal static StorageMirrorCell[] CellsOf(EntityId player, IReadOnlyList<InventorySlot>? storage = null)
    {
        if (CellsHook is { } hook) return hook(player);
        try
        {
            if (PlayerSlots.Selection(player) is not { } sel) return [];
            var selected = new List<(EquipmentSlot, SlotId)>(InPlaceSlots.Length);
            foreach (var slot in InPlaceSlots)
                if (PlayerSlots.Equipment(sel, slot) is { IsNone: false } at) selected.Add((slot, at));
            return selected.Count == 0 ? [] : CellsFrom(selected, storage ?? Items.PlayerStorageSlots(player));
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Of the selected cells, those that lie in <paramref name="storage"/> (the player's own storages' slots) and
    /// hold something, in equipment slot order. Pure.</summary>
    internal static StorageMirrorCell[] CellsFrom(IReadOnlyList<(EquipmentSlot Slot, SlotId At)> selected, IReadOnlyList<InventorySlot> storage)
    {
        var list = new List<StorageMirrorCell>();
        foreach (var (slot, at) in selected)
        {
            if (at.IsNone || !StorageMirrorCells.InPlaceSlot((byte)Items.GameSlot(slot))) continue;
            var s = storage.FirstOrDefault(x => x.Slot == at);
            if (s is null || s.IsEmpty) continue;
            list.Add(new StorageMirrorCell((byte)Items.GameSlot(slot), at.Value, s.Item.Value));
        }
        list.Sort((a, b) => a.EquipmentSlot.CompareTo(b.EquipmentSlot));
        return [.. list.Take(StorageMirrorCells.MaxCells)];
    }

    // A player's cells: into this process's lookup for a hosting game's own player, else to the player's game on a
    // change, again every CellsRefreshMs while there are any, and an emptied set once more after CellsRefreshMs (kiln.net
    // may lose one; the latest set wins).
    private static void SendCells(IStorageMirrorLink link, StorageMirrorViewer v, View view, long now, IReadOnlyList<InventorySlot> storage)
    {
        var cells = CellsOf(v.Player, storage);
        var same = cells.AsSpan().SequenceEqual(view.Cells);
        if (v.Local)
        {
            // again every CellsRefreshMs while kiln.items could not take them (kiln.types not loaded yet)
            if (!same || (!view.LocalPushed && cells.Length > 0 && now - view.CellsSentMs >= CellsRefreshMs))
            {
                view.LocalPushed = SetLocalCells(cells);
                view.CellsSentMs = now;
            }
            view.Cells = cells;
            return;
        }
        if (view.CellsStale) same = false;
        if (same && ((cells.Length == 0 && !view.CellsClearAgain) || now - view.CellsSentMs < CellsRefreshMs)) return;
        if (!link.SendCells(v.Player, new StorageMirrorCells(view.Id, ++view.CellSeq, cells))) return;
        view.CellsStale = false;
        view.CellsClearAgain = cells.Length == 0 && !same;
        view.Cells = cells;
        view.CellsSentMs = now;
    }

    internal static void OnAck(EntityId player, StorageMirrorAck m)
    {
        if (!Views.TryGetValue(player.Value, out var view) || m.View != view.Id || m.Seq != view.SentSeq) return;
        view.Acked = true;
        view.WaitMs = FirstWaitMs;
    }

    private static void OnPick(EntityId player, StorageAmmoPick m) => HandlePick(player, m);

    /// <summary>The server: a player's pick of a row ProvideAmmo showed (tick thread). A wish: every part is checked, and
    /// a pick that does not check out is dropped (logged, at most once a minute per reason).</summary>
    internal static void HandlePick(EntityId player, StorageAmmoPick m)
    {
        if (player.IsNone) return;
        var now = Clock();
        if (!PickStates.TryGetValue(player.Value, out var state)) PickStates[player.Value] = state = new PickState(now);
        state.Tokens = Math.Min(PickBurst, state.Tokens + Math.Max(0, now - state.TokensMs) * PicksPerSecond / 1000.0);
        state.TokensMs = now;
        if (state.Tokens < 1)
        {
            Refuse(player, m, "more than 4 picks a second");
            return;
        }
        state.Tokens -= 1;
        StorageAmmoAcceptor? acceptor;
        lock (Gate) Acceptors.TryGetValue(m.Key, out acceptor);
        var kind = (AmmoKinds)m.Kind;
        if (acceptor is null || acceptor.Mod is { Alive: false } || (acceptor.Kinds & kind) == 0)
        {
            Refuse(player, m, "no mod takes picks of this storage here");
            return;
        }
        var storage = PlayerStorageRuntime.Find(m.Key);
        if (storage is null || !storage.IsReady(player))
        {
            Refuse(player, m, "the storage is not ready for the player");
            return;
        }
        var item = new ItemId(m.Item);
        if (KindOf(item) != kind)
        {
            Refuse(player, m, "an item that is no ammunition of the picked kind", $"item {item} is no {kind} ammunition");
            return;
        }
        var contents = storage.Read(player);
        var index = -1;
        InventorySlot? found = null;
        if (contents is not null)
        {
            var pages = new Dictionary<uint, int>();
            for (var i = 0; i < contents.Inventories.Count; i++) pages[contents.Inventories[i].Inventory.Value] = i;
            foreach (var s in contents.Slots)
            {
                if (s.IsEmpty || s.Item != item || !pages.TryGetValue(s.Slot.Inventory.Value, out var page)) continue;
                var at = page * 8 + s.Slot.Index;
                if (at >= storage.Slots || (index >= 0 && at > index)) continue;
                index = at;
                found = s;
            }
        }
        if (found is null)
        {
            Refuse(player, m, "an item that is not in the storage", $"item {item} is not in the storage");
            return;
        }
        lock (acceptor.Pending)
            if (!acceptor.Pending.Add((player.Value, m.Item))) return;  // the same pick is under way: a repeat
        // The work is the storage's mod's: its requests run as that mod (its unload drops them), and each await of it comes
        // back to the tick thread through the mod's scheduler. Kiln's own passes, where picks arrive, have no
        // synchronization context, and kiln.items completes its tasks off the step.
        var outer = ModAttribution.Capture();
        outer.SwitchToScheduled(acceptor.Mod);
        try
        {
            Task<EquipResult> task;
            try
            {
                var slot = kind == AmmoKinds.Arrow ? EquipmentSlot.Arrow : EquipmentSlot.Spell;
                var equipOptions = acceptor.InPlace ? EquipOptions.InPlace : EquipOptions.None;
                task = acceptor.Activate ? storage.Activate(player, index)
                    : EquipHook is { } hook ? hook(player, found.Slot, slot, equipOptions, found.ItemEntity)
                    : Items.Equip(player, found.Slot, slot, equipOptions, found.ItemEntity);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
            {
                lock (acceptor.Pending) acceptor.Pending.Remove((player.Value, m.Item));
                Refuse(player, m, "the equip could not start", e.Message);
                return;
            }
            _ = Finish(task, acceptor, storage, player, m, index);
        }
        finally
        {
            outer.Restore();
        }
    }

    // A pick's outcome, on the tick thread (the await comes back through the storage mod's scheduler): logged, and the
    // pick is no longer under way.
    private static async Task Finish(Task<EquipResult> task, StorageAmmoAcceptor acceptor, PlayerStorage storage, EntityId player,
        StorageAmmoPick m, int index)
    {
        string line;
        try
        {
            line = (await task).ToString();
        }
        catch (Exception e)
        {
            line = e is OperationCanceledException ? "canceled" : e.Message;
        }
        finally
        {
            lock (acceptor.Pending) acceptor.Pending.Remove((player.Value, m.Item));
        }
        Backend.Current.Log(storage.Owner, LogLevel.Info, $"player-storage: {m.Key} pick by {player}: {new ItemId(m.Item)} from slot {index}" +
            (acceptor.Activate ? " (activate)" : "") + $": {line}");
    }

    // when each reason was last logged: a fixed set of reasons, never what a game made up (an item id, a key)
    private static readonly Dictionary<string, long> RefusalLogged = new(StringComparer.Ordinal);

    private static void Refuse(EntityId player, StorageAmmoPick m, string reason, string? detail = null)
    {
        Interlocked.Increment(ref _picksRefused);
        var now = Clock();
        if (RefusalLogged.TryGetValue(reason, out var at) && now - at < 60_000) return;
        RefusalLogged[reason] = now;
        Backend.Current.Log(0, LogLevel.Info, $"player-storage: a pick of {m.Key} by {player} was not taken: {detail ?? reason}");
    }

    // A rate whose bucket is full again is the rate of a player who never picked: it is not kept (players come and go; the
    // next player in a slot, the same entity id, starts with a full bucket either way).
    private static void PruneRates(long now)
    {
        List<uint>? idle = null;
        foreach (var (player, state) in PickStates)
            if (state.Tokens + Math.Max(0, now - state.TokensMs) * PicksPerSecond / 1000.0 >= PickBurst) (idle ??= []).Add(player);
        if (idle is not null)
            foreach (var player in idle) PickStates.Remove(player);
    }

    // ---- acceptors (ProvideAmmo's server half) ----

    internal static void Accept(StorageAmmoAcceptor acceptor)
    {
        lock (Gate)
        {
            if (Acceptors.TryGetValue(acceptor.Key, out var had) && had.Mod is not { Alive: false })
                throw new InvalidOperationException($"{acceptor.Key} provides its ammunition already (dispose the first ProvideAmmo)");
            Acceptors[acceptor.Key] = acceptor;
        }
    }

    internal static void Withdraw(StorageAmmoAcceptor acceptor)
    {
        lock (Gate)
            if (Acceptors.TryGetValue(acceptor.Key, out var had) && ReferenceEquals(had, acceptor)) Acceptors.Remove(acceptor.Key);
    }

    /// <summary>The server world is stopping (ServerStoppingEvent: a hosted session ends, or the server shuts down; on the
    /// tick thread while the world still runs): its views, the picks its own player queued and the pick rates go with it,
    /// and a hosting game's own copy empties now (the game's menu runs no pass that could notice).</summary>
    internal static void WorldStopping()
    {
        Chunks.Clear();
        SheetPicks.Clear();
        ApplySheet(null);
        while (LocalPicks.TryDequeue(out _)) { }
        var local = Views.Values.Any(v => v.Local);
        Views.Clear();
        RemoteSheets.Clear();
        RemoteRows.Clear();
        EquipmentWatch.Clear();
        PickStates.Clear();
        PlayerStorageRuntime.ForgetActivations(null);
        _lastPass = long.MinValue;
        if (local)
        {
            Changed(Store.Clear());
            ClearClientCells();
        }
    }

    /// <summary>Tests: how many players' pick rates are kept.</summary>
    internal static int PickStateCount => PickStates.Count;

    /// <summary>What the copy did, for a status line.</summary>
    internal static (bool Open, long Sent, long PicksRefused) Counters()
    {
        lock (Gate) return (_link is not null, Interlocked.Read(ref _sent), Interlocked.Read(ref _picksRefused));
    }

    /// <summary>Tests: a link in place of kiln.net (null: none), and a fresh state.</summary>
    internal static void UseLinkForTests(IStorageMirrorLink? link)
    {
        lock (Gate)
        {
            _link = link;
            _started = true;
        }
        ReportCapability();
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _link = _channel is null ? null : new NetStorageMirrorLink(_channel);
            Acceptors.Clear();
            Views.Clear();
            RemoteSheets.Clear();
            RemoteRows.Clear();
            PickStates.Clear();
            RefusalLogged.Clear();
            _lastPass = long.MinValue;
            _sent = _picksRefused = 0;
        }
        Chunks.Clear();
        SheetPicks.Clear();
        ApplySheet(null);
        while (LocalPicks.TryDequeue(out _)) { }
        Store.Clear();
        lock (CellsGate)
        {
            _cellView = _cellSeq = 0;
            _clientCells = [];
            _pushed = true;
            _cellsWarned = 0;
        }
        CellsHook = null;
        PushCellsHook = null;
        EquipHook = null;
        PlayerStorageActivation.MoveHook = null;
        PlayerStorageActivation.EquipHook = null;
        Clock = static () => Environment.TickCount64;
    }
}
