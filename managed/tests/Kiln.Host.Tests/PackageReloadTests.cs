// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class PackageReloadTests : ModsFixture
{
    private string Pack(string version = "1.0.0", string name = "hello.kiln", string? feature = null)
    {
        var folder = Install("Hello", "_staging");
        var manifest = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["version"] = version;
        json["side"] = "both";
        if (feature is not null) json["features"] = new JsonArray(feature);
        File.WriteAllText(manifest, json.ToJsonString());
        var path = Path.Combine(ModsDir, name);
        var staged = Path.Combine(Root, "next.kiln");
        ZipFile.CreateFromDirectory(folder, staged);
        Directory.Delete(folder, true);
        File.Move(staged, path, true);
        return path;
    }

    /// <summary>A package of a manifest alone (a mod without code), moved into place like a finished download.</summary>
    private string PackData(string id, string version, string dependencies = "", string features = "", string side = "server")
    {
        var staged = Path.Combine(Root, "next.kiln");
        using (var zip = ZipFile.Open(staged, ZipArchiveMode.Create))
        using (var entry = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open()))
            entry.Write($$"""{ "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "side": "{{side}}", "apiVersion": "0.2", "features": [{{features}}], "dependencies": { {{dependencies}} } }""");
        var path = Path.Combine(ModsDir, id + ".kiln");
        File.Move(staged, path, true);
        return path;
    }

    private const string OnEngine = "\"engine\": \">=1.0.0\"";

    [Fact]
    public void A_dependent_package_that_is_gone_from_disk_does_not_hold_up_its_providers_update()
    {
        PackData("engine", "1.0.0");
        var gone = PackData("gone", "1.0.0", OnEngine);
        PackData("stays", "1.0.0", OnEngine);
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        Assert.Equal(3, mods.Mods.Count);
        File.Delete(gone);
        PackData("engine", "1.1.0");
        var r = mods.ReloadCore("engine");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("reloaded engine 1.1.0 with stays; gone stays unloaded: its files are gone from disk", r.Message);
        Assert.Equal(["engine", "stays"], mods.Mods.Select(m => m.Id).Order());
        Assert.Null(Kiln.Mods.Get("gone"));

        // the updated mod's own package gone: nothing to load from, so the running version stays
        File.Delete(Path.Combine(ModsDir, "engine.kiln"));
        var running = mods.Mods.ToArray();
        Assert.False(mods.ReloadCore("engine").Ok);
        Assert.Equal(running, mods.Mods);
    }

    // Removed after the reload took its bytes: the mod comes back from them, as an update written in that moment does not count.
    [Fact]
    public void A_dependent_package_removed_during_the_reload_still_comes_back()
    {
        PackData("engine", "1.0.0");
        var late = PackData("late", "1.0.0", OnEngine);
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        PackData("engine", "1.1.0");
        host.OnLine = line => { if (line.StartsWith("mod late unloaded", StringComparison.Ordinal)) File.Delete(late); };
        var r = mods.ReloadCore("engine");
        Assert.False(File.Exists(late));
        Assert.True(r.Ok, r.Message);
        Assert.Equal("reloaded engine 1.1.0 with late", r.Message);
        Assert.NotNull(mods.Find("late"));
    }

    // engine's update waits for a dependent whose new version cannot load here. The watcher tries it again when that one changes.
    [Theory]
    [InlineData(">=1.0.0")]
    [InlineData(">=1.1.0")]  // the fixed version needs the update that was refused for the broken one's sake
    [InlineData(null)]       // removed instead of fixed
    public void An_update_refused_for_a_dependent_goes_in_when_the_dependent_changes(string? engine)
    {
        PackData("engine", "1.0.0");
        PackData("user", "1.0.0", OnEngine);
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        var user = PackData("user", "1.1.0", OnEngine, "\"no.such.feature\"");
        PackData("engine", "1.1.0");
        Run(mods, () => Kiln.Mods.Get("engine")!.Error is not null, max: 1000, sleepMs: 5);
        Assert.StartsWith("mod user 1.1.0 not loaded: needs feature no.such.feature, unavailable on this game build. ", Kiln.Mods.Get("engine")!.Error);
        Run(mods, () => false, max: 80, sleepMs: 5);  // the notices of both files are through
        Assert.Equal(before, mods.Mods);

        if (engine is null) File.Delete(user);
        else PackData("user", "1.2.0", $"\"engine\": \"{engine}\"");
        Run(mods, () => mods.Find("engine")?.Manifest.Version == "1.1.0" && (engine is null || mods.Find("user")?.Manifest.Version == "1.2.0"),
            max: 1000, sleepMs: 5);
        Assert.True(mods.Find("engine")?.Manifest.Version == "1.1.0", host.Dump());
        Assert.Equal(engine is null ? null : "1.2.0", mods.Find("user")?.Manifest.Version);
        Assert.Null(Kiln.Mods.Get("engine")!.Error);
    }

    // The same refused files seen again: the retry asks once more and says nothing new.
    [Fact]
    public void A_refused_update_that_is_tried_again_is_reported_once_and_the_retries_end()
    {
        while (PackageFileNotices.Pending.TryDequeue(out _)) { }
        PackData("engine", "1.0.0", side: "both");
        PackData("user", "1.0.0", OnEngine, side: "both");
        var host = new FakeHost();
        using var mods = NewManager(host, new ModManagerOptions { Side = ManifestSide.Client, HasFeature = name => name != "no.such.feature" });
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        Assert.Equal(2, before.Length);
        int Said() { lock (host.Lines) return host.Lines.Count(l => l.Contains("mod user 1.1.0 not loaded", StringComparison.Ordinal)); }
        for (var round = 0; round < 2; round++)
        {
            PackData("engine", "1.1.0", side: "both");
            PackData("user", "1.1.0", OnEngine, "\"no.such.feature\"", side: "both");
            Run(mods, () => false, max: 160, sleepMs: 5);  // both files, and the retry the second one asks for
            Assert.Equal(2, Said());  // one for each file
        }
        Assert.Equal(2, PackageFileNotices.Pending.Count);
        Assert.Equal(before, mods.Mods);
        lock (host.Lines) host.Lines.Clear();
        Run(mods, () => false, max: 160, sleepMs: 5);
        Assert.Empty(host.Lines);  // nothing left to try
        while (PackageFileNotices.Pending.TryDequeue(out _)) { }
    }

    // Both files are updated, and the user's new version needs a symbol that engine's new version ships. Seen first, the user's update
    // waits. Then engine's goes in with it, which is what brings the symbol.
    [Fact]
    public void An_update_goes_in_when_a_dependents_update_needs_what_it_registers()
    {
        const string symbol = "sig/engine/New";
        var there = false;
        PackData("engine", "1.0.0");
        PackData("user", "1.0.0", OnEngine);
        var host = new FakeHost { Feature = _ => false };
        using var mods = NewManager(host, new ModManagerOptions
        {
            Capability = name => there && name == symbol ? new(name, CapabilityState.Available, CapabilityReason.None, "", "sigdb")
                : new(name, CapabilityState.Unavailable, CapabilityReason.Unknown, "no capability of this name is registered", ""),
        });
        mods.LoadAll();
        var before = mods.Mods.ToArray();
        host.OnLine = line => there |= line.StartsWith("mod engine 1.1.0 loaded", StringComparison.Ordinal);
        PackData("user", "1.1.0", OnEngine, $"\"{symbol}\"");
        Run(mods, () => Kiln.Mods.Get("user")!.Error is not null, max: 1000, sleepMs: 5);
        Assert.Equal(before, mods.Mods);
        PackData("engine", "1.1.0");
        Run(mods, () => mods.Find("engine")?.Manifest.Version == "1.1.0", max: 1000, sleepMs: 5);
        Assert.True(mods.Find("engine")?.Manifest.Version == "1.1.0", host.Dump());
        Assert.True(host.Has("reload engine: reloaded engine, but not all dependents came back: user"), host.Dump());
        Assert.True(mods.Reload("user", out var error), error);
        Assert.Equal("1.1.0", mods.Find("user")!.Manifest.Version);
    }

    [Fact]
    public void Hot_package_update_honors_a_folder_that_arrived_after_startup()
    {
        Pack();
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        var folder = InstallHello();
        var file = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(file))!; json["side"] = "both";
        File.WriteAllText(file, json.ToJsonString());
        Pack("1.1.0");
        Run(mods, () => mods.Find("hello")?.Directory == folder, max: 1000, sleepMs: 5);
        Assert.Equal(folder, mods.Find("hello")!.Directory);
        Assert.Equal(folder, Kiln.Mods.Get("hello")!.Directory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unreadable_entry_assembly_does_not_unload_the_working_version(bool nativeImage)
    {
        var path = Pack();
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        var old = mods.Find("hello");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.GetEntry("Hello.dll")!.Delete();
            using var entry = zip.CreateEntry("Hello.dll").Open();
            if (!nativeImage) entry.WriteByte(0);
            else
            {
                // Use the fixture assembly's valid PE headers with no CLI directory.
                var bytes = File.ReadAllBytes(typeof(PackageReloadTests).Assembly.Location);
                using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(bytes));
                var headers = pe.PEHeaders;
                var directories = headers.PEHeaderStartOffset + (headers.PEHeader!.Magic == System.Reflection.PortableExecutable.PEMagic.PE32 ? 96 : 112);
                Array.Clear(bytes, directories + 14 * 8, 8);
                entry.Write(bytes);
            }
        }
        Assert.False(mods.Reload("hello", out _));
        Assert.Same(old, mods.Find("hello"));
    }

    [Fact]
    public void Watcher_does_not_load_a_replacement_for_a_different_profile_id()
    {
        var path = Pack();
        using var mods = NewManager(new FakeHost(), new ModManagerOptions {
            Profile = new HostProfile { Mode = ProfileMode.Active, Dropins = false, Folders = [new("another-id", null, path, true)] },
        });
        mods.LoadAll();
        Pack("1.1.0");
        Run(mods, () => mods.Find("hello") != null, max: 180, sleepMs: 5);
        Assert.Null(mods.Find("hello"));
    }

    [Fact]
    public void Deleted_package_keeps_its_running_snapshot_and_reports_why()
    {
        var path = Pack();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var old = mods.Find("hello");
        File.Delete(path);
        Run(mods, () => host.Has("removed"), max: 200, sleepMs: 5);
        Assert.True(host.Has("removed"), host.Dump());
        Assert.Same(old, mods.Find("hello"));
    }

    [Fact]
    public void A_later_disk_update_does_not_change_the_accepted_reload_snapshot()
    {
        var path = Pack();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        Pack("1.1.0");
        host.OnLine = line => { if (line.StartsWith("mod hello unloaded")) Pack("1.2.0"); };
        Assert.True(mods.Reload("hello", out var error), error);
        host.OnLine = null;
        var context = mods.Find("hello")!.ModContext;
        Assert.Equal("1.1.0", context.Info.Version);
        Assert.Contains("1.1.0", context.Files.ReadText(Manifest.FileName));
        Assert.Equal(context.Files.PhysicalDirectory, ModFiles.ContentDirectory(path));
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "state", $"mod-files-{Environment.ProcessId}.json")))!;
        Assert.Equal(context.Files.PhysicalDirectory, index["mods"]![0]!["directory"]!.GetValue<string>());
    }

    [Fact]
    public void Client_runtime_refusal_is_queued_once_for_a_toast()
    {
        while (PackageFileNotices.Pending.TryDequeue(out _)) { }
        var path = Pack();
        using var mods = NewManager(new FakeHost(), new ModManagerOptions { Side = ManifestSide.Client });
        mods.LoadAll();
        var first = mods.Find("hello");
        File.WriteAllText(path, "not a zip");
        Assert.False(mods.Reload("hello", out _));
        Assert.True(PackageFileNotices.Pending.TryDequeue(out var notice));
        Assert.Contains("zip", notice);
        Assert.False(mods.Reload("hello", out _));
        Assert.Empty(PackageFileNotices.Pending);
        Assert.Same(first, mods.Find("hello"));
    }

    [Fact]
    public void Hot_reload_watches_profile_packages_outside_the_dropin_directory()
    {
        var path = Pack();
        var profilePath = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "library")).FullName, "hello.kiln");
        File.Move(path, profilePath);
        using var mods = NewManager(new FakeHost(), new ModManagerOptions {
            Profile = new HostProfile { Mode = ProfileMode.Active, Dropins = false, Folders = [new("hello", null, profilePath, true)] },
        });
        mods.LoadAll();
        File.Move(Pack("1.1.0"), profilePath, true);
        Run(mods, () => mods.Find("hello")?.Manifest.Version == "1.1.0", max: 1000, sleepMs: 5);
        Assert.Equal("1.1.0", mods.Find("hello")!.Manifest.Version);
        Assert.Equal(profilePath, mods.Find("hello")!.Directory);
    }

    [Fact]
    public void Hot_reload_also_discovers_a_new_package()
    {
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        Pack();
        Run(mods, () => mods.Find("hello") is not null, max: 1000, sleepMs: 5);
        Assert.NotNull(mods.Find("hello"));
    }

    [Fact]
    public void Reload_finds_a_new_package_by_manifest_id_not_its_versioned_filename()
    {
        using var mods = NewManager(new FakeHost());
        Pack(name: "hello-1.0.0.kiln");
        Assert.True(mods.Reload("hello", out var error), error);
        Assert.Equal("1.0.0", mods.Find("hello")!.Manifest.Version);
    }

    [Fact]
    public void Package_rename_and_update_reload_the_new_source_and_publish_its_cache()
    {
        var path = Pack();
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        var old = mods.Find("hello")!.ModContext.Files.PhysicalDirectory;
        File.Delete(path);
        var next = Pack("1.1.0", "hello-1.1.0.kiln");
        Assert.True(mods.Reload("hello", out var error), error);
        Assert.Equal(next, mods.Find("hello")!.Directory);
        Assert.Equal("1.1.0", mods.Find("hello")!.Manifest.Version);
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "state", $"mod-files-{Environment.ProcessId}.json")))!;
        Assert.Equal(next, index["mods"]![0]!["source"]!.GetValue<string>());
        Assert.NotEqual(old, index["mods"]![0]!["directory"]!.GetValue<string>());
    }

    [Fact]
    public void Corrupt_update_is_refused_without_unloading_the_running_instance()
    {
        var path = Pack();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var first = mods.Find("hello");
        File.WriteAllText(path, "not a zip");
        Assert.False(mods.Reload("hello", out var error));
        Assert.Contains("zip", error);
        Assert.Same(first, mods.Find("hello"));
        Assert.True(host.Has("zip"), host.Dump());
    }

    // The manifest reads and the entry assembly is there, so the snapshot is accepted: the resolver refuses the version.
    [Fact]
    public void An_update_this_game_build_cannot_load_leaves_the_running_instance_and_says_why_once()
    {
        while (PackageFileNotices.Pending.TryDequeue(out _)) { }
        Pack();
        using var mods = NewManager(new FakeHost(), new ModManagerOptions { Side = ManifestSide.Client, HasFeature = name => name != "no.such.feature" });
        mods.LoadAll();
        var first = mods.Find("hello");
        Pack("1.1.0", feature: "no.such.feature");
        Assert.False(mods.Reload("hello", out var error));
        Assert.Equal("mod hello 1.1.0 not loaded: needs feature no.such.feature, unavailable on this game build. The running version stays loaded", error);
        Assert.Same(first, mods.Find("hello"));
        Assert.Equal(error, Kiln.Mods.Get("hello")!.Error);
        Assert.True(PackageFileNotices.Pending.TryDequeue(out var notice));
        Assert.Equal(error, notice);
        Assert.False(mods.Reload("hello", out _));
        Assert.Empty(PackageFileNotices.Pending);
        // a version that loads clears the notice
        Pack("1.2.0");
        Assert.True(mods.Reload("hello", out error), error);
        Assert.Null(Kiln.Mods.Get("hello")!.Error);
    }

    [Fact]
    public void Hot_reload_watches_the_package_file_and_does_not_treat_kilnpack_as_a_mod()
    {
        Pack();
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        File.WriteAllText(Path.Combine(ModsDir, "not-a-mod.kilnpack"), "not a zip");
        Pack("1.1.0");
        Run(mods, () => mods.Find("hello")?.Manifest.Version == "1.1.0", max: 1000, sleepMs: 5);
        Assert.Equal("1.1.0", mods.Find("hello")!.Manifest.Version);
        Assert.DoesNotContain(mods.Records, r => r.Directory.EndsWith(".kilnpack"));
    }

    [Fact]
    public void A_new_folder_wins_when_reloading_a_previously_packaged_mod()
    {
        Pack();
        using var mods = NewManager(new FakeHost());
        mods.LoadAll();
        var folder = InstallHello();
        var file = Path.Combine(folder, Manifest.FileName);
        var json = JsonNode.Parse(File.ReadAllText(file))!; json["side"] = "both";
        File.WriteAllText(file, json.ToJsonString());
        Assert.True(mods.Reload("hello", out var error), error);
        Assert.Equal(folder, mods.Find("hello")!.Directory);
        Assert.Equal(folder, Kiln.Mods.Get("hello")!.Directory);
        Assert.Contains(mods.Records, r => r.Directory.EndsWith(".kiln") && r.State == ModState.Skipped && r.Error!.Contains("folder wins"));
    }
}
