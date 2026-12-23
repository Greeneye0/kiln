// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Alone: these measure the managed heap of the whole process.</summary>
[CollectionDefinition("package memory", DisableParallelization = true)]
public sealed class PackageMemoryCollection;

[Collection("package memory")]
public sealed class PackageMemoryTests : ModsFixture
{
    private const int Large = 64 * 1024 * 1024;

    private string LargePackage()
    {
        var path = Path.Combine(ModsDir, "large.kiln");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var manifest = new StreamWriter(archive.CreateEntry("kiln.mod.json").Open()))
            manifest.Write("""{"id":"large","version":"1.0.0","apiVersion":"0.2","side":"both"}""");
        using var big = archive.CreateEntry("assets/big.bin", CompressionLevel.NoCompression).Open();
        var random = new Random(1);
        var chunk = new byte[64 * 1024];
        for (var written = 0; written < Large; written += chunk.Length)
        {
            random.NextBytes(chunk);
            big.Write(chunk);
        }
        return path;
    }

    [Fact]
    public void A_large_package_stays_off_the_managed_heap()
    {
        var path = LargePackage();
        var heap = GC.GetTotalMemory(forceFullCollection: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var package = ModPackage.Read(path);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        heap = GC.GetTotalMemory(forceFullCollection: true) - heap;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"package {new FileInfo(path).Length / 1048576.0:F1} MB: managed heap +{heap / 1048576.0:F2} MB, allocated {allocated / 1048576.0:F2} MB");
        Assert.True(heap < 4 * 1024 * 1024, $"the managed heap grew by {heap / 1048576.0:F2} MB");
        // no second full copy on the way either
        Assert.True(allocated < 8 * 1024 * 1024, $"reading allocated {allocated / 1048576.0:F2} MB");
        GC.KeepAlive(package);
    }

    private static readonly string Long = string.Concat(Enumerable.Repeat("a line that deflates well\n", 400));

    private string Small(string value = "one")
    {
        var path = Path.Combine(ModsDir, "small.kiln");
        File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string text, CompressionLevel level)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name, level).Open());
            writer.Write(text);
        }
        Add("kiln.mod.json", """{"id":"small","version":"1.0.0","apiVersion":"0.2","side":"both"}""", CompressionLevel.Optimal);
        Add("stored.txt", value, CompressionLevel.NoCompression);
        Add("deflated.txt", value + Long, CompressionLevel.Optimal);
        Add("empty.bin", "", CompressionLevel.NoCompression);
        Add("empty-too.bin", "", CompressionLevel.Optimal);
        return path;
    }

    [Fact]
    public void Stored_deflated_and_empty_entries_read_as_written()
    {
        var package = ModPackage.Read(Small());
        Assert.Equal("one", package.ReadText("stored.txt"));
        Assert.Equal("one" + Long, package.ReadText("deflated.txt"));
        Assert.Equal("one"u8.ToArray(), package.ReadBytes("stored.txt"));
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("one" + Long), package.ReadBytes("deflated.txt"));
        Assert.Empty(package.ReadBytes("empty.bin"));
        Assert.Empty(package.ReadBytes("empty-too.bin"));
        Assert.Equal("", package.ReadText("empty.bin"));
        using var stored = package.Open("stored.txt");
        Assert.False(stored.CanWrite);
        Assert.Throws<NotSupportedException>(() => stored.WriteByte(0));
        Assert.Equal(3, stored.Length);
        stored.Position = 1;
        Assert.Equal((int)'n', stored.ReadByte());
        using var copy = new MemoryStream();
        using (var deflated = package.Open("deflated.txt")) deflated.CopyTo(copy);
        Assert.Equal(package.ReadBytes("deflated.txt"), copy.ToArray());
    }

    [Fact]
    public void A_stream_reads_its_own_bytes_after_the_package_was_replaced_and_collected()
    {
        var memory = ReadAcrossAReplacement(Small());
        for (var i = 0; i < 10 && memory.IsAlive; i++) Collect();
        Assert.False(memory.IsAlive);  // and once the streams are gone too, the finalizer has freed it
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference ReadAcrossAReplacement(string path)
    {
        var (stored, deflated, memory) = StreamsOfADroppedPackage(path);
        Small("two");
        Assert.Equal("two", ModPackage.Read(path).ReadText("stored.txt"));
        Collect();
        Assert.True(memory.IsAlive);
        Assert.False(((PackageMemory)memory.Target!).Freed);
        using (var reader = new StreamReader(stored)) Assert.Equal("one", reader.ReadToEnd());
        using (var reader = new StreamReader(deflated)) Assert.Equal("one" + Long, reader.ReadToEnd());
        return memory;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Stream Stored, Stream Deflated, WeakReference Memory) StreamsOfADroppedPackage(string path)
    {
        WeakReference? memory = null;
        using var input = File.OpenRead(path);
        // tracked through finalization: dead only when the finalizer has run
        var package = ModPackage.Read(input, null, m => memory = new WeakReference(m, trackResurrection: true));
        return (package.Open("stored.txt"), package.Open("deflated.txt"), memory!);
    }

    [Fact]
    public void The_file_can_be_replaced_and_deleted_right_after_Read()
    {
        var path = Small();
        var package = ModPackage.Read(path);
        if (OperatingSystem.IsLinux())
        {
            // neither open nor mapped
            Assert.DoesNotContain(path, File.ReadAllText("/proc/self/maps"));
            Assert.DoesNotContain(Directory.GetFiles("/proc/self/fd"), fd => new FileInfo(fd).LinkTarget == path);
        }
        File.WriteAllBytes(path, [1, 2, 3]);
        File.Delete(path);
        Assert.Equal("one", package.ReadText("stored.txt"));
    }

    [Fact]
    public void The_same_bytes_keep_the_previous_snapshot_and_other_bytes_of_the_same_size_do_not()
    {
        var path = Small();
        var first = ModPackage.Read(path);
        Assert.Same(first, ModPackage.Read(path, first));
        var bytes = File.ReadAllBytes(path);
        Small("two");
        Assert.Equal(bytes.Length, new FileInfo(path).Length);
        var next = ModPackage.Read(path, first);
        Assert.NotSame(first, next);
        Assert.Equal("two", next.ReadText("stored.txt"));
    }

    [Theory]
    [InlineData("broke off")]
    [InlineData("grew")]
    [InlineData("read error")]
    [InlineData("damaged")]
    public void A_read_that_fails_leaves_no_native_memory(string how)
    {
        var bytes = File.ReadAllBytes(Small());
        if (how == "damaged") bytes[bytes.AsSpan().IndexOf("one"u8)] ^= 1;  // the stored entry: its CRC no longer holds
        using Stream input = how switch
        {
            "broke off" => new Torn(bytes, claimed: bytes.Length + 10),
            "grew" => new Torn(bytes, claimed: bytes.Length - 1),
            "read error" => new Torn(bytes, claimed: bytes.Length, failAt: bytes.Length / 2),
            _ => new Torn(bytes, claimed: bytes.Length),
        };
        PackageMemory? memory = null;
        var error = Record.Exception(() => ModPackage.Read(input, null, m => memory = m));
        switch (how)
        {
            case "broke off": Assert.IsType<EndOfStreamException>(error); break;
            case "grew": Assert.Equal("invalid .kiln zip: package changed while reading", Assert.IsType<InvalidDataException>(error).Message); break;
            case "read error": Assert.Equal("read failed", Assert.IsType<IOException>(error).Message); break;
            default: Assert.Equal("invalid .kiln zip: CRC mismatch: stored.txt", Assert.IsType<InvalidDataException>(error).Message); break;
        }
        Assert.True(memory!.Freed);
    }

    [Fact]
    public void An_empty_file_is_refused_as_before()
    {
        var path = Path.Combine(ModsDir, "none.kiln");
        File.WriteAllBytes(path, []);
        Assert.Equal("invalid .kiln zip: missing end record", Assert.Throws<InvalidDataException>(() => ModPackage.Read(path)).Message);
    }

    [Fact]
    public void Two_threads_read_different_entries()
    {
        var package = ModPackage.Read(Small());
        var names = new[] { "stored.txt", "deflated.txt" };
        var expected = names.Select(package.ReadBytes).ToArray();
        var wrong = 0;
        var threads = names.Select((name, i) => new Thread(() =>
        {
            for (var round = 0; round < 500; round++)
                if (!package.ReadBytes(name).AsSpan().SequenceEqual(expected[i])) Interlocked.Increment(ref wrong);
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        Assert.Equal(0, wrong);
    }

    /// <summary>A file as it looks while someone writes it: claims one length, holds another, or fails partway.</summary>
    private sealed class Torn(byte[] data, long claimed, long failAt = long.MaxValue) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => claimed;
        public override long Position { get => _at; set => _at = (int)value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= failAt) throw new IOException("read failed");
            var n = (int)Math.Min(Math.Min(count, data.Length - _at), failAt - _at);
            data.AsSpan(_at, n).CopyTo(buffer.AsSpan(offset));
            _at += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
