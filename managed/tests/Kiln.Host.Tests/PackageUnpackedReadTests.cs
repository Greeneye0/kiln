// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>A package's bytes go once it is unpacked: everything reads the unpacked files. One that is not what the package
/// held is read from the package's own file, or is an error that names it when that is gone too: never other data.</summary>
public sealed class PackageUnpackedReadTests : ModsFixture
{
    private const int Big = 2 * 1024 * 1024;  // over the size whose digest is checked at each open
    private static readonly string Text = string.Concat(Enumerable.Repeat("a line that deflates well\n", 400));

    private string Package => Path.Combine(ModsDir, "hello.kiln");

    /// <summary>Hello with a second DLL it loads late, a small text, a small stored file and a big one.</summary>
    private string Pack(string value = "one", string version = "1.0.0")
    {
        var folder = Install("Hello", "_staging");
        File.Copy(Path.Combine(SampleOutput("SampleLib"), "SampleLib.dll"), Path.Combine(folder, "SampleLib.dll"));
        var manifest = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["version"] = version;
        File.WriteAllText(manifest, json.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        File.WriteAllText(Path.Combine(folder, "data", "small.txt"), value);
        File.WriteAllText(Path.Combine(folder, "data", "text.txt"), value + Text);
        File.WriteAllBytes(Path.Combine(folder, "data", "big.bin"), Enumerable.Repeat((byte)value[0], Big).ToArray());
        var staged = Path.Combine(Root, "next.kiln");
        ZipFile.CreateFromDirectory(folder, staged);
        Directory.Delete(folder, true);
        File.Move(staged, Package, true);
        return Package;
    }

    private static string HashOf(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private string Unpacked(string hash) => Path.Combine(DataDir, "hello", ModPackageCache.Folder, hash);

    private static void Change(string file, byte[] bytes)
    {
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllBytes(file, bytes);
    }

    private static string Refused(Action read) => Assert.Throws<IOException>(read).Message;

    private (ModManager Mods, FakeHost Host, ModFiles Files, string Root) Load()
    {
        var hash = HashOf(Package);
        var host = new FakeHost();
        var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello") ?? throw new InvalidOperationException(host.Dump());
        Assert.Equal(hash, mod.PackageHash);
        return (mods, host, mod.ModContext.Files, Unpacked(hash));
    }

    /// <summary>The package's own file is away (removed, or a drive that is gone) while <paramref name="then"/> runs.</summary>
    private void WithoutPackage(Action then)
    {
        var aside = Path.Combine(Root, "aside.kiln");
        File.Move(Package, aside);
        try { then(); }
        finally { File.Move(aside, Package); }
    }

    [Fact]
    public void A_changed_small_file_is_read_from_the_package_or_an_error_that_names_it()
    {
        Pack();
        var (mods, host, files, root) = Load();
        using var disposing = mods;
        Assert.Equal("one", files.ReadText("data/small.txt"));
        Change(Path.Combine(root, "data", "small.txt"), "two"u8.ToArray());  // the same size
        WithoutPackage(() =>
        {
            Assert.Contains("data/small.txt", Refused(() => files.Open("data/small.txt").Dispose()));
            Assert.Contains("data/small.txt", Refused(() => files.ReadAllBytes("data/small.txt")));
            Assert.Equal("one" + Text, files.ReadText("data/text.txt"));  // the others read on
        });
        Assert.False(host.Has("read from the package itself"), host.Dump());
        Assert.Equal("one", files.ReadText("data/small.txt"));
        Assert.True(host.Has("data/small.txt of the mod package hello.kiln is not what the package holds"), host.Dump());
    }

    [Fact]
    public void A_big_file_of_another_size_is_read_from_the_package_or_an_error_that_names_it()
    {
        Pack();
        var (mods, _, files, root) = Load();
        using var disposing = mods;
        var big = Path.Combine(root, "data", "big.bin");
        Assert.Equal(Big, files.ReadAllBytes("data/big.bin").Length);
        foreach (var size in new[] { Big - 1, Big + 1 })
        {
            Change(big, new byte[size]);
            WithoutPackage(() => Assert.Contains("data/big.bin", Refused(() => files.Open("data/big.bin").Dispose())));
            Assert.Equal(Enumerable.Repeat((byte)'o', Big), files.ReadAllBytes("data/big.bin"));
        }
    }

    [Fact]
    public void A_changed_dll_is_never_loaded_late()
    {
        Pack();
        var (mods, _, _, root) = Load();
        using var disposing = mods;
        var dll = Path.Combine(root, "SampleLib.dll");
        var bytes = File.ReadAllBytes(dll);
        Change(dll, new byte[bytes.Length]);  // the same size, and no DLL
        var context = mods.Find("hello")!.Context;
        WithoutPackage(() => Assert.Contains("SampleLib.dll", Refused(() => context.LoadOwn("SampleLib"))));
        Assert.Equal("SampleLib", context.LoadOwn("SampleLib")!.GetName().Name);  // the package's own
    }

    /// <summary>A virus scanner or a cleaner has the file for a while.</summary>
    [Fact]
    public void A_locked_file_is_read_from_the_package()
    {
        Pack();
        var (mods, _, files, root) = Load();
        using var disposing = mods;
        using (new FileStream(Path.Combine(root, "data", "text.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal("one" + Text, files.ReadText("data/text.txt"));
            WithoutPackage(() => Assert.Contains("cannot be read", Refused(() => files.Open("data/text.txt").Dispose())));
        }
        WithoutPackage(() => Assert.Equal("one" + Text, files.ReadText("data/text.txt")));
    }

    /// <summary>The folder is damaged and the player updated the mod: the file at the package's place is another one.</summary>
    [Fact]
    public void Another_version_of_the_package_never_answers_for_a_lost_file()
    {
        Pack();
        var (mods, _, files, root) = Load();
        using var disposing = mods;
        ModPackageCache.Delete(root);
        var whole = File.ReadAllBytes(Package);
        Assert.Equal("one", files.ReadText("data/small.txt"));
        Pack("two", "1.1.0");
        Assert.Contains("data/small.txt", Refused(() => files.ReadAllBytes("data/small.txt")));
        // another file of the same length, whose bytes at that place differ, or are no zip at all
        var other = (byte[])whole.Clone();
        for (var at = 0; at < other.Length; at++) other[at] ^= 0x55;
        File.WriteAllBytes(Package, other);
        foreach (var name in new[] { "data/small.txt", "data/text.txt", "data/big.bin", "SampleLib.dll" })
            Assert.Contains(name, Refused(() => files.ReadAllBytes(name)));
        File.WriteAllBytes(Package, whole);
        Assert.Equal("one" + Text, files.ReadText("data/text.txt"));
    }

    [Fact]
    public void A_dll_loads_late_from_the_unpacked_files()
    {
        Pack();
        var (mods, _, _, _) = Load();
        using var disposing = mods;
        Assert.Equal("SampleLib", mods.Find("hello")!.Context.LoadOwn("SampleLib")!.GetName().Name);
    }

    [Fact]
    public void A_cleared_folder_is_read_from_the_package_and_the_next_start_unpacks_again()
    {
        Pack();
        var (mods, host, files, root) = Load();
        ModPackageCache.Delete(root);
        Assert.True(files.Exists("data/small.txt"));  // the package's own list, as before
        WithoutPackage(() =>
        {
            var lost = Refused(() => files.ReadAllBytes("data/small.txt"));
            Assert.Contains("data/small.txt", lost);
            Assert.Contains("missing", lost);
            Refused(() => files.Open("data/big.bin").Dispose());
            Refused(() => mods.Find("hello")!.Context.LoadOwn("SampleLib"));
        });
        Assert.Equal("one", files.ReadText("data/small.txt"));
        Assert.Equal(Enumerable.Repeat((byte)'o', Big), files.ReadAllBytes("data/big.bin"));
        Assert.Single(host.Lines, l => l.Contains("read from the package itself"));  // not said for every file
        Assert.Equal("SampleLib", mods.Find("hello")!.Context.LoadOwn("SampleLib")!.GetName().Name);
        Assert.True(mods.ReloadCore("hello").Ok, host.Dump());
        mods.Dispose();

        var (again, _, fresh, _) = Load();
        using var disposing = again;
        Assert.True(File.Exists(Path.Combine(root, "data", "small.txt")));
        Assert.Equal("one", fresh.ReadText("data/small.txt"));
    }

    [Fact]
    public void An_update_while_playing_leaves_the_running_version_its_files()
    {
        Pack();
        var (mods, host, files, root) = Load();
        using var disposing = mods;
        Pack("two", "1.1.0");  // the player updates the mod
        Assert.Equal("one", files.ReadText("data/small.txt"));
        Assert.Equal((byte)'o', files.ReadAllBytes("data/big.bin")[0]);
        var result = mods.ReloadCore("hello");
        Assert.True(result.Ok, result.Message + "\n" + host.Dump());
        Assert.Equal("two", mods.Find("hello")!.ModContext.Files.ReadText("data/small.txt"));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_file_held_open_over_a_reload_never_reads_other_data()
    {
        Pack();
        var (mods, host, files, root) = Load();
        var held = files.Open("data/big.bin");
        Assert.Equal((byte)'o', held.ReadByte());
        Pack("two", "1.1.0");
        var result = mods.ReloadCore("hello");
        Assert.True(result.Ok, result.Message + "\n" + host.Dump());
        var rest = new MemoryStream();
        held.CopyTo(rest);
        Assert.Equal(Big - 1, rest.Length);
        Assert.All(rest.ToArray(), b => Assert.Equal((byte)'o', b));
        // Windows refuses to delete an open file: said once, and the next start deletes the folder
        if (OperatingSystem.IsWindows())
        {
            Assert.True(Directory.Exists(root));
            Assert.True(host.Has("old content could not be removed"), host.Dump());
        }
        held.Dispose();
        mods.Dispose();
        var (again, _, _, _) = Load();
        using var disposing = again;
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_reload_of_the_same_package_reads_the_unpacked_files()
    {
        Pack();
        var (mods, host, _, root) = Load();
        using var disposing = mods;
        var result = mods.ReloadCore("hello");
        Assert.True(result.Ok, result.Message + "\n" + host.Dump());
        var mod = mods.Find("hello")!;
        Assert.Equal(HashOf(Package), mod.PackageHash);
        Assert.Equal("one", mod.ModContext.Files.ReadText("data/small.txt"));
        // with its DLL lost there the reload takes the package's own
        var dll = Path.Combine(root, "Hello.dll");
        Change(dll, new byte[new FileInfo(dll).Length]);
        result = mods.ReloadCore("hello");
        Assert.True(result.Ok, result.Message + "\n" + host.Dump());
        Assert.NotSame(mod, mods.Find("hello"));
    }

    // ---- the package itself ----

    private (ModPackage Package, PackageMemory Memory, string Root, IDisposable Lease) Unpack()
    {
        Pack();
        PackageMemory? memory = null;
        ModPackage package;
        using (var input = File.OpenRead(Package)) package = ModPackage.Read(input, null, m => memory = m);
        var root = Unpacked(package.Hash);
        return (package, memory!, root, ModPackageCache.Materialize(package, root));
    }

    [Fact]
    public void The_bytes_go_and_the_hash_and_every_entry_stay()
    {
        var (package, memory, root, lease) = Unpack();
        using var held = lease;
        var expected = package.Names.ToDictionary(n => n, package.ReadBytes);
        Assert.False(memory.Freed);
        Assert.Equal(memory.Length, package.HeldBytes);
        package.ReadFrom(root);
        Assert.True(memory.Freed);
        Assert.True(package.Released);
        // the memory line counts this package's bytes no more
        Assert.Equal(0, package.HeldBytes);
        Assert.Equal(HashOf(Package), package.Hash);
        foreach (var (name, bytes) in expected)
        {
            Assert.Equal(bytes, package.ReadBytes(name));
            using var stream = package.Open(name);
            Assert.False(stream.CanWrite);
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        using (var input = File.OpenRead(Package)) Assert.Same(package, ModPackage.Read(input, package));
        // read whole, a big file is checked by its digest too
        Change(Path.Combine(root, "data", "big.bin"), new byte[Big]);
        Assert.Equal(expected["data/big.bin"], package.ReadBytes("data/big.bin"));
    }

    [Fact]
    public void Streams_opened_before_keep_the_bytes_until_they_close()
    {
        var (package, memory, root, lease) = Unpack();
        using var held = lease;
        var stored = package.Open("data/small.txt");
        var deflated = package.Open("data/text.txt");
        package.ReadFrom(root);
        Assert.False(memory.Freed);
        using (var reader = new StreamReader(stored)) Assert.Equal("one", reader.ReadToEnd());
        Assert.False(memory.Freed);
        using (var reader = new StreamReader(deflated)) Assert.Equal("one" + Text, reader.ReadToEnd());
        Assert.True(memory.Freed);
    }

    [Fact]
    public void A_lost_folder_is_unpacked_again_from_the_same_file_only()
    {
        var (package, _, root, lease) = Unpack();
        package.ReadFrom(root);
        lease.Dispose();
        ModPackageCache.Delete(root);
        using (ModPackageCache.Materialize(package, root))
            Assert.Equal("one", Encoding.UTF8.GetString(package.ReadBytes("data/small.txt")));
        ModPackageCache.Delete(root);
        Pack("two", "1.1.0");  // the file holds another version now
        Assert.Contains("hello.kiln", Refused(() => ModPackageCache.Materialize(package, root).Dispose()));
        Assert.False(Directory.Exists(root));
    }
}
