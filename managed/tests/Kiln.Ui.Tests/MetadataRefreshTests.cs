// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json;
using Kiln.FakeUi;
using Kiln.PageModsTests;
using Xunit;

#pragma warning disable KILNX033
namespace Kiln.MetadataRefreshTests;

[Collection(UiSerial.Name)]
public sealed class MetadataRefreshTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-metadata-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private CatalogMod Mod(string id, string author)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, id)).FullName;
        var m = Fixture.Mod("kiln", id, id, folder: dir);
        Write(m, author);
        return m;
    }

    private static void Write(CatalogMod mod, string author)
    {
        var path = Path.Combine(mod.Folder!, "kiln.mod.json");
        File.WriteAllText(path, author == "{" ? "{" : $$"""{"id":"{{mod.Id}}","author":"{{author}}"}""");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 1, 2, 3, DateTimeKind.Utc));
    }

    private CatalogSources NativeCatalog(List<string> opened)
    {
        var state = Directory.CreateDirectory(Path.Combine(_root, "kiln", "state"));
        var native = new { id = "probe", state = "loaded", folder = _root };
        File.WriteAllText(Path.Combine(state.FullName, "native.json"), JsonSerializer.Serialize(new { mods = new[] { native } }));
        return new CatalogSources { KilnRoot = state.Parent!.FullName, Side = "client", ManifestOpened = opened.Add };
    }

    private static string PollName()
    {
        ModCatalog.Snapshot(TimeSpan.Zero);
        return Assert.Single(ModCatalog.WaitForSnapshot().Mods, m => m.Id == "probe").Name;
    }

    [Fact]
    public void RoutineCatalogPollsSkipStableFilesAndReconsiderPriorityAndFailures()
    {
        var opened = new List<string>();
        var source = NativeCatalog(opened);
        var path = Path.Combine(_root, "native.json");
        var priority = Path.Combine(_root, "kiln.mod.json");
        var stamp = DateTime.UtcNow.AddHours(-1);
        void Save(string file, string name, DateTime time)
        {
            File.WriteAllText(file, name == "{" ? name : JsonSerializer.Serialize(new { name }));
            File.SetLastWriteTimeUtc(file, time);
        }
        var previous = ModCatalog.Sources;
        try
        {
            ModCatalog.Sources = () => source;
            Save(path, "Alpha", stamp);
            Assert.Equal("Alpha", PollName());
            Assert.Equal("Alpha", PollName());
            Assert.Equal("Alpha", PollName());
            Assert.Equal([path], opened);

            Save(path, "Bravo", stamp.AddMinutes(1));
            Assert.Equal("Bravo", PollName());
            Save(priority, "First", stamp);
            Assert.Equal("First", PollName());
            Save(priority, "{", stamp);
            Assert.Equal("First", PollName());
            File.Delete(priority);
            Assert.Equal("Bravo", PollName());
            Assert.Equal([path, path, priority, priority, path], opened);

            Save(path, "{", stamp);
            Assert.Equal("Bravo", PollName());
            Save(path, "Fixed", stamp.AddMinutes(1));  // same length and stamp as last good
            Assert.Equal("Fixed", PollName());
            Assert.Equal("Fixed", PollName());
            Assert.Equal(7, opened.Count);
            var now = DateTime.UtcNow.AddSeconds(1);
            Save(path, "Fresh", now);
            Assert.Equal("Fresh", PollName());
            Save(path, "Again", now);
            Assert.Equal("Again", PollName());
            Assert.Equal(9, opened.Count);
        }
        finally { ModCatalog.Sources = previous; }
    }

    [Fact]
    public async Task ExplicitReadsReportSameStampNativeNameChangesEvenWhenTheBylineDidNotChange()
    {
        var opened = new List<string>();
        var source = NativeCatalog(opened);
        var path = Path.Combine(_root, "native.json");
        var stamp = DateTime.UtcNow.AddHours(-1);
        void Save(string name)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { name, author = "Author" }));
            File.SetLastWriteTimeUtc(path, stamp);
        }
        var previous = ModCatalog.Sources;
        PageMods.About.ResetForTests();
        try
        {
            ModCatalog.Sources = () => source;
            Save("Alpha");
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata(null)).Changed);
            Save("Bravo");
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata("probe")).Changed);
            Assert.Equal("Bravo", Assert.Single(ModCatalog.WaitForSnapshot().Mods).Name);
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata(null)).Unchanged);
            Save("Third");
            ModCatalog.Invalidate();
            Assert.Equal("Third", PollName());
            Assert.Equal(4, opened.Count);
            Save("Final");
            Assert.Equal("Final", ModCatalog.Manifest(_root).Name);
        }
        finally
        {
            PageMods.About.ResetForTests();
            ModCatalog.Sources = previous;
        }
    }

    [Fact]
    public async Task ArchivePollSkipsUnchangedPackageButExplicitReadSeesReplacementAndRetainsGoodDetails()
    {
        var opened = new List<string>();
        var root = Directory.CreateDirectory(Path.Combine(_root, "kiln")).FullName;
        var path = Path.Combine(_root, "probe.kiln");
        var stamp = DateTime.UtcNow.AddHours(-1);
        var item = new { id = "probe", path };
        File.WriteAllText(Path.Combine(root, "profile.json"), JsonSerializer.Serialize(new { mods = new { kiln = new[] { item } } }));
        void Save(string name)
        {
            File.Delete(path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("kiln.mod.json", CompressionLevel.NoCompression).Open()))
                writer.Write(JsonSerializer.Serialize(new { name, description = name }));
            File.SetLastWriteTimeUtc(path, stamp);
        }
        var previous = ModCatalog.Sources;
        PageMods.About.ResetForTests();
        try
        {
            ModCatalog.Sources = () => new CatalogSources { KilnRoot = root, ManifestOpened = opened.Add };
            Save("Alpha");
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata("probe")).Changed);
            Assert.Equal("Alpha", PollName());
            Assert.Equal([path], opened);
            Save("Bravo");
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata(null)).Changed);
            var row = Assert.Single(ModCatalog.WaitForSnapshot().Mods);
            Assert.Equal("Bravo", row.Name);
            Assert.Equal("Bravo", PageMods.About.Get(row)!.Description);
            File.WriteAllText(path, "broken");
            var failure = Assert.Single((await PageMods.RefreshMetadata("probe")).Failed);
            Assert.Equal(("probe", "InvalidArchive"), (failure.Id, failure.Reason));
            Assert.Equal("Bravo", PollName());
            Assert.Equal("Bravo", PageMods.About.Get(row)!.Description);
            Save("Fixed");
            Assert.Equal(["probe"], (await PageMods.RefreshMetadata(null)).Changed);
            Assert.Equal("Fixed", PageMods.About.Get(row)!.Description);
            Assert.Null(PageMods.About.Failure(row));
        }
        finally
        {
            PageMods.About.ResetForTests();
            ModCatalog.Sources = previous;
        }
    }

    [Fact]
    public void PollDetectsRetargetedLinkWithSameSizeAndTime()
    {
        var opened = new List<string>();
        var source = NativeCatalog(opened);
        var link = Path.Combine(_root, "native.json");
        var one = Path.Combine(_root, "one.json");
        var two = Path.Combine(_root, "two.json");
        File.WriteAllText(one, """{"name":"Alpha"}""");
        File.WriteAllText(two, """{"name":"Bravo"}""");
        var stamp = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(one, stamp);
        File.SetLastWriteTimeUtc(two, stamp);
        try { File.CreateSymbolicLink(link, one); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("The Windows runner cannot create symbolic links.");
        }
        var previous = ModCatalog.Sources;
        try
        {
            ModCatalog.Sources = () => source;
            Assert.Equal("Alpha", PollName());
            Assert.Equal("Alpha", PollName());
            Assert.Single(opened);
            File.Delete(link);
            File.CreateSymbolicLink(link, two);
            Assert.Equal("Bravo", PollName());
            Assert.Equal(2, opened.Count);
        }
        finally { ModCatalog.Sources = previous; }
    }

    [Fact]
    public async Task TargetedReadsIgnoreTimestampsKeepOtherEntriesAndDoNotLoadUnrelatedMods()
    {
        var a = Mod("a", "One");
        var b = Mod("b", "Two");
        var c = Mod("c", "Never read");
        var cache = new ModAboutCache();
        cache.Want([a, b]);
        cache.WaitForReads();
        Write(a, "New");
        Write(b, "Old");
        var result = await cache.RefreshForCommand([a, b, c], "A");
        Assert.Equal(["a"], result.Changed);
        Assert.Empty(result.Unchanged);
        Assert.Empty(result.Missing);
        Assert.Empty(result.Failed);
        Assert.Equal("New", cache.Get(a)!.Authors);
        Assert.Equal("Two", cache.Get(b)!.Authors);
        Assert.Null(cache.Get(c));
        Assert.Equal(["a"], (await cache.RefreshForCommand([a, b, c], "a")).Unchanged);
        Assert.Equal(["gone"], (await cache.RefreshForCommand([a, b], "gone")).Missing);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task AllReportsEachOutcomeAndPreservesLastGoodDetailsUntilRecovery()
    {
        var a = Mod("a", "One");
        var b = Mod("b", "Two");
        var c = Mod("c", "Three");
        var d = Mod("d", "Four");
        var cache = new ModAboutCache();
        await cache.RefreshForCommand([a, b, c, d], null);
        Write(a, "New");
        Write(c, "{");
        File.Delete(Path.Combine(d.Folder!, "kiln.mod.json"));
        var report = await cache.RefreshForCommand([a, b, c, d], null);
        Assert.Equal(["a"], report.Changed);
        Assert.Equal(["b"], report.Unchanged);
        Assert.Equal("c", Assert.Single(report.Failed).Id);
        Assert.Equal(["d"], report.Missing);
        Assert.Equal("Three", cache.Get(c)!.Authors);
        Assert.Equal(ModAboutFailureKind.InvalidJson, cache.Failure(c)!.Kind);
        Write(c, "Fixed");
        Assert.Equal(["c"], (await cache.RefreshForCommand([a, c], null)).Changed);
        Assert.Equal("Fixed", cache.Get(c)!.Authors);
        Assert.Null(cache.Failure(c));
        Assert.Null(cache.Get(b));
        Assert.Null(cache.Get(d));
    }

    [Fact]
    public async Task AnAmbiguousIdNeverPicksTheFirstLoader()
    {
        var a = Mod("sample", "One");
        var b = Mod("other", "Two") with { Id = "sample", Engine = "emf" };
        var cache = new ModAboutCache();
        var report = await cache.RefreshForCommand([a, b], "sample");
        Assert.Equal("sample", Assert.Single(report.Failed).Id);
        Assert.Empty(report.Changed);
        Assert.Equal(0, cache.Count);
        var other = Mod("unique", "Third");
        File.Move(Path.Combine(b.Folder!, "kiln.mod.json"), Path.Combine(b.Folder!, "mod.json"));
        var all = await cache.RefreshForCommand([a, b, other], null);
        Assert.Empty(all.Failed);
        Assert.Equal(["kiln:sample", "emf:sample", "unique"], all.Changed);
        Assert.Equal(3, cache.Count);
        var gone = await cache.RefreshForCommand([other with { Missing = true }], "unique");
        Assert.Equal(["unique"], gone.Missing);
        Assert.Null(cache.Get(other));
    }

    [Fact]
    public async Task FolderAndPackageWithTheSameEngineAndIdHaveDistinctOutcomes()
    {
        var folder = Mod("sample", "One");
        var path = Path.Combine(_root, "sample.kiln");
        var package = folder with { Folder = path };
        File.WriteAllText(path, "broken");
        var cache = new ModAboutCache();
        var one = await cache.RefreshForCommand([folder, package], "sample");
        Assert.Equal("AmbiguousId", Assert.Single(one.Failed).Reason);
        var all = await cache.RefreshForCommand([folder, package], null);
        Assert.Equal(["kiln:sample#1"], all.Changed);
        Assert.Equal("kiln:sample#2", Assert.Single(all.Failed).Id);
        File.Delete(path);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("kiln.mod.json").Open()))
            writer.Write("""{"id":"sample","author":"Two"}""");
        var fixedAll = await cache.RefreshForCommand([folder, package], null);
        Assert.Equal(["kiln:sample#1"], fixedAll.Unchanged);
        Assert.Equal(["kiln:sample#2"], fixedAll.Changed);
        Assert.Equal("Two", cache.Get(package)!.Authors);
    }

    [Fact]
    public async Task NeverCommitsASupersededReadOrResurrectsARemovedMod()
    {
        var a = Mod("a", "Initial");
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        var cache = ModAboutCache.WithProbe((engine, folder) =>
        {
            var probe = ModAboutCache.ProbeDisk(engine, folder);
            if (Interlocked.Increment(ref probes) == 1)
            {
                entered.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return probe;
        });
        var read = cache.RefreshForCommand([a], "a");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            cache.Want([]);
        }
        finally { resume.Set(); }
        Assert.Equal(["a"], (await read).Missing);
        Assert.Null(cache.Get(a));
        Write(a, "Updated");
        Assert.Equal(["a"], (await cache.RefreshForCommand([a], "a")).Changed);
        Assert.Equal("Updated", cache.Get(a)!.Authors);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("client")]
    public async Task RefreshReadsTheRunningCatalogEvenWhenThePageHasNeverOpened(string side)
    {
        var a = Mod("my-mod", "Initial");
        var root = Directory.CreateDirectory(Path.Combine(_root, "kiln")).FullName;
        var previous = ModCatalog.Sources;
        var running = new KilnModInput(a.Id, a.Name, "1.0.0", a.Folder!, ModSide.Both, ModState.Loaded, null, [], 7);
        var mods = new[] { running };
        PageMods.About.ResetForTests();
        try
        {
            ModCatalog.Sources = () => new CatalogSources { KilnRoot = root, KilnMods = () => mods, Side = side };
            Assert.Equal(["my-mod"], (await PageMods.RefreshMetadata("my-mod")).Changed);
            Assert.Equal("Initial", PageMods.About.Get(a)!.Authors);
            Write(a, "Edited!");
            Assert.Equal(["my-mod"], (await PageMods.RefreshMetadata(null)).Changed);
            Assert.Equal("Edited!", PageMods.About.Get(a)!.Authors);
            var snapshot = ModCatalog.WaitForSnapshot();
            var after = Assert.Single(snapshot.Mods, m => m.Id == a.Id);
            Assert.Equal(7, after.LoadIndex);
            Assert.Equal(ModRunState.Loaded, after.State);
            mods = [];
            Assert.Equal(["my-mod"], (await PageMods.RefreshMetadata("my-mod")).Missing);
            Assert.Null(PageMods.About.Get(a));
        }
        finally
        {
            PageMods.About.ResetForTests();
            ModCatalog.Sources = previous;
        }
    }
}
