// SPDX-License-Identifier: MIT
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
