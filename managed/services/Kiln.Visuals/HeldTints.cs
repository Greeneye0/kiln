// SPDX-License-Identifier: MIT
// ItemVisual names both the physical stack and its distinct drawn entity. Only the latter reaches
// the per-instance upload tap. No shared material or character colour is edited.
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

internal static unsafe class HeldTints
{
    private const string Name = "kiln:held_tints";
    private static NetChannel? _channel;
    internal readonly record struct Look(uint Tint, bool HasDyes, uint First, uint Second, uint Third);
    internal readonly record struct Layout(int Start, int Count, int Stride, int Instance, int Item, int Visual);
    private static Layout? _layout;
    private static readonly Dictionary<uint, ItemInstanceRef> ItemsByEntity = [];
    private static readonly List<EntityId> Watching = [];
    private static Dictionary<uint, Look> _server = [];
    private static Dictionary<uint, Look> _applied = [];
    private static Dictionary<uint, Look>? _next;
    private static readonly Snapshot Incoming = new();
    private static int _dirty;
    private static long _retryAfter;
    private static uint _session;
    private static ulong _owner;
    internal static int Tracked => _server.Count;
    internal static bool Drawing => _applied.Count != 0;

    internal static uint Multiplier(Color tint)
    {
        uint Blend(uint component) => 255 - ((255 - component) * tint.A + 127) / 255;
        return Blend(tint.R) | (Blend(tint.G) << 8) | (Blend(tint.B) << 16);
    }

    private static uint Rgb(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

    private static Layout? Resolve()
    {
        if (GameTypes.Find("keen::ecs::Equipment")?.Field("equipmentVisuals") is not { } field ||
            field.Type.Resolved is not { Kind: GameTypeKind.StaticArray, ArrayLength: > 0 } array ||
            array.Inner?.Resolved is not { Size: > 0 } row ||
            row.Field("itemInstance") is not { } stack ||
            stack.Type.Resolved.Field("pide") is not { Type.Size: 4 } instance ||
            stack.Type.Resolved.Field("itemId") is not { Type.Size: 4 } item ||
            row.Field("entityId") is not { Type.Size: 4 } visual) return null;
        return new Layout(field.Offset, array.ArrayLength, row.Size, stack.Offset + instance.Offset,
            stack.Offset + item.Offset, visual.Offset);
    }

    // The selected action-bar slot can be different from the weapon on a player's back. Use the
    // game's actual visual rows and compare with stamped refs from the store, never synthesize a ref.
    internal static void Refresh(IReadOnlyList<EntityId>? players = null)
    {
        var key = LiveItemColorHost.Key();
        if (players != null)
        {
            ItemsByEntity.Clear();
            var store = InstanceData.Use("Visuals.ItemColors", key);
            foreach (var (live, _) in store.AllOf(key.Info)) ItemsByEntity[live.Ref.Entity.Id.Value] = live.Ref;
        }
        var results = new Dictionary<uint, Look>();
        if (ItemsByEntity.Count != 0 && (_layout ??= Resolve()) is { } layout)
        {
            if (players != null) Watching.Clear();
            foreach (var player in players ?? Watching)
            {
                if (World.ReadBytes(player, "Equipment") is not { } equipment) continue;
                var before = results.Count;
                Match(equipment, layout, ItemsByEntity, Read, results);
                if (players != null && before != results.Count) Watching.Add(player);
            }
        }
        Publish(results);

        Look? Read(ItemInstanceRef item)
        {
            if (!item.TryGet(key, out var v)) return null;
            bool dyes = v.DyesActive;
            uint? tint = v.ActiveTint;
            if (!dyes && tint == null) return null;
            var colors = v.ToColors();
            return new Look(tint is { } t ? Multiplier(Color.FromRgba(t)) : 0xffffffu, dyes,
                Rgb(colors.Color0), Rgb(colors.Color1), Rgb(colors.Color2));
        }
    }

    internal static void Match(ReadOnlySpan<byte> equipment, Layout layout,
        IReadOnlyDictionary<uint, ItemInstanceRef> items, Func<ItemInstanceRef, Look?> read, Dictionary<uint, Look> results)
    {
        if (layout.Count < 1 || layout.Stride < sizeof(uint) || layout.Start < 0 ||
            (long)layout.Start + (long)layout.Stride * layout.Count > equipment.Length ||
            (uint)layout.Item > layout.Stride - 4 || (uint)layout.Instance > layout.Stride - 4 ||
            (uint)layout.Visual > layout.Stride - 4) return;
        for (int i = 0; i < layout.Count; ++i)
        {
            var row = equipment.Slice(layout.Start + i * layout.Stride, layout.Stride);
            var stack = ReadUInt32LittleEndian(row[layout.Instance..]);
            if (stack == 0 || !items.TryGetValue(stack, out var item) || item.IsNone ||
                ReadUInt32LittleEndian(row[layout.Item..]) != item.Item.Value) continue;
            var visual = new EntityId(ReadUInt32LittleEndian(row[layout.Visual..]));
            if (!visual.IsNone && !visual.IsPlayer && read(item) is { } look) results[visual.Value] = look;
        }
    }

    internal static void Open()
    {
        if (_channel != null) return;
        var channel = Network.Channel(Name, "1", required: false, maxMessageBytes: VisualsWire.MaxMessageBytes);
        channel.OnRaw(static (ctx, id, body) =>
        {
            if (ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer && Incoming.Receive(id, body) is { } rows)
                Interlocked.Exchange(ref _next, rows);
        });
        channel.Ready += static peer =>
        {
            if (!peer.IsServer && Tracked > 0) Interlocked.Exchange(ref _dirty, 1);
        };
        _channel = channel;
    }

    // Only drawing ids travel on the wire. Neither inventories nor stack stamps leave the server.
    private const int RowBytes = 24;
    internal static byte[] Encode(Dictionary<uint, Look> rows)
    {
        byte[] body = new byte[rows.Count * RowBytes];
        int offset = 0;
        foreach (var (id, c) in rows)
        {
            var row = body.AsSpan(offset, RowBytes);
            WriteUInt32LittleEndian(row, id);
            WriteUInt32LittleEndian(row[4..], c.Tint);
            WriteUInt32LittleEndian(row[8..], c.HasDyes ? 1u : 0u);
            WriteUInt32LittleEndian(row[12..], c.First);
            WriteUInt32LittleEndian(row[16..], c.Second);
            WriteUInt32LittleEndian(row[20..], c.Third);
            offset += RowBytes;
        }
        return body;
    }

    internal static Dictionary<uint, Look>? Decode(ReadOnlySpan<byte> body)
    {
        if (body.Length % RowBytes != 0 || body.Length > VisualsWire.MaxMessageBytes) return null;
        var rows = new Dictionary<uint, Look>();
        while (!body.IsEmpty)
        {
            var id = new EntityId(ReadUInt32LittleEndian(body));
            uint hasDyes = ReadUInt32LittleEndian(body[8..]);
            var c = new Look(ReadUInt32LittleEndian(body[4..]), hasDyes != 0, ReadUInt32LittleEndian(body[12..]),
                ReadUInt32LittleEndian(body[16..]), ReadUInt32LittleEndian(body[20..]));
            if (id.IsNone || id.IsPlayer || hasDyes > 1 || (c.Tint | c.First | c.Second | c.Third) > 0xffffff ||
                !rows.TryAdd(id.Value, c)) return null;
            body = body[RowBytes..];
        }
        return rows;
    }

    // Send a complete replacement, including an explicit clear. Never show an incomplete
    // transfer. A retry starts with a new first chunk on the same ordered channel.
    private const ushort First = 1, Last = 2;
    internal static IEnumerable<(ushort Id, ReadOnlyMemory<byte> Body)> Chunks(byte[] body, int limit)
    {
        int step = limit / RowBytes * RowBytes;
        if (step < RowBytes) throw new ArgumentOutOfRangeException(nameof(limit));
        int start = 0;
        do
        {
            int length = Math.Min(body.Length - start, step);
            ushort id = (ushort)((start == 0 ? First : 0) | (start + length == body.Length ? Last : 0));
            yield return (id, body.AsMemory(start, length));
            start += length;
        } while (start < body.Length);
    }

    internal sealed class Snapshot
    {
        private Dictionary<uint, Look>? _pending;
        internal void Reset() => _pending = null;
        internal Dictionary<uint, Look>? Receive(ushort id, ReadOnlySpan<byte> body)
        {
            if (id > (First | Last) || Decode(body) is not { } part) { Reset(); return null; }
            if ((id & First) != 0) _pending = part;
            else
            {
                if (_pending == null) return null;
                foreach (var (key, look) in part)
                    if (!_pending.TryAdd(key, look)) { Reset(); return null; }
            }
            if ((id & Last) == 0) return null;
            var complete = _pending;
            Reset();
            return complete;
        }
    }

    internal static void Publish(Dictionary<uint, Look> desired)
    {
        if (desired.Count == _server.Count && desired.All(r => _server.TryGetValue(r.Key, out var old) && old == r.Value)) return;
        _server = desired;
        Interlocked.Exchange(ref _dirty, 1);
    }

    internal static void Send()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        var rows = _server;
        if (Client.Available && Client.IsHosting) Interlocked.Exchange(ref _next, rows);
        if (_channel == null || !Network.Available) return;
        var body = Encode(rows);
        foreach (var peer in Network.Peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready || !peer.HasChannel(Name)) continue;
            if (Client.Available && Client.IsHosting && Client.HasLocalPlayer && peer.Player == Client.LocalPlayer) continue;
            foreach (var chunk in Chunks(body, _channel.MaxMessageBytes))
            {
                if (_channel.SendRaw(peer, chunk.Id, chunk.Body.Span)) continue;
                Interlocked.Exchange(ref _dirty, 1);
                break;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Entry
    {
        internal ModelColorsNative.Entry Base;
        internal uint First, Second, Third;
    }

    internal static Entry Native(uint id, Look look)
    {
        Entry e = default;
        e.Base.Size = (uint)sizeof(Entry);
        e.Base.Entity = id;
        e.Base.Priority = int.MinValue;
        e.Base.Flags = look.HasDyes ? 1u : 0;
        for (int i = 0; i < 3; i++)
        {
            e.Base.Glow[i] = 1;
            e.Base.Tint[i] = ((look.Tint >> (8 * i)) & 255) / 255f;
        }
        e.First = look.First;
        e.Second = look.Second;
        e.Third = look.Third;
        return e;
    }

    internal static void ClientPump()
    {
        if (!Drawing && Volatile.Read(ref _next) == null) return;
        if (!Client.Available || !Client.InGame) { if (Drawing) Disconnect(); return; }
        if (_session != 0 && Client.ClientWorldSession != _session) { Disconnect(); return; }
        _session = Client.ClientWorldSession;
        if (Volatile.Read(ref _next) == null || Environment.TickCount64 < _retryAfter) return;
        var table = ModelColorsNative.Table;
        if (table == null || Interlocked.Exchange(ref _next, null) is not { } rows) return;
        if (!Drawing && rows.Count == 0) return;
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.held_tints");
        if (_owner == 0) { Retry(rows); return; }
        foreach (uint id in _applied.Keys.ToArray())
        {
            if (rows.ContainsKey(id)) continue;
            table->Clear(_owner, id, 0);
            _applied.Remove(id);
        }
        foreach (var (id, look) in rows)
        {
            if (_applied.TryGetValue(id, out var old) && old == look) continue;
            Entry e = Native(id, look);
            if (table->Set(_owner, &e.Base) == VisualsNative.Ok) _applied[id] = look;
            else Retry(rows);
        }
    }

    private static void Retry(Dictionary<uint, Look> rows)
    {
        // A newer server snapshot (including a clear) always wins over a delayed retry.
        Interlocked.CompareExchange(ref _next, rows, null);
        _retryAfter = Environment.TickCount64 + 1000;
    }

    internal static void Disconnect()
    {
        Interlocked.Exchange(ref _next, null);
        Incoming.Reset();
        _retryAfter = 0;
        if (_owner != 0 && Drawing) LiveModelColorsHost.Instance.NativeClearOwner(_owner);
        _applied = [];
        _session = 0;
    }

    internal static void Stop()
    {
        ItemsByEntity.Clear();
        Watching.Clear();
        _layout = null;
        _server = [];
        _dirty = 0;
        Disconnect();
    }
}
