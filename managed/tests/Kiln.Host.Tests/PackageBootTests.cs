// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class PackageBootTests : ModsFixture
{
    private string Pack(string version)
    {
        var path = Path.Combine(ModsDir, "example.kiln");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName, CompressionLevel.NoCompression).Open()))
            writer.Write($$"""{"id":"example","version":"{{version}}","apiVersion":"0.2","side":"both"}""");
        using var output = zip.CreateEntry("asset", CompressionLevel.NoCompression).Open();
        var block = new byte[65536];
        for (int i = 0; i < 80; i++) output.Write(block);
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cook_space_counts_the_second_tree_and_the_launcher_entry_allowance(bool emptyCookedFolder)
    {
        var path = Pack("1.0.0");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.CreateEntry("assets/cook.json");
            if (emptyCookedFolder) zip.CreateEntry("assets/cooked/");
        }
        var package = ModPackage.Read(path);
        var root = Path.Combine(DataDir, "cache", package.Hash);
        long copies = 2 * package.Names.Sum(package.Size);
        long required = copies + copies / 20 + (256L << 20) + 4096L * package.Names.Count();
        PackageSpace.TestSpace = (emptyCookedFolder ? required - 1 : required, 4096);
        try
        {
            if (emptyCookedFolder)
            {
                var error = Assert.Throws<IOException>(() => ModPackageCache.Materialize(package, root).Dispose());
                Assert.Contains("needed", error.Message);
                Assert.False(Directory.Exists(root));
            }
            else ModPackageCache.Materialize(package, root).Dispose();
        }
        finally { PackageSpace.TestSpace = null; }
    }

    [Fact]
    public void The_boot_walk_uses_verified_file_stamps_but_not_after_an_edit()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        ModPackage.TestLarge = ModPackage.Block;
        try
        {
            var path = Pack("1.0.0");
            using var manager = NewManager(new FakeHost());
            manager.LoadAll();
            var root = Assert.Single(manager.Mods).ModContext.Files.PhysicalDirectory;
            BootInputs.ForgetDigests();
            var before = manager.ReadBootInputs(root);
            Assert.True(before.Cost.Hashed < before.Cost.Files);
            var file = Path.Combine(root, "asset");
            var time = File.GetLastWriteTimeUtc(file);
            File.SetAttributes(file, FileAttributes.Normal);
            using (var edit = File.OpenWrite(file)) edit.WriteByte(7);
            File.SetLastWriteTimeUtc(file, time);
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.Equal(["asset changed"], manager.ReadBootInputs(path).Differences(before));
        }
        finally { ModPackage.TestLarge = null; }
    }

    [Fact]
    public void A_large_JSON_input_already_counted_by_bytes_is_streamed()
    {
        var path = Path.Combine(ModsDir, "data.json");
        using (var file = File.Create(path)) file.SetLength(BootInputs.MaxParsed + 1);
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var inputs = BootInputs.Read(ModsDir);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Assert.True(allocated < BootInputs.MaxParsed / 2, $"allocated {allocated} bytes");
        using var stream = File.OpenRead(path);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)), inputs.Files["data.json"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_change_before_the_manifest_read_retries_then_uses_the_previous_tree_if_needed(bool fixedOnRetry)
    {
        var path = Pack("1.0.0");
        using (var old = NewManager(new FakeHost())) old.LoadAll();
        File.Delete(path);
        Pack("1.0.1");
        bool changed = false;
        ModPackage.Taken = p =>
        {
            if (path != p || changed) return;
            changed = true;
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer.SetLength(0);
        };
        ModPackage.Looked = p =>
        {
            if (!fixedOnRetry || path != p || !changed || new FileInfo(path).Length != 0) return;
            File.Delete(path);
            Pack("1.0.1");
        };
        try
        {
            var host = new FakeHost();
            using var next = NewManager(host);
            next.PreparePackageFiles();
            next.LoadAll();
            Assert.True(changed);
            Assert.Equal(fixedOnRetry ? "1.0.1" : "1.0.0", Assert.Single(next.Mods).Manifest.Version);
            Assert.Equal(fixedOnRetry ? 0 : 1, host.Lines.Count(l => l.Contains("using the previous version")));
        }
        finally { ModPackage.Looked = null; ModPackage.Taken = null; }
    }
}
