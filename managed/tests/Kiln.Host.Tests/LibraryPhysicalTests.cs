// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryPhysicalTests : ModsFixture
{
    private static string Source(string name, bool control) => Path.Combine(
        Environment.GetEnvironmentVariable("KILN_OBSERVATION_PACKAGES") ?? throw new InvalidOperationException("Pack the fixtures first."),
        control ? "controls" : "", name + "-1.0.0.kiln");
    private void InstallPackages(bool reverse = false, bool fault = false)
    {
        string[] names = ["voyager", "pioneer", "watcher", "guide", "pulse"];
        for (var i = 0; i < names.Length; ++i)
            File.Copy(Source(names[i], fault && names[i] == "watcher"), Path.Combine(ModsDir, (reverse ? 5 - i : i) + ".kiln"));
    }

    private ModManager Start(FakeHost host, LibraryNativeFixture native, int expected = 5)
    {
        var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, Observations = native.Host });
        manager.PreparePackageFiles();
        manager.LoadAll();
        Assert.True(manager.Mods.Count == expected, host.Dump());
        manager.LibraryWorldChanged(LibraryRole.Authority, 11, "test-world");
        manager.Pre(Tick(1), []);
        return manager;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndependentAliasesOneActionAndOnlyTheTypedQueryNeedsItsObservation(bool reverse)
    {
        InstallPackages(reverse);
        var host = new FakeHost();
        using var native = new LibraryNativeFixture { Installing = true };
        using var manager = Start(host, native);
        CheckBothAliases(manager, host, native);
        Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckBothAliases(ModManager manager, FakeHost host, LibraryNativeFixture native)
    {
        Assert.All(manager.Mods, m => Assert.False(m.Manifest.Advanced));
        Assert.Equal(1, native.Host.Catalog.Used);
        Assert.Equal(3, native.Registered);
        Assert.Equal(["pioneer", "voyager"], native.Proofs.Keys.Order().ToArray());
        Assert.True(host.Has("Watcher setup AcceptedPending AcceptedPending"), host.Dump());
        Assert.True(host.Has("Guide Pending"), host.Dump());
        native.Installing = false;
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Watcher primary Ready r2, secondary Ready"), host.Dump());
        Assert.True(host.Has("Guide destination 0"), host.Dump());
        Assert.Equal(0u, native.Originals);
        native.Dispatch(42);
        Assert.Equal(1u, native.Originals);
        Assert.Collection(host.Lines.Where(l => l.EndsWith(" 42")),
            l => Assert.Contains("Watcher departure", l), l => Assert.Contains("Pulse departure", l),
            l => Assert.Contains("Watcher audit", l));
        manager.Pre(Tick(3), []);
        Assert.True(host.Has("Guide destination 42"), host.Dump());
        Assert.True(host.Has("Watcher next tick 42"), host.Dump());

        native.Dispatch(43);
        manager.LibraryWorldChanged(LibraryRole.Authority, 12, "world-b");
        manager.Pre(Tick(4), []);
        Assert.False(host.Has("Watcher next tick 43"), host.Dump());
        Assert.Equal(2, host.Lines.Count(l => l.Contains("Guide destination 0")));
        native.Dispatch(44);
        native.Proofs["voyager"].Hold();
        manager.Pre(Tick(5), []);
        Assert.True(host.Has("Guide Unavailable"), host.Dump());
        Assert.False(host.Has("Watcher next tick 44"), host.Dump());
        native.Dispatch(45);
        Assert.False(host.Has("Watcher departure 45"), host.Dump());
        Assert.True(host.Has("Watcher audit 45"), host.Dump());
        Assert.True(host.Has("Pulse departure 45"), host.Dump());
        Assert.True(manager.Unload("voyager", out _));
        native.Dispatch(46);
        Assert.Single(host.Lines, l => l.Contains("Pulse departure 46"));
        Assert.False(host.Has("Watcher audit 46"), host.Dump());
        Assert.True(manager.Unload("pioneer", out _));
        native.Dispatch(47);
        Assert.False(host.Has("Pulse departure 47"), host.Dump());
        Assert.Equal(6u, native.Originals);
        Assert.Equal(3, native.Destroyed);
        Assert.Empty(manager.Mods);
    }

    [Fact]
    public void OneHundredPhysicalReloadsReuseTheSiteAndReleaseEveryCallback()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var retained = new List<WeakReference>();
        for (var i = 1; i <= 100; ++i)
        {
            ReplaceObserver(manager, host, native, retained, i);
            Assert.Equal(1, native.Host.Catalog.Used);
            Assert.Equal(3 + 2 * i, native.Registered);
            Assert.Equal(2 * i, native.Destroyed);
            Assert.Equal(5 + 3 * i, host.OwnerIds.Count);
            Assert.Equal(3 * i, host.Revoked.Count);
            if (i % 10 == 0)
            {
                Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
                Assert.All(retained, r => Assert.False(r.IsAlive));
            }
        }
        Assert.Equal(100u, native.Originals);
        Assert.Equal(0u, native.Faults);
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Watcher departure ")));
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Watcher audit ")));
        Assert.Equal(100, host.Lines.Count(line => line.Contains("Pulse departure ")));
        manager.UnloadAll("done");
        Assert.Equal(native.Registered, native.Destroyed);
        Assert.Equal(host.OwnerIds.Keys.Order(), host.Revoked.Order());
        native.Dispatch(1001);
        Assert.Equal(101u, native.Originals);
        Assert.DoesNotContain(host.Lines, line => line.EndsWith(" 1001", StringComparison.Ordinal));
        Assert.True(manager.CollectAndCountLeaks(out var final) == 0, string.Join(", ", final));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReplaceObserver(ModManager manager, FakeHost host, LibraryNativeFixture native,
        List<WeakReference> retired, int step)
    {
        var keep = manager.Find("pulse")!.Owner;
        var before = manager.Find("watcher")!;
        var source = before.Library!.Members["watcher:api.last"].Source!;
        retired.Add(new(source));
        retired.Add(new(before.Context));
        native.Dispatch((uint)step);
        manager.Pre(Tick((ulong)step + 1), []);
        Assert.Contains(host.Lines, line => line.EndsWith($"Guide destination {step}", StringComparison.Ordinal));
        Assert.True(manager.Reload("voyager", out var why), why);
        Assert.Equal(LibraryStatus.StaleGeneration, source.Effective);
        Assert.NotEqual(before.Owner, manager.Find("watcher")!.Owner);
        Assert.Equal(keep, manager.Find("pulse")!.Owner);
    }

    [Fact]
    public void ManagedFaultClosesTwoAliasesBeforeNoticeAndDoesNotAffectTheOtherOwner()
    {
        InstallPackages(fault: true);
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var source = manager.Find("watcher")!.Library!.Members["watcher:api.last"].Source!;
        var during = new List<LibraryStatus>();
        native.AtDisable = () => during.Add(source.Effective);
        native.Dispatch(uint.MaxValue);
        Assert.Equal(1u, native.Faults);
        Assert.Equal(1, manager.Find("watcher")!.Faults);
        Assert.Equal(0, manager.Find("pulse")!.Faults);
        Assert.Equal(2, native.Notices);
        Assert.Equal([LibraryStatus.Unavailable, LibraryStatus.Unavailable], during);
        native.Dispatch(18);
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Guide Unavailable"), host.Dump());
        Assert.True(host.Has("Watcher primary Disabled r3, secondary Disabled"), host.Dump());
        Assert.False(host.Has("Watcher next tick"), host.Dump());
        Assert.False(host.Has("Watcher departure 18"), host.Dump());
        Assert.False(host.Has("Watcher audit"), host.Dump());
        Assert.Equal(2, host.Lines.Count(l => l.Contains("Pulse departure")));
        Assert.Equal(2u, native.Originals);
        manager.UnloadAll("done");
        Assert.Equal(3, native.Destroyed);
    }

    [Fact]
    public void OneMissingProofDoesNotRetireAnIndependentlyVerifiedAlias()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        native.Source.Missing.Add("voyager");
        using var manager = Start(host, native, expected: 2);
        Assert.True(host.Has("voyager:api.depart"), host.Dump());
        Assert.False(host.Has("Voyager declares"));
        Assert.DoesNotContain("mod:watcher", host.OwnerIds.Values);
        Assert.DoesNotContain("mod:guide", host.OwnerIds.Values);
        native.Dispatch(31);
        Assert.Single(host.Lines, line => line.Contains("Pulse departure 31"));
        manager.UnloadAll("done");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedRegistrationOrPublicationReleasesEveryAcceptedContext(bool registration)
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture { FailPublish = !registration, RefuseAt = registration ? 2 : 0 };
        using var manager = Start(host, native, expected: 0);
        native.Dispatch(24);
        Assert.Equal(1u, native.Originals);
        Assert.Equal(registration ? 1 : 3, native.Registered);
        Assert.Equal(native.Registered, native.Destroyed);
        Assert.False(host.Has("departure 24"));
        Assert.True(host.Has("observation"), host.Dump());
    }

    [Fact]
    public void CorrectedPrivateMappingRepairsOnlyTheAffectedAliasWithoutRebuildingTheQueryConsumer()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var guide = Path.Combine(ModsDir, "3.kiln");
        var original = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(guide));
        var incumbent = manager.Find("pulse")!.Owner;
        native.Proofs["voyager"].Hold();
        native.Dispatch(61);
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Guide Unavailable"), host.Dump());
        Assert.True(host.Has("Pulse departure 61"));
        Assert.False(host.Has("Watcher departure 61"));
        var package = Path.Combine(ModsDir, "0.kiln");
        Rewrite(package, "kiln.mod.json", text =>
        {
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            manifest["libraries"]!["provides"]![0]!["mapping"] = "fixed";
            return manifest.ToJsonString();
        });
        foreach (var file in new[] { "gameFunctions.json", "sigdb/server.json" })
            Rewrite(package, file, text => text.Replace("voyager/depart", "voyager/fixed", StringComparison.Ordinal));
        native.Verify = claim => claim.Owner != "voyager" || claim.Entry.Symbol == "voyager/fixed"
            ? native.Source.Verify(claim) : null;
        Assert.True(manager.Reload("voyager", out var reason), reason);
        Assert.Equal(incumbent, manager.Find("pulse")!.Owner);
        Assert.Equal(original, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(guide)));
        native.Dispatch(62);
        manager.Pre(Tick(3), []);
        Assert.Single(host.Lines, l => l.Contains("Watcher departure 62"));
        Assert.Single(host.Lines, l => l.Contains("Pulse departure 62"));
        Assert.True(host.Has("Guide destination 62"), host.Dump());
        Assert.Equal(1, native.Host.Catalog.Used);
        manager.UnloadAll("done");
    }

    [Fact]
    public void ChangingTheRequiredSourceWithoutRebuildingFailsBeforeAnyRetirement()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var owner = manager.Find("watcher")!.Owner;
        var package = Path.Combine(ModsDir, "2.kiln");
        Rewrite(package, "kiln.mod.json", text =>
        {
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            manifest["libraries"]!["observations"]!["api.last"] = "pioneer:api.leave";
            return manifest.ToJsonString();
        });
        Assert.Contains("contract pin", ModCandidate.Read(package).Error);
        Assert.False(manager.Reload("watcher", out _));
        Assert.Equal(owner, manager.Find("watcher")!.Owner);
        Assert.Equal(0, native.Destroyed);
        manager.UnloadAll("done");
    }

    private static void Rewrite(string package, string file, Func<string, string> edit)
    {
        using var archive = ZipFile.Open(package, ZipArchiveMode.Update);
        var entry = archive.GetEntry(file)!;
        string before;
        using (var reader = new StreamReader(entry.Open())) before = reader.ReadToEnd();
        entry.Delete();
        using var writer = new StreamWriter(archive.CreateEntry(file).Open());
        writer.Write(edit(before));
    }

    [Fact]
    public void ChangedPhysicalClaimCannotTearDownAWorkingGeneration()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var before = manager.Find("watcher")!.Owner;
        native.Verify = claim => native.Source.Verify(claim, 101);
        Assert.False(manager.Reload("voyager", out var error));
        Assert.Contains("compatible observation mapping", error);
        Assert.Equal(before, manager.Find("watcher")!.Owner);
        Assert.Equal(0, native.Destroyed);
        native.Dispatch(19);
        manager.Pre(Tick(2), []);
        Assert.True(host.Has("Guide destination 19"), host.Dump());
        manager.UnloadAll("done");
    }

    [Fact]
    public void LateRequiredFailureSeesOnlyTheUnchangedAliasAndRestoresOneFreshGeneration()
    {
        InstallPackages();
        var host = new FakeHost();
        using var native = new LibraryNativeFixture();
        using var manager = Start(host, native);
        var before = manager.Find("watcher")!.Owner;
        var old = manager.Find("watcher")!.Library!.Members["watcher:api.last"].Source!;
        var incumbent = manager.Find("pulse")!.Owner;
        File.Copy(Source("guide", true), Path.Combine(ModsDir, "3.kiln"), true);
        using var entered = new AutoResetEvent(false);
        using var resume = new AutoResetEvent(false);
        using var done = new ManualResetEvent(false);
        host.OnLine = line =>
        {
            if (!line.Contains("Guide ready to finish setup")) return;
            entered.Set();
            if (!resume.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        // Pause the loader on a separate thread. The real registered world thread observes
        // one action while each Guide setup (candidate and restoration) is still provisional.
        var ok = true;
        var why = "";
        Exception? failure = null;
        var loader = new Thread(() =>
        {
            try { ok = manager.Reload("voyager", out why); }
            catch (Exception e) { failure = e; }
            finally { done.Set(); }
        });
        loader.Start();
        var visits = 0;
        while (WaitHandle.WaitAny([entered, done], TimeSpan.FromSeconds(15)) == 0)
        {
            try { native.Dispatch((uint)++visits + 100); }
            finally { resume.Set(); }
        }
        Assert.True(loader.Join(TimeSpan.FromSeconds(15)));
        host.OnLine = null;
        Assert.Null(failure);
        Assert.False(ok);
        Assert.Contains("restored", why);
        Assert.Equal(2, visits);
        Assert.DoesNotContain(host.Lines, l => l.Contains("Watcher departure 10"));
        Assert.Equal(2, host.Lines.Count(l => l.Contains("Pulse departure 10")));
        Assert.Equal(incumbent, manager.Find("pulse")!.Owner);
        Assert.NotEqual(before, manager.Find("watcher")!.Owner);
        Assert.Equal(LibraryStatus.StaleGeneration, old.Effective);
        native.Dispatch(110);
        manager.Pre(Tick(2), []);
        Assert.Single(host.Lines, line => line.Contains("Watcher departure 110"));
        Assert.Single(host.Lines, line => line.Contains("Watcher audit 110"));
        Assert.Single(host.Lines, line => line.Contains("Pulse departure 110"));
        Assert.True(host.Has("Guide destination 110"), host.Dump());
        Assert.Equal(1, native.Host.Catalog.Used);
        Assert.Equal(3u, native.Originals);
        manager.UnloadAll("done");
    }
}
#endif
