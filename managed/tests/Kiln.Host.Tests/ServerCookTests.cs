// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class ServerCookTests : IDisposable
{
    private readonly string _root;

    public ServerCookTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "kiln-server-cook-tests-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string RepoRoot([CallerFilePath] string self = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", ".."));

    private sealed class TestHost : IHostServices
    {
        private ulong _next = 1;
        public List<(LogLevel Level, string Text)> Logs { get; } = [];
        public ulong OwnerCreate(string id) => _next++;
        public void OwnerRevoke(ulong owner) { }
        public void Log(LogLevel level, string text) { lock (Logs) Logs.Add((level, text)); }
    }

    private (string Game, string KilnDir, string Mods, string Data, string Config, string State) MakeServer(string name)
    {
        var game = Path.Combine(_root, name);
        var kiln = Path.Combine(game, "kiln");
        var mods = Path.Combine(kiln, "mods");
        var data = Path.Combine(kiln, "data");
        var config = Path.Combine(kiln, "config");
        var state = Path.Combine(kiln, "state");
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(game, "enshrouded_server.exe"), "MZ fake");
        File.WriteAllText(Path.Combine(game, "enshrouded_server.kfc"), "fake kfc");
        return (game, kiln, mods, data, config, state);
    }

    private static string WriteMod(string modsDir, string id, string? depsJson = null, string side = "both")
    {
        var dir = Path.Combine(modsDir, id);
        Directory.CreateDirectory(dir);
        var deps = depsJson is null ? "" : $", \"dependencies\": {depsJson}";
        File.WriteAllText(Path.Combine(dir, "kiln.mod.json"),
            $$"""{"id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "apiVersion": "{{Kiln.Mods.RuntimeApiVersion}}", "side": "{{side}}"{{deps}}}""");
        return dir;
    }

    private static string MakeFakeTools(string root)
    {
        foreach (var (_, script, _) in ServerCookPython.Tools)
        {
            var p = Path.Combine(root, script.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "# fake tool\n");
        }
        var kfc = Path.Combine(root, "tools", "kfc", "kfc", "archive.py");
        Directory.CreateDirectory(Path.GetDirectoryName(kfc)!);
        File.WriteAllText(kfc, "def zstd_backend(): return 'stdlib'\n");
        return root;
    }

    private static (string ZipPath, string Sha256) MakeZip(string path, params (string Name, string Body)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var z = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (name, body) in entries)
            {
                var e = z.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(body);
            }
        }
        var (sha, _) = ServerCookHash.Sha256File(path);
        return (path, sha);
    }

    // ---- Config & Pin Parity ----

    [Fact]
    public void Config_Defaults_Download_Off_And_Enabled_On()
    {
        var logs = new List<(LogLevel, string)>();
        var cfg = ServerCookConfig.Read(Path.Combine(_root, "missing-config"), (l, t) => logs.Add((l, t)));
        Assert.True(cfg.Enabled);
        Assert.False(cfg.Download);  // zero unconsented network requests at server start
        Assert.Null(cfg.Python);
        Assert.Equal(ServerCookConfig.DefaultTimeoutSeconds, cfg.TimeoutSeconds);
        Assert.Equal(ServerCookConfig.DefaultQuietTimeoutSeconds, cfg.QuietTimeoutSeconds);
        Assert.Equal(0, cfg.MemoryLimitMb);
        Assert.Equal(0, cfg.MaxJobs);
        Assert.Empty(logs);
    }

    [Fact]
    public void Config_Corrupt_Json_Fails_Closed_Without_Downloading()
    {
        var dir = Path.Combine(_root, "bad-cfg");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "cook.json"), "{ not valid json");
        var logs = new List<(LogLevel, string)>();
        var cfg = ServerCookConfig.Read(dir, (l, t) => logs.Add((l, t)));
        Assert.False(cfg.Enabled);
        Assert.False(cfg.Download);
        Assert.True(cfg.Unreadable);
        Assert.Contains(logs, l => l.Item1 == LogLevel.Warn && l.Item2.Contains("unreadable"));
    }

    [Fact]
    public void Pinned_Python_Matches_Fetch_Python_Script()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "package", "fetch-python.sh"));
        var version = Regex.Match(script, @"^VERSION=(\S+)$", RegexOptions.Multiline).Groups[1].Value;
        var sha = Regex.Match(script, @"^SHA256=([0-9a-f]{64})$", RegexOptions.Multiline).Groups[1].Value;
        Assert.Equal(ServerCookConfig.PinnedPythonVersion, version);
        Assert.Equal(ServerCookConfig.PinnedPythonSha256, sha);
        Assert.Equal(ServerCookConfig.PinnedPythonUrl, $"https://www.python.org/ftp/python/{version}/python-{version}-embed-amd64.zip");
    }

    // ---- kdh1 Mod Identity Parity ----

    [Fact]
    public void ModIdentity_Matches_All_Dirhash_Fixtures()
    {
        var dirhashRoot = Path.Combine(RepoRoot(), "schema", "fixtures", "dirhash");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dirhashRoot, "expected.json")));
        var identity = doc.RootElement.GetProperty("identity");
        var count = 0;
        foreach (var prop in identity.EnumerateObject())
        {
            var caseDir = Path.Combine(dirhashRoot, "cases", prop.Name);
            var expected = prop.Value.GetString()!;
            var actual = ServerCookHash.ModIdentity(caseDir);
            Assert.Equal(expected, actual);
            count++;
        }
        Assert.True(count >= 15);
    }

    // ---- Point 1 & Point 3: Analyzer Classification ----

    [Fact]
    public void Analyzer_Distinguishes_Plain_ClientOnly_And_ServerNeeded_Mods()
    {
        var (game, _, mods, _, _, _) = MakeServer("analyze");
        var build = ServerCookHash.GameBuild(game);
        var state = new ServerCookHash.CookedStateDoc();

        // 1. Plain mod (no cook.json, no blocks) -> None
        var plain = WriteMod(mods, "plain-mod");
        var rPlain = ServerCookAnalyzer.Inspect(game, "plain-mod", "Plain", plain, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.None, rPlain.Kind);
        Assert.Null(rPlain.DueJob);

        // 2. Plain item-only blocks/*.json -> None (does not falsely trigger cooking!)
        var items = WriteMod(mods, "items-mod");
        Directory.CreateDirectory(Path.Combine(items, "blocks"));
        File.WriteAllText(Path.Combine(items, "blocks", "items.json"), """{"format": 1, "items": {"sword": {"like": "IronSword"}}}""");
        var rItems = ServerCookAnalyzer.Inspect(game, "items-mod", "Items", items, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.None, rItems.Kind);
        Assert.Null(rItems.DueJob);

        // 3. Client-only modelcook recipe (sword mesh + worn look + region + boneSet) -> ClientOnly, never due on server!
        var mesh = WriteMod(mods, "mesh-only");
        Directory.CreateDirectory(Path.Combine(mesh, "assets"));
        File.WriteAllText(Path.Combine(mesh, "assets", "cook.json"), """
            {
              "format": 1, "tool": "modelcook",
              "steps": [
                {"op": "model", "name": "sword", "gltf": "src/sword.glb", "base": "m"},
                {"op": "worn", "name": "hat", "model": "models/hat.glb"},
                {"op": "region", "name": "hair", "of": "head", "bone": "Head"},
                {"op": "boneSet", "name": "cape", "model": "models/cape.glb"}
              ]
            }
            """);
        var rMesh = ServerCookAnalyzer.Inspect(game, "mesh-only", "Mesh", mesh, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.ClientOnly, rMesh.Kind);
        Assert.Null(rMesh.DueJob);

        // 4. Creature body model (skeleton != @player) -> ServerNeeded (writes .model.json)
        var body = WriteMod(mods, "creature-body");
        Directory.CreateDirectory(Path.Combine(body, "assets"));
        File.WriteAllText(Path.Combine(body, "assets", "cook.json"), """
            {"format": 1, "tool": "modelcook", "steps": [{"op": "model", "name": "golem", "gltf": "src/golem.glb", "skeleton": "golem", "base": "m"}]}
            """);
        var rBody = ServerCookAnalyzer.Inspect(game, "creature-body", "Body", body, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.ServerNeeded, rBody.Kind);
        Assert.NotNull(rBody.DueJob);
        Assert.Equal(ServerCookReason.NotCooked, rBody.DueJob!.Reason);

        // 5. Impact program recipe -> ServerNeeded
        var imp = WriteMod(mods, "impact-mod");
        Directory.CreateDirectory(Path.Combine(imp, "impact"));
        File.WriteAllText(Path.Combine(imp, "impact", "cook.json"), """{"format": 1, "tool": "impact", "steps": []}""");
        var rImp = ServerCookAnalyzer.Inspect(game, "impact-mod", "Impact", imp, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.ServerNeeded, rImp.Kind);
        Assert.NotNull(rImp.DueJob);

        // 6. Blocks with animations -> ServerNeeded
        var anim = WriteMod(mods, "anim-blocks");
        Directory.CreateDirectory(Path.Combine(anim, "blocks"));
        File.WriteAllText(Path.Combine(anim, "blocks", "mob.json"), """{"format": 1, "animations": {"walk": {"clips": "models/mob.glb"}}}""");
        var rAnim = ServerCookAnalyzer.Inspect(game, "anim-blocks", "Anim", anim, null, false, null, "1.0.0", build, state);
        Assert.Equal(ServerCookKind.ServerNeeded, rAnim.Kind);
        Assert.NotNull(rAnim.DueJob);

        // 7. Point 1 single-line format names mod, reason, and action
        var line = ServerCookAnalyzer.FormatDueLine(rImp.DueJob!, "set \"download\": true");
        Assert.DoesNotContain("\n", line);
        Assert.Contains("impact-mod", line);
        Assert.Contains("not cooked for this server yet", line);
        Assert.Contains("set \"download\": true", line);
    }

    // ---- Point 2: Python Discovery, Opt-in Download, Offline Zip, Hash Check, Spawn-Forbidden ----

    [Fact]
    public void Python_Never_Downloads_When_Download_Is_False()
    {
        var (game, kiln, _, data, _, _) = MakeServer("no-dl");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var downloadCalled = false;
        var logs = new List<(LogLevel, string)>();
        var res = ServerCookPython.Resolve(
            game, data, ServerCookConfig.Default, (l, t) => logs.Add((l, t)),
            new ServerCookPython.EnvironmentOverrides
            {
                EnvPython = "",
                PathEnv = "",
                Downloader = (_, _, _, _) => { downloadCalled = true; return Task.CompletedTask; },
                Prober = (_, _, _) => new ServerCookPython.ProbeOutcome(false, 0, 0, null, false, "none"),
            });
        Assert.False(downloadCalled);
        Assert.Equal(PythonResolutionStatus.NotFound, res.Status);
        Assert.Contains("kiln/cook/python.zip", res.Message);
    }

    [Fact]
    public void Python_OptIn_Download_Verifies_Pinned_Sha256_And_Caches()
    {
        var (game, kiln, _, data, _, _) = MakeServer("optin-dl");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var (zipPath, sha) = MakeZip(Path.Combine(_root, "good-py.zip"),
            ("python.exe", "MZ"), ("LICENSE.txt", "PSF"), ("_zstd.pyd", "zstd"),
            ("python314.zip", "std"), ("python314._pth", "python314.zip\n.\n"));
        var pin = new PinnedPythonSpec("3.14.10", "https://example.invalid/py.zip", sha, RequireWindowsEmbedEntries: true);
        var downloads = 0;
        var ov = new ServerCookPython.EnvironmentOverrides
        {
            EnvPython = "",
            PathEnv = "",
            Pin = pin,
            Downloader = (_, dest, _, _) => { downloads++; File.Copy(zipPath, dest, overwrite: true); return Task.CompletedTask; },
            Prober = (prog, _, _) => new ServerCookPython.ProbeOutcome(File.Exists(prog), 3, 14, "stdlib", false, null),
        };
        var cfg = ServerCookConfig.Default with { Download = true };
        var r1 = ServerCookPython.Resolve(game, data, cfg, (_, _) => { }, ov);
        Assert.Equal(PythonResolutionStatus.Ok, r1.Status);
        Assert.Equal(1, downloads);
        Assert.NotNull(r1.Python);
        Assert.EndsWith("python.exe", r1.Python!.Program);

        // A second start verifies the cached zip again with downloads disabled.
        var r2 = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { }, ov);
        Assert.Equal(PythonResolutionStatus.Ok, r2.Status);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public void Python_Wrong_Sha256_And_ZipSlip_Are_Refused_Without_Unpacking()
    {
        var (game, kiln, _, data, _, _) = MakeServer("bad-hash");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var (zipPath, _) = MakeZip(Path.Combine(_root, "tampered.zip"), ("python.exe", "MZ evil"));
        var pin = new PinnedPythonSpec("3.14.10", "https://example.invalid/py.zip", new string('a', 64), RequireWindowsEmbedEntries: true);

        // Tampered download refused
        var r1 = ServerCookPython.Resolve(
            game, data, ServerCookConfig.Default with { Download = true }, (_, _) => { },
            new ServerCookPython.EnvironmentOverrides
            {
                EnvPython = "",
                PathEnv = "",
                Pin = pin,
                Downloader = (_, dest, _, _) => { File.Copy(zipPath, dest, overwrite: true); return Task.CompletedTask; },
            });
        Assert.Equal(PythonResolutionStatus.HashMismatch, r1.Status);
        Assert.Contains("sha256 mismatch", r1.Message);
        Assert.False(Directory.Exists(Path.Combine(data, "cook", "python", pin.Sha256[..16])));

        // Zip-slip entry refused even if sha256 matches
        var (slipZip, slipSha) = MakeZip(Path.Combine(_root, "slip.zip"), ("../escape.txt", "bad"), ("python.exe", "MZ"));
        var slipPin = new PinnedPythonSpec("3.14.10", "https://example.invalid/slip.zip", slipSha, RequireWindowsEmbedEntries: false);
        Directory.CreateDirectory(Path.Combine(kiln, "cook"));
        File.Copy(slipZip, Path.Combine(kiln, "cook", "python.zip"), overwrite: true);
        var r2 = ServerCookPython.Resolve(
            game, data, ServerCookConfig.Default, (_, _) => { },
            new ServerCookPython.EnvironmentOverrides { EnvPython = "", PathEnv = "", Pin = slipPin });
        Assert.Equal(PythonResolutionStatus.HashMismatch, r2.Status);
        Assert.Contains("unsafe zip path", r2.Message);
    }

    [Fact]
    public void Python_PreUploaded_Zip_Unpacks_Offline_Without_Download()
    {
        var (game, kiln, _, data, _, _) = MakeServer("offline-zip");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var (zipPath, sha) = MakeZip(Path.Combine(kiln, "cook", "python.zip"),
            ("python.exe", "MZ"), ("LICENSE.txt", "PSF"), ("_zstd.pyd", "zstd"),
            ("python314.zip", "std"), ("python314._pth", "python314.zip\n.\n"));
        var pin = new PinnedPythonSpec("3.14.10", "https://example.invalid/py.zip", sha, RequireWindowsEmbedEntries: true);
        var downloadCalled = false;
        var res = ServerCookPython.Resolve(
            game, data, ServerCookConfig.Default with { Download = false }, (_, _) => { },
            new ServerCookPython.EnvironmentOverrides
            {
                EnvPython = "",
                PathEnv = "",
                Pin = pin,
                Downloader = (_, _, _, _) => { downloadCalled = true; return Task.CompletedTask; },
                Prober = (prog, _, _) => new ServerCookPython.ProbeOutcome(File.Exists(prog), 3, 14, "stdlib", false, null),
            });
        Assert.False(downloadCalled);
        Assert.Equal(PythonResolutionStatus.Ok, res.Status);
        Assert.Contains("python.zip", res.Python!.Source);
    }

    [Fact]
    public void SpawnForbidden_Host_Falls_Back_To_Point1_Line_Without_Disabling_Mod()
    {
        var (game, kiln, mods, data, config, state) = MakeServer("no-spawn");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var m = WriteMod(mods, "need-cook");
        Directory.CreateDirectory(Path.Combine(m, "impact"));
        File.WriteAllText(Path.Combine(m, "impact", "cook.json"), """{"format": 1, "tool": "impact", "steps": []}""");
        var fakePy = Path.Combine(kiln, "python", OperatingSystem.IsWindows() ? "python.exe" : "python3");
        Directory.CreateDirectory(Path.GetDirectoryName(fakePy)!);
        File.WriteAllText(fakePy, "fake");

        var host = new TestHost();
        using var manager = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var summary = ServerCookPreflight.Run(
            game, data, config, "1.0.0", manager, host.Log,
            ct: TestContext.Current.CancellationToken,
            envOverrides: new ServerCookPython.EnvironmentOverrides
            {
                EnvPython = "",
                PathEnv = "",
                Prober = (_, _, _) => new ServerCookPython.ProbeOutcome(false, 0, 0, null, SpawnForbidden: true, Error: "access denied by host policy"),
            });

        Assert.True(summary.SpawnForbidden);
        Assert.False(summary.RanCook);
        Assert.Empty(summary.FailedCooks);  // does NOT switch mod off; falls back to Point 1 warning
        Assert.Contains(host.Logs, l => l.Level == LogLevel.Warn && l.Text.Contains("need-cook") && l.Text.Contains("forbids starting another program"));
    }

    // ---- Point 2: Parallel Pool, Memory Bound, Timeout, Failed Mod Off Without Stopping Server ----

    [Fact]
    public void Pool_Runs_Smallest_First_Respects_Memory_Budget_And_Parallel_Slots()
    {
        var (game, _, mods, _, _, _) = MakeServer("pool");
        var small = WriteMod(mods, "mod-small");
        File.WriteAllBytes(Path.Combine(small, "a.bin"), new byte[10]);
        var big = WriteMod(mods, "mod-big");
        File.WriteAllBytes(Path.Combine(big, "b.bin"), new byte[50000]);
        var mid = WriteMod(mods, "mod-mid");
        File.WriteAllBytes(Path.Combine(mid, "c.bin"), new byte[1000]);

        ServerCookJob Job(string id, string dir) => new(id, id, dir, null, "kdh1:0", null, ServerCookReason.NotCooked, null, false, false, false, []);
        var jobs = new[] { Job("mod-big", big), Job("mod-mid", mid), Job("mod-small", small) };

        // Tight memory: only 1 mod runs at a time (never starves the first, never launches a second concurrently)
        var tightPlaces = Path.Combine(_root, "places-tight");
        var maxConcurrentTight = 0;
        var activeTight = 0;
        var orderTight = new List<string>();
        var tightOutcomes = ServerCookPool.Run(
            jobs,
            new ServerCookPool.Budget { Threads = 8, FreeMemoryOverride = ServerCookPool.ReserveBytes + 100L * 1024 * 1024, PlacesDir = tightPlaces },
            (job, _, _) =>
            {
                var cur = Interlocked.Increment(ref activeTight);
                lock (orderTight) { maxConcurrentTight = Math.Max(maxConcurrentTight, cur); orderTight.Add(job.Id); }
                Thread.Sleep(40);
                Interlocked.Decrement(ref activeTight);
                return new ServerCookPool.ModOutcome(job.Id, true, true, null, false);
            },
            (_, _) => { },
            TestContext.Current.CancellationToken);
        Assert.Equal(1, maxConcurrentTight);
        Assert.Equal(["mod-small", "mod-mid", "mod-big"], orderTight);
        Assert.Equal(["mod-big", "mod-mid", "mod-small"], tightOutcomes.Select(o => o.ModId).ToArray());

        // Ample memory + 4 threads: multiple mods run in parallel using shared slots!
        var widePlaces = Path.Combine(_root, "places-wide");
        var maxConcurrentWide = 0;
        var activeWide = 0;
        var signaled = 0;
        using var gate = new CountdownEvent(2);
        var wideOutcomes = ServerCookPool.Run(
            jobs,
            new ServerCookPool.Budget { Threads = 8, FreeMemoryOverride = 16L << 30, PlacesDir = widePlaces },
            (job, _, _) =>
            {
                var cur = Interlocked.Increment(ref activeWide);
                lock (orderTight) maxConcurrentWide = Math.Max(maxConcurrentWide, cur);
                if (Interlocked.Increment(ref signaled) <= 2) gate.Signal();
                gate.Wait(TimeSpan.FromSeconds(2));
                Thread.Sleep(30);
                Interlocked.Decrement(ref activeWide);
                return new ServerCookPool.ModOutcome(job.Id, true, true, null, false);
            },
            (_, _) => { },
            TestContext.Current.CancellationToken);
        Assert.True(maxConcurrentWide >= 2, $"expected parallel cooking, saw max {maxConcurrentWide}");
        Assert.All(wideOutcomes, o => Assert.True(o.Ok));
    }

    [Fact]
    public void Failed_Cook_Turns_Mod_Off_With_Reason_While_Good_And_ClientOnly_Mods_Load()
    {
        var (game, kiln, mods, data, config, state) = MakeServer("fail-isol");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var okDir = WriteMod(mods, "mod-ok");
        Directory.CreateDirectory(Path.Combine(okDir, "impact"));
        File.WriteAllText(Path.Combine(okDir, "impact", "cook.json"), """{"format": 1, "tool": "impact", "steps": []}""");

        var badDir = WriteMod(mods, "mod-bad");
        Directory.CreateDirectory(Path.Combine(badDir, "impact"));
        File.WriteAllText(Path.Combine(badDir, "impact", "cook.json"), """{"format": 1, "tool": "impact", "steps": []}""");

        WriteMod(mods, "mod-dep", depsJson: """{"mod-bad": ">=1.0.0"}""");

        var meshDir = WriteMod(mods, "mod-mesh");
        Directory.CreateDirectory(Path.Combine(meshDir, "assets"));
        File.WriteAllText(Path.Combine(meshDir, "assets", "cook.json"),
            """{"format": 1, "tool": "modelcook", "steps": [{"op": "model", "name": "s", "gltf": "src/s.glb", "base": "m"}]}""");

        var fakePy = Path.Combine(kiln, "python", OperatingSystem.IsWindows() ? "python.exe" : "python3");
        Directory.CreateDirectory(Path.GetDirectoryName(fakePy)!);
        File.WriteAllText(fakePy, "fake");

        var host = new TestHost();
        using var preflightMgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var summary = ServerCookPreflight.Run(
            game, data, config, "1.0.0", preflightMgr, host.Log,
            ct: TestContext.Current.CancellationToken,
            envOverrides: new ServerCookPython.EnvironmentOverrides
            {
                EnvPython = "",
                PathEnv = "",
                Prober = (_, _, _) => new ServerCookPython.ProbeOutcome(true, 3, 14, "stdlib", false, null),
            },
            budgetOverride: new ServerCookPool.Budget { Threads = 4, FreeMemoryOverride = 8L << 30, PlacesDir = Path.Combine(_root, "pl-fail") },
            cookOneOverride: (job, _, _) => job.Id == "mod-ok"
                ? new ServerCookPool.ModOutcome(job.Id, true, true, null, false)
                : new ServerCookPool.ModOutcome(job.Id, false, false, "step 0: unknown opcode BADOP", false));

        Assert.Equal(2, summary.DueCount);
        Assert.Equal(1, summary.CookedCount);
        Assert.Equal(1, summary.ClientOnlyCount);
        Assert.Single(summary.FailedCooks);
        Assert.Contains("unknown opcode BADOP", summary.FailedCooks["mod-bad"]);

        // Publish native mod-files-<pid>.json excluding mod-bad (as ServerCookPreflight.PrepareInner does)
        preflightMgr.SetFailedCooks(summary.FailedCooks);
        preflightMgr.PreparePackageFiles();
        var indexPath = ModFilesIndex.PathFor(state, Environment.ProcessId);
        Assert.True(File.Exists(indexPath), "mod-files-<pid>.json must be written when a cook fails so native services skip the mod");
        var indexText = File.ReadAllText(indexPath);
        Assert.Contains("\"mod-ok\"", indexText);
        Assert.Contains("\"mod-mesh\"", indexText);
        Assert.DoesNotContain("\"mod-bad\"", indexText);

        // Hand prepared state into real ModManager and LoadAll (data-only mods: no entryAssembly)
        var prepared = preflightMgr.TakePackages();
        using var runtimeMgr = new ModManager(host, mods, data, new ModManagerOptions
        {
            Side = ManifestSide.Server,
            ModsJsonFile = Path.Combine(state, "mods.json"),
        });
        runtimeMgr.AdoptPrepared(prepared);
        runtimeMgr.LoadAll();

        Assert.NotNull(runtimeMgr.Find("mod-ok"));
        Assert.NotNull(runtimeMgr.Find("mod-mesh"));  // Point 3: client-only mesh mod NOT refused!
        Assert.Null(runtimeMgr.Find("mod-bad"));
        Assert.Null(runtimeMgr.Find("mod-dep"));

        var badRec = runtimeMgr.Records.Single(r => r.Key == "mod-bad");
        Assert.Equal(ModState.Failed, badRec.State);
        Assert.Contains("unknown opcode BADOP", badRec.Error);

        var depRec = runtimeMgr.Records.Single(r => r.Key == "mod-dep");
        Assert.Equal(ModState.Failed, depRec.State);
        Assert.Contains("server cook failed", depRec.Error);
    }

    [Fact]
    public void Off_Switch_In_Config_Disables_Cooking_And_Logs_Point1_Line()
    {
        var (game, kiln, mods, data, config, _) = MakeServer("off-switch");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var dir = WriteMod(mods, "due-mod");
        Directory.CreateDirectory(Path.Combine(dir, "impact"));
        File.WriteAllText(Path.Combine(dir, "impact", "cook.json"), """{"format": 1, "tool": "impact", "steps": []}""");
        File.WriteAllText(Path.Combine(config, "cook.json"), """{"enabled": false}""");

        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var summary = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, summary.DueCount);
        Assert.False(summary.RanCook);
        Assert.Empty(summary.FailedCooks);
        Assert.Contains(host.Logs, l => l.Level == LogLevel.Warn && l.Text.Contains("due-mod") && l.Text.Contains("server cooking is off"));
    }

    [Fact]
    public void JobRunner_Enforces_Run_And_Quiet_Timeouts()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var ct = TestContext.Current.CancellationToken;
        var res = ServerCookJobRunner.RunProcess(
            py, ["-c", "import time; time.sleep(30)"],
            _root, null,
            runTimeout: TimeSpan.FromMilliseconds(400),
            quietTimeout: TimeSpan.FromSeconds(10),
            memoryLimitBytes: 0,
            onLine: null,
            ct: ct);
        Assert.False(res.Succeeded);
        Assert.NotNull(res.StoppedReason);
        Assert.Contains("stopped after", res.StoppedReason);

        var quiet = ServerCookJobRunner.RunProcess(
            py, ["-c", "import time; time.sleep(30)"],
            _root, null,
            runTimeout: TimeSpan.FromSeconds(10),
            quietTimeout: TimeSpan.FromMilliseconds(400),
            memoryLimitBytes: 0,
            onLine: null,
            ct: ct);
        Assert.False(quiet.Succeeded);
        Assert.NotNull(quiet.StoppedReason);
        Assert.Contains("said nothing", quiet.StoppedReason);
    }

    [Fact]
    public void EndToEnd_Real_Python_Cooks_Synthetic_Server_Mod_And_Second_Start_Is_Up_To_Date()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = RepoRoot();
        var py = FindPythonWithStdlibZstd(repo);
        if (py is null)
        {
            if (Environment.GetEnvironmentVariable("KILN_REQUIRE_PY314") == "1")
                Assert.Fail("KILN_REQUIRE_PY314=1 set, but no Python 3.14+ with stdlib compression.zstd was found");
            return;  // runner lacks Python 3.14 needed by fakegame.py's build_kfc
        }

        var (game, _, mods, data, config, _) = MakeServer("e2e-real");
        var outDir = Path.Combine(_root, "e2e-out");
        Directory.CreateDirectory(outDir);
        // Build a synthetic server game (enshrouded_server.kfc) + mod with model (skipped), visual (cooked), and anim clip (cooked)
        var setupCode = """
            import sys
            from pathlib import Path
            repo, game, mod, out = [Path(a) for a in sys.argv[1:5]]
            sys.path.insert(0, str(repo / "tools/modelcook/tests"))
            sys.path.insert(0, str(repo / "tools/modelcook"))
            import fakegame as F
            F.build(game, "server", kiln_out=out).close()
            F.write_mod(mod)
            """;
        var modDir = Path.Combine(mods, "fake-server-mod");
        var setup = ServerCookJobRunner.RunProcess(
            py, ["-B", "-I", "-X", "utf8", "-c", setupCode, repo, game, modDir, outDir],
            repo, new Dictionary<string, string?> { ["KILN_OUT"] = outDir, ["PYTHONDONTWRITEBYTECODE"] = "1" },
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), 0, null, ct);
        Assert.True(setup.Succeeded, setup.Tail);
        File.WriteAllText(Path.Combine(modDir, "kiln.mod.json"),
            $$"""{"id": "fake-server-mod", "name": "Fake Server Mod", "version": "1.0.0", "apiVersion": "{{Kiln.Mods.RuntimeApiVersion}}", "side": "both"}""");
        // Seed an old cooked file to verify SetAside clean cook replaces it cleanly
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "cooked"));
        File.WriteAllText(Path.Combine(modDir, "assets", "cooked", "stale.bin"), "stale");

        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var envOv = new ServerCookPython.EnvironmentOverrides
        {
            EnvRepo = repo,
            EnvPython = py,
            ExtraToolEnv = new Dictionary<string, string?> { ["KILN_OUT"] = outDir },
        };
        var budget = new ServerCookPool.Budget { Threads = 4, FreeMemoryOverride = 8L << 30, PlacesDir = Path.Combine(_root, "pl-e2e") };

        // Start 1: cooks mod against synthetic enshrouded_server.kfc
        var s1 = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, ct: ct, envOverrides: envOv, budgetOverride: budget);
        Assert.Equal(1, s1.DueCount);
        Assert.Equal(1, s1.CookedCount);
        Assert.Empty(s1.FailedCooks);
        Assert.True(File.Exists(Path.Combine(modDir, "assets", "cooked", "v.bin")));
        Assert.True(File.Exists(Path.Combine(modDir, "assets", "cooked", "clip_idle.bin")));
        Assert.False(File.Exists(Path.Combine(modDir, "assets", "cooked", "stale.bin")));
        Assert.False(File.Exists(Path.Combine(modDir, "assets", "cooked", "a.bin")));  // client-only model skipped on server
        var (listed, intact) = ServerCookHash.CheckReceipts(game, modDir);
        Assert.True(listed > 0 && intact, $"expected valid receipts (listed={listed}, intact={intact})");

        // Start 2: completely up to date -> DueCount == 0, nothing re-cooked!
        var s2 = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, ct: ct, envOverrides: envOv, budgetOverride: budget);
        Assert.Equal(0, s2.DueCount);
        Assert.False(s2.RanCook);

        // Break the recipe -> Start 3 fails cleanly, rolls back prior assets/cooked, and marks mod failed!
        var brokenPath = Path.Combine(modDir, "assets", "cook.json");
        File.WriteAllText(brokenPath, "{ broken json");
        var s3 = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, ct: ct, envOverrides: envOv, budgetOverride: budget);
        Assert.Equal(1, s3.DueCount);
        Assert.Equal(0, s3.CookedCount);
        Assert.True(s3.FailedCooks.ContainsKey("fake-server-mod"));
        Assert.True(File.Exists(Path.Combine(modDir, "assets", "cooked", "v.bin")), "SetAside must restore prior cooked files on failure");
    }

    [Fact]
    public void Python_Does_Not_Probe_The_Game_Or_A_Mod_On_Path()
    {
        var (game, kiln, mods, data, _, _) = MakeServer("bad-path");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var mod = WriteMod(mods, "package");
        var name = OperatingSystem.IsWindows() ? "python.exe" : "python";
        File.WriteAllText(Path.Combine(game, name), "not a program");
        File.WriteAllText(Path.Combine(mod, name), "not a program");
        var probed = new List<string>();
        var result = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { },
            new ServerCookPython.EnvironmentOverrides {
                PathEnv = string.Join(Path.PathSeparator, game, mod),
                Prober = (p, _, _) => { probed.Add(p); return new(true, 3, 14, "stdlib", false, null); }
            });
        Assert.Empty(probed);
        Assert.Equal(PythonResolutionStatus.NotFound, result.Status);
    }

    [Fact]
    public void Python_Rechecks_Cached_Interpreter_And_Import_Files_Before_Probe()
    {
        var (game, kiln, _, data, _, _) = MakeServer("damaged");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var (_, digest) = MakeZip(Path.Combine(kiln, "cook", "python.zip"),
            ("python.exe", "original"), ("python314.zip", "stdlib"));
        var ov = new ServerCookPython.EnvironmentOverrides {
            PathEnv = "", Pin = new("3.14", "https://example.invalid", digest, false),
            Prober = (p, _, _) => {
                Assert.Equal("original", File.ReadAllText(p));
                Assert.Equal("stdlib", File.ReadAllText(Path.Combine(Path.GetDirectoryName(p)!, "python314.zip")));
                return new(true, 3, 14, "stdlib", false, null);
            }
        };
        var first = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { }, ov);
        var program = first.Python!.Program;
        File.WriteAllText(program, "changed");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(program)!, "python314.zip"), "changed");
        var again = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { }, ov);
        Assert.Equal(PythonResolutionStatus.Ok, again.Status);
    }

    [Fact]
    public void Python_No_Space_For_Download_Is_An_Ordinary_Failure()
    {
        var (game, kiln, _, data, _, _) = MakeServer("read-only");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        File.WriteAllText(Path.Combine(data, "cook"), "blocked");
        File.WriteAllText(Path.Combine(kiln, "cook"), "blocked");
        var result = ServerCookPython.Resolve(game, data, ServerCookConfig.Default with { Download = true },
            (_, _) => { }, new ServerCookPython.EnvironmentOverrides {
                PathEnv = "", Downloader = (_, _, _, _) => throw new IOException("disk full")
            });
        Assert.Equal(PythonResolutionStatus.DownloadFailed, result.Status);
    }

    private static string? FindSystemPython()
    {
        foreach (var p in EnumerateSystemPythons()) return p;
        return null;
    }

    private static string? FindPythonWithStdlibZstd(string repo)
    {
        foreach (var p in EnumerateSystemPythons())
        {
            var probe = ServerCookPython.DefaultProbe(p, repo, TimeSpan.FromSeconds(30));
            if (probe.Ok && probe.Zstd == "stdlib") return p;
        }
        return null;
    }

    private static IEnumerable<string> EnumerateSystemPythons()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var env = Environment.GetEnvironmentVariable("KILN_PYTHON");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env) && seen.Add(env)) yield return env;
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] names = OperatingSystem.IsWindows() ? ["python3.14.exe", "python3.exe", "python.exe"] : ["python3.14", "python3", "python"];
        foreach (var name in names)
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p) && seen.Add(p)) yield return p;
            }
    }
}
