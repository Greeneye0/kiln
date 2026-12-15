// SPDX-License-Identifier: MIT
// Regression suite for kiln#308: Installed Mods authors/descriptions staying stale after reload or edit,
// transient invalid reads, removed mods, rapid successive reloads, .kiln archives, stale async reads,
// and zero file I/O during render-thread drawing.
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Kiln.PageModsTests;
using Xunit;

#pragma warning disable KILNX033 // redesign internal experimental types

namespace Kiln.PageModsAboutReloadTests;

[Collection(UiSerial.Name)]
public sealed class PageModsAboutReloadTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "kiln-about308-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private string SubDir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void WriteSameStamp(string path, string content, DateTime stamp)
    {
        File.WriteAllText(path, content, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, stamp);
    }

    private static void WriteZip(string archivePath, params (string Name, string Content)[] entries)
    {
        if (File.Exists(archivePath)) File.Delete(archivePath);
        using var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach (var (name, content) in entries)
        {
            var e = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var s = e.Open();
            var bytes = Encoding.UTF8.GetBytes(content);
            s.Write(bytes, 0, bytes.Length);
        }
    }

    private static ModDetail DetailOf(CatalogMod mod, ModAboutCache cache)
    {
        var snap = Fixture.Snap(mod);
        var row = new ModsRow(mod, ModManagerLogic.KeyOf(mod), ModPackageState.On, ModsRules.DisplayName(mod),
            ModsRules.Subtitle(mod, cache.Get(mod)), "On", UiTone.Ok, null, ModsRules.VersionText(mod));
        return ModDetail.For(row, cache.Get(mod), new ModDetailFacts("client", snap, [], false, null, false, false, cache.Failure(mod)));
    }

    [Fact]
    public void Same_folder_same_size_and_coarse_timestamp_updates_authors_and_description()
    {
        var dir = SubDir("map-mod");
        var manifest = Path.Combine(dir, "kiln.mod.json");
        var coarse = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        const string v1 = """{"id":"map","name":"Alpha Map","version":"1.0.0","authors":["Alpha Maker"],"description":"Old description text."}""";
        const string v2 = """{"id":"map","name":"Bravo Map","version":"1.0.1","authors":["Bravo Maker"],"description":"New description text."}""";
        Assert.Equal(v1.Length, v2.Length);

        WriteSameStamp(manifest, v1, coarse);

        var mod = Fixture.Mod("kiln", "map", "Alpha Map", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Alpha Maker", "Old description text."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Alpha Map", "1.0.0"), ModCatalog.Manifest(dir));

        var beforeStamp = cache.Stamp;
        WriteSameStamp(manifest, v2, coarse);

        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Bravo Maker", "New description text."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.True(cache.Stamp > beforeStamp);
        Assert.Equal(("Bravo Map", "1.0.1"), ModCatalog.Manifest(dir));

        var detail = DetailOf(mod, cache);
        Assert.Contains("Bravo Maker", detail.Byline);
        Assert.Equal("New description text.", detail.Description);
        Assert.Null(detail.MetadataError);
    }

    [Theory]
    [InlineData("kiln", "kiln.mod.json")]
    [InlineData("native", "native.json")]
    [InlineData("greeneye", "mod.json")]
    [InlineData("shroudforge", "mod.json")]
    [InlineData("eml", "mod.json")]
    [InlineData("xhl", "mod.json")]
    [InlineData("emf", "mod.json")]
    [InlineData("shroudtopia", "mod.json")]
    public void Other_engines_refresh_on_same_folder_same_size_and_coarse_timestamp(string engine, string fileName)
    {
        var dir = SubDir("eng-" + engine);
        var path = Path.Combine(dir, fileName);
        var coarse = new DateTime(2026, 12, 15, 13, 0, 0, DateTimeKind.Utc);
        const string v1 = """{"id":"m","author":"First Author","description":"Desc one."}""";
        const string v2 = """{"id":"m","author":"Final Author","description":"Desc two."}""";
        Assert.Equal(v1.Length, v2.Length);

        WriteSameStamp(path, v1, coarse);
        var mod = Fixture.Mod(engine, "m", "M", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("First Author", "Desc one."), cache.Get(mod));

        WriteSameStamp(path, v2, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Final Author", "Desc two."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
    }

    [Fact]
    public void Bare_dll_folder_for_native_or_greeneye_is_not_a_failure()
    {
        var dll = Path.Combine(_root, "CarryOn.dll");
        File.WriteAllBytes(dll, [0x4D, 0x5A]);
        var nativeMod = Fixture.Mod("native", "carryon", "CarryOn.dll", folder: dll);
        var geMod = Fixture.Mod("greeneye", "map", "Map.dll", folder: dll);
        var cache = new ModAboutCache();
        cache.Want([nativeMod, geMod]);
        cache.WaitForReads();
        Assert.Same(ModAbout.None, cache.Get(nativeMod));
        Assert.Null(cache.Failure(nativeMod));
        Assert.Same(ModAbout.None, cache.Get(geMod));
        Assert.Null(cache.Failure(geMod));
    }

    [Fact]
    public void Transient_invalid_reads_preserve_last_good_result_show_failure_and_recover()
    {
        var dir = SubDir("transient");
        var path = Path.Combine(dir, "kiln.mod.json");
        var coarse = new DateTime(2026, 12, 15, 14, 0, 0, DateTimeKind.Utc);
        const string good1 = """{"id":"t","name":"Ledger","version":"1.0.0","authors":["Iona Vale"],"description":"Good description one."}""";
        const string good2 = """{"id":"t","name":"Ledger","version":"1.0.1","authors":["Rowan Ash"],"description":"Good description two."}""";
        Assert.Equal(good1.Length, good2.Length);

        WriteSameStamp(path, good1, coarse);
        var mod = Fixture.Mod("kiln", "t", "Ledger", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Iona Vale", "Good description one."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Ledger", "1.0.0"), ModCatalog.Manifest(dir));

        void AssertBad(Action breakFile, ModAboutFailureKind expectedKind)
        {
            breakFile();
            cache.Want([mod]);
            cache.WaitForReads();
            Assert.Equal(new ModAbout("Iona Vale", "Good description one."), cache.Get(mod));
            var failure = cache.Failure(mod);
            Assert.NotNull(failure);
            Assert.Equal(expectedKind, failure!.Kind);
            Assert.True(failure.HasPrevious);
            var detail = DetailOf(mod, cache);
            Assert.Contains("Iona Vale", detail.Byline);
            Assert.Equal("Good description one.", detail.Description);
            Assert.NotNull(detail.MetadataError);
            Assert.Contains("kiln.mod.json", detail.MetadataError);
            Assert.Equal(("Ledger", "1.0.0"), ModCatalog.Manifest(dir));
        }

        // 1. Half-written / broken JSON
        AssertBad(() => WriteSameStamp(path, "{ \"authors\": [\"Broken", coarse), ModAboutFailureKind.InvalidJson);
        // 2. Empty truncated file (editor O_TRUNC window)
        AssertBad(() => WriteSameStamp(path, "", coarse), ModAboutFailureKind.InvalidJson);
        // 3. Non-object JSON root
        AssertBad(() => WriteSameStamp(path, "[1, 2, 3]", coarse), ModAboutFailureKind.NotObject);
        // 4. Trailing garbage from non-truncating overwrite
        AssertBad(() => WriteSameStamp(path, """{"author":"X"} trailing""", coarse), ModAboutFailureKind.InvalidJson);
        // 5. Lone surrogate escape
        AssertBad(() => WriteSameStamp(path, """{"description":"\ud83d"}""", coarse), ModAboutFailureKind.InvalidJson);
        // 6. Oversized file (> MaxBytes)
        AssertBad(() => WriteSameStamp(path, "{\"description\":\"" + new string('x', ModAboutCache.MaxBytes) + "\"}", coarse), ModAboutFailureKind.TooLarge);
        // 7. Missing file during unlink/rename window
        AssertBad(() => File.Delete(path), ModAboutFailureKind.Missing);

        // Recovery with same size and same coarse timestamp as good1
        var beforeRecover = cache.Stamp;
        WriteSameStamp(path, good2, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Rowan Ash", "Good description two."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.True(cache.Stamp > beforeRecover);
        Assert.Null(DetailOf(mod, cache).MetadataError);
        Assert.Equal(("Ledger", "1.0.1"), ModCatalog.Manifest(dir));
    }

    [Fact]
    public void Initial_invalid_manifest_shows_failure_without_previous_details_and_recovers()
    {
        var dir = SubDir("bad-first");
        var path = Path.Combine(dir, "kiln.mod.json");
        File.WriteAllText(path, "{ broken");

        var mod = Fixture.Mod("kiln", "b", "Broken", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Same(ModAbout.None, cache.Get(mod));
        var failure = cache.Failure(mod);
        Assert.NotNull(failure);
        Assert.Equal(ModAboutFailureKind.InvalidJson, failure!.Kind);
        Assert.False(failure.HasPrevious);
        var detail = DetailOf(mod, cache);
        Assert.Equal(ModCatalog.EngineAbout("kiln"), detail.Description);
        Assert.Equal(KilnText.T("modspage.detail.metadata_failed", ("file", "kiln.mod.json"),
            ("reason", KilnText.T("modspage.detail.metadata_reason_invalid"))), detail.MetadataError);

        File.WriteAllText(path, """{"authors":["Mina"],"description":"Fixed now."}""");
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Mina", "Fixed now."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Null(DetailOf(mod, cache).MetadataError);
    }

    [Fact]
    public void Valid_empty_manifest_clears_old_text_without_reporting_failure()
    {
        var dir = SubDir("cleared");
        var path = Path.Combine(dir, "kiln.mod.json");
        File.WriteAllText(path, """{"id":"c","authors":["Ada"],"description":"Had text."}""");

        var mod = Fixture.Mod("kiln", "c", "C", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Ada", "Had text."), cache.Get(mod));

        File.WriteAllText(path, """{"id":"c","name":"C"}""");
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Same(ModAbout.None, cache.Get(mod));
        Assert.Null(cache.Failure(mod));
    }

    [Fact]
    public void Removed_mods_drop_entries_and_in_flight_reads_never_resurrect_them()
    {
        var dirA = SubDir("rem-a");
        var dirB = SubDir("rem-b");
        File.WriteAllText(Path.Combine(dirA, "kiln.mod.json"), """{"author":"A","description":"First"}""");
        File.WriteAllText(Path.Combine(dirB, "kiln.mod.json"), """{"author":"B","description":"Second"}""");

        var modA = Fixture.Mod("kiln", "a", "A", folder: dirA);
        var modB = Fixture.Mod("kiln", "b", "B", folder: dirB);
        var cache = new ModAboutCache();
        cache.Want([modA, modB]);
        cache.WaitForReads();
        Assert.Equal(2, cache.Count);

        var stampBefore = cache.Stamp;
        cache.Want([modB]);
        Assert.Equal(1, cache.Count);
        Assert.Null(cache.Get(modA));
        Assert.Null(cache.Failure(modA));
        Assert.True(cache.Stamp > stampBefore);
        cache.WaitForReads();
        Assert.Equal(1, cache.Count);
        Assert.Equal("B", cache.Get(modB)!.Authors);

        // In-flight read for a mod removed before the read completes must never resurrect the entry.
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var probeCache = ModAboutCache.WithProbe((engine, folder) =>
        {
            if (folder == dirA)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return ModAboutCache.ProbeDisk(engine, folder);
        });
        probeCache.Want([modA]);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        probeCache.Want([]); // modA removed while its async read is blocked
        release.Set();
        probeCache.WaitForReads();
        Assert.Equal(0, probeCache.Count);
        Assert.Null(probeCache.Get(modA));
    }

    [Fact]
    public void Rapid_successive_reloads_and_stale_async_reads_converge_to_latest()
    {
        var dir = SubDir("rapid");
        var mod = Fixture.Mod("kiln", "rapid", "Rapid", folder: dir);

        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var version = 1;
        var probeCalls = 0;

        var cache = ModAboutCache.WithProbe((_, folder) =>
        {
            var call = Interlocked.Increment(ref probeCalls);
            var snapVersion = Volatile.Read(ref version);
            if (call == 1)
            {
                firstEntered.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
                // Return stale v1 bytes long after newer reloads arrived.
                var stale = Encoding.UTF8.GetBytes("""{"authors":["Stale Author"],"description":"Stale text."}""");
                return new ModAboutCache.ProbeResult(ModAboutCache.ProbeStatus.Ok, folder, "kiln.mod.json",
                    stale, ModAboutCache.DigestOf(stale), null, null);
            }
            var json = Encoding.UTF8.GetBytes($$"""{"authors":["Author {{snapVersion}}"],"description":"Desc {{snapVersion}}"}""");
            return new ModAboutCache.ProbeResult(ModAboutCache.ProbeStatus.Ok, folder, "kiln.mod.json",
                json, ModAboutCache.DigestOf(json), null, null);
        });

        cache.Want([mod]);
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        // Issue 15 rapid reloads while read #1 is still blocked.
        for (var i = 2; i <= 16; i++)
        {
            Volatile.Write(ref version, i);
            cache.InvalidateModIds(["rapid"]);
            cache.Want([mod]);
        }

        // Release stale read #1: it must be discarded and never overwrite or commit before converging to version 16.
        releaseFirst.Set();
        cache.WaitForReads();

        Assert.Equal(new ModAbout("Author 16", "Desc 16"), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        // Coalescing ensured far fewer worker probes than the 16 reloads.
        Assert.True(probeCalls <= 4, $"expected coalesced reads, got {probeCalls}");
    }

    [Fact]
    public void Kiln_archives_refresh_across_same_stamp_replacements_and_preserve_last_good_on_corrupt_archive()
    {
        var archive = Path.Combine(_root, "sample.kiln");
        var coarse = new DateTime(2026, 12, 15, 15, 0, 0, DateTimeKind.Utc);
        const string m1 = """{"id":"sample","name":"Sample One","version":"1.0.0","authors":["Maker One"],"description":"Archive desc one."}""";
        const string m2 = """{"id":"sample","name":"Sample Two","version":"1.0.1","authors":["Maker Two"],"description":"Archive desc two."}""";
        const string m3 = """{"id":"sample","name":"Sample Tri","version":"1.0.2","authors":["Maker Tri"],"description":"Archive desc tri."}""";
        Assert.Equal(m1.Length, m2.Length);
        Assert.Equal(m1.Length, m3.Length);

        WriteZip(archive, ("kiln.mod.json", m1));
        File.SetLastWriteTimeUtc(archive, coarse);

        var mod = Fixture.Mod("kiln", "sample", "Sample One", folder: archive);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker One", "Archive desc one."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Sample One", "1.0.0"), ModCatalog.Manifest(archive));

        // Replace archive in place with same manifest size and same coarse timestamp.
        WriteZip(archive, ("kiln.mod.json", m2));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Sample Two", "1.0.1"), ModCatalog.Manifest(archive));

        // Corrupt archive bytes: preserve last good result and show InvalidArchive failure.
        File.WriteAllBytes(archive, Encoding.UTF8.GetBytes("not a zip archive"));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Equal(ModAboutFailureKind.InvalidArchive, cache.Failure(mod)?.Kind);
        Assert.True(cache.Failure(mod)?.HasPrevious);
        Assert.Equal(("Sample Two", "1.0.1"), ModCatalog.Manifest(archive));

        // Valid zip missing root kiln.mod.json: preserve last good result and show Missing failure.
        WriteZip(archive, ("readme.txt", "no manifest"));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(mod)?.Kind);

        // Recover with valid archive v3.
        WriteZip(archive, ("kiln.mod.json", m3));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Tri", "Archive desc tri."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Sample Tri", "1.0.2"), ModCatalog.Manifest(archive));
    }

    [Fact]
    public void Materialized_kiln_package_updates_on_content_change_and_view_swap()
    {
        var source = Path.Combine(_root, "pkg.kiln");
        var dir1 = SubDir("pkg-v1");
        var dir2 = SubDir("pkg-v2");
        var coarse = new DateTime(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);
        WriteSameStamp(Path.Combine(dir1, "kiln.mod.json"), """{"id":"pkg","authors":["Pkg One"],"description":"First view."}""", coarse);
        WriteSameStamp(Path.Combine(dir2, "kiln.mod.json"), """{"id":"pkg","authors":["Pkg Two"],"description":"Second view."}""", coarse);

        var v1 = new ModFiles(source, "Pkg", _ => throw new NotSupportedException(), _ => false, () => []) { PhysicalDirectory = dir1 };
        v1.Register();

        var mod = Fixture.Mod("kiln", "pkg", "Pkg", folder: source);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Pkg One", "First view."), cache.Get(mod));

        var v2 = new ModFiles(source, "Pkg", _ => throw new NotSupportedException(), _ => false, () => []) { PhysicalDirectory = dir2 };
        v2.Register();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Pkg Two", "Second view."), cache.Get(mod));

        GC.KeepAlive(v1);
        GC.KeepAlive(v2);
    }

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Fact]
    public void Metadata_failure_messages_are_localized_in_all_shipped_locales()
    {
        var root = RepoRoot();
        var locales = Directory.GetFiles(Path.Combine(root, "runtime", "locales"), "*.json");
        Assert.True(locales.Length >= 11);
        string[] keys =
        [
            "modspage.detail.metadata_failed",
            "modspage.detail.metadata_failed_kept",
            "modspage.detail.metadata_reason_invalid",
            "modspage.detail.metadata_reason_not_object",
            "modspage.detail.metadata_reason_too_large",
            "modspage.detail.metadata_reason_changing",
            "modspage.detail.metadata_reason_missing",
            "modspage.detail.metadata_reason_archive",
            "modspage.detail.metadata_reason_unreadable",
        ];
        foreach (var file in locales)
        {
            var table = ModLocale.ParseText(File.ReadAllText(file), _ => { });
            foreach (var key in keys)
                Assert.True(table.ContainsKey(key), $"{Path.GetFileName(file)} is missing '{key}'");
        }
    }
}

/// <summary>Verifies PageMods.Draw performs zero synchronous file I/O on the render thread and refreshes open
/// rows and details after reload invalidation even when the snapshot version has not bumped yet.</summary>
[Collection(UiSerial.Name)]
public unsafe sealed class PageModsDrawNoIoTests : IDisposable
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Place(float x0, float y0, float x1, float y1) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetState(WidgetsNative.State* s) { if (s != null) *s = default; return 1; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetInput(WidgetsNative.Input* i) { if (i != null) *i = default; return 1; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGlyphs(uint family) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr l, uint k, float w, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Toggle(NativeStr id, NativeStr l, byte* v, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Check(NativeStr id, NativeStr l, byte* v, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Slider(NativeStr id, NativeStr l, float* v, float lo, float hi, float step, NativeStr fmt, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Dropdown(NativeStr id, NativeStr l, int* cur, NativeStr* items, uint count, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TextField(NativeStr id, NativeStr l, byte* buf, nuint cap, NativeStr h, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Search(NativeStr id, byte* buf, nuint cap, NativeStr h, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Tabs(NativeStr id, NativeStr* items, uint count, int* cur, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Divider(NativeStr id, NativeStr l) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ValueRow(NativeStr k, NativeStr v, uint f) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Badge(NativeStr t, uint tone, uint f) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Hint(uint a, NativeStr l) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint InfoTip(NativeStr id, uint f, NativeStr t) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusRing(float x0, float y0, float x1, float y1) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint s, float w, float h) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PanelEnd() { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ListBegin(NativeStr id, uint count, float rowH, WidgetsNative.ListState* state)
    {
        if (state != null)
        {
            state->Count = count;
            state->First = 0;
            state->Last = count > 0 ? (int)count - 1 : -1;
            state->FirstFull = state->First;
            state->LastFull = state->Last;
        }
        return 1;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ListEnd(WidgetsNative.ListState* state) { }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ListRow(NativeStr id, WidgetsNative.Row* r, uint f) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Card(NativeStr id, WidgetsNative.Card* c, uint f) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemSlot(NativeStr id, ulong img, uint r, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Meter(NativeStr id, float frac, NativeStr l, uint f, NativeStr e) => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HintBar(WidgetsNative.Hint* h, uint c) => -1;

    private readonly IKilnBackend _previous;
    private readonly WidgetsNative.Table* _table;
    private readonly UiDraw _ui = new();
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "kiln-draw-noio-" + Guid.NewGuid().ToString("N"))).FullName;

    public PageModsDrawNoIoTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        _table = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _table->Place = &Place;
        _table->GetState = &GetState;
        _table->GetInput = &GetInput;
        _table->SetGlyphs = &SetGlyphs;
        _table->Button = &Button;
        _table->Toggle = &Toggle;
        _table->Check = &Check;
        _table->Slider = &Slider;
        _table->Dropdown = &Dropdown;
        _table->TextField = &TextField;
        _table->Search = &Search;
        _table->Tabs = &Tabs;
        _table->Divider = &Divider;
        _table->ValueRow = &ValueRow;
        _table->Badge = &Badge;
        _table->Hint = &Hint;
        _table->InfoTip = &InfoTip;
        _table->FocusRing = &FocusRing;
        _table->PanelBegin = &PanelBegin;
        _table->PanelEnd = &PanelEnd;
        _table->ListBegin = &ListBegin;
        _table->ListEnd = &ListEnd;
        _table->ListRow = &ListRow;
        _table->CardFn = &Card;
        _table->ItemSlot = &ItemSlot;
        _table->Meter = &Meter;
        _table->HintBar = &HintBar;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        KilnShell.ResetForTests();
        _ui.Frame.Number = 10;
        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
    }

    public void Dispose()
    {
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Draw_never_runs_manifest_io_on_render_thread_and_refreshes_on_invalidation()
    {
        var manifest = Path.Combine(_root, "kiln.mod.json");
        var coarse = new DateTime(2026, 12, 15, 17, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(manifest, """{"id":"m","authors":["Author One"],"description":"Before reload."}""");
        File.SetLastWriteTimeUtc(manifest, coarse);

        var renderThread = Environment.CurrentManagedThreadId;
        var probesOnRenderThread = 0;
        var totalProbes = 0;
        var cache = ModAboutCache.WithProbe((engine, folder) =>
        {
            Interlocked.Increment(ref totalProbes);
            if (Environment.CurrentManagedThreadId == renderThread) Interlocked.Increment(ref probesOnRenderThread);
            return ModAboutCache.ProbeDisk(engine, folder);
        });

        var mod = Fixture.Mod("kiln", "m", "My Mod", folder: _root);
        var snap = Fixture.Snap(mod);
        var page = new PageMods
        {
            Source = () => snap,
            MenuSource = () => [],
            RestartSource = () => [],
            AboutCache = cache,
        };
        var nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(0, 0, 1400, 800), Scale = 1 };

        void DrawFrame()
        {
            _ui.Frame.Number++;
            ctx.BeginFrame(ctx.Nav.TakeEntry());
            page.Draw(_ui, ctx);
            ctx.Nav.EndFrame();
        }

        DrawFrame();
        cache.WaitForReads();
        DrawFrame();
        Assert.Equal(0, probesOnRenderThread);
        Assert.True(totalProbes >= 1);
        Assert.Equal("Author One · Kiln", page.Library.Selected!.Subtitle);

        // Edit manifest with same size and same coarse timestamp, then invalidate without changing snap.Version.
        File.WriteAllText(manifest, """{"id":"m","authors":["Author Two"],"description":"After  reload."}""");
        File.SetLastWriteTimeUtc(manifest, coarse);
        cache.InvalidateModIds(["m"]);

        DrawFrame();
        cache.WaitForReads();
        DrawFrame();
        Assert.Equal(0, probesOnRenderThread);
        Assert.Equal("Author Two · Kiln", page.Library.Selected!.Subtitle);
    }
}
