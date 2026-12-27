// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class PackageRecoveryTests : ModsFixture
{
    private string Pack(string version = "1.0.0")
    {
        var path = Path.Combine(ModsDir, "mod.kiln");
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
            writer.Write($$"""{"id":"packed","version":"{{version}}","apiVersion":"0.2","side":"both"}""");
        using var entry = new StreamWriter(zip.CreateEntry("item.txt").Open());
        entry.Write(version);
        return path;
    }

    [Fact]
    public void Recovering_the_previous_version_does_not_confirm_a_staged_update()
    {
        var path = Pack();
        using (var manager = NewManager(new FakeHost())) manager.LoadAll();
        File.WriteAllText(path, "incomplete");
        var staged = Path.Combine(Root, "staged");
        var pending = Path.Combine(Directory.CreateDirectory(Path.Combine(staged, "probation")).FullName, "mod.mod.kiln.json");
        File.WriteAllText(pending, """{"state":"pending","unit":"mod.mod.kiln"}""");
        var host = new FakeHost();
        using var next = NewManager(host, new ModManagerOptions
        {
            KilnVersion = host.Version, HasFeature = host.HasFeature, Probation = new StagedProbation(staged, ModsDir, host.Log)
        });
        next.LoadAll();
        Assert.Equal("1.0.0", Assert.Single(next.Mods).Manifest.Version);
        Assert.True(File.Exists(pending), host.Dump());
        Assert.Contains("failed", File.ReadAllText(pending));
    }

    [Fact]
    public void Warm_large_packages_reuse_validation_but_recheck_the_tree_and_same_time_replacements()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        var path = Pack();
        void Grow()
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
            using var entry = archive.CreateEntry("large", CompressionLevel.NoCompression).Open();
            entry.Write(new byte[ModPackage.Block + 1]);
        }
        Grow();
        var stamp = File.GetLastWriteTimeUtc(path);
        var whole = 0;
        ModPackage.TestLarge = ModPackage.Block;
        ModPackage.Taken = p => { if (p == path) whole++; };
        try
        {
            string Start(string version)
            {
                var host = new FakeHost();
                using var manager = NewManager(host);
                manager.PreparePackageFiles();
                manager.LoadAll();
                var mod = Assert.Single(manager.Mods);
                Assert.Equal(version, mod.Manifest.Version);
                return Path.Combine(mod.ModContext.Files.PhysicalDirectory, "large");
            }
            var item = Start("1.0.0");
            Assert.Equal(1, whole);
            var receipt = ModPackage.ReceiptPath(Path.Combine(Root, "state"), path, DataDir);
            var saved = ModPackage.Read(path, receipt: receipt);
            saved.ReadFrom(Path.GetDirectoryName(item)!);
            using (var buffer = new OnCores.Buffer())
            using (var file = File.OpenRead(item))
            {
                Assert.True(saved.Matches("large", file, buffer));
                Assert.Equal(0, file.Position); // unchanged identity, no payload read
            }
            var originalTime = File.GetLastWriteTimeUtc(item);
            File.SetAttributes(item, FileAttributes.Normal);
            using (var f = File.OpenWrite(item)) { f.Position = 200; f.WriteByte(7); }
            File.SetLastWriteTimeUtc(item, originalTime);
            File.SetAttributes(item, FileAttributes.ReadOnly);
            Start("1.0.0");
            using (var f = File.OpenRead(item)) { f.Position = 200; Assert.Equal(0, f.ReadByte()); }
            Assert.Equal(1, whole);
            Pack("1.0.1");
            Grow();
            File.SetLastWriteTimeUtc(path, stamp);
            Start("1.0.1");
            Assert.Equal(2, whole);
        }
        finally { ModPackage.TestLarge = null; ModPackage.Taken = null; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_bad_download_or_no_room_keeps_the_previous_files_across_restarts(bool corrupt)
    {
        var path = Pack();
        string root;
        using (var manager = NewManager(new FakeHost()))
        {
            manager.LoadAll();
            root = Assert.Single(manager.Mods).ModContext.Files.PhysicalDirectory;
        }
        var state = Path.Combine(DataDir, "packed", "state.json");
        File.WriteAllText(state, "mine");
        if (corrupt) File.WriteAllText(path, "incomplete");
        else Pack("1.0.1");
        var host = new FakeHost();
        using var next = NewManager(host);
        PackageSpace.TestSpace = (12, 4096);
        try
        {
            next.PreparePackageFiles();
            next.LoadAll();
            var files = Assert.Single(next.Mods).ModContext.Files;
            Assert.Equal(root, files.PhysicalDirectory);
            Assert.Equal("1.0.0", files.ReadText("item.txt"));
            Assert.Equal("mine", File.ReadAllText(state));
            var line = Assert.Single(host.Lines, l => l.Contains("using the previous version"));
            if (!corrupt) { Assert.Contains("needed", line); Assert.Contains("12 bytes free", line); }
            Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(root)!));
        }
        finally { PackageSpace.TestSpace = null; }
    }

    [Fact]
    public void No_room_for_a_first_install_writes_no_cache_and_other_mods_still_load()
    {
        Pack();
        WriteManifest("other", """{"id":"other","version":"1.0.0","apiVersion":"0.2","side":"both"}""");
        var host = new FakeHost();
        using var mods = NewManager(host);
        PackageSpace.TestSpace = (12, 4096);
        try
        {
            mods.PreparePackageFiles();
            mods.LoadAll();
            Assert.Equal("other", Assert.Single(mods.Mods).Id);
            Assert.Single(host.Lines, l => l.Contains("12 bytes free"));
            Assert.False(Directory.Exists(Path.Combine(DataDir, "packed", ModPackageCache.Folder)));
        }
        finally { PackageSpace.TestSpace = null; }
    }

    [Fact]
    public void A_broken_download_never_promotes_a_modified_cache_or_a_missing_source()
    {
        var path = Pack();
        string root;
        using (var manager = NewManager(new FakeHost()))
        {
            manager.LoadAll();
            root = Assert.Single(manager.Mods).ModContext.Files.PhysicalDirectory;
        }
        File.Delete(path);
        using (var gone = NewManager(new FakeHost())) { gone.LoadAll(); Assert.Empty(gone.Mods); }
        var item = Path.Combine(root, "item.txt");
        File.SetAttributes(item, FileAttributes.Normal);
        File.WriteAllText(item, "2.0.0");
        File.SetAttributes(item, FileAttributes.ReadOnly);
        File.WriteAllText(path, "broken");
        using var next = NewManager(new FakeHost());
        next.LoadAll();
        Assert.Empty(next.Mods);
    }

    [Fact]
    public void A_failed_hot_update_leaves_the_live_mod_and_its_files()
    {
        Pack();
        var host = new FakeHost();
        using var manager = NewManager(host);
        manager.LoadAll();
        var old = Assert.Single(manager.Mods);
        Pack("1.0.1");
        PackageSpace.TestSpace = (12, 4096);
        try
        {
            var result = manager.ReloadCore("packed");
            Assert.False(result.Ok);
            Assert.Contains("12 bytes free", result.Message);
            Assert.Same(old, Assert.Single(manager.Mods));
            Assert.Equal("1.0.0", old.ModContext.Files.ReadText("item.txt"));
        }
        finally { PackageSpace.TestSpace = null; }
    }
}
