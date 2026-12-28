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
        Assert.Equal(0, cfg.TimeoutSeconds);
        Assert.Equal(ServerCookConfig.DefaultQuietTimeoutSeconds, cfg.QuietTimeoutSeconds);
        Assert.Equal(0, cfg.MemoryLimitMb);
        Assert.Equal(0, cfg.MaxJobs);
        Assert.Empty(logs);
    }

    [Fact]
    public void Config_Keeps_Explicit_Deadlines_And_Limits_Silence_Without_One()
    {
        var path = Path.Combine(_root, "cook.json");
        File.WriteAllText(path, """{"quietTimeoutSeconds":45}""");
        Assert.Equal(new ServerCookConfig(QuietTimeoutSeconds: 45), ServerCookConfig.Read(_root, (_, _) => { }));
        File.WriteAllText(path, """{"timeoutSeconds":600,"quietTimeoutSeconds":75}""");
        Assert.Equal(new ServerCookConfig(TimeoutSeconds: 600, QuietTimeoutSeconds: 75), ServerCookConfig.Read(_root, (_, _) => { }));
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
        using var r1Copy = r1.Python;
        Assert.Equal(PythonResolutionStatus.Ok, r1.Status);
        Assert.Equal(1, downloads);
        Assert.NotNull(r1.Python);
        Assert.EndsWith("python.exe", r1.Python!.Program);

        // A second start verifies the cached zip again with downloads disabled.
        var r2 = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { }, ov);
        using var r2Copy = r2.Python;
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
        using var copy = res.Python;
        Assert.Contains("python.zip", copy!.Source);
    }

    [Fact]
    public void Python_Uses_The_Shipped_Archive_Before_Path_And_Protects_Live_Extractions()
    {
        var (game, kiln, mods, data, config, _) = MakeServer("shipped");
        var tools = MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var (archive, digest) = MakeZip(Path.Combine(tools, "python.zip"), ("python.exe", "verified"));
        var exe = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        var installed = Path.Combine(_root, exe);
        var local = Path.Combine(Directory.CreateDirectory(Path.Combine(kiln, "python")).FullName, exe);
        File.WriteAllText(installed, "system");
        File.WriteAllText(local, "local");
        var probes = 0;
        var env = new ServerCookPython.EnvironmentOverrides {
            EnvRepo = "", PathEnv = _root, Pin = new("3.14", "https://example.invalid", digest, false),
            Downloader = (_, _, _, _) => throw new InvalidOperationException("no download"),
            Prober = (path, _, _) => {
                probes++;
                Assert.True(File.Exists(path));
                return new(true, 3, 14, "stdlib", false, null);
            }
        };
        ResolvedPython Choose(string source, string? named = null)
        {
            var r = ServerCookPython.Resolve(game, data, new(Python: named), (_, _) => { }, env);
            Assert.Equal(PythonResolutionStatus.Ok, r.Status);
            Assert.Equal(source, r.Python!.Source);
            return r.Python;
        }
        Choose("cook.json python", installed).Dispose();
        Choose("kiln/python").Dispose();
        File.Delete(local);
        var cook = Directory.CreateDirectory(Path.Combine(kiln, "cook")).FullName;
        var upload = Path.Combine(cook, "python.zip");
        File.Copy(archive, upload);
        Choose("kiln/cook/python.zip").Dispose();
        File.WriteAllText(upload, "incomplete upload");
        using var first = Choose("kiln/cooktools/python.zip");
        Assert.Equal("verified", File.ReadAllText(first.Program));
        var abandoned = Directory.CreateDirectory(Path.Combine(cook, ".python-" + Guid.NewGuid().ToString("N")));
        var partial = Directory.CreateDirectory(Path.Combine(cook, ".unpack-" + Guid.NewGuid().ToString("N")));
        var unrelated = Directory.CreateDirectory(Path.Combine(cook, ".python-mine"));
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var idle = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, env);
        Assert.False(idle.RanCook);
        Assert.Equal(4, probes);
        Assert.False(Directory.Exists(abandoned.FullName));
        Assert.False(Directory.Exists(partial.FullName));
        Assert.True(Directory.Exists(unrelated.FullName));
        Assert.True(File.Exists(first.Program));
        first.Dispose();
        Assert.False(Directory.Exists(first.Unpacked));
        File.WriteAllText(archive, "not pinned");
        Choose("PATH").Dispose();
        Assert.Equal(5, probes);
        Assert.Equal("incomplete upload", File.ReadAllText(upload));
    }

    [Fact]
    public void SpawnForbidden_Host_Logs_One_Action_And_Reports_The_Due_Mod()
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
        Assert.Equal("need-cook", Assert.Single(summary.CookWarnings).Key);
        Assert.Contains(host.Logs, l => l.Level == LogLevel.Error && l.Text.Contains("need-cook") && l.Text.Contains("forbids starting another program"));
    }

    // ---- Point 2: Parallel Pool, Memory Bound, Timeout, Cook Errors Preserve Mod Selection ----

    [Fact]
    public void Progress_Tracks_Launch_Order_And_Repeats_Only_Active_Mods()
    {
        ServerCookJob Job(string id) => new(id, id, id, null, "kdh1:0", null, ServerCookReason.NotCooked, null, false, false, false, []);
        var host = new TestHost();
        var steps = new List<(string Detail, ulong Done, ulong Total)>();
        using var progress = new ServerCookPool.Progress([Job("large"), Job("small")], host.Log,
            (text, done, total) => steps.Add((text, done, total)));
        progress.Start(1);
        progress.Start(0);
        progress.Finish(1);
        progress.Pulse();
        progress.Finish(0);
        progress.Pulse();
        Assert.Equal(["cook: 1/2 small", "cook: 2/2 large", "cook: 2/2 large"], host.Logs.Select(l => l.Text));
        Assert.StartsWith("cook: 1/2 large (", steps[0].Detail);
        Assert.Matches(@"^cook: 2/2 large \(\d+ s\)$", steps[^1].Detail);
        Assert.Equal((1UL, 2UL), (steps[^1].Done, steps[^1].Total));
    }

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

        // Enough free memory for exactly one small job and the server reserve.
        var tightPlaces = Path.Combine(_root, "places-tight");
        var maxConcurrentTight = 0;
        var activeTight = 0;
        var orderTight = new List<string>();
        var tightOutcomes = ServerCookPool.Run(
            jobs,
            new ServerCookPool.Budget { Threads = 8, FreeMemoryOverride = ServerCookPool.ReserveBytes + ServerCookPool.PerModMinBytes, PlacesDir = tightPlaces },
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
    public void Failed_Cook_Keeps_The_Ordinary_Mod_List_And_Reports_The_Error()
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
        Assert.Single(summary.CookWarnings);
        Assert.Contains("unknown opcode BADOP", summary.CookWarnings["mod-bad"]);

        // A native file view must retain the complete resolved list.
        preflightMgr.PreparePackageFiles();
        var indexPath = ModFilesIndex.PathFor(state, Environment.ProcessId);
        if (!File.Exists(indexPath)) { File.WriteAllText(indexPath, "{}"); preflightMgr.PreparePackageFiles(); }
        var indexText = File.ReadAllText(indexPath);
        Assert.Contains("\"mod-ok\"", indexText);
        Assert.Contains("\"mod-mesh\"", indexText);
        Assert.Contains("\"mod-bad\"", indexText);
        Assert.Contains("\"mod-dep\"", indexText);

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
        Assert.NotNull(runtimeMgr.Find("mod-mesh"));
        Assert.NotNull(runtimeMgr.Find("mod-bad"));
        Assert.NotNull(runtimeMgr.Find("mod-dep"));
        Assert.All(runtimeMgr.Records, r => Assert.Equal(ModState.Loaded, r.State));
        var stateText = File.ReadAllText(Path.Combine(state, "mods.json"));
        Assert.Contains("unknown opcode BADOP", stateText);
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
        Assert.Equal("due-mod", Assert.Single(summary.CookWarnings).Key);
        Assert.Contains(host.Logs, l => l.Level == LogLevel.Error && l.Text.Contains("due-mod") && l.Text.Contains("server cooking is off"));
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
        Assert.True(quiet.TimedOut);
        Assert.True(res.TimedOut);
        var active = ServerCookJobRunner.RunProcess(py,
            ["-c", "import time\nfor i in range(12): print(i, flush=True); time.sleep(.12)"],
            _root, null, TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, null, ct);
        Assert.True(active.Succeeded, active.StoppedReason);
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
        // Seed old output and check that only a complete cook replaces it.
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
        Assert.True(s1.CookedCount == 1, string.Join(" | ", host.Logs.Select(x => x.Text)));
        Assert.Empty(s1.CookWarnings);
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

        // Optional cross-language check: point KILN_TEST_KILNCTL at a built CLI on Linux.
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("KILN_TEST_KILNCTL") is { } cli)
            CheckLauncherInterop(cli, game, modDir, py, outDir, envOv, budget, ct);

        // Start 3 reports the broken recipe and keeps the previous outputs.
        var brokenPath = Path.Combine(modDir, "assets", "cook.json");
        File.WriteAllText(brokenPath, "{ broken json");
        var s3 = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, ct: ct, envOverrides: envOv, budgetOverride: budget);
        Assert.Equal(1, s3.DueCount);
        Assert.Equal(0, s3.CookedCount);
        Assert.True(s3.CookWarnings.ContainsKey("fake-server-mod"));
        Assert.True(File.Exists(Path.Combine(modDir, "assets", "cooked", "v.bin")), "a failed cook must preserve prior cooked files");
    }

    private void CheckLauncherInterop(string cli, string game, string folder, string python, string output,
        ServerCookPython.EnvironmentOverrides env, ServerCookPool.Budget budget, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return;
        var write = TestContext.Current.TestOutputHelper!;
        // Ship the author's client manifest, just as kiln pack does. An unpacked source tree
        // lacks assets.json, so cooking it as a package would rightly reject a changed input.
        var repo = RepoRoot();
        var client = Path.Combine(_root, "client");
        void Author(params string[] args)
        {
            var result = ServerCookJobRunner.RunProcess(python, ["-B", .. args], repo,
                new Dictionary<string, string?> { ["KILN_OUT"] = output, ["PYTHONDONTWRITEBYTECODE"] = "1" },
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), 0, null, ct);
            Assert.True(result.Succeeded, result.Tail);
        }
        var source = Path.Combine(_root, "packed");
        Author("tools/modelcook/tests/fakegame.py", client, "--side", "client", "--kiln-out", output, "--mod", source);
        // Skeleton and clip IDs depend on the mod ID, which must be final before cooking.
        var manifest = File.ReadAllText(Path.Combine(folder, "kiln.mod.json"));
        File.WriteAllText(Path.Combine(source, "kiln.mod.json"), manifest.Replace("fake-server-mod", "packed", StringComparison.Ordinal));
        Author("tools/modelcook/modelcook.py", "--game", client, "recipe", Path.Combine(source, "assets", "cook.json"), "--update-manifest");
        Assert.True(File.Exists(Path.Combine(source, "assets", "assets.json")));
        File.Delete(Path.Combine(folder, "assets", "cooked", "clip_idle.bin"));
        File.Delete(Path.Combine(folder, "CMakeLists.txt"));
        var kiln = Path.Combine(game, "kiln");
        var data = Path.Combine(kiln, "data");
        var mods = Path.Combine(kiln, "mods");
        var package = Path.Combine(mods, "packed.kiln");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(source, "assets"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, path);
                if (!rel.StartsWith("assets/cooked/", StringComparison.Ordinal)) zip.CreateEntryFromFile(path, rel);
            }
            zip.CreateEntryFromFile(Path.Combine(source, "kiln.mod.json"), "kiln.mod.json");
        }
        var hash = ServerCookHash.Sha256File(package).Hex;
        var unpacked = Path.Combine(data, "packed", ".kiln-content", hash);
        var instances = Directory.CreateDirectory(Path.Combine(_root, "kiln", "instances")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(_root, "wine", "bin")).FullName;
        foreach (var tool in new[] { "wine", "wineserver" })
        {
            var path = Path.Combine(bin, tool);
            File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(game, "dinput8.dll"), "proxy");
        File.WriteAllText(Path.Combine(kiln, "kiln-core.dll"), "core");
        File.WriteAllText(Path.Combine(instances, "test.toml"), $"dir = \"{game}\"\nwine = \"{bin}/wine\"\n");
        void Prepare(int count)
        {
            var vars = new Dictionary<string, string?> {
                ["HOME"] = _root, ["XDG_CONFIG_HOME"] = _root, ["XDG_STATE_HOME"] = _root,
                ["KILN_DATA_DIR"] = Path.Combine(_root, "launcher"), ["KILN_OUT"] = output,
                ["KILN_PYTHON"] = python, ["KILN_COOK_PLACES"] = budget.PlacesDir, ["KILN_REPO"] = null,
            };
            var result = ServerCookJobRunner.RunProcess(cli, ["run", "test"], _root, vars,
                TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(60), 0, null, ct);
            Assert.True(result.Succeeded, result.Tail);
            var ran = Regex.Matches(result.Tail, "cooking mod ").Count;
            write.WriteLine($"Pre-launch cook count: {ran}. {result.Tail}");
            Assert.False(result.Tail.Contains("warning: could not cook", StringComparison.Ordinal), result.Tail);
            Assert.Equal(count, ran);
        }
        void Host(int count)
        {
            var host = new TestHost();
            using var manager = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
            var result = ServerCookPreflight.Run(game, data, Path.Combine(kiln, "config"), "1.0.0", manager, host.Log,
                ct: ct, envOverrides: env, budgetOverride: budget);
            var log = string.Join(" | ", host.Logs.Select(x => x.Text));
            Assert.True(result.DueCount == count && result.CookedCount == count && result.RanCook == (count != 0), log);
            Assert.Empty(result.CookWarnings);
            write.WriteLine($"Server preflight due {result.DueCount}, cooked {result.CookedCount}. {log}");
        }
        void CheckFiles()
        {
            Assert.Equal(hash, ServerCookHash.Sha256File(package).Hex);
            foreach (var mod in new[] { folder, unpacked })
            {
                var (listed, intact) = ServerCookHash.CheckReceipts(game, mod);
                Assert.True(listed > 0 && intact, mod);
                Assert.True(File.Exists(Path.Combine(mod, "assets", "cooked", "clip_idle.bin")), mod);
                write.WriteLine($"{Path.GetFileName(mod)}: {listed} receipt entries intact");
            }
        }
        Prepare(2);
        CheckFiles();
        Host(0);
        CheckFiles();
        foreach (var mod in new[] { folder, unpacked }) File.Delete(Path.Combine(mod, "assets", "cooked", "clip_idle.bin"));
        Host(2);
        CheckFiles();
        Prepare(0);
        CheckFiles();
    }

    [Fact]
    public void Restart_Retries_Only_The_Interrupted_Mod_After_An_Earlier_Publication()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var (game, kiln, mods, data, config, _) = MakeServer("restart");
        var tools = MakeFakeTools(Path.Combine(kiln, "cooktools"));
        foreach (var id in new[] { "first", "later" })
        {
            var mod = WriteMod(mods, id);
            var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
            File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"modelcook","steps":[{"op":"visual"}]}""");
            if (id == "later") File.WriteAllBytes(Path.Combine(assets, "extra.bin"), new byte[1024]);
        }
        File.WriteAllText(Path.Combine(tools, "tools", "modelcook", "modelcook.py"), """
            import hashlib, json, os
            from pathlib import Path
            assert os.environ["KILN_COOK_LEAVE_OUT"] == "1"
            cooked = Path(os.environ["KILN_SERVER_WORK"]) / "assets/cooked"
            cooked.mkdir(parents=True, exist_ok=True)
            (cooked / "part.bin").write_bytes(b"complete")
            receipt = {"format":1, "mod":os.environ["KILN_SERVER_MOD"], "tool":"modelcook",
                       "recipe":"assets/cook.json", "files":{"cooked/part.bin":hashlib.sha256(b"complete").hexdigest()}}
            (Path(os.environ["KILN_SERVER_RECEIPTS"]) / ("1"*24+".json")).write_text(json.dumps(receipt))
            """);
        var host = new TestHost();
        var env = new ServerCookPython.EnvironmentOverrides { EnvRepo = "", EnvPython = py,
            Prober = (_, _, _) => new(true, 3, 14, "stdlib", false, null) };
        var budget = new ServerCookPool.Budget { Threads = 2, FreeMemoryOverride = 8L << 30, PlacesDir = Path.Combine(_root, "places") };
        var calls = new List<string>();
        ServerCookPreflight.Summary Start()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
            return ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, env, budget, (job, places, ct) =>
            {
                calls.Add(job.Id);
                if (job.Id == "later")
                {
                    stop.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                return ServerCookPool.CookOneMod(game, ServerCookHash.GameBuild(game), job, new(tools, "1.0.0", "test"),
                    new(py, 3, 14, "stdlib", "test"), ServerCookConfig.Default, places, host.Log, ct);
            }, stop.Token);
        }
        var first = Start();
        Assert.True(first.CookedCount == 1, string.Join(" | ", host.Logs.Select(x => x.Text)));
        Assert.Equal("later", Assert.Single(first.CookWarnings).Key);
        var next = Start();
        Assert.Equal(1, next.DueCount);
        Assert.Equal(["first", "later", "later"], calls);
        Assert.Equal((1, true), ServerCookHash.CheckReceipts(game, Path.Combine(mods, "first")));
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
        using var firstCopy = first.Python;
        var program = first.Python!.Program;
        File.WriteAllText(program, "changed");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(program)!, "python314.zip"), "changed");
        var again = ServerCookPython.Resolve(game, data, ServerCookConfig.Default, (_, _) => { }, ov);
        using var againCopy = again.Python;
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

    [Fact]
    public void Pool_Does_Not_Launch_Without_Memory_Or_A_Free_Slot()
    {
        var (game, _, mods, _, _, _) = MakeServer("busy");
        var mod = WriteMod(mods, "busy-mod");
        var places = Path.Combine(_root, "slots");
        var job = new ServerCookJob("busy-mod", "Busy", mod, null, "", null, ServerCookReason.NotCooked, null, false, false, false, []);
        bool ran = false;
        void Run(long free)
        {
            var results = ServerCookPool.Run([job],
                new ServerCookPool.Budget { Threads = 2, FreeMemoryOverride = free, PlacesDir = places },
                (_, _, _) => { ran = true; return new(job.Id, true, true, null, false); },
                (_, _) => { }, TestContext.Current.CancellationToken);
            Assert.False(ran);
            Assert.False(Assert.Single(results).Ok);
        }
        Run(0);
        using var other = ServerCookPool.PlacesLock.TryAcquireSlot(places, 1, [], out _, out _);
        Assert.NotNull(other);
        Run(8L << 30);
    }

    [Fact]
    public void JobRunner_Bounds_A_Long_Line()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var longest = 0;
        var run = ServerCookJobRunner.RunProcess(py, ["-B", "-I", "-c", "print('x' * 2000000)"],
            _root, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), 0,
            (_, line) => longest = Math.Max(longest, line.Length), TestContext.Current.CancellationToken);
        Assert.True(run.Succeeded, run.Tail);
        Assert.InRange(longest, 1, ServerCookJobRunner.MaxLineChars);
    }


    [Fact]
    public void Idle_Fifty_Mods_No_Probe_Log_Or_State()
    {
        var (game, _, mods, data, config, state) = MakeServer("idle");
        for (int i = 0; i < 50; i++) WriteMod(mods, $"idle-{i}");
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var summary = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { Prober = (_, _, _) => throw new InvalidOperationException() }, ct: TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper!.WriteLine($"50 plain mods, managed check {clock.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(0, summary.DueCount);
        Assert.Empty(host.Logs);
        Assert.Empty(Directory.EnumerateFileSystemEntries(state));
    }

    [Fact]
    public void Retry_Broken_Recipe_Only_After_Change()
    {
        var (game, _, mods, data, config, _) = MakeServer("retry");
        var mod = WriteMod(mods, "bad-recipe");
        var recipe = Path.Combine(Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName, "cook.json");
        File.WriteAllText(recipe, "{ bad");
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var env = new ServerCookPython.EnvironmentOverrides { EnvRepo = RepoRoot(), EnvPython = FindSystemPython(),
            Prober = (_, _, _) => new(true, 3, 14, "stdlib", false, null) };
        ServerCookPreflight.Summary Run() => ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, env,
            new() { Threads = 2, FreeMemoryOverride = 8L << 30, PlacesDir = Path.Combine(_root, "pl") },
            ct: TestContext.Current.CancellationToken);
        if (env.EnvPython is null) return;
        var first = Run();
        Assert.Single(first.CookWarnings);
        Assert.True(first.RanCook);
        var next = Run();
        Assert.Single(next.CookWarnings);
        Assert.False(next.RanCook);
        // A launcher failure has the same mod and build, but a different Python environment.
        var last = ServerCookHash.ReadCookedState(game).Mods["bad-recipe"];
        var key = "launcher:" + new string('a', 64);
        last.RetryKey = key;
        ServerCookHash.RecordCookedMod(game, "bad-recipe", last);
        var afterLauncher = Run();
        Assert.Single(afterLauncher.CookWarnings);
        Assert.False(afterLauncher.RanCook);
        Assert.StartsWith(key + ":", ServerCookHash.ReadCookedState(game).Mods["bad-recipe"].RetryKey);
        Assert.False(Run().RanCook);
        File.WriteAllText(Path.Combine(config, "cook.json"), "{}");
        Assert.True(Run().RanCook);
        File.WriteAllText(recipe, "{ changed");
        Assert.True(Run().RanCook);
    }

    [Fact]
    public void Missing_Interpreter_Reports_Only_The_Due_Mod()
    {
        var (game, kiln, mods, data, config, _) = MakeServer("missing");
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        WriteMod(mods, "fine");
        var mod = WriteMod(mods, "uncooked");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log, new() { PathEnv = "" },
            ct: TestContext.Current.CancellationToken);
        Assert.Equal("uncooked", Assert.Single(result.CookWarnings).Key);
        Assert.Contains("kiln/cook/python.zip", Assert.Single(host.Logs).Text);
        Assert.DoesNotContain(" or ", host.Logs[0].Text);
    }

    [Fact]
    public void Bad_Receipt_Does_Not_Abort_All_Cooks()
    {
        var (game, _, mods, _, _, _) = MakeServer("bad-receipt");
        var mod = WriteMod(mods, "test");
        var path = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        File.WriteAllText(Path.Combine(path, "bad.json"), """{"format":1e100}""");
        Assert.Empty(ServerCookHash.ReceiptsOf(game, mod));
        Assert.False(ServerCookHash.SafeListed("cooked/file:stream"));
    }

    [Fact]
    public void Failed_Tool_Cannot_Disturb_The_Live_Folder_Or_Lose_A_Concurrent_Save()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var (game, kiln, mods, _, _, _) = MakeServer("rollback");
        var mod = WriteMod(mods, "broken");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        var live = Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName;
        var old = Path.Combine(live, "old.bin");
        File.WriteAllText(old, "old");
        var own = Path.Combine(assets, "assets.json");
        File.WriteAllText(own, "before");
        var recipe = Path.Combine(assets, "cook.json");
        File.WriteAllText(recipe, """{"tool":"modelcook"}""");
        var root = MakeFakeTools(Path.Combine(kiln, "cooktools"));
        File.WriteAllText(Path.Combine(root, "tools", "modelcook", "modelcook.py"), "raise SystemExit(1)");
        var job = new ServerCookJob("broken", "Broken", mod, null, ServerCookHash.ModIdentity(mod), null,
            ServerCookReason.NotCooked, null, false, false, false, [recipe]);
        bool visible = false;
        var result = ServerCookPool.CookOneMod(game, "build", job, new(root, "1.0.0", "test"),
            new(py, 3, 14, "stdlib", "test"), ServerCookConfig.Default, Path.Combine(_root, "places"),
            (_, _) => { visible = File.Exists(old); File.WriteAllText(own, "author save"); },
            TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal("old", File.ReadAllText(old));
        Assert.Equal("author save", File.ReadAllText(own));
        Assert.True(visible);
    }

    [Fact]
    public void A_Linked_Assets_Folder_Is_Not_Cooked()
    {
        if (OperatingSystem.IsWindows()) return;
        var (game, _, mods, data, config, _) = MakeServer("linked");
        var mod = WriteMod(mods, "linked");
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "cook.json"), """{"tool":"impact"}""");
        Directory.CreateSymbolicLink(Path.Combine(mod, "assets"), other);
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = RepoRoot(), EnvPython = FindSystemPython(),
                Prober = (_, _, _) => throw new InvalidOperationException("must not start") },
            ct: TestContext.Current.CancellationToken);
        Assert.Single(result.CookWarnings);
        Assert.False(result.RanCook);
    }


    [Fact]
    public void Server_Tools_Reject_Input_Outside_Their_Working_Copy()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var (game, _, mods, _, _, _) = MakeServer("sources");
        var mod = WriteMod(mods, "inputs");
        var outside = Path.Combine(_root, "other-mod.txt");
        File.WriteAllText(outside, "do not read");
        var test = """
            import sys
            from pathlib import Path
            sys.path.insert(0, sys.argv[1])
            from impact import cookpaths
            assert Path(sys.argv[2], "kiln.mod.json").read_bytes()
            try:
                Path(sys.argv[3]).read_bytes()
            except (PermissionError, cookpaths.Refused):
                sys.exit(0)
            sys.exit(1)
            """;
        var result = ServerCookJobRunner.RunProcess(py,
            ["-B", "-I", "-c", test, Path.Combine(RepoRoot(), "tools", "impact"), mod, outside], RepoRoot(),
            new Dictionary<string, string?> { ["KILN_SERVER_COOK"] = "1", ["KILN_SERVER_WORK"] = mod,
                ["KILN_SERVER_GAME"] = game, ["KILN_OUT"] = Path.Combine(_root, "out") },
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 0, null, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Tail + " should refuse an unrelated input");
    }

    [Fact]
    public void Concurrent_Cook_Holds_The_Same_Folder_Lock_As_The_Launcher()
    {
        var (game, kiln, mods, data, config, _) = MakeServer("lock");
        var mod = WriteMod(mods, "locked");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var path = ServerCookHash.NormalizeFolderKey(mod);
        if (!OperatingSystem.IsWindows())
        {
            var alias = Path.Combine(_root, "also-mods");
            Directory.CreateSymbolicLink(alias, mods);
            mods = alias;
        }
        if (OperatingSystem.IsWindows()) path = @"\\?\" + path;
        var key = ServerCookHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(path))[..24];
        var locks = ServerCookPool.DefaultPlacesDir().Replace("kiln-cook-slots", "kiln-cook-locks");
        Directory.CreateDirectory(locks);
        using var other = new FileStream(Path.Combine(locks, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = RepoRoot(), EnvPython = FindSystemPython(),
                Prober = (_, _, _) => throw new InvalidOperationException("must not start") },
            ct: TestContext.Current.CancellationToken);
        Assert.Single(result.CookWarnings);
        Assert.False(result.RanCook);
    }

    [Fact]
    public void Recipe_Disappeared_Or_No_Receipt_Never_Counts_As_Success()
    {
        var py = FindSystemPython();
        if (py is null) return;
        var (game, kiln, mods, _, _, _) = MakeServer("interrupted");
        var mod = WriteMod(mods, "incomplete");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        var old = Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "old.bin");
        File.WriteAllText(old, "old");
        var recipe = Path.Combine(assets, "cook.json");
        File.WriteAllText(recipe, """{"tool":"modelcook"}""");
        var root = MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var job = new ServerCookJob("incomplete", "Incomplete", mod, null, ServerCookHash.ModIdentity(mod), null,
            ServerCookReason.NotCooked, null, false, false, false, [recipe]);
        var result = ServerCookPool.CookOneMod(game, "build", job, new(root, "1.0.0", "test"),
            new(py, 3, 14, "stdlib", "test"), ServerCookConfig.Default, Path.Combine(_root, "places"),
            (_, _) => { }, TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal("old", File.ReadAllText(old));
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_Broken_Block_Is_Left_Out_And_The_Rest_Is_Cooked(bool othersCook)
    {
        var py = FindSystemPython();
        if (py is null) return;
        var (game, kiln, mods, _, _, _) = MakeServer("left-out");
        var build = ServerCookHash.GameBuild(game);
        var mod = WriteMod(mods, "fox");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"modelcook","steps":[]}""");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(mod, "blocks")).FullName, "fox.json"),
            """{"animations":{"walk":{"clips":"walk.glb"}},"bodies":{"fox":{"model":"fox.glb"}}}""");
        var old = Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "old.bin");
        File.WriteAllText(old, "old");
        var root = MakeFakeTools(Path.Combine(kiln, "cooktools"));
        File.WriteAllText(Path.Combine(root, "tools", "modelcook", "modelcook.py"), $$"""
            import hashlib, json, os
            from pathlib import Path
            assert os.environ["KILN_COOK_LEAVE_OUT"] == "1"
            cooked = Path(os.environ["KILN_SERVER_WORK"]) / "assets/cooked"
            cooked.mkdir(parents=True, exist_ok=True)
            (cooked / "left-out.json").write_text('{"animation walk": "clip walk: no animation Walk"}')
            files = {}
            if {{(othersCook ? "True" : "False")}}:
                (cooked / "fox.bin").write_bytes(b"body")
                files["cooked/fox.bin"] = hashlib.sha256(b"body").hexdigest()
            receipt = {"format":1, "mod":os.environ["KILN_SERVER_MOD"], "tool":"modelcook", "recipe":"assets/cook.json", "files":files}
            (Path(os.environ["KILN_SERVER_RECEIPTS"]) / ("1"*24+".json")).write_text(json.dumps(receipt))
            """);
        ServerCookInspection Look(string version) => ServerCookAnalyzer.Inspect(game, "fox", "Fox", mod, null, false, null, version, build,
            ServerCookHash.ReadCookedState(game));
        var result = ServerCookPool.CookOneMod(game, build, Look("1.0.0").DueJob!, new(root, "1.0.0", "test"),
            new(py, 3, 14, "stdlib", "test"), ServerCookConfig.Default, Path.Combine(_root, "places"),
            (_, _) => { }, TestContext.Current.CancellationToken);
        Assert.Equal(othersCook, result.Ok);
        Assert.Equal(!othersCook, File.Exists(old));
        if (!othersCook)
        {
            Assert.Contains("animation walk: clip walk: no animation Walk", result.Error);
            return;
        }
        Assert.Equal("body", File.ReadAllText(Path.Combine(assets, "cooked", "fox.bin")));
        Assert.Null(Look("1.0.0").DueJob);
        Assert.Null(Look("1.0.0-dev").DueJob);
        Assert.Equal(ServerCookReason.LastFailed, Look("1.0.1").DueJob?.Reason); // another Kiln's tools may manage it
    }

    [Fact]
    public void Interrupted_Publication_Restores_Old_Tree_And_Metadata_Before_Checking_For_Python()
    {
        var (game, _, mods, data, config, state) = MakeServer("recover");
        var mod = WriteMod(mods, "recover");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var key = ServerCookHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(ServerCookHash.NormalizeFolderKey(mod)))[..24];
        var pending = Path.Combine(state, "server-cook", key);
        var backup = Directory.CreateDirectory(Path.Combine(pending, "before", "assets", "cooked")).FullName;
        File.WriteAllText(Path.Combine(backup, "old.bin"), "complete");
        File.WriteAllText(Path.Combine(pending, "before", "assets", "assets.json"), "previous manifest");
        File.WriteAllText(Path.Combine(assets, "assets.json"), "new manifest");
        Directory.CreateDirectory(Path.Combine(pending, "mod", "assets"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "new.bin"), "new");
        File.WriteAllText(Path.Combine(pending, "pending.json"), """
            [{"Name":"assets/cooked","HadOriginal":true},{"Name":"assets/assets.json","HadOriginal":true}]
            """);
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
        Assert.Equal("previous manifest", File.ReadAllText(Path.Combine(assets, "assets.json")));
        Assert.Equal("complete", File.ReadAllText(Path.Combine(assets, "cooked", "old.bin")));
        Assert.False(Directory.Exists(pending));
        Assert.Single(result.CookWarnings);
    }

    [Fact]
    public void A_Blocked_State_Write_Does_Not_Replace_A_Previous_Cook()
    {
        var (game, _, mods, data, config, state) = MakeServer("blocked");
        var mod = WriteMod(mods, "blocked");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        File.WriteAllText(Path.Combine(state, "server-cook"), "blocked");
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = RepoRoot(), EnvPython = FindSystemPython(),
                Prober = (_, _, _) => new(true, 3, 14, "stdlib", false, null) },
            cookOneOverride: (job, _, _) => new(job.Id, true, true, null, false), ct: TestContext.Current.CancellationToken);
        Assert.Single(result.CookWarnings);
        Assert.Equal(0, result.CookedCount);
    }


    [Theory]
    [InlineData("""{"not-installed": ">=1.0.0"}""")]
    [InlineData("""{"kiln": ">=99.0.0"}""")]
    public void A_Server_Never_Cooks_A_Mod_Rejected_By_Dependency_Resolution(string dependencies)
    {
        var (game, _, mods, data, config, _) = MakeServer("rejected");
        var mod = WriteMod(mods, "rejected", dependencies);
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server, KilnVersion = "1.0.0" });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
        Assert.Equal(0, result.DueCount);
        Assert.Empty(host.Logs);
    }

    [Fact]
    public void A_Missing_Receipt_In_A_Mixed_Cook_Makes_It_Due()
    {
        var (game, _, mods, _, _, _) = MakeServer("mixed-receipts");
        var mod = WriteMod(mods, "mixed");
        foreach (var name in new[] { "assets", "impact" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(mod, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "cook.json"), """{"tool":"impact"}""");
        }
        var cooked = Directory.CreateDirectory(Path.Combine(mod, "assets", "cooked")).FullName;
        File.WriteAllText(Path.Combine(cooked, "file"), "ok");
        var state = new ServerCookHash.CookedStateDoc();
        state.Mods["mixed"] = new() { Ok = true, Files = true, Identity = ServerCookHash.ModIdentity(mod), GameBuild = "test" };
        var receipts = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        File.WriteAllText(Path.Combine(receipts, "abcdefabcdefabcdefabcdef.json"), JsonSerializer.Serialize(new {
            format = 1, mod, tool = "impact", recipe = "impact/cook.json", files = new Dictionary<string,string> {
                ["cooked/file"] = ServerCookHash.Sha256Hex("ok"u8) }
        }));
        var result = ServerCookAnalyzer.Inspect(game, "mixed", "mixed", mod, null, false, null, "1.0.0", "test", state);
        Assert.Equal(ServerCookReason.FilesGone, result.DueJob?.Reason);
    }


    [Fact]
    public void Client_Sounds_Without_Server_Voiceovers_Do_Not_Require_Python_To_Load()
    {
        var (game, _, mods, data, config, _) = MakeServer("client-sounds");
        var mod = WriteMod(mods, "chimes");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """
            {"format":1,"tool":"soundcook","guidNamespace":"ffffffff-aaaa-4aaa-baaa-aaaaaaaaaaaa",
             "steps":[{"op":"sound","name":"chime","src":"chime.mp3","cue":true}]}
            """);
        var host = new TestHost();
        using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
            new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
        Assert.Empty(result.CookWarnings);
        Assert.Empty(host.Logs);
    }

    [Fact]
    public void A_Multi_Tool_Recipe_Needs_Each_Server_Tools_Receipt()
    {
        var (game, _, mods, _, _, _) = MakeServer("multi");
        var mod = WriteMod(mods, "multi");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """
            {"tool":"modelcook","steps":[{"op":"visual"},{"op":"clips","tool":"animcook"}]}
            """);
        var cooked = Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName;
        File.WriteAllText(Path.Combine(cooked, "visual.bin"), "ok");
        var state = new ServerCookHash.CookedStateDoc();
        state.Mods["multi"] = new() { Ok = true, Files = true, Identity = ServerCookHash.ModIdentity(mod), GameBuild = "test" };
        var receipts = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        File.WriteAllText(Path.Combine(receipts, "abcdefabcdefabcdefabcdef.json"), JsonSerializer.Serialize(new {
            format = 1, mod, tool = "modelcook", recipe = "assets/cook.json", files = new Dictionary<string,string> {
                ["cooked/visual.bin"] = ServerCookHash.Sha256Hex("ok"u8) }
        }));
        var result = ServerCookAnalyzer.Inspect(game, "multi", "multi", mod, null, false, null, "1.0.0", "test", state);
        Assert.Equal(ServerCookReason.FilesGone, result.DueJob?.Reason);
    }

    [Fact]
    public void Two_Server_Processes_Cannot_Write_The_Cook_State_At_Once()
    {
        var (game, _, _, _, _, _) = MakeServer("writer");
        var path = ServerCookHash.NormalizeFolderKey(game);
        if (OperatingSystem.IsWindows()) path = @"\\?\" + path;
        var key = ServerCookHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(path))[..24];
        var locks = ServerCookPool.DefaultPlacesDir().Replace("kiln-cook-slots", "kiln-cook-locks");
        Directory.CreateDirectory(locks);
        using var other = new FileStream(Path.Combine(locks, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => ServerCookHash.RecordCookedMod(game, "busy", new() { Ok = true }));
        Assert.False(File.Exists(ServerCookHash.StateFile(game)));
    }

    [Fact]
    public void Interrupted_Success_Record_Never_Certifies_Rolled_Back_Bytes()
    {
        var (game, _, mods, data, config, state) = MakeServer("rollback-stamp");
        var mod = WriteMod(mods, "rollback");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var pending = Path.Combine(state, "server-cook", ServerCookTransaction.Key(mod));
        var backup = Directory.CreateDirectory(Path.Combine(pending, "before", "assets", "cooked")).FullName;
        File.WriteAllText(Path.Combine(backup, "old.bin"), "old");
        Directory.CreateDirectory(Path.Combine(pending, "mod", "assets"));
        var receipts = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        const string receipt = "abcdefabcdefabcdefabcdef.json";
        var previous = Directory.CreateDirectory(Path.Combine(pending, "before", "receipts")).FullName;
        File.WriteAllText(Path.Combine(previous, receipt), JsonSerializer.Serialize(new {
            format = 1, mod, tool = "impact", recipe = "assets/cook.json", files = new Dictionary<string,string> {
                ["cooked/old.bin"] = ServerCookHash.Sha256Hex("old"u8) }
        }));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "new.bin"), "new");
        File.WriteAllText(Path.Combine(receipts, receipt), "new receipt");
        ServerCookHash.RecordCookedMod(game, "rollback", new() { Ok = true, Files = true,
            GameBuild = ServerCookHash.GameBuild(game), Identity = ServerCookHash.ModIdentity(mod) });
        File.WriteAllText(Path.Combine(pending, "pending.json"), """
            [{"Name":"assets/cooked","HadOriginal":true},{"Name":"receipts/abcdefabcdefabcdefabcdef.json","HadOriginal":true}]
            """);
        for (int restart = 0; restart < 2; restart++)
        {
            var host = new TestHost();
            using var mgr = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
            var result = ServerCookPreflight.Run(game, data, config, "1.0.0", mgr, host.Log,
                new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
            Assert.Equal("old", File.ReadAllText(Path.Combine(assets, "cooked", "old.bin")));
            Assert.Equal("rollback", Assert.Single(result.CookWarnings).Key);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4194304)]
    public void Animation_Blocks_Cannot_Be_Satisfied_By_An_Unrelated_Recipe(int padding)
    {
        var (game, _, mods, _, _, _) = MakeServer("blocks");
        var mod = WriteMod(mods, "blocks");
        var blocks = Directory.CreateDirectory(Path.Combine(mod, "blocks")).FullName;
        File.WriteAllText(Path.Combine(blocks, "moves.json"), new string(' ', padding) +
            """{"animations":{"walk":{"clips":"walk.glb"}}}""");
        var impact = Directory.CreateDirectory(Path.Combine(mod, "impact")).FullName;
        File.WriteAllText(Path.Combine(impact, "cook.json"), """{"tool":"impact"}""");
        var cooked = Directory.CreateDirectory(Path.Combine(mod, "assets", "cooked")).FullName;
        File.WriteAllText(Path.Combine(cooked, "spell"), "ok");
        var state = new ServerCookHash.CookedStateDoc();
        state.Mods["blocks"] = new() { Ok = true, Files = true, Identity = ServerCookHash.ModIdentity(mod), GameBuild = "test" };
        var receipts = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        File.WriteAllText(Path.Combine(receipts, "abcdefabcdefabcdefabcdef.json"), JsonSerializer.Serialize(new {
            format = 1, mod, tool = "impact", recipe = "impact/cook.json", files = new Dictionary<string,string> {
                ["cooked/spell"] = ServerCookHash.Sha256Hex("ok"u8) }
        }));
        var result = ServerCookAnalyzer.Inspect(game, "blocks", "blocks", mod, null, false, null, "1.0.0", "test", state);
        Assert.Equal(ServerCookReason.FilesGone, result.DueJob?.Reason);
    }

    [Fact]
    public void A_Recipe_That_Only_Dispatches_Uses_The_Dispatched_Receipt()
    {
        var (game, _, mods, _, _, _) = MakeServer("dispatch");
        var mod = WriteMod(mods, "dispatch");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        var recipe = Path.Combine(assets, "cook.json");
        File.WriteAllText(recipe, """{"tool":"modelcook","steps":[{"op":"clips","tool":"animcook"}]}""");
        var receipt = new ServerCookHash.CookReceipt("test.json", "animcook", mod, "assets/cook.json", null, null,
            new Dictionary<string, string> { ["cooked/clip.bin"] = "ok" });
        Assert.True(ServerCookAnalyzer.RecipesCovered(mod, [recipe], [receipt]));
    }

    [Theory]
    [InlineData("no-python", "kiln/cook/python.zip")]
    [InlineData("no-outputs", "kiln/cook/python.zip")]
    [InlineData("no-tools", "server pack")]
    [InlineData("download", "kiln/cook/python.zip")]
    [InlineData("corrupt-zip", "kiln/cook/python.zip")]
    [InlineData("forbidden", "allow Kiln")]
    [InlineData("disabled", "enabled")]
    [InlineData("timeout", "retry")]
    [InlineData("tool", "retry")]
    [InlineData("write", "write")]
    [InlineData("memory", "memory")]
    [InlineData("locked", "Restart")]
    [InlineData("last-failure", "retry")]
    [InlineData("publish", "retry")]
    public void Unavailable_Cook_Preserves_Mod_Dependents_And_Old_Files(string failure, string action)
    {
        var (game, kiln, mods, data, config, state) = MakeServer(failure);
        var mod = WriteMod(mods, "furniture");
        WriteMod(mods, "upgrades", """{"furniture":">=1.0.0"}""");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        var recipe = Path.Combine(assets, "cook.json");
        File.WriteAllText(recipe, """{"tool":"impact"}""");
        File.WriteAllText(Path.Combine(assets, "assets.json"), """{"format":1,"assets":[]}""");
        var receipts = Directory.CreateDirectory(ServerCookHash.ReceiptsDir(game)).FullName;
        if (failure != "no-outputs")
        {
            var cooked = Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName;
            File.WriteAllBytes(Path.Combine(cooked, "from-pc.bin"), [0, 19, 255]);
            File.WriteAllText(Path.Combine(receipts, "abcdefabcdefabcdefabcdef.json"), JsonSerializer.Serialize(new {
                format = 1, mod, tool = "impact", recipe = "assets/cook.json", files = new Dictionary<string,string> {
                    ["cooked/from-pc.bin"] = "previous" }
            }));
        }
        string[] Snapshot() => new[] { mod, receipts }
            .SelectMany(root => Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(f => f + "=" + ServerCookHash.Sha256File(f).Hex).ToArray();
        var before = Snapshot();
        if (failure != "no-tools") MakeFakeTools(Path.Combine(kiln, "cooktools"));
        if (failure == "disabled") File.WriteAllText(Path.Combine(config, "cook.json"), """{"enabled":false}""");
        if (failure == "download") File.WriteAllText(Path.Combine(config, "cook.json"), """{"download":true}""");
        if (failure == "corrupt-zip")
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(kiln, "cook")).FullName, "python.zip"), "damaged");
        if (failure == "write") File.WriteAllText(Path.Combine(state, "server-cook"), "blocked");
        if (failure is not ("no-python" or "no-outputs" or "download" or "corrupt-zip"))
        {
            var py = Directory.CreateDirectory(Path.Combine(kiln, "python")).FullName;
            File.WriteAllText(Path.Combine(py, OperatingSystem.IsWindows() ? "python.exe" : "python3"), "fake");
        }
        using var holder = failure == "locked" ? ServerCookPool.PlacesLock.TryAcquireFolder(mod) : null;
        if (failure == "locked") Assert.NotNull(holder);
        var env = new ServerCookPython.EnvironmentOverrides {
            PathEnv = "", EnvRepo = "", Prober = (_, _, _) => new(failure != "forbidden", 3, 14, "stdlib", failure == "forbidden", null),
            Downloader = (_, _, _, _) => throw new IOException("offline") };
        var budget = new ServerCookPool.Budget { Threads = 2, FreeMemoryOverride = failure == "memory" ? 0 : 8L << 30,
            PlacesDir = Path.Combine(_root, "slots") };
        int attempts = 0;
        ServerCookPool.ModOutcome Tool(ServerCookJob job, string _, CancellationToken token)
        {
            attempts++;
            if (failure == "publish")
            {
                using var stage = new ServerCookTransaction(game, mod);
                stage.Begin(job, token);
                var cooked = Directory.CreateDirectory(Path.Combine(stage.Work, "assets", "cooked")).FullName;
                File.WriteAllText(Path.Combine(cooked, "new.bin"), "new");
                File.WriteAllText(Path.Combine(stage.Work, "assets", "assets.json"), "{}");
                File.WriteAllText(Path.Combine(stage.Receipts, "111111111111111111111111.json"), JsonSerializer.Serialize(new {
                    format = 1, mod, tool = "impact", recipe = "assets/cook.json", files = new Dictionary<string,string> {
                        ["cooked/new.bin"] = ServerCookHash.Sha256Hex("new"u8) }
                }));
                stage.Commit(job, () => throw new IOException("disk full after replacement"));
            }
            return new(job.Id, false, false, failure == "timeout" ? "stopped after 30 seconds" : "bad opcode\nin recipe",
                false, Interrupted: failure == "timeout");
        }
        var options = new ModManagerOptions { Side = ManifestSide.Server, ModsJsonFile = Path.Combine(state, "mods.json") };
        var index = ModFilesIndex.PathFor(state, Environment.ProcessId);
        // Exercise the native index even with an all-folder fixture.
        File.WriteAllText(index, "{}");
        for (var start = 0; start < (failure is "last-failure" or "timeout" ? 2 : 1); start++)
        {
            var host = new TestHost();
            using var pre = new ModManager(host, mods, data, options);
            pre.PreparePackageFiles();
            var summary = ServerCookPreflight.Run(game, data, config, "1.0.0", pre, host.Log, env, budget, Tool, TestContext.Current.CancellationToken);
            Assert.Equal(0, summary.CookedCount);
            Assert.Equal(before, Snapshot());
            if (failure == "last-failure") Assert.Equal(1, attempts);
            if (failure == "timeout") Assert.Equal(start + 1, attempts);
            pre.PreparePackageFiles();
            using var runtime = new ModManager(host, mods, data, options);
            runtime.AdoptPrepared(pre.TakePackages());
            runtime.LoadAll();
            Assert.NotNull(runtime.Find("furniture"));
            Assert.NotNull(runtime.Find("upgrades"));
            var native = File.ReadAllText(index);
            Assert.Contains("\"furniture\"", native);
            Assert.Contains("\"upgrades\"", native);
            var line = Assert.Single(host.Logs, l => l.Level == LogLevel.Error && l.Text.Contains("furniture")).Text;
            Assert.Contains("missing", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(action, line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain("switched off", line);
            if (failure == "publish") Assert.Contains("disk full after replacement", line);
            using var json = JsonDocument.Parse(File.ReadAllText(options.ModsJsonFile!));
            foreach (var row in json.RootElement.GetProperty("mods").EnumerateArray())
            {
                Assert.Equal("loaded", row.GetProperty("state").GetString());
                Assert.Equal(row.GetProperty("id").GetString() == "furniture" ? line : null, row.GetProperty("reason").GetString());
            }
            Assert.Equal(before, Snapshot());
        }
    }

    [Fact]
    public void Busy_Server_Keeps_Reading_One_Complete_Generation_Until_Shutdown()
    {
        var (game, _, mods, data, config, _) = MakeServer("busy-reader");
        var mod = WriteMod(mods, "furniture");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        var recipe = Path.Combine(assets, "cook.json");
        File.WriteAllText(recipe, """{"tool":"impact"}""");
        var manifest = Path.Combine(assets, "assets.json");
        File.WriteAllText(manifest, "old manifest");
        var old = Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "old.bin");
        File.WriteAllText(old, "old");
        var job = new ServerCookJob("furniture", "Furniture", mod, null, ServerCookHash.ModIdentity(mod), null,
            ServerCookReason.NotCooked, null, false, false, false, [recipe]);
        using var writer = ServerCookPool.PlacesLock.TryAcquireFolder(mod);
        Assert.NotNull(writer);
        void Publish()
        {
            using var stage = new ServerCookTransaction(game, mod);
            stage.Begin(job, TestContext.Current.CancellationToken);
            var cooked = Directory.CreateDirectory(Path.Combine(stage.Work, "assets", "cooked")).FullName;
            File.WriteAllText(Path.Combine(cooked, "new.bin"), "new");
            File.WriteAllText(Path.Combine(stage.Work, "assets", "assets.json"), "new manifest");
            File.WriteAllText(Path.Combine(stage.Receipts, "111111111111111111111111.json"), JsonSerializer.Serialize(new {
                format = 1, mod, tool = "impact", recipe = "assets/cook.json", files = new Dictionary<string,string> {
                    ["cooked/new.bin"] = ServerCookHash.Sha256Hex("new"u8) }
            }));
            stage.Commit(job, () => { });
        }

        // The second server enters during the long cook, before the first server swaps any files.
        var host = new TestHost();
        var options = new ModManagerOptions { Side = ManifestSide.Server };
        using (var runtime = new ModManager(host, mods, data, options))
        {
            using (var pre = new ModManager(host, mods, data, options))
            {
                var result = ServerCookPreflight.Run(game, data, config, "1.0.0", pre, host.Log,
                    new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
                Assert.Contains("Restart", Assert.Single(result.CookWarnings).Value);
                runtime.AdoptPrepared(pre.TakePackages());
            }
            runtime.LoadAll();
            Assert.NotNull(runtime.Find("furniture"));
            Assert.Equal("old manifest", File.ReadAllText(manifest));
            Assert.Throws<IOException>(Publish);
            Assert.Equal("old", File.ReadAllText(old));
            Assert.Equal("old manifest", File.ReadAllText(manifest));
        }
        Publish();
        Assert.Equal("new manifest", File.ReadAllText(manifest));
        Assert.Equal("new", File.ReadAllText(Path.Combine(assets, "cooked", "new.bin")));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void Blocked_Receipt_Recovery_Restores_The_Old_Tree_And_Retries_Next_Start()
    {
        var (game, _, mods, data, config, state) = MakeServer("recovery-conflict");
        var mod = WriteMod(mods, "recover");
        WriteMod(mods, "dependent", """{"recover":">=1.0.0"}""");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        var pending = Path.Combine(state, "server-cook", ServerCookTransaction.Key(mod));
        var backup = Directory.CreateDirectory(Path.Combine(pending, "before", "assets", "cooked")).FullName;
        File.WriteAllText(Path.Combine(backup, "old.bin"), "old");
        Directory.CreateDirectory(Path.Combine(pending, "mod", "assets"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(assets, "cooked")).FullName, "new.bin"), "new");
        var prior = Directory.CreateDirectory(Path.Combine(pending, "before", "receipts")).FullName;
        const string receipt = "111111111111111111111111.json";
        var blocked = Directory.CreateDirectory(Path.Combine(ServerCookHash.ReceiptsDir(game), receipt)).FullName;
        File.WriteAllText(Path.Combine(prior, receipt), "previous receipt");
        var journal = Path.Combine(pending, "pending.json");
        File.WriteAllText(journal, """
            [{"Name":"assets/cooked","HadOriginal":true},{"Name":"receipts/111111111111111111111111.json","HadOriginal":true}]
            """);
        for (int pass = 0; pass < 2; pass++)
        {
            var host = new TestHost();
            using var manager = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
            ServerCookPreflight.Run(game, data, config, "1.0.0", manager, host.Log,
                new() { EnvRepo = "", PathEnv = "" }, ct: TestContext.Current.CancellationToken);
            manager.LoadAll();
            Assert.NotNull(manager.Find("recover"));
            Assert.NotNull(manager.Find("dependent"));
            Assert.False(File.Exists(Path.Combine(assets, "cooked", "new.bin")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(assets, "cooked", "old.bin")));
            if (pass == 0)
            {
                Assert.True(File.Exists(journal));
                Assert.Contains(host.Logs, l => l.Level == LogLevel.Error && l.Text.Contains("recovery", StringComparison.OrdinalIgnoreCase));
                Directory.Delete(blocked);
            }
            else
            {
                Assert.False(File.Exists(journal));
                Assert.Equal("previous receipt", File.ReadAllText(blocked));
            }
        }
    }

    // Linux counts bytes returned to this process by read calls, even when the OS cache is hot.
    private static long ReadCount() => long.Parse(File.ReadLines("/proc/self/io").First(s => s.StartsWith("rchar:"))[6..].Trim());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Warm_Check_Uses_Validated_Large_Inputs_And_Sees_Edits(bool packed)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/proc/self/io")) return;
        var (game, _, mods, data, config, _) = MakeServer("warm");
        var mod = WriteMod(mods, "large");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName, "cook.json"), """{"tool":"impact"}""");
        var large = Path.Combine(mod, "payload");
        const long size = 12L << 20;
        using (var file = File.Create(large)) file.SetLength(size);
        var expected = ServerCookHash.ModIdentity(mod);
        if (packed)
        {
            ZipFile.CreateFromDirectory(mod, mod + ".kiln", CompressionLevel.NoCompression, false);
            Directory.Delete(mod, true);
        }
        ModPackage.TestLarge = ModPackage.Block;
        try
        {
            var host = new TestHost();
            using var pre = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
            using var step = pre.ReadPackagesOnce();
            pre.PreparePackageFiles();
            var candidates = pre.ServerCookCandidates((_, why) => Assert.Fail(why));
            var folder = Assert.Single(candidates).PhysicalDirectory;
            var state = new ServerCookHash.CookedStateDoc();
            string Check() => ServerCookAnalyzer.Inspect(game, "large", "Large", folder, packed ? mod + ".kiln" : null,
                false, null, "1.0.0", "build", state).DueJob!.Identity;
            if (!packed) Assert.Equal(expected, Check());
            var before = ReadCount();
            var result = ServerCookPreflight.Run(game, data, config, "1.0.0", pre, host.Log,
                new() { PathEnv = "", EnvRepo = "" }, ct: TestContext.Current.CancellationToken);
            var bytes = ReadCount() - before;
            Assert.Equal(1, result.DueCount);
            Assert.True(bytes < size / 2, $"Unchanged inputs cost {bytes} bytes (packed={packed})");
            if (packed) return;
            var time = File.GetLastWriteTimeUtc(large);
            using (var file = File.OpenWrite(large)) file.WriteByte(5);
            File.SetLastWriteTimeUtc(large, time);
            Assert.NotEqual(expected, Check());
            Assert.Equal(ServerCookHash.ModIdentity(mod), Check());
            var replacement = Path.Combine(_root, "replacement");
            using (var file = File.Create(replacement)) file.SetLength(size);
            File.SetLastWriteTimeUtc(replacement, time);
            File.Move(replacement, large, overwrite: true);
            Assert.Equal(expected, Check());
        }
        finally { ModPackage.TestLarge = null; }
    }

    [Fact]
    public void Staging_Reads_Large_Inputs_Once_And_Verifies_Them_Before_Publishing()
    {
        var (game, _, mods, _, _, _) = MakeServer("staging-reads");
        var mod = WriteMod(mods, "large");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName, "cook.json"), """{"tool":"impact"}""");
        var path = Path.Combine(mod, "payload");
        const long size = 12L << 20;
        using (var file = File.Create(path)) file.SetLength(size);
        var job = ServerCookAnalyzer.Inspect(game, "large", "Large", mod, null, false, null, "1.0.0",
            "build", new ServerCookHash.CookedStateDoc()).DueJob!;
        using var stage = new ServerCookTransaction(game, mod);
        var measure = OperatingSystem.IsLinux() && File.Exists("/proc/self/io");
        var before = measure ? ReadCount() : 0;
        stage.Begin(job, TestContext.Current.CancellationToken);
        if (measure) Assert.InRange(ReadCount() - before, size, size + (2L << 20));
        var time = File.GetLastWriteTimeUtc(path);
        using (var file = File.OpenWrite(path)) file.WriteByte(7);
        File.SetLastWriteTimeUtc(path, time);
        var error = Assert.Throws<IOException>(() => stage.Commit(job, () => Assert.Fail("published changed files")));
        Assert.Contains("mod changed", error.Message);
        using var stale = new ServerCookTransaction(game, mod);
        error = Assert.Throws<IOException>(() => stale.Begin(job, TestContext.Current.CancellationToken));
        Assert.Contains("mod changed", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insufficient_Staging_Space_Reports_Both_Amounts_Before_Copy_And_Keeps_Mod(bool package)
    {
        var (game, kiln, mods, data, config, state) = MakeServer("space");
        var mod = WriteMod(mods, "large");
        var assets = Directory.CreateDirectory(Path.Combine(mod, "assets")).FullName;
        File.WriteAllText(Path.Combine(assets, "cook.json"), """{"tool":"impact"}""");
        using (var file = File.Create(Path.Combine(mod, "payload"))) file.SetLength(8L << 20);
        if (package)
        {
            ZipFile.CreateFromDirectory(mod, mod + ".kiln", CompressionLevel.NoCompression, false);
            Directory.Delete(mod, recursive: true);
        }
        MakeFakeTools(Path.Combine(kiln, "cooktools"));
        var python = Directory.CreateDirectory(Path.Combine(kiln, "python")).FullName;
        File.WriteAllText(Path.Combine(python, OperatingSystem.IsWindows() ? "python.exe" : "python3"), "fake");
        var host = new TestHost();
        using var manager = new ModManager(host, mods, data, new ModManagerOptions { Side = ManifestSide.Server });
        var started = false;
        var copied = false;
        // The package fits on the drive. A second copy with the cook reserve does not.
        long free = package ? 32L << 20 : 12;
        string old;
        PackageSpace.TestSpace = (free, 4096);
        try
        {
            if (package)
            {
                manager.PreparePackageFiles();
                mod = Assert.Single(manager.ServerCookCandidates((_, why) => Assert.Fail(why))).PhysicalDirectory;
                Assert.Equal(8L << 20, new FileInfo(Path.Combine(mod, "payload")).Length);
            }
            old = Path.Combine(Directory.CreateDirectory(Path.Combine(mod, "assets", "cooked")).FullName, "old.bin");
            File.WriteAllText(old, "old");
            var result = ServerCookPreflight.Run(game, data, config, "1.0.0", manager, host.Log,
                new() { PathEnv = "", EnvRepo = "", Prober = (_, _, _) => new(true, 3, 14, "stdlib", false, null) },
                new() { Threads = 2, FreeMemoryOverride = 8L << 30, PlacesDir = Path.Combine(_root, "places") },
                (job, _, token) => {
                    started = true;
                    using var stage = new ServerCookTransaction(game, mod);
                    try { stage.Begin(job, token); }
                    finally { copied = Directory.Exists(stage.Work); }
                    return new(job.Id, false, false, "unexpected copy", false);
                }, TestContext.Current.CancellationToken);
            Assert.True(started);
            Assert.False(copied);
            var reason = Assert.Single(result.CookWarnings).Value;
            Assert.Contains("bytes needed", reason);
            Assert.Contains($"{free:N0} bytes free", reason);
            Assert.Contains("space", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally { PackageSpace.TestSpace = null; }
        Assert.False(Directory.Exists(Path.Combine(state, "server-cook", ServerCookTransaction.Key(mod))));
        Assert.Equal("old", File.ReadAllText(old));
        manager.LoadAll();
        Assert.NotNull(manager.Find("large"));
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
