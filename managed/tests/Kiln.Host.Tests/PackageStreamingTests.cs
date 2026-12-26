// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

[Collection("package memory")]
public sealed class PackageStreamingTests : ModsFixture
{
    private string Make(byte value = 1)
    {
        var path = Path.Combine(Root, $"{value}.kiln");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var entry = zip.CreateEntry(Manifest.FileName).Open()) entry.Write("{}"u8);
        using var payload = zip.CreateEntry("asset", CompressionLevel.NoCompression).Open();
        var block = new byte[65536];
        block[^1] = value;
        for (int i = 0; i < 160; ++i) payload.Write(block);
        return path;
    }

    [Fact]
    public void A_large_snapshot_keeps_only_the_file_and_checks_every_byte_it_unpacks()
    {
        var path = Make();
        var package = ModPackage.Read(path);
        Assert.InRange(package.HeldBytes, 0, ModPackage.Block);
        using var held = package.Open("asset");
        var next = Make(2);
        // Same rename sequence as KilnReplaceFile on Windows when the old handle is still open.
        File.Move(path, path + ".old");
        File.Move(next, path);
        File.Delete(path + ".old");
        held.Position = 65535;
        Assert.Equal(1, held.ReadByte());
        var root = Path.Combine(DataDir, "cache", package.Hash);
        using var lease = ModPackageCache.Materialize(package, root);
        package.ReadFrom(root);
        Assert.Equal(1, package.ReadBytes("asset")[^1]);
        Assert.Equal(2, ModPackage.Read(path).ReadBytes("asset")[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_in_place_edit_or_short_read_never_publishes_a_mixed_tree(bool cut)
    {
        var path = Make();
        var package = ModPackage.Read(path);
        using (var edit = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            if (cut) edit.SetLength(ModPackage.Block);
            else { edit.Position = ModPackage.Block; edit.WriteByte(7); }
        }
        var root = Path.Combine(DataDir, "cache", package.Hash);
        var error = Assert.Throws<IOException>(() => ModPackageCache.Materialize(package, root).Dispose());
        Assert.Contains("package changed while reading", error.Message);
        Assert.False(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(root)!));
    }

    [Fact]
    public void The_directory_and_local_header_can_follow_four_GiB()
    {
        using var input = new Padded();
        using (var zip = new ZipArchive(input, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry(Manifest.FileName).Open()) entry.Write("{}"u8);
        input.Position = 0;
        var package = ModPackage.Read(input, null);
        Assert.Equal("{}", package.ReadText(Manifest.FileName));
        Assert.True(input.Largest <= ModPackage.Block);
    }

    // ZIP64 with a long self-extracting prefix. No disk space and only the end is kept.
    private sealed class Padded : Stream
    {
        private const long Prefix = (1L << 32) + 123;
        private readonly MemoryStream _tail = new();
        public int Largest { get; private set; }
        public override long Position { get; set; } = Prefix;
        public override long Length => Prefix + _tail.Length;
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override void Flush() { }
        public override long Seek(long n, SeekOrigin origin) => Position = n + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.End ? Length : Position);
        public override void SetLength(long value) => _tail.SetLength(value - Prefix);
        public override void Write(byte[] bytes, int start, int count)
        {
            _tail.Position = Position - Prefix;
            _tail.Write(bytes, start, count);
            Position += count;
        }
        public override int Read(byte[] bytes, int start, int count) => Read(bytes.AsSpan(start, count));
        public override int Read(Span<byte> bytes)
        {
            Largest = Math.Max(Largest, bytes.Length);
            int n;
            if (Position < Prefix)
            {
                n = (int)Math.Min(bytes.Length, Prefix - Position);
                bytes[..n].Clear();
            }
            else { _tail.Position = Position - Prefix; n = _tail.Read(bytes); }
            Position += n;
            return n;
        }
    }
}
