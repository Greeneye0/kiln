// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class PackageCompressedTests : ModsFixture
{
    [Fact]
    public void A_small_archive_with_a_large_expanded_entry_checks_all_compressed_bytes_but_skips_reinflation()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        var source = Path.Combine(ModsDir, "compressed.kiln");
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName, CompressionLevel.NoCompression).Open()))
                writer.Write("""{"id":"compressed","version":"1.0.0","apiVersion":"0.2","side":"both"}""");
            using var output = zip.CreateEntry("asset", CompressionLevel.Optimal).Open();
            var block = new byte[65536];
            for (int i = 0; i < 80; i++) output.Write(block);
        }
        Assert.True(new FileInfo(source).Length < ModPackage.Block);
        ModPackage.TestLarge = ModPackage.Block;
        int checkedWhole = 0;
        ModPackage.Taken = p => { if (p == source) checkedWhole++; };
        try
        {
            using (var first = NewManager(new FakeHost())) first.LoadAll();
            var baseline = checkedWhole;
            var receipt = ModPackage.ReceiptPath(Path.Combine(Root, "state"), source, DataDir);
            var saved = ModPackage.Read(source, receipt: receipt);
            var folder = Path.Combine(DataDir, "compressed", ModPackageCache.Folder, saved.Hash);
            saved.ReadFrom(folder);
            using var buffer = new OnCores.Buffer();
            using var file = File.OpenRead(Path.Combine(folder, "asset"));
            Assert.True(saved.Matches("asset", file, buffer));
            Assert.Equal(0, file.Position);
            Assert.Equal(baseline, checkedWhole);
            using (var edit = File.OpenWrite(source)) { edit.Position = 56; edit.WriteByte(255); }
            Assert.Throws<InvalidDataException>(() => ModPackage.Read(source, receipt: receipt));
        }
        finally { ModPackage.TestLarge = null; ModPackage.Taken = null; }
    }
}
