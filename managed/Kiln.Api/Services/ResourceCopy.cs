// SPDX-License-Identifier: MIT
// A copy of a served resource that holds everything it refers to. The lists, texts, optionals and variants of a resource are
// reached by offsets relative to where the offset itself lies. A data rule that makes a list longer puts the new list in Kiln's
// memory, outside the resource, so that offset is right only at the address the resource is served at. Bytes that are served at
// another address (a field edit, Overrides) must therefore bring such a list along.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A resource refers to memory outside its bytes that could not be copied. The message names the list.</summary>
internal sealed class ResourceCopyException(string message) : Exception(message);

internal static unsafe class ResourceCopy
{
    internal delegate bool Reader(nint address, Span<byte> into);

    /// <summary>Copies memory of this process; false when it can't be read. Replaced by tests.</summary>
    internal static Reader Memory = ReadMemory;

    /// <summary>What the game gets for the resource, as bytes that can be served anywhere: each list (text, optional, variant) that
    /// lies outside them is copied behind them and its offset corrected. Null when the resource is not served.</summary>
    /// <param name="own">How many of them are the resource's own: what was copied in comes after them.</param>
    /// <exception cref="ResourceCopyException">Such a list can't be copied.</exception>
    public static byte[]? Read(ResourceId id, GameType type, out int own)
    {
        own = 0;
        var list = "";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var bytes = ResourceStore.Read(id);
            own = bytes?.Length ?? 0;
            if (bytes == null) return null;
            var check = new Walk(bytes, 0, copy: false);
            if (check.Run(type.Resolved)) return bytes;                                              // nothing outside: nearly every resource
            list = check.Where;
            if (!ResourceStore.TryLocate(id, out var address))
                throw new ResourceCopyException(Outside(list) + "where the game reads the resource was not found");
            var walk = new Walk(bytes, address, copy: true);
            walk.Run(type.Resolved);
            if (ResourceStore.TryLocate(id, out var after) && after == address && ResourceStore.Read(id).AsSpan().SequenceEqual(bytes))
                return walk.Bytes;                                                                   // else a rule changed it meanwhile
        }
        throw new ResourceCopyException(Outside(list) + "a data rule changed the resource each time it was copied: try again later");
    }

    private static string Outside(string list) =>
        $"the list '{list}' lies outside the resource's own bytes (where a data rule puts a list it changes), and ";

    private static bool ReadMemory(nint address, Span<byte> into)
    {
        if (!OperatingSystem.IsWindows()) return false;   // the game is a Windows program, under Wine too
        fixed (byte* p = into) return ReadProcessMemory(-1, address, p, (nuint)into.Length, out var got) && got == (nuint)into.Length;
    }

    // Of this very process (-1), for its answer: false where a plain read would end the process.
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, void* buffer, nuint size, out nuint read);

    private readonly record struct Link(string Name, int Offset, GameTypeKind Kind, GameType? Inner);
    private static readonly ConditionalWeakTable<GameType, Link[]> KnownLinks = new();

    // Every reference inside a value of the type itself: through its structs and fixed arrays, not through the references.
    private static Link[] LinksOf(GameType type) => KnownLinks.GetValue(type, static t =>
    {
        var links = new List<Link>();
        Collect(t, 0, "", links, 0);
        return links.ToArray();
    });

    private static void Collect(GameType type, int offset, string name, List<Link> links, int depth)
    {
        var t = type.Resolved;
        if (depth > 32) return;
        switch (t.Kind)
        {
            case GameTypeKind.Struct:
                foreach (var f in t.AllFields) Collect(f.Type, offset + f.Offset, name.Length == 0 ? f.Name : name + "." + f.Name, links, depth + 1);
                break;
            case GameTypeKind.StaticArray when t.Inner is { Size: > 0 } e:
                var before = links.Count;
                for (var i = 0; i < t.ArrayLength; i++)
                {
                    Collect(e, offset + i * e.Size, $"{name}[{i}]", links, depth + 1);
                    if (links.Count == before) break;          // plain elements
                }
                break;
            case GameTypeKind.BlobArray or GameTypeKind.BlobOptional or GameTypeKind.BlobString or GameTypeKind.BlobVariant:
                links.Add(new Link(name, offset, t.Kind, t.Inner?.Resolved));
                break;
        }
    }

    private struct Walk(byte[] source, nint address, bool copy)
    {
        private const int MaxDepth = 32, MaxBytes = 64 << 20;
        private byte[] _out = source;                // another array from the first list that is brought in on
        private int _length = source.Length;
        private readonly HashSet<(long, GameType)> _seen = [];
        private readonly Dictionary<(long, long), int> _copied = [];
        private readonly List<string> _path = [];

        public readonly byte[] Bytes => _length == _out.Length ? _out : _out.AsSpan(0, _length).ToArray();

        /// <summary>Without copy, after Run said false: the path of the first list that lies outside.</summary>
        public readonly string Where => string.Join('.', _path);

        /// <summary>Without copy: whether every reference stays inside the bytes. With it: brings the others in, always true.</summary>
        public bool Run(GameType root) => Visit(root, 0, address, 0);

        private readonly int I32(long at) => BinaryPrimitives.ReadInt32LittleEndian(_out.AsSpan((int)at, 4));
        private readonly uint U32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(_out.AsSpan((int)at, 4));

        private readonly ResourceCopyException Fail(string why) => new(Outside(Where) + why);

        // The value of `type` at `at` in the bytes; `from`: where it lies in memory, which its offsets are relative to.
        private bool Visit(GameType type, long at, long from, int depth)
        {
            foreach (var link in LinksOf(type))
            {
                var head = at + link.Offset;
                var field = link.Kind == GameTypeKind.BlobVariant ? head + 4 : head;   // the offset itself
                if (head < 0 || head + (link.Kind switch { GameTypeKind.BlobVariant => 12, GameTypeKind.BlobOptional => 4, _ => 8 }) > _length) continue;
                var rel = I32(field);
                if (rel == 0) continue;
                var inner = link.Inner;
                long count = 1, size;
                switch (link.Kind)
                {
                    case GameTypeKind.BlobArray when inner is { Size: > 0 }:
                        count = U32(head + 4);
                        size = count * inner.Size;
                        break;
                    case GameTypeKind.BlobOptional when inner is { Size: > 0 }:
                        size = inner.Size;
                        break;
                    case GameTypeKind.BlobString:
                        inner = null;
                        size = U32(head + 4);
                        break;
                    case GameTypeKind.BlobVariant when U32(head) is not 0 and var hash:
                        inner = GameTypes.ByHash(hash)?.Resolved;
                        size = U32(head + 8);
                        break;
                    default:
                        continue;
                }
                if (size == 0) continue;
                _path.Add(link.Name);
                var target = from + (field - at) + rel;
                long place = target - address;
                if (place < 0 || place > source.Length - size)
                {
                    if (!copy) return false;
                    if (link.Kind == GameTypeKind.BlobVariant && inner == null) throw Fail("holds a type this build does not know");
                    if (depth >= MaxDepth) throw Fail("is nested too deep to copy");
                    place = Bring(target, size);
                    BinaryPrimitives.WriteInt32LittleEndian(_out.AsSpan((int)field, 4), (int)(place - field));
                }
                else if (at >= source.Length)   // brought in itself, it refers back to the resource's own bytes
                    BinaryPrimitives.WriteInt32LittleEndian(_out.AsSpan((int)field, 4), (int)(place - field));
                if (inner != null && depth < MaxDepth && LinksOf(inner).Length > 0 && _seen.Add((place, inner)))
                    for (long i = 0; i < count; i++)
                    {
                        if (!Visit(inner, place + i * inner.Size, target + i * inner.Size, depth + 1)) return false;
                    }
                _path.RemoveAt(_path.Count - 1);
            }
            return true;
        }

        private int Bring(long target, long size)
        {
            if (_copied.TryGetValue((target, size), out var known)) return known;
            var place = (_length + 15) & ~15;
            if (size > MaxBytes - place) throw Fail("is too large to copy");
            var end = place + (int)size + 1;              // a zero byte behind it: a text's end
            if (end > _out.Length) Array.Resize(ref _out, Math.Max(end, _out.Length * 2));
            if (!Memory((nint)target, _out.AsSpan(place, (int)size))) throw Fail("could not be read there");
            _length = end;
            _copied[(target, size)] = place;
            return place;
        }
    }
}
