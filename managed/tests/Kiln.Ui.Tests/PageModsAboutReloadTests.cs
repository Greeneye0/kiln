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

        cache.InvalidateModIds(["map"]);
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
        cache.InvalidateAll();  // the page opens: these engines have no reload event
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
            cache.InvalidateModIds(["t"]);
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
        cache.InvalidateModIds(["t"]);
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
        cache.Refresh();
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
        cache.Refresh();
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
        cache.InvalidateModIds(["sample"]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Null(cache.Failure(mod));
        Assert.Equal(("Sample Two", "1.0.1"), ModCatalog.Manifest(archive));

        // Corrupt archive bytes: preserve last good result and show InvalidArchive failure.
        File.WriteAllBytes(archive, Encoding.UTF8.GetBytes("not a zip archive"));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.InvalidateModIds(["sample"]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Equal(ModAboutFailureKind.InvalidArchive, cache.Failure(mod)?.Kind);
        Assert.True(cache.Failure(mod)?.HasPrevious);
        Assert.Equal(("Sample Two", "1.0.1"), ModCatalog.Manifest(archive));

        // Valid zip missing root kiln.mod.json: preserve last good result and show Missing failure.
        WriteZip(archive, ("readme.txt", "no manifest"));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.InvalidateModIds(["sample"]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "Archive desc two."), cache.Get(mod));
        Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(mod)?.Kind);

        // Recover with valid archive v3.
        WriteZip(archive, ("kiln.mod.json", m3));
        File.SetLastWriteTimeUtc(archive, coarse);
        cache.InvalidateModIds(["sample"]);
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
        cache.InvalidateModIds(["pkg"]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Pkg Two", "Second view."), cache.Get(mod));

        GC.KeepAlive(v1);
        GC.KeepAlive(v2);
    }

    // ---- the open page's looks (PR #310 on the one cache) ----

    private static readonly DateTime Old = new(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);

    /// <summary>The page's list is asked for again at every catalog snapshot (about every two seconds): that alone never
    /// reads a manifest it already knows.</summary>
    [Fact]
    public void A_new_snapshot_of_the_same_mods_reads_no_manifest_again()
    {
        var dir = SubDir("same-set");
        WriteSameStamp(Path.Combine(dir, "kiln.mod.json"), """{"author":"A","description":"One."}""", Old);
        var mod = Fixture.Mod("kiln", "a", "A", folder: dir);
        var probes = 0;
        var cache = ModAboutCache.WithProbe((engine, folder) =>
        {
            Interlocked.Increment(ref probes);
            return ModAboutCache.ProbeDisk(engine, folder);
        });
        for (var i = 0; i < 5; i++)
        {
            cache.Want([mod]);
            cache.WaitForReads();
        }
        Assert.Equal(new ModAbout("A", "One."), cache.Get(mod));
        Assert.Equal(1, probes);
    }

    /// <summary>The open page's look reads only what changed: an unchanged manifest, a mod without one and a missing one are
    /// asked for their size and time, and no more.</summary>
    [Fact]
    public void A_look_reads_only_the_manifests_that_changed()
    {
        CatalogMod Make(string id, string? json)
        {
            var dir = SubDir("only-" + id);
            if (json is not null) WriteSameStamp(Path.Combine(dir, "mod.json"), json, Old);
            return Fixture.Mod("emf", id, id, folder: dir);
        }
        CatalogMod same = Make("same", """{"author":"Same"}"""), none = Make("none", null), bad = Make("bad", "{ broken"),
            gone = Make("gone", """{"author":"Gone"}"""), edited = Make("edited", """{"author":"Edited"}""");
        var read = new List<string>();
        var cache = ModAboutCache.WithProbe((engine, folder, known) =>
        {
            var r = ModAboutCache.ProbeDisk(engine, folder, known);
            if (r.Status != ModAboutCache.ProbeStatus.Same) lock (read) read.Add(Path.GetFileName(folder)["only-".Length..]);
            return r;
        });
        cache.Want([same, none, bad, gone, edited]);
        cache.WaitForReads();
        Assert.Equal(["same", "none", "bad", "gone", "edited"], read);
        read.Clear();
        cache.Refresh();
        cache.WaitForReads();
        Assert.Empty(read);

        File.Delete(Path.Combine(gone.Folder!, "mod.json"));
        File.WriteAllText(Path.Combine(edited.Folder!, "mod.json"), """{"author":"Edited again"}""");
        File.SetLastWriteTimeUtc(Path.Combine(edited.Folder!, "mod.json"), Old.AddHours(1));
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal(["gone", "edited"], read);
        Assert.Equal("Edited again", cache.Get(edited)!.Authors);
        Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(gone)?.Kind);
        read.Clear();
        var stamp = cache.Stamp;
        cache.Refresh();
        cache.WaitForReads();
        Assert.Empty(read);
        Assert.Equal(stamp, cache.Stamp);
        Assert.Equal("Gone", cache.Get(gone)!.Authors);
        Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(gone)?.Kind);
        Assert.Equal(ModAboutFailureKind.InvalidJson, cache.Failure(bad)?.Kind);

        // back exactly as it was (moved away and back): the same words, and no error any more
        WriteSameStamp(Path.Combine(gone.Folder!, "mod.json"), """{"author":"Gone"}""", Old);
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("Gone", cache.Get(gone)!.Authors);
        Assert.Null(cache.Failure(gone));
    }

    /// <summary>Requests that arrive while a slow manifest is being read (a sleeping disk, a network folder, hundreds of
    /// mods) never throw that read away: without a reload it is still the newest there is.</summary>
    [Fact]
    public void Requests_during_a_slow_read_never_starve_it()
    {
        var dir = SubDir("slow");
        var mod = Fixture.Mod("kiln", "slow", "Slow", folder: dir);
        var json = Encoding.UTF8.GetBytes("""{"author":"Slow Maker","description":"Read once."}""");
        var probes = 0;
        ModAboutCache cache = null!;
        cache = ModAboutCache.WithProbe((_, folder) =>
        {
            // every read takes longer than the page's two seconds: the next request is always there before it ends
            if (Interlocked.Increment(ref probes) < 20)
            {
                cache.Want([mod]);
                cache.Refresh();
            }
            return new ModAboutCache.ProbeResult(ModAboutCache.ProbeStatus.Ok, folder, "kiln.mod.json", json, ModAboutCache.DigestOf(json), null, null);
        });
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Slow Maker", "Read once."), cache.Get(mod));
        Assert.Equal(1, probes);
    }

    /// <summary>A file that could not be opened (an editor or a virus scanner holds it) is read once it can be, although
    /// nothing about the file itself changed.</summary>
    [Fact]
    public void A_look_reads_a_manifest_again_after_it_could_not_be_opened()
    {
        var dir = SubDir("locked");
        WriteSameStamp(Path.Combine(dir, "mod.json"), """{"author":"Held","description":"Now readable."}""", Old);
        var mod = Fixture.Mod("emf", "locked", "Locked", folder: dir);
        var locked = true;
        var cache = ModAboutCache.WithProbe((engine, folder) => Volatile.Read(ref locked)
            ? new ModAboutCache.ProbeResult(ModAboutCache.ProbeStatus.Failed, folder, "mod.json", null, null, ModAboutFailureKind.Unreadable, "in use")
            : ModAboutCache.ProbeDisk(engine, folder));
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal(ModAboutFailureKind.Unreadable, cache.Failure(mod)?.Kind);

        Volatile.Write(ref locked, false);
        cache.Refresh();
        cache.WaitForReads();
        Assert.Null(cache.Failure(mod));
        Assert.Equal(new ModAbout("Held", "Now readable."), cache.Get(mod));
    }

    /// <summary>A look finds what changed wherever a mod keeps its words: a .kiln archive, a package's new content view, an
    /// engine's own file name, a linked manifest.</summary>
    [Fact]
    public void A_look_sees_a_replaced_kiln_archive()
    {
        var archive = Path.Combine(_root, "look.kiln");
        WriteZip(archive, ("kiln.mod.json", """{"author":"Maker One","description":"First."}"""));
        File.SetLastWriteTimeUtc(archive, Old);
        var mod = Fixture.Mod("kiln", "look", "Look", folder: archive);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal("Maker One", cache.Get(mod)!.Authors);

        WriteZip(archive, ("kiln.mod.json", """{"author":"Maker Two","description":"The second one."}"""));
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal(new ModAbout("Maker Two", "The second one."), cache.Get(mod));

        File.Delete(archive);  // gone, and back as it was before: the last readable words meanwhile
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("Maker Two", cache.Get(mod)!.Authors);
        Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(mod)?.Kind);
        WriteZip(archive, ("kiln.mod.json", """{"author":"Maker Two","description":"The second one."}"""));
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("Maker Two", cache.Get(mod)!.Authors);
        Assert.Null(cache.Failure(mod));
    }

    [Fact]
    public void A_look_sees_a_packages_new_content_view_of_the_same_size_and_time()
    {
        var source = Path.Combine(_root, "view.kiln");
        string dir1 = SubDir("view-1"), dir2 = SubDir("view-2");
        WriteSameStamp(Path.Combine(dir1, "kiln.mod.json"), """{"author":"View One","description":"A."}""", Old);
        WriteSameStamp(Path.Combine(dir2, "kiln.mod.json"), """{"author":"View Two","description":"B."}""", Old);
        ModFiles View(string dir)
        {
            var files = new ModFiles(source, "View", _ => throw new NotSupportedException(), _ => false, () => []) { PhysicalDirectory = dir };
            files.Register();
            return files;
        }
        var first = View(dir1);
        var mod = Fixture.Mod("kiln", "view", "View", folder: source);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal("View One", cache.Get(mod)!.Authors);

        var second = View(dir2);
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("View Two", cache.Get(mod)!.Authors);
        GC.KeepAlive(first);
        GC.KeepAlive(second);
    }

    [Fact]
    public void A_look_sees_shroudtopias_own_manifest_name()
    {
        var dir = SubDir("topia");
        var path = Path.Combine(dir, "shroudtopia.json");
        WriteSameStamp(path, """{"author":"First"}""", Old);
        var mod = Fixture.Mod("shroudtopia", "topia", "Topia", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal("First", cache.Get(mod)!.Authors);
        File.WriteAllText(path, """{"author":"Second one"}""");
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("Second one", cache.Get(mod)!.Authors);
    }

    [Fact]
    public void A_look_follows_a_linked_manifest_to_its_file()
    {
        var target = Path.Combine(SubDir("link-target"), "mod.json");
        var dir = SubDir("linked");
        File.WriteAllText(target, """{"author":"Before"}""");
        File.SetLastWriteTimeUtc(target, Old);
        try { File.CreateSymbolicLink(Path.Combine(dir, "mod.json"), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }  // Windows without the right to make links
        var mod = Fixture.Mod("eml", "linked", "Linked", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal("Before", cache.Get(mod)!.Authors);
        File.WriteAllText(target, """{"author":"After the edit"}""");
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("After the edit", cache.Get(mod)!.Authors);
    }

    /// <summary>On a disk that keeps times to two seconds, two saves of the same size can have the same time: a manifest
    /// written just before its read is read again at the next look.</summary>
    [Fact]
    public void A_look_does_not_trust_the_time_of_a_file_written_just_now()
    {
        var dir = SubDir("just-now");
        var path = Path.Combine(dir, "mod.json");
        var now = DateTime.UtcNow.AddSeconds(1);  // (a coarse time is rounded up)
        WriteSameStamp(path, """{"author":"Save one"}""", now);
        var mod = Fixture.Mod("emf", "now", "Now", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        Assert.Equal("Save one", cache.Get(mod)!.Authors);
        WriteSameStamp(path, """{"author":"Save two"}""", now);
        cache.Refresh();
        cache.WaitForReads();
        Assert.Equal("Save two", cache.Get(mod)!.Authors);
    }

    /// <summary>A folder and a package of the same mod are two rows with one id: a reload checks the content of both, also
    /// when size and time say nothing changed.</summary>
    [Fact]
    public void A_reload_checks_every_row_of_its_id_by_content()
    {
        string a = SubDir("twin-a"), b = SubDir("twin-b");
        string pa = Path.Combine(a, "kiln.mod.json"), pb = Path.Combine(b, "kiln.mod.json");
        WriteSameStamp(pa, """{"author":"Folder 1"}""", Old);
        WriteSameStamp(pb, """{"author":"Package 1"}""", Old);
        CatalogMod ma = Fixture.Mod("kiln", "twin", "Twin", folder: a), mb = Fixture.Mod("kiln", "twin", "Twin", folder: b);
        var cache = new ModAboutCache();
        cache.Want([ma, mb]);
        cache.WaitForReads();
        cache.Refresh();
        cache.WaitForReads();

        WriteSameStamp(pa, """{"author":"Folder 2"}""", Old);
        WriteSameStamp(pb, """{"author":"Package 2"}""", Old);
        cache.InvalidateModIds(["twin"]);
        cache.WaitForReads();
        Assert.Equal("Folder 2", cache.Get(ma)!.Authors);
        Assert.Equal("Package 2", cache.Get(mb)!.Authors);
    }

    /// <summary>More reloaded ids than the cache remembers one by one are still checked.</summary>
    [Fact]
    public void A_reload_after_thousands_of_others_is_not_forgotten()
    {
        var dir = SubDir("many");
        var path = Path.Combine(dir, "kiln.mod.json");
        WriteSameStamp(path, """{"author":"Early"}""", Old);
        var mod = Fixture.Mod("kiln", "many", "Many", folder: dir);
        var cache = new ModAboutCache();
        cache.Want([mod]);
        cache.WaitForReads();
        cache.Refresh();
        cache.WaitForReads();
        WriteSameStamp(path, """{"author":"Later"}""", Old);
        cache.InvalidateModIds(Enumerable.Range(0, 5000).Select(i => "other-" + i).Append("many"));
        cache.WaitForReads();
        Assert.Equal("Later", cache.Get(mod)!.Authors);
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
public unsafe sealed partial class PageModsDrawNoIoTests : IDisposable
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

    // ---- the open page (PR #310) ----

    private (PageMods Page, Action Draw, ShellNav Nav) Open(ModAboutCache cache, Func<CatalogSnapshot> source, Func<long>? clock = null)
    {
        var page = new PageMods { Source = source, MenuSource = () => [], RestartSource = () => [], AboutCache = cache };
        if (clock is not null) page.NowMs = clock;
        var nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(0, 0, 1400, 800), Scale = 1 };
        return (page, () =>
        {
            _ui.Frame.Number++;
            ctx.BeginFrame(ctx.Nav.TakeEntry());
            page.Draw(_ui, ctx);
            ctx.Nav.EndFrame();
        }, nav);
    }

    /// <summary>The catalog is read again about every two seconds while the page is open, and each time it is a new
    /// snapshot: the manifests are not read again for that.</summary>
    [Fact]
    public void New_snapshots_of_the_open_page_read_no_unchanged_manifest()
    {
        var manifest = Path.Combine(_root, "kiln.mod.json");
        File.WriteAllText(manifest, """{"authors":["Author One"],"description":"Same."}""");
        File.SetLastWriteTimeUtc(manifest, new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        var probes = 0;
        var cache = ModAboutCache.WithProbe((engine, folder) =>
        {
            Interlocked.Increment(ref probes);
            return ModAboutCache.ProbeDisk(engine, folder);
        });
        var mod = Fixture.Mod("kiln", "m", "My Mod", folder: _root);
        var (page, draw, _) = Open(cache, () => Fixture.Snap(mod), () => 5_000);  // a new version at every frame
        for (var i = 0; i < 6; i++)
        {
            draw();
            cache.WaitForReads();
        }
        Assert.Equal("Author One · Kiln", page.Library.Selected!.Subtitle);
        Assert.Equal(1, probes);
    }

    /// <summary>An edit shows by itself two seconds later at most, with no reload and no new snapshot, and the read is
    /// never the render thread's.</summary>
    [Fact]
    public void An_edit_shows_at_the_open_pages_next_look()
    {
        var manifest = Path.Combine(_root, "mod.json");
        File.WriteAllText(manifest, """{"author":"Author One"}""");
        File.SetLastWriteTimeUtc(manifest, new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        long now = 10_000;
        var snap = Fixture.Snap(Fixture.Mod("emf", "m", "My Mod", folder: _root));
        var cache = new ModAboutCache();
        var (page, draw, _) = Open(cache, () => snap, () => now);
        void Frame() { draw(); cache.WaitForReads(); }
        Frame();
        Frame();
        Assert.StartsWith("Author One", page.Library.Selected!.Subtitle);

        File.WriteAllText(manifest, """{"author":"The second author"}""");
        now += 1_999;
        Frame();
        Frame();
        Assert.StartsWith("Author One", page.Library.Selected!.Subtitle);
        now += 1;
        Frame();
        Frame();
        Assert.StartsWith("The second author", page.Library.Selected!.Subtitle);
    }

    /// <summary>The engines without a reload event of their own: opening the page checks every manifest's content, so even
    /// an edit of the same size and time never stays hidden until the game closes.</summary>
    [Fact]
    public void Opening_the_page_again_checks_the_content_of_every_manifest()
    {
        var manifest = Path.Combine(_root, "mod.json");
        var time = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.WriteAllText(manifest, """{"author":"Author One"}""");
        File.SetLastWriteTimeUtc(manifest, time);
        long now = 10_000;
        var snap = Fixture.Snap(Fixture.Mod("emf", "m", "My Mod", folder: _root));
        var cache = new ModAboutCache();
        var (page, draw, nav) = Open(cache, () => snap, () => now);
        void Frame() { draw(); cache.WaitForReads(); }
        Frame();
        Frame();
        Assert.StartsWith("Author One", page.Library.Selected!.Subtitle);

        nav.Close();
        page.Hidden();
        File.WriteAllText(manifest, """{"author":"Author Two"}""");
        File.SetLastWriteTimeUtc(manifest, time);
        now += 60_000;
        nav.Open(ShellSection.Mods);
        Frame();
        Frame();
        Assert.StartsWith("Author Two", page.Library.Selected!.Subtitle);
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

public sealed partial class PageModsDrawNoIoTests
{
    [Fact]
    public async Task CommandUpdatesTheSelectedModAndItsLinkInPlaceWhenTheAuthorSortMovesIt()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var other = Fixture.Mod("kiln", "first", "First", folder: _root);
        var selected = Fixture.Mod("kiln", "second", "Second", folder: dir);
        var snap = Fixture.Snap(other, selected);
        var cache = new ModAboutCache();
        var (page, draw, _) = Open(cache, () => snap, () => 5000);
        page.Library.SetSort(ModsSort.AuthorAz);
        File.WriteAllText(Path.Combine(_root, "kiln.mod.json"), """{"author":"Middle"}""");
        var path = Path.Combine(dir, "kiln.mod.json");
        var stamp = DateTime.UtcNow.AddHours(-1);
        void Write(string word)
        {
            File.WriteAllText(path, $$"""{"author":"{{word}}","description":"{{word}}","url":"https://example.org/{{word}}"}""");
            File.SetLastWriteTimeUtc(path, stamp);
        }
        Write("Zulu");
        draw();
        cache.WaitForReads();
        draw();
        page.Library.SelectIndex(1);
        draw();
        Assert.Equal(selected, page.Library.Selected?.Mod);
        Write("Able");
        Assert.Equal(["second"], (await cache.RefreshForCommand(snap.Mods, "second")).Changed);
        draw();
        Assert.Equal(0, page.Library.SelectedIndex);
        Assert.Equal(selected, page.Library.Selected?.Mod);
        Assert.Equal("Able · Kiln", page.Library.Selected!.Subtitle);
        Assert.Equal(new ModAbout("Able", "Able", "https://example.org/Able"), cache.Get(selected));
    }
}
