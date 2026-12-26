// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Kiln.Host;

/// <summary>An immutable, validated zip snapshot. No open file, extraction, policy size caps or mod code. Until it is
/// unpacked its bytes are outside the managed heap (<see cref="PackageMemory"/>), and never a mapped file: the launcher
/// and authors replace a package while the game runs, which Windows refuses for a mapped one. Once unpacked
/// (<see cref="ReadFrom"/>) the bytes go: every entry is read from its unpacked file. One that is lost, changed or locked
/// there (a virus scanner, a cleaner) is read from the package's own file instead, which must still hold those very bytes
/// (<see cref="FromSource"/>); otherwise it is an error that names it, never other data.</summary>
internal sealed class ModPackage
{
    /// <summary>An unpacked file up to this size, and every DLL, is checked against its digest at each open; a bigger one
    /// by its size alone, or a mod with large models would read each of them twice.</summary>
    private const long SmallFile = 1024 * 1024;
    /// <summary>A later look at the package's file compares it in blocks of this size (<see cref="Holds"/>).</summary>
    internal const int Block = OnCores.Piece;
    private byte[][] _blocks = [];          // SHA-256 of each block of the file, as it was read first
    private readonly object _gate = new();
    private readonly PackageMemory _bytes;  // disposed once unpacked
    private string? _unpacked;              // then the folder the entries are read from
    private string? _source;                // the file it was read from, to unpack it again (Reread)
    private volatile bool _retired;         // this version is forgotten: its folder may be gone on purpose
    private int _warned;                    // Warn was called: once for a package
    /// <summary>Hears, once, that an unpacked file could not be used and the package's own file was read.</summary>
    internal Action<string>? Warn { get; set; }
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private sealed record Entry(int Offset, int Compressed, long Size, ushort Method, uint Crc)
    {
        public byte[] Digest { get; set; } = [];
    }
    public IEnumerable<string> Names => _entries.Keys;
    public string Hash { get; private set; } = "";
    /// <summary>The snapshot's bytes still held, for the memory line.</summary>
    internal long HeldBytes => _bytes.IsClosed ? 0 : _bytes.Length;
    private ModPackage(PackageMemory bytes) => _bytes = bytes;
    public static bool IsPackage(string path) => Path.GetExtension(path).Equals(".kiln", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tests: a package file was opened to be read or compared, by its path.</summary>
    internal static Action<string>? Looked;
    /// <summary>Tests: a package file was read whole and checked, not just compared.</summary>
    internal static Action<string>? Taken;

    public static ModPackage Read(string path, ModPackage? previous = null)
    {
        Looked?.Invoke(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var package = Read(input, previous);
        if (package != previous) Taken?.Invoke(path);
        return package;
    }

    /// <summary>The snapshot of an open, seekable stream (tests hand their own, and watch the memory).</summary>
    internal static ModPackage Read(Stream input, ModPackage? previous, Action<PackageMemory>? allocated = null)
    {
        if (previous != null && input.Length == previous._bytes.Length)
        {
            if (previous.Holds(input)) return previous;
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
            var package = new ModPackage(bytes) { _source = (input as FileStream)?.Name };
            package.Validate();  // and the hashes of the whole file and of its blocks
            return package;
        }
        catch
        {
            bytes.Dispose();  // a file that broke off, changed or does not check leaves nothing behind
            throw;
        }
    }

    /// <summary>Whether <paramref name="input"/>, as long as the snapshot, still holds its bytes: the SHA-256 of each
    /// block, those of a file on several cores (one SHA-256 over a large package took seconds, at every look). The blocks
    /// are read one at a time and in order, for a hard disk.</summary>
    private bool Holds(Stream input)
    {
        var length = (long)_bytes.Length;
        var same = true;
        var handle = (input as FileStream)?.SafeFileHandle;
        void Compare(int i, OnCores.Buffer buffer)
        {
            if (!Volatile.Read(ref same)) return;
            var at = (long)i * Block;
            var block = buffer.Piece[..(int)Math.Min(Block, length - at)];
            var read = handle is null ? OnCores.ReadInTurn(input, block) : OnCores.ReadInTurn(handle, block, at);
            // a file shorter by now differs too
            if (!SHA256.HashData(block[..read]).AsSpan().SequenceEqual(_blocks[i])) Volatile.Write(ref same, false);
        }
        if (handle is not null) OnCores.For(_blocks.Length, _ => Block, Compare);
        else
        {
            using var buffer = new OnCores.Buffer();
            for (var i = 0; i < _blocks.Length; i++) Compare(i, buffer);
        }
        return same && input.Length == length;
    }

    internal long Size(string name) => _entries.TryGetValue(name, out var e) ? e.Size : 0;

    internal bool Matches(string name, FileStream file, OnCores.Buffer buffer) => _entries.TryGetValue(name, out var e) &&
        file.Length == e.Size && OnCores.Hash(file, buffer).Sha256.AsSpan().SequenceEqual(e.Digest);

    public ModFiles CreateFiles(string path, string name) => new(path, name, Open, Exists, () => Names, Recorded);

    public bool Exists(string path) => _entries.ContainsKey(path);
    private Entry Find(string path) =>
        _entries.TryGetValue(path, out var entry) ? entry : throw new FileNotFoundException("no package entry", path);
    private (long Size, byte[] Sha256) Recorded(string path) { var entry = Find(path); return (entry.Size, entry.Digest); }

    /// <summary>The bytes are gone: entries are read from the unpacked files.</summary>
    internal bool Released { get { lock (_gate) return _unpacked is not null; } }

    /// <summary>The package is unpacked in <paramref name="root"/> (<see cref="ModPackageCache.Materialize"/>): from now on
    /// its entries are read there, and its bytes are freed, once no stream opened before still reads them.</summary>
    internal void ReadFrom(string root)
    {
        lock (_gate)
        {
            _unpacked = root;
            _retired = false;  // unpacked once more after it was forgotten (a retry of the same candidate)
            _bytes.Dispose();
        }
    }

    /// <summary>This version is not loaded any more and its folder goes: a file asked of it afterwards is an error that says
    /// so.</summary>
    internal void Retire() => _retired = true;
    internal bool Retired => _retired;

    /// <summary>The bytes of an unpacked package, read again from its file: to unpack it once more.</summary>
    internal ModPackage Reread()
    {
        var file = _source ?? throw new IOException("a mod package that was not read from a file cannot be unpacked again");
        ModPackage again;
        try { again = Read(file); }
        catch (InvalidDataException e) { throw new IOException($"{Path.GetFileName(file)}: {e.Message}", e); }
        if (again.Hash == Hash) return again;
        again._bytes.Dispose();  // another version: its bytes go at once
        throw new IOException($"{Path.GetFileName(file)} holds another version now: load the mod again");
    }

    public Stream Open(string path)
    {
        var entry = Find(path);
        return InMemory(entry) ??
            Unpacked(path, entry, digest: entry.Size <= SmallFile || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
    }
    public byte[] ReadBytes(string path)
    {
        var entry = Find(path);
        if (entry.Size > Array.MaxLength) throw new IOException("entry cannot be represented as a byte array");
        var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Size);
        var memory = InMemory(entry);
        using (var stream = memory ?? Unpacked(path, entry, digest: false)) stream.ReadExactly(bytes);
        // read whole, the digest costs little: every unpacked file is checked here, whatever its size
        return memory is not null || SHA256.HashData(bytes).AsSpan().SequenceEqual(entry.Digest) ? bytes
            : Instead(path, entry, "is not what the package holds");
    }

    private Stream? InMemory(Entry entry)
    {
        Stream compressed;
        // under the lock: ReadFrom frees the bytes only when no stream holds them
        lock (_gate)
        {
            if (_unpacked is not null) return null;
            compressed = new EntryStream(_bytes, entry.Offset, entry.Compressed);
        }
        return entry.Method == 0 ? compressed : new DeflateStream(compressed, CompressionMode.Decompress);
    }

    private Stream Unpacked(string path, Entry entry, bool digest)
    {
        if (path.EndsWith('/')) return new MemoryStream([], writable: false);  // a folder entry holds nothing
        string why;
        FileStream? stream = null;
        try
        {
            // FileShare.Read: nobody writes into it while it is open (Windows, Wine), so what was checked is what is read
            stream = new FileStream(Path.Combine(_unpacked!, path.Replace('/', Path.DirectorySeparatorChar)),
                FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != entry.Size) why = $"has {stream.Length} bytes, not the {entry.Size} the package holds";
            else if (digest && !SHA256.HashData(stream).AsSpan().SequenceEqual(entry.Digest)) why = "is not what the package holds";
            else
            {
                stream.Position = 0;
                return stream;
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { why = "is missing"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = "cannot be read (" + e.Message + ")"; }
        stream?.Dispose();
        return new MemoryStream(Instead(path, entry, why), writable: false);
    }

    /// <summary>What an unusable unpacked file should have held (<see cref="FromSource"/>), or the error that names it.</summary>
    private byte[] Instead(string path, Entry entry, string why)
    {
        if (FromSource(entry) is not { } bytes) throw Lost(path, why);
        if (Interlocked.Exchange(ref _warned, 1) == 0)
            Warn?.Invoke($"{path} of the mod package {Path.GetFileName(_source)} {why} in {_unpacked}: it was read from the package itself. " +
                "The next start unpacks the package again");
        return bytes;
    }

    /// <summary>An entry's bytes from the file the package was read from, or null when it does not hold them any more (an
    /// update, a removed mod). The digest decides, so another version of the package never answers.</summary>
    private byte[]? FromSource(Entry entry)
    {
        if (_retired || _source is null || entry.Size > Array.MaxLength) return null;
        try
        {
            using var file = new FileStream(_source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length != _bytes.Length) return null;
            file.Position = entry.Offset;
            using Stream data = entry.Method == 0 ? file : new DeflateStream(file, CompressionMode.Decompress);
            var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Size);
            data.ReadExactly(bytes);
            return SHA256.HashData(bytes).AsSpan().SequenceEqual(entry.Digest) ? bytes : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    // Not FileNotFoundException for a lost file: a mod takes that for a file its package never had.
    private IOException Lost(string path, string why) => new($"{path} of the mod package {Path.GetFileName(_source)} {why} " +
        $"in {_unpacked}. " + (_retired ? "This version of the mod is not loaded any more."
            : "The package file does not give it either (updated or removed). Restart the game or the server: Kiln unpacks the package again."));

    /// <summary>A stream over the bytes in memory. It holds them: <see cref="ReadFrom"/> frees them after the last one.</summary>
    private sealed class EntryStream : UnmanagedMemoryStream
    {
        private PackageMemory? _held;

        public EntryStream(PackageMemory bytes, long offset, long length) : base(bytes, offset, length)
        {
            var added = false;
            bytes.DangerousAddRef(ref added);
            _held = bytes;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Interlocked.Exchange(ref _held, null)?.DangerousRelease();
        }

        ~EntryStream() => Dispose(false);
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
        // On several cores: each entry, then the whole file's SHA-256 and each block's (Holds). The error is that of the
        // first bad entry in the archive's order.
        var entries = _entries.ToArray();
        var length = (long)_bytes.Length;
        var sizes = new long[entries.Length];
        var blocks = new byte[(int)((length + Block - 1) / Block)][];
        var whole = entries.Length + blocks.Length;
        OnCores.For(whole + 1, i => i < entries.Length ? entries[i].Value.Size : i < whole ? Block : long.MaxValue, i =>
        {
            if (i < entries.Length) sizes[i] = Check(entries[i].Key, entries[i].Value);
            else if (i == whole) Hash = Convert.ToHexStringLower(SHA256.HashData(_bytes.Span));
            else
            {
                var at = (i - entries.Length) * (long)Block;
                blocks[i - entries.Length] = SHA256.HashData(_bytes.Span.Slice((int)at, (int)Math.Min(Block, length - at)));
            }
        });
        _blocks = blocks;
        actualTotal += sizes.Sum();
        if (actualTotal != declaredTotal) throw Bad("total size mismatch");
        if (!Exists(Manifest.FileName)) throw Bad("missing root " + Manifest.FileName);
    }

    /// <summary>Reads one entry to its end: its size and CRC are the archive's, and its SHA-256 is kept. Its size.</summary>
    private long Check(string name, Entry e)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            var unpacked = e.Size;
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
                checksum = Crc32(checksum, buffer.AsSpan(0, read));
            }
            if (actual != unpacked) throw Bad("expanded size differs from declared size: " + name);
            if (~checksum != e.Crc) throw Bad("CRC mismatch: " + name);
            e.Digest = digest.GetHashAndReset();
            return actual;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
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

    // CRC-32 eight bytes a round (slicing-by-8): a byte at a time it was a large part of reading a large package.
    private static readonly uint[] CrcTable = MakeCrcTable();
    private static uint[] MakeCrcTable()
    {
        var table = new uint[8 * 256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (uint)i;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }
        for (var i = 256; i < table.Length; i++) table[i] = (table[i - 256] >> 8) ^ table[table[i - 256] & 255];
        return table;
    }

    /// <summary>The CRC-32 of <paramref name="data"/> after <paramref name="crc"/> (no inversion before or after).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        var table = CrcTable;
        for (; data.Length >= 8; data = data[8..])
        {
            var low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            var high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = table[0x700 + (int)(low & 255)] ^ table[0x600 + (int)((low >> 8) & 255)] ^
                table[0x500 + (int)((low >> 16) & 255)] ^ table[0x400 + (int)(low >> 24)] ^
                table[0x300 + (int)(high & 255)] ^ table[0x200 + (int)((high >> 8) & 255)] ^
                table[0x100 + (int)((high >> 16) & 255)] ^ table[(int)(high >> 24)];
        }
        foreach (var b in data) crc = table[(int)((crc ^ b) & 255)] ^ (crc >> 8);
        return crc;
    }
}
