// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>A start lists the mods many times over. Each step of it looks at a package's file once, and a package replaced
/// between two steps is still the one that loads.</summary>
public sealed class PackageStartReadsTests : ModsFixture
{
    private string Path_ => Path.Combine(ModsDir, "hello.kiln");

    /// <summary>Hello as a package, every entry stored: two versions of one length.</summary>
    private void Pack(string value, string version = "1.0.0")
    {
        var folder = Install("Hello", "_staging");
        var manifest = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["version"] = version;
        File.WriteAllText(manifest, json.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        File.WriteAllText(Path.Combine(folder, "data", "value.txt"), value);
        var staged = Path.Combine(Root, "staged.kiln");
        using (var zip = ZipFile.Open(staged, ZipArchiveMode.Create))
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                zip.CreateEntryFromFile(file, Path.GetRelativePath(folder, file).Replace('\\', '/'), CompressionLevel.NoCompression);
        Directory.Delete(folder, true);
        File.Move(staged, Path_, true);
    }

    private static void DrainPrepared()
    {
        if (PackageContentBootstrap.TakePrepared() is not { } prepared) return;
        foreach (var lease in prepared.Leases.Values) lease.Dispose();
    }

    private void Preflight() => PackageContentBootstrap.Prepare(new FakeHost(), ModsDir, DataDir, HostProfile.Legacy, pin: true);

    /// <summary>What Entry runs between the preflight and the first load.</summary>
    private static void BootSection(ModManager mods)
    {
        mods.PrepareGameplayHooks();
        mods.RegistryCandidates();
        mods.BootCandidates();
        mods.RegistryOrder();
    }

    private string Loaded(ModManager mods) => Assert.Single(mods.Mods).ModContext.Files.ReadText("data/value.txt");

    [Fact]
    public void A_start_looks_at_a_package_once_a_step()
    {
        Pack("one");
        var looks = 0;
        var path = Path_;
        ModPackage.Looked = p => { if (p == path) looks++; };
        try
        {
            Preflight();
            Assert.Equal(1, looks);
            using var mods = NewManager(new FakeHost());
            using (mods.ReadPackagesOnce()) BootSection(mods);
            Assert.Equal(2, looks);
            mods.LoadAll();
            Assert.Equal(4, looks);  // the lists before the load: one look; after the mods' code ran: one
            Assert.Equal("one", Loaded(mods));
        }
        finally { ModPackage.Looked = null; DrainPrepared(); }
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("boot")]
    public void A_package_replaced_by_one_of_the_same_length_between_two_steps_is_the_one_that_loads(string after)
    {
        Pack("one");
        var length = new FileInfo(Path_).Length;
        try
        {
            Preflight();
            void Replace() { Pack("two", "1.0.1"); Assert.Equal(length, new FileInfo(Path_).Length); }
            if (after == "preflight") Replace();
            using var mods = NewManager(new FakeHost());
            using (mods.ReadPackagesOnce()) BootSection(mods);
            if (after == "boot") Replace();
            mods.LoadAll();
            Assert.Equal("1.0.1", Assert.Single(mods.Mods).Manifest.Version);
            Assert.Equal("two", Loaded(mods));
        }
        finally { DrainPrepared(); }
    }

    [Fact]
    public void After_a_mods_code_ran_a_step_looks_at_the_file_again()
    {
        Pack("one");
        using var mods = NewManager(new FakeHost());
        using var step = mods.ReadPackagesOnce();
        Assert.Equal("1.0.0", Assert.Single(mods.RegistryOrder()).Version);
        Pack("two", "1.0.1");
        Assert.Equal("1.0.0", Assert.Single(mods.RegistryOrder()).Version);  // the same step, nobody's code between
        mods.ModCodeRan();
        Assert.Equal("1.0.1", Assert.Single(mods.RegistryOrder()).Version);
    }

    [Fact]
    public void A_later_look_keeps_the_snapshot_only_while_the_whole_file_is_the_same()
    {
        var path = Path.Combine(Root, "large.kiln");
        void Make(byte last)
        {
            File.Delete(path);
            var content = new byte[2 * ModPackage.Block + 4096];  // three blocks, not all of them full
            content[^1] = last;
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
                writer.Write("""{"id":"large","version":"1.0.0","apiVersion":"0.2"}""");
            using var entry = zip.CreateEntry("big.bin", CompressionLevel.NoCompression).Open();
            entry.Write(content);
        }
        Make(1);
        var first = ModPackage.Read(path);
        Assert.Same(first, ModPackage.Read(path, first));
        using (var copy = new MemoryStream(File.ReadAllBytes(path)))
            Assert.Same(first, ModPackage.Read(copy, first));
        var length = new FileInfo(path).Length;
        Make(2);
        Assert.Equal(length, new FileInfo(path).Length);
        var second = ModPackage.Read(path, first);
        Assert.NotSame(first, second);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.Equal(2, second.ReadBytes("big.bin")[^1]);

        // one byte in each block, the end cut off, and more behind it: none of them passes for the snapshot
        var good = File.ReadAllBytes(path);
        void Differs(byte[] now)
        {
            File.WriteAllBytes(path, now);
            Assert.Throws<InvalidDataException>(() => ModPackage.Read(path, second));
            using var copy = new MemoryStream(now);
            Assert.Throws<InvalidDataException>(() => ModPackage.Read(copy, second));
        }
        for (var block = 0; block < 3; block++)
        {
            var now = good.ToArray();
            now[block * ModPackage.Block + 2000] ^= 1;
            Differs(now);
        }
        Differs(good[..^1]);
        Differs(good[..(ModPackage.Block + 7)]);
        Differs([.. good, 0]);
        File.WriteAllBytes(path, good);
        Assert.Same(second, ModPackage.Read(path, second));

        // and an unpacked file of several pieces, changed in the middle, is unpacked again
        var root = Path.Combine(DataDir, ModPackageCache.Folder, second.Hash);
        using (ModPackageCache.Materialize(second, root)) { }
        var file = Path.Combine(root, "big.bin");
        File.SetAttributes(file, FileAttributes.Normal);
        using (var stream = File.OpenWrite(file)) { stream.Position = ModPackage.Block + 5; stream.WriteByte(9); }
        File.SetAttributes(file, FileAttributes.ReadOnly);
        using (ModPackageCache.Materialize(second, root)) { }
        Assert.Equal(second.ReadBytes("big.bin"), File.ReadAllBytes(file));
    }

    // Each look still opens the file (a mod's code runs in between); reading it whole and checking it is the slow part, and
    // it happens on the game's thread.
    [Theory]
    [InlineData(true)]   // the file watcher saw the new package
    [InlineData(false)]  // the reload was asked for
    public void A_reload_reads_the_new_package_whole_only_once(bool watched)
    {
        Pack("one");
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        Assert.Equal("one", Loaded(mods));
        int whole = 0, looks = 0;
        var path = Path_;
        ModPackage.Taken = p => { if (p == path) whole++; };
        ModPackage.Looked = p => { if (p == path) looks++; };
        try
        {
            Pack("two", "1.0.1");
            if (watched) Run(mods, () => mods.Find("hello")?.Manifest.Version == "1.0.1", max: 1000, sleepMs: 5);
            else Assert.True(mods.Reload("hello", out var error), error);
            Assert.Equal("two", Loaded(mods));
            Assert.Equal(1, whole);
            Assert.True(looks > 1, $"{looks} look(s): a list of the reload took the first one's word");
        }
        finally { ModPackage.Taken = ModPackage.Looked = null; }
    }

    [Fact]
    public void Jobs_run_once_each_a_loop_in_a_loop_too_and_the_lowest_error_comes_out()
    {
        var ran = new int[20 * 50];
        OnCores.For(20, _ => 1, i => OnCores.For(50, _ => 1, j => Interlocked.Increment(ref ran[i * 50 + j])));
        Assert.All(ran, n => Assert.Equal(1, n));
        for (var run = 0; run < 20; run++)
        {
            var seen = new int[200];
            // the biggest first: 150 fails before 41, and that before 40
            var error = Assert.Throws<InvalidDataException>(() => OnCores.For(200, i => (i + 1L) * 2 * OnCores.Piece, i =>
            {
                Interlocked.Increment(ref seen[i]);
                if (i is 40 or 41 or 150) throw new InvalidDataException($"{i}");
            }));
            Assert.Equal("40", error.Message);
            Assert.All(seen[..41], n => Assert.Equal(1, n));
        }
    }

    private sealed class WatchedFile(byte[] content, Action<int> reading) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            reading(1);
            Thread.Sleep(2);
            try { return base.Read(buffer, offset, count); }
            finally { reading(-1); }
        }
    }

    [Fact]
    public void Large_files_are_read_one_after_another_while_others_are_hashed()
    {
        var content = new byte[2 * OnCores.Piece + 1000];
        new Random(5).NextBytes(content);
        int now = 0, most = 0;
        void Reading(int n)
        {
            var at = Interlocked.Add(ref now, n);
            for (int seen; at > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, at, seen) != seen;) { }
        }
        OnCores.For(24, _ => content.Length, (_, buffer) =>
        {
            var (sha, length) = OnCores.Hash(new WatchedFile(content, Reading), buffer);
            Assert.Equal(content.Length, length);
            Assert.Equal(SHA256.HashData(content), sha);
        });
        Assert.Equal(1, most);
        using var own = new OnCores.Buffer();
        foreach (var length in new[] { 0, 1, 5000, OnCores.Piece - 1, OnCores.Piece, OnCores.Piece + 1 })
        {
            var (sha, read) = OnCores.Hash(new MemoryStream(content, 0, length), own);
            Assert.Equal(length, read);
            Assert.Equal(SHA256.HashData(content.AsSpan(0, length)), sha);
        }
    }

    [Fact]
    public void Of_two_damaged_entries_the_first_in_the_archive_is_named()
    {
        var path = Path.Combine(Root, "damaged.kiln");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] content)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(content);
            }
            Add(Manifest.FileName, """{"id":"damaged","version":"1.0.0","apiVersion":"0.2"}"""u8.ToArray());
            // the later one is the larger: it is checked first when the checks run beside each other
            Add("a.bin", [.. "first-damaged"u8, .. new byte[1000]]);
            Add("b.bin", [.. "later-damaged"u8, .. new byte[3_000_000]]);
            for (var i = 0; i < 40; i++) Add($"fine-{i}.bin", new byte[2000 + i]);
        }
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.AsSpan().IndexOf("first-damaged"u8)] ^= 1;
        bytes[bytes.AsSpan().IndexOf("later-damaged"u8)] ^= 1;
        File.WriteAllBytes(path, bytes);
        for (var run = 0; run < 20; run++)
            Assert.Equal("invalid .kiln zip: CRC mismatch: a.bin",
                Assert.Throws<InvalidDataException>(() => ModPackage.Read(path)).Message);
    }

    [Fact]
    public void The_crc_eight_bytes_a_round_is_the_crc_a_byte_at_a_time()
    {
        static uint Slow(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                crc ^= b;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
            }
            return crc;
        }
        var random = new Random(7);
        var data = new byte[4096];
        random.NextBytes(data);
        for (var length = 0; length < 40; length++)
            Assert.Equal(Slow(uint.MaxValue, data.AsSpan(3, length)), ModPackage.Crc32(uint.MaxValue, data.AsSpan(3, length)));
        Assert.Equal(Slow(123u, data), ModPackage.Crc32(123u, data));
        Assert.Equal(0xCBF43926u, ~ModPackage.Crc32(uint.MaxValue, "123456789"u8));
    }

    [Fact]
    public void Many_files_are_unpacked_and_one_damaged_among_them_is_still_found()
    {
        var path = Path.Combine(Root, "many.kiln");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
                writer.Write("""{"id":"many","version":"1.0.0","apiVersion":"0.2"}""");
            for (var i = 0; i < 200; i++)
            {
                using var entry = new StreamWriter(zip.CreateEntry($"data/{i % 7}/file-{i}.txt").Open());
                entry.Write(new string((char)('a' + i % 26), 100 + i * 37));
            }
        }
        var package = ModPackage.Read(path);
        var root = Path.Combine(DataDir, ModPackageCache.Folder, package.Hash);
        using (ModPackageCache.Materialize(package, root)) { }
        for (var i = 0; i < 200; i += 51)
        {
            var file = Path.Combine(root, "data", $"{i % 7}", $"file-{i}.txt");
            var held = File.ReadAllText(file);
            File.SetAttributes(file, FileAttributes.Normal);
            File.WriteAllText(file, held.ToUpperInvariant());  // the same size
            File.SetAttributes(file, FileAttributes.ReadOnly);
            using (ModPackageCache.Materialize(package, root)) { }
            Assert.Equal(held, File.ReadAllText(file));
        }
    }

    [Fact]
    public void A_mods_inputs_hashed_on_several_cores_are_the_same_inputs()
    {
        var folder = WriteManifest("inputs", """{"id":"inputs","version":"1.0.0","apiVersion":"0.2"}""");
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 300; i++)
        {
            var name = $"data/{i % 5}/file-{i}.bin";
            var content = new byte[10 + i * 101 % 7000];
            new Random(i).NextBytes(content);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
            File.WriteAllBytes(Path.Combine(folder, name), content);
            expected[name] = Convert.ToHexStringLower(SHA256.HashData(content));
        }
        var model = new byte[OnCores.Piece + 77];  // more than one piece
        new Random(9).NextBytes(model);
        File.WriteAllBytes(Path.Combine(folder, "model.bin"), model);
        expected["model.bin"] = Convert.ToHexStringLower(SHA256.HashData(model));
        for (var i = 0; i < 3; i++)  // large ones are parsed one at a time
        {
            var list = "[" + string.Join(",", Enumerable.Range(i, 60_000)) + "]";
            File.WriteAllText(Path.Combine(folder, $"list-{i}.json"), list.Replace(",", ", "));
            expected[$"list-{i}.json"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("json:" + list)));
        }
        BootInputs.ForgetDigests();
        var read = BootInputs.Read(folder);
        Assert.Null(read.Error);
        Assert.Equal(305, read.Cost.Hashed);  // and the manifest
        foreach (var (name, digest) in expected) Assert.Equal(digest, read.Files[name]);
        Assert.Equal(read.Hash, BootInputs.Read(folder).Hash);
    }

    [Fact]
    public void A_part_of_the_start_says_how_long_it_took_only_when_it_took_long()
    {
        var lines = new List<string>();
        using (StartTimes.Measure((_, line) => lines.Add(line), "a quick part")) { }
        Assert.Empty(lines);
        var slow = StartTimes.Slow;
        try
        {
            StartTimes.Slow = TimeSpan.Zero;
            var part = StartTimes.Measure((_, line) => lines.Add(line), "a slow part");
            Thread.Sleep(20);
            part.Dispose();
            part.Dispose();
        }
        finally { StartTimes.Slow = slow; }
        Assert.StartsWith("start: a slow part took 0.", Assert.Single(lines));
    }
}

/// <summary>A mod whose code puts another file in a package's place.</summary>
public sealed class ReplacingBootMod : Kiln.Mod
{
    public const string From = "kiln.tests.start-reads.from", To = "kiln.tests.start-reads.to";
    public static void Replace() =>
        File.Move((string)AppDomain.CurrentDomain.GetData(From)!, (string)AppDomain.CurrentDomain.GetData(To)!, true);
    public override void OnBoot(BootContext boot) => Replace();
}

/// <summary>The same, as soon as the registry's author is made.</summary>
public sealed class ReplacingRegistryMod : Kiln.Mod
{
    public ReplacingRegistryMod() => ReplacingBootMod.Replace();
#pragma warning disable KILNX031  // the registry API is marked as experimental
    public override void OnRegistry(RegistryContext context) { }
#pragma warning restore KILNX031
}

[Collection("boot generation")]
public sealed class PackageStartModCodeTests : ModsFixture
{
    private static void Pack(string version, string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var entry = new StreamWriter(zip.CreateEntry(Manifest.FileName, CompressionLevel.NoCompression).Open());
        entry.Write($$"""{ "id": "other", "version": "{{version}}", "apiVersion": "0.2", "side": "server" }""");
    }

    [Theory]
    [InlineData(typeof(ReplacingBootMod))]
    [InlineData(typeof(ReplacingRegistryMod))]
    public void A_package_a_mods_own_code_replaced_is_the_one_the_steps_next_list_has(Type mod)
    {
        var path = Path.Combine(ModsDir, "other.kiln");
        var next = Path.Combine(Root, "next.kiln");
        Pack("1.0.0", path);
        Pack("1.0.1", next);
        var folder = WriteManifest("replacing", $$"""
            { "id": "replacing", "version": "1.0.0", "apiVersion": "0.2", "side": "server", "boot": true,
              "entryAssembly": "Kiln.Host.Tests.dll", "entryType": "{{mod.FullName}}" }
            """);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Kiln.Host.Tests.dll"), Path.Combine(folder, "Kiln.Host.Tests.dll"));
        AppDomain.CurrentDomain.SetData(ReplacingBootMod.From, next);
        AppDomain.CurrentDomain.SetData(ReplacingBootMod.To, path);
        try
        {
            using var mods = NewManager(new FakeHost());
            using var step = mods.ReadPackagesOnce();
            string Other() => mods.RegistryOrder().Single(m => m.Id == "other").Version;
            Assert.Equal("1.0.0", Other());
            var manifest = Manifest.Read(folder);
            if (mod == typeof(ReplacingBootMod))
            {
                var boot = new BootContext("replacing", 1, BootRoles.DedicatedServer, new UnavailableGameData());
                Assert.True(mods.RunBootAuthor(manifest, folder, 77, boot, out var why), why);
            }
            else
            {
                var author = mods.CreateRegistryAuthor(manifest, folder, mods.RegistryCandidates())!.Value;
                author.Context.Retire();
                author.Assembly.Unload();
            }
            Assert.False(File.Exists(next));  // its code ran
            Assert.Equal("1.0.1", Other());
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(ReplacingBootMod.From, null);
            AppDomain.CurrentDomain.SetData(ReplacingBootMod.To, null);
        }
    }
}
