// SPDX-License-Identifier: MIT
// Internal kiln:visuals_overlay v1 wire codec (1.0): server-to-client replication of whole-character overlays.
// Registered with required: false, so vanilla clients and older Kiln clients ignore it.
//
// Every message: version:u8, flags:u8, count:u16, reserved:u16, then `count` items. Little endian, strict decode.
//   Styles     {id:u32, growth:u8, flags:u8, 0:u16, rgb:u32, opacity, cover, roughness, softness, tile:f32, priority:i32,
//               owner, key, path: (length:u16, UTF-8), sha256[32]}
//   Entities   {entity:u32, n:u16, flags:u16, n x {style:u32, from, to:f32, elapsedMs:u32, durationMs:u32, flags:u32}}
//   StylesGone {id:u32}
// A style is sent before the first entity that names it. An entity's block replaces its list (n = 0: none); a block with
// the append flag adds to it (a list too long for one message).
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

/// <summary>What a layer looks like and whose it is: everything but the entity and its strength.</summary>
internal readonly record struct OverlayStyle(
    string Owner, string Key, string Path, string Sha256, OverlayGrowth Growth, uint Rgb, float Opacity, float Cover,
    float Roughness, float Softness, float Tile, int Priority)
{
    public bool HasTexture => Path.Length > 0;

    /// <summary>Roughness below 0 on the wire and in the native layer: the surface keeps its own.</summary>
    public static OverlayStyle Of(string owner, OverlayLayer layer, string sha256) => new(
        owner, layer.Key, layer.Texture ?? "", layer.Texture is null ? "" : sha256,
        layer.Texture is null ? OverlayGrowth.Fade : layer.Growth,
        ((uint)layer.Color.R << 16) | ((uint)layer.Color.G << 8) | layer.Color.B,
        layer.Opacity, layer.Cover, layer.Roughness ?? -1f, layer.Softness, layer.TileSize, layer.Priority);

    public OverlayLayer ToLayer(float strength, float fadeSeconds) => new()
    {
        Texture = HasTexture ? Path : null,
        Key = Key,
        Strength = strength,
        FadeTime = fadeSeconds,
        Growth = Growth,
        Softness = Softness,
        TileSize = Tile,
        Color = new Color((byte)(Rgb >> 16), (byte)(Rgb >> 8), (byte)Rgb),
        Opacity = Opacity,
        Cover = Cover,
        Roughness = Roughness < 0f ? null : Roughness,
        Priority = Priority,
    };
}

internal readonly record struct OverlayWireLayer(uint Style, float From, float To, uint ElapsedMs, uint DurationMs, bool RemoveAtEnd);

internal readonly record struct OverlayWireEntity(uint Entity, bool Append, IReadOnlyList<OverlayWireLayer> Layers);

internal static class VisualsOverlayWire
{
    internal const string ChannelName = "kiln:visuals_overlay";
    internal const string ChannelVersion = "1";
    internal const byte FormatVersion = 1;
    internal const ushort MsgStyles = 1;
    internal const ushort MsgEntities = 2;
    internal const ushort MsgStylesGone = 3;

    internal const byte FlagReset = 1;          // Entities: forget every entity's layers first
    private const byte StyleRoughness = 1, StyleTexture = 2;
    private const ushort BlockAppend = 1;
    private const uint LayerRemoveAtEnd = 1;

    private const int HeaderBytes = 6;
    // kiln-game-value: not a game value: kiln:visuals_overlay v1 record sizes
    private const int StyleFixedBytes = 4 + 4 + 4 + 5 * 4 + 4 + 3 * 2 + 32, BlockBytes = 8, LayerBytes = 24;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Room for kiln.net's 4-byte zero padding on the real game transport (native/services/net/session_io.cpp).
    private static int Room(int maxMessageBytes) => (Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes) & ~3) - HeaderBytes;

    private static byte[] Message(byte flags, int count, ReadOnlySpan<byte> items)
    {
        var buf = new byte[HeaderBytes + items.Length];
        buf[0] = FormatVersion;
        buf[1] = flags;
        WriteUInt16LittleEndian(buf.AsSpan(2), (ushort)count);
        items.CopyTo(buf.AsSpan(HeaderBytes));
        return buf;
    }

    // Items of their own sizes, as many to a message as fit.
    private static List<byte[]> Pack(IEnumerable<byte[]> items, int maxMessageBytes)
    {
        var room = Room(maxMessageBytes);
        var chunks = new List<byte[]>();
        var buf = new List<byte>();
        var count = 0;
        foreach (var item in items)
        {
            if (item.Length > room) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
            if (buf.Count + item.Length > room || count == ushort.MaxValue)
            {
                chunks.Add(Message(0, count, buf.ToArray()));
                buf.Clear();
                count = 0;
            }
            buf.AddRange(item);
            count++;
        }
        if (count > 0) chunks.Add(Message(0, count, buf.ToArray()));
        return chunks;
    }

    internal static List<byte[]> EncodeStyles(IEnumerable<(uint Id, OverlayStyle Style)> styles, int maxMessageBytes) =>
        Pack(styles.Select(s => Style(s.Id, s.Style)), maxMessageBytes);

    private static byte[] Style(uint id, in OverlayStyle s)
    {
        var owner = Utf8.GetBytes(s.Owner);
        var key = Utf8.GetBytes(s.Key);
        var path = Utf8.GetBytes(s.Path);
        var buf = new byte[StyleFixedBytes + owner.Length + key.Length + path.Length];
        var at = buf.AsSpan();
        WriteUInt32LittleEndian(at, id);
        at[4] = (byte)s.Growth;
        at[5] = (byte)((s.Roughness >= 0f ? StyleRoughness : 0) | (s.HasTexture ? StyleTexture : 0));
        WriteUInt32LittleEndian(at[8..], s.Rgb);
        WriteSingleLittleEndian(at[12..], s.Opacity);
        WriteSingleLittleEndian(at[16..], s.Cover);
        WriteSingleLittleEndian(at[20..], s.Roughness < 0f ? 0f : s.Roughness);
        WriteSingleLittleEndian(at[24..], s.Softness);
        WriteSingleLittleEndian(at[28..], s.Tile);
        WriteInt32LittleEndian(at[32..], s.Priority);
        var rest = at[36..];
        foreach (var text in (byte[][])[owner, key, path])
        {
            WriteUInt16LittleEndian(rest, checked((ushort)text.Length));
            text.CopyTo(rest[2..]);
            rest = rest[(2 + text.Length)..];
        }
        if (s.HasTexture) Convert.FromHexString(s.Sha256).CopyTo(rest);
        return buf;
    }

    // At least one message when reset is wanted (it empties the other side even with nothing to say).
    internal static List<byte[]> EncodeEntities(IReadOnlyList<OverlayWireEntity> entities, bool reset, int maxMessageBytes)
    {
        var room = Room(maxMessageBytes);
        var perBlock = (room - BlockBytes) / LayerBytes;
        if (perBlock < 1) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        var blocks = new List<byte[]>();
        foreach (var e in entities)
        {
            var at = 0;
            do
            {
                var n = Math.Min(e.Layers.Count - at, Math.Min(perBlock, ushort.MaxValue));
                var buf = new byte[BlockBytes + n * LayerBytes];
                WriteUInt32LittleEndian(buf, e.Entity);
                WriteUInt16LittleEndian(buf.AsSpan(4), (ushort)n);
                WriteUInt16LittleEndian(buf.AsSpan(6), e.Append || at > 0 ? BlockAppend : (ushort)0);
                for (var i = 0; i < n; i++)
                {
                    var l = e.Layers[at + i];
                    var d = buf.AsSpan(BlockBytes + i * LayerBytes, LayerBytes);
                    WriteUInt32LittleEndian(d, l.Style);
                    WriteSingleLittleEndian(d[4..], l.From);
                    WriteSingleLittleEndian(d[8..], l.To);
                    WriteUInt32LittleEndian(d[12..], l.ElapsedMs);
                    WriteUInt32LittleEndian(d[16..], l.DurationMs);
                    WriteUInt32LittleEndian(d[20..], l.RemoveAtEnd ? LayerRemoveAtEnd : 0u);
                }
                blocks.Add(buf);
                at += n;
            } while (at < e.Layers.Count);
        }
        var chunks = Pack(blocks, maxMessageBytes);
        if (reset)
        {
            if (chunks.Count == 0) chunks.Add(Message(FlagReset, 0, []));
            else chunks[0][1] = FlagReset;
        }
        return chunks;
    }

    internal static List<byte[]> EncodeStylesGone(IEnumerable<uint> ids, int maxMessageBytes) =>
        Pack(ids.Select(id =>
        {
            var buf = new byte[4];
            WriteUInt32LittleEndian(buf, id);
            return buf;
        }), maxMessageBytes);

    private static bool Header(ReadOnlySpan<byte> body, int maxMessageBytes, byte allowedFlags, out byte flags, out int count)
    {
        flags = 0;
        count = 0;
        if (body.Length < HeaderBytes || body.Length > Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes)) return false;
        if (body[0] != FormatVersion) return false;
        flags = body[1];
        if ((flags & ~allowedFlags) != 0) return false;
        count = ReadUInt16LittleEndian(body[2..]);
        return ReadUInt16LittleEndian(body[4..]) == 0;
    }

    private static bool Unit(float v) => float.IsFinite(v) && v >= 0f && v <= 1f;

    internal static bool TryDecodeStyles(ReadOnlySpan<byte> body, int maxMessageBytes, out List<(uint Id, OverlayStyle Style)> styles)
    {
        styles = [];
        if (!Header(body, maxMessageBytes, 0, out _, out var count)) return false;
        var at = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - at < 36) return false;
            var s = body[at..];
            var id = ReadUInt32LittleEndian(s);
            var growth = s[4];
            var flags = s[5];
            var rgb = ReadUInt32LittleEndian(s[8..]);
            var opacity = ReadSingleLittleEndian(s[12..]);
            var cover = ReadSingleLittleEndian(s[16..]);
            var roughness = ReadSingleLittleEndian(s[20..]);
            var softness = ReadSingleLittleEndian(s[24..]);
            var tile = ReadSingleLittleEndian(s[28..]);
            var priority = ReadInt32LittleEndian(s[32..]);
            if (id == 0 || growth > 1 || (flags & ~(StyleRoughness | StyleTexture)) != 0 || ReadUInt16LittleEndian(s[6..]) != 0 ||
                (rgb & 0xFF000000u) != 0 || !Unit(opacity) || !Unit(cover) || !Unit(roughness) || !Unit(softness) ||
                !float.IsFinite(tile) || tile <= 0f)
                return false;
            at += 36;
            var texts = new string[3];
            for (var t = 0; t < 3; t++)
            {
                if (body.Length - at < 2) return false;
                var len = ReadUInt16LittleEndian(body[at..]);
                var max = t == 2 ? OverlayLayer.MaxPathBytes : OverlayLayer.MaxKeyBytes;
                if (len > max || body.Length - at - 2 < len) return false;
                try { texts[t] = Utf8.GetString(body.Slice(at + 2, len)); }
                catch (ArgumentException) { return false; }
                at += 2 + len;
            }
            if (body.Length - at < 32) return false;
            var textured = (flags & StyleTexture) != 0;
            if (texts[0].Length == 0 || textured != (texts[2].Length > 0)) return false;
            var sha = textured ? Convert.ToHexString(body.Slice(at, 32)) : "";
            at += 32;
            styles.Add((id, new OverlayStyle(texts[0], texts[1], texts[2], sha, (OverlayGrowth)growth, rgb, opacity, cover,
                (flags & StyleRoughness) != 0 ? roughness : -1f, softness, tile, priority)));
        }
        return VisualsWire.EndsAt(body, at);
    }

    internal static bool TryDecodeEntities(ReadOnlySpan<byte> body, int maxMessageBytes, out bool reset,
        out List<OverlayWireEntity> entities)
    {
        reset = false;
        entities = [];
        if (!Header(body, maxMessageBytes, FlagReset, out var header, out var count)) return false;
        reset = (header & FlagReset) != 0;
        var at = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - at < BlockBytes) return false;
            var entity = ReadUInt32LittleEndian(body[at..]);
            var n = ReadUInt16LittleEndian(body[(at + 4)..]);
            var flags = ReadUInt16LittleEndian(body[(at + 6)..]);
            at += BlockBytes;
            if (entity == 0 || (flags & ~BlockAppend) != 0 || body.Length - at < n * LayerBytes) return false;
            var layers = new OverlayWireLayer[n];
            for (var k = 0; k < n; k++, at += LayerBytes)
            {
                var d = body.Slice(at, LayerBytes);
                var style = ReadUInt32LittleEndian(d);
                var from = ReadSingleLittleEndian(d[4..]);
                var to = ReadSingleLittleEndian(d[8..]);
                var layerFlags = ReadUInt32LittleEndian(d[20..]);
                if (style == 0 || !Unit(from) || !Unit(to) || (layerFlags & ~LayerRemoveAtEnd) != 0) return false;
                layers[k] = new OverlayWireLayer(style, from, to, ReadUInt32LittleEndian(d[12..]), ReadUInt32LittleEndian(d[16..]),
                    (layerFlags & LayerRemoveAtEnd) != 0);
            }
            entities.Add(new OverlayWireEntity(entity, (flags & BlockAppend) != 0, layers));
        }
        return VisualsWire.EndsAt(body, at);
    }

    internal static bool TryDecodeStylesGone(ReadOnlySpan<byte> body, int maxMessageBytes, out List<uint> ids)
    {
        ids = [];
        if (!Header(body, maxMessageBytes, 0, out _, out var count)) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * 4)) return false;
        for (var i = 0; i < count; i++) ids.Add(ReadUInt32LittleEndian(body[(HeaderBytes + i * 4)..]));
        return true;
    }
}
