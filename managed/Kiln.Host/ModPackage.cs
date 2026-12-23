// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Kiln.Host;

/// <summary>An immutable, validated zip snapshot. No open file, extraction, policy size caps or mod code. Its bytes are
/// outside the managed heap (<see cref="PackageMemory"/>), and never a mapped file: the launcher and authors replace a
/// package while the game runs, which Windows refuses for a mapped one.</summary>
internal sealed class ModPackage
{
    private readonly PackageMemory _bytes;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private sealed record Entry(int Offset, int Compressed, long Size, ushort Method, uint Crc)
    {
        public byte[] Digest { get; set; } = [];
    }
    public IEnumerable<string> Names => _entries.Keys;
    public string Hash { get; }
    private ModPackage(PackageMemory bytes) { _bytes = bytes; Hash = Convert.ToHexStringLower(SHA256.HashData(bytes.Span)); }
    public static bool IsPackage(string path) => Path.GetExtension(path).Equals(".kiln", StringComparison.OrdinalIgnoreCase);

    public static ModPackage Read(string path, ModPackage? previous = null)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(input, previous);
    }

    /// <summary>The snapshot of an open, seekable stream (tests hand their own, and watch the memory).</summary>
    internal static ModPackage Read(Stream input, ModPackage? previous, Action<PackageMemory>? allocated = null)
    {
        if (previous != null && input.Length == previous._bytes.Length)
        {
            if (Convert.ToHexStringLower(SHA256.HashData(input)) == previous.Hash) return previous;
            input.Position = 0;
        }
        var length = input.Length;
        if (length > Array.MaxLength) throw Bad("snapshot cannot be represented in memory");  // offsets here are int
        var bytes = new PackageMemory((int)length);
        try
        {
            allocated?.Invoke(bytes);
            input.ReadExactly(bytes.Span);  // into the native memory: no second copy on the way
            if (input.ReadByte() != -1) throw Bad("package changed while reading");
            var package = new ModPackage(bytes);
            package.Validate();
            return package;
        }
        catch
        {
            bytes.Dispose();  // a file that broke off, changed or does not check leaves nothing behind
            throw;
        }
    }

    internal bool Matches(string name, FileStream file) => _entries.TryGetValue(name, out var e) &&
        file.Length == e.Size && SHA256.HashData(file).AsSpan().SequenceEqual(e.Digest);

    public ModFiles CreateFiles(string path, string name) => new(path, name, Open, Exists, () => Names);

    public bool Exists(string path) => _entries.ContainsKey(path);
    public Stream Open(string path)
    {
        if (!_entries.TryGetValue(path, out var entry)) throw new FileNotFoundException("no package entry", path);
        // The stream holds the memory's handle: it stays readable after the package is replaced or dropped.
        var compressed = new UnmanagedMemoryStream(_bytes, entry.Offset, entry.Compressed);
        return entry.Method == 0 ? compressed : new DeflateStream(compressed, CompressionMode.Decompress);
    }
    public byte[] ReadBytes(string path)
    {
        using var stream = Open(path);
        if (_entries[path].Size > Array.MaxLength) throw new IOException("entry cannot be represented as a byte array");
        var bytes = GC.AllocateUninitializedArray<byte>((int)_entries[path].Size);
        stream.ReadExactly(bytes);
        return bytes;
    }
    public string ReadText(string path) { using var reader = new StreamReader(Open(path)); return reader.ReadToEnd(); }

    private static InvalidDataException Bad(string why) => new("invalid .kiln zip: " + why);
    private int Index(long at, long length = 0)
    {
        if (at < 0 || length < 0 || at > _bytes.Length || length > _bytes.Length - at) throw Bad("truncated header or entry size");
        return (int)at;
    }
    private ushort U16(long at) => BinaryPrimitives.ReadUInt16LittleEndian(_bytes.Span[Index(at, 2)..]);
    private uint U32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(_bytes.Span[Index(at, 4)..]);
    private long U64(long at)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(_bytes.Span[Index(at, 8)..]);
        return value <= long.MaxValue ? (long)value : throw Bad("unrepresentable size");
    }

    private void Validate()
    {
        // EOCD can have a uint16-sized comment. Its declared count and directory size bound our scan, not a policy cap.
        var end = _bytes.Length - 22;
        for (; end >= Math.Max(0, _bytes.Length - 22 - ushort.MaxValue); end--)
            if (U32(end) == 0x06054b50 && end + 22 + U16(end + 20) == _bytes.Length) break;
        if (end < 0 || end < _bytes.Length - 22 - ushort.MaxValue) throw Bad("missing end record");
        if (U16(end + 4) != 0 || U16(end + 6) != 0) throw Bad("split archive");
        long count = U16(end + 10), size = U32(end + 12), at = U32(end + 16), directoryEnd = end;
        if ((count == ushort.MaxValue && end >= 20 && U32(end - 20) == 0x07064b50) || size == uint.MaxValue || at == uint.MaxValue)
        {
            var locator = end - 20;
            if (U32(locator) != 0x07064b50 || U32(locator + 4) != 0 || U32(locator + 16) != 1) throw Bad("bad ZIP64 locator");
            var z = U64(locator + 8);
            if (U32(z) != 0x06064b50 || U64(z + 4) < 44 || z + 12 + U64(z + 4) != locator ||
                U32(z + 16) != 0 || U32(z + 20) != 0 || U64(z + 24) != U64(z + 32)) throw Bad("bad ZIP64 end record");
            count = U64(z + 32); size = U64(z + 40); at = U64(z + 48); directoryEnd = z;
        }
        else if (U16(end + 8) != count) throw Bad("entry count mismatch");
        Index(at, size);
        if (size != directoryEnd - at || count > size / 46) throw Bad("directory size or entry count mismatch");
        using var archive = new ZipArchive(new UnmanagedMemoryStream(_bytes, 0, _bytes.Length), ZipArchiveMode.Read);
        if (archive.Entries.Count != count) throw Bad("entry count mismatch");
        var directory = at;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranges = new List<(long Start, long End)>();
        long declaredTotal = 0, actualTotal = 0;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            if (U32(at) != 0x02014b50) throw Bad("missing central header");
            var flags = U16(at + 8);
            if ((flags & 0x41) != 0) throw Bad("encrypted entry: " + entry.FullName);
            var method = U16(at + 10);
            if (method is not (0 or 8)) throw Bad("compression must be stored or deflate");
            var crc = U32(at + 16);
            long compressed = U32(at + 20), unpacked = U32(at + 24), local = U32(at + 42);
            var nameLength = U16(at + 28); var extraLength = U16(at + 30);
            Zip64(at + 46 + nameLength, extraLength, ref unpacked, ref compressed, ref local);
            if (U16(at + 34) != 0) throw Bad("split entry");
            // Read the same ZIP name as the launcher: UTF-8 when valid, otherwise legacy CP437.
            // ZipArchive's platform default can substitute U+FFFD, changing both lookup and the logical hash.
            ReadOnlySpan<byte> rawName = _bytes.Span.Slice(Index(at + 46, nameLength), nameLength);
            var name = System.Text.Unicode.Utf8.IsValid(rawName) ? System.Text.Encoding.UTF8.GetString(rawName)
                : System.Text.CodePagesEncodingProvider.Instance.GetEncoding(437)!.GetString(rawName);
            var key = (name.EndsWith('/') ? name[..^1] : name).Normalize();
            if (!key.Split('/').All(ModFiles.PortablePart)) throw Bad("unsafe entry path: " + name);
            if (name.EndsWith('/') && unpacked != 0) throw Bad("nonempty directory entry: " + name);
            if (!names.Add(key) || files.Contains(key) || (!name.EndsWith('/') && parents.Contains(key))) throw Bad("duplicate entry path: " + name);
            var parent = key;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            {
                parent = parent[..slash];
                if (files.Contains(parent)) throw Bad("duplicate file/directory path: " + name);
                parents.Add(parent);
            }
            if (!name.EndsWith('/')) files.Add(key);
            // A symlink cannot become an ordinary extracted file (nor be followed in the native view).
            if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0) throw Bad("symlink entry path: " + name);
            if (U32(local) != 0x04034b50) throw Bad("missing local header");
            var localFlags = U16(local + 6);
            if ((localFlags & 0x41) != 0) throw Bad("encrypted local entry: " + name);
            var localName = U16(local + 26); var localExtra = U16(local + 28);
            if (flags != localFlags || method != U16(local + 8) || localName != nameLength ||
                !_bytes.Span.Slice(Index(at + 46, nameLength), nameLength).SequenceEqual(_bytes.Span.Slice(Index(local + 30, localName), localName)))
                throw Bad("central/local header mismatch: " + name);
            var data = local + 30 + localName + localExtra;
            if ((flags & 8) == 0)
            {
                long lc = U32(local + 18), lu = U32(local + 22), unused = 0;
                Zip64(local + 30 + localName, localExtra, ref lu, ref lc, ref unused);
                if (lc != compressed || lu != unpacked) throw Bad("central/local size mismatch: " + name);
                if (U32(local + 14) != crc) throw Bad("central/local CRC mismatch: " + name);
            }
            Index(data, compressed);
            if (data > directory || compressed > directory - data || entry.Length != unpacked || entry.CompressedLength != compressed)
                throw Bad("entry size mismatch: " + name);
            var entryEnd = data + compressed;
            if ((flags & 8) != 0)
            {
                var descriptor = entryEnd;
                if (U32(descriptor) == 0x08074b50) descriptor += 4;
                var wide = U32(at + 20) == uint.MaxValue || U32(at + 24) == uint.MaxValue;
                var dc = wide ? U64(descriptor + 4) : U32(descriptor + 4);
                var du = wide ? U64(descriptor + 12) : U32(descriptor + 8);
                if (dc != compressed || du != unpacked) throw Bad("data descriptor size mismatch: " + name);
                if (U32(descriptor) != crc) throw Bad("data descriptor CRC mismatch: " + name);
                entryEnd = descriptor + (wide ? 20 : 12);
                if (entryEnd > directory) throw Bad("data descriptor outside entry data");
            }
            ranges.Add((local, entryEnd));
            // A DEFLATE match emits at most 258 bytes for at least two code bits. No policy ratio limit.
            if (method == 0 ? unpacked != compressed : unpacked > compressed * 1032L) throw Bad("impossible entry size: " + name);
            _entries.Add(name, new Entry((int)data, (int)compressed, unpacked, method, crc));
            if (unpacked > long.MaxValue - declaredTotal) throw Bad("total size overflow");
            declaredTotal += unpacked;
            at += 46L + nameLength + extraLength + U16(at + 32);
            if (at > directoryEnd) throw Bad("central directory size mismatch");
        }
        if (at != directoryEnd) throw Bad("directory or total size mismatch");
        long previous = 0;
        foreach (var range in ranges.OrderBy(r => r.Start))
        {
            if (range.Start < previous) throw Bad("overlapping entries");
            previous = range.End;
        }
        // Establish all ranges first. An overlapping archive must not multiply the work of inflating one range.
        foreach (var (name, e) in _entries)
        {
            var unpacked = e.Size;
            var crc = e.Crc;
            using var stream = Open(name);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long actual = 0; uint checksum = uint.MaxValue;
            int read;
            // Read independently of ZipArchiveEntry.Open: that stream may stop at the declared size and hide excess expansion.
            while ((read = stream.Read(buffer)) > 0)
            {
                if (read > unpacked - actual) throw Bad("expanded size exceeds declared size: " + name);
                actual += read;
                digest.AppendData(buffer, 0, read);
                foreach (var b in buffer.AsSpan(0, read)) checksum = CrcTable[(checksum ^ b) & 255] ^ (checksum >> 8);
            }
            if (actual != unpacked) throw Bad("expanded size differs from declared size: " + name);
            if (~checksum != crc) throw Bad("CRC mismatch: " + name);
            e.Digest = digest.GetHashAndReset();
            actualTotal += actual;
        }
        if (actualTotal != declaredTotal) throw Bad("total size mismatch");
        if (!Exists(Manifest.FileName)) throw Bad("missing root " + Manifest.FileName);
    }

    private void Zip64(long at, int length, ref long unpacked, ref long compressed, ref long offset)
    {
        var end = at + length;
        Index(at, length);
        while (at + 4 <= end)
        {
            var tag = U16(at); var size = U16(at + 2); at += 4;
            if (size > end - at) throw Bad("bad extra field size");
            if (tag == 1)
            {
                var zEnd = at + size;
                long Next() { if (at + 8 > zEnd) throw Bad("bad ZIP64 sizes"); var n = U64(at); at += 8; return n; }
                if (unpacked == uint.MaxValue) unpacked = Next();
                if (compressed == uint.MaxValue) compressed = Next();
                if (offset == uint.MaxValue) offset = Next();
                return;
            }
            at += size;
        }
        if (unpacked == uint.MaxValue || compressed == uint.MaxValue || offset == uint.MaxValue) throw Bad("missing ZIP64 sizes");
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var crc = (uint)i;
        for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
        return crc;
    }).ToArray();
}
