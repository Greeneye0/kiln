// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Kiln.Host;

/// <summary>Dedicated-server boot-time cook preflight: runs after <see cref="PackageContentBootstrap"/> (so
/// <c>.kiln</c> packages are materialized) and before native plugins' <c>on_ready</c> / <c>boot_svc::decide</c>.
/// <list type="number">
/// <item>Point 1: detects due server cooks and logs one clear <c>kiln.log</c> line per mod (which mod, why, what to do).</item>
/// <item>Point 2: cooks due mods in parallel via <see cref="ServerCookPool"/> using Kiln's cook tools and a verified
/// Python (never downloading without <c>"download": true</c>), bounded memory and timeouts; a failed cook never stops
/// the server and instead turns that mod off with the reason across native services and <see cref="ModManager"/>.</item>
/// <item>Point 3: skips purely client-only recipes/blocks (meshes, worn looks, regions, bone sets/clips) cleanly without
/// refusing the mod.</item>
/// </list></summary>
internal static unsafe class ServerCookPreflight
{
    internal sealed record Summary(
        int DueCount,
        int CookedCount,
        int ClientOnlyCount,
        Dictionary<string, string> FailedCooks,
        bool RanCook,
        bool SpawnForbidden);

    internal static void Prepare(KilnApi* api)
    {
        if (KilnAbi.SideName(api) == "client") return;
        var context = AssemblyLoadContext.GetLoadContext(typeof(ServerCookPreflight).Assembly) ?? AssemblyLoadContext.Default;
        var directory = Path.GetDirectoryName(typeof(ServerCookPreflight).Assembly.Location)!;
        Assembly? Resolve(AssemblyLoadContext load, AssemblyName name)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? load.LoadFromAssemblyPath(path) : null;
        }
        context.Resolving += Resolve;
        try
        {
            PrepareInner(api);
        }
        finally { context.Resolving -= Resolve; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrepareInner(KilnApi* api)
    {
        var host = new PackageContentBootstrap.PreflightHost((nint)api);
        var profile = HostProfile.Read(api);
        if (profile.LoadsNothing) return;

        var gameDir = NativeCalls.Path(api, KilnAbi.PathGame);
        var kilnDir = NativeCalls.Path(api, KilnAbi.PathKiln);
        var modsDir = NativeCalls.Path(api, KilnAbi.PathMods);
        var dataDir = profile.DataDirectory ?? NativeCalls.Path(api, KilnAbi.PathData);
        var configDir = profile.ConfigDirectory ?? NativeCalls.TryPath(api, KilnAbi.PathConfig) ?? Path.Combine(kilnDir, "config");
        var hostConfig = HostConfig.Read(Path.Combine(kilnDir, "kiln.json"), host.Log);
        var kilnVersion = api->Version().ToString();

        var options = new ModManagerOptions
        {
            Profile = profile,
            Side = ManifestSide.Server,
            HostedServerMods = hostConfig.Hosted,
            Libraries = LibraryInstallation.SelectForPreflight(hostConfig, api),
            KilnVersion = kilnVersion,
            HasFeature = host.HasFeature,
        };

        var priorPrepared = PackageContentBootstrap.TakePrepared();
        using var manager = new ModManager(host, modsDir, dataDir, options);
        if (priorPrepared is not null) manager.AdoptPrepared(priorPrepared);

        var summary = Run(gameDir, dataDir, configDir, kilnVersion, manager, host.Log);

        if (summary.FailedCooks.Count > 0)
        {
            manager.SetFailedCooks(summary.FailedCooks);
            manager.PreparePackageFiles();  // writes mod-files-<pid>.json excluding failed-cook mods for all native services
        }

        PackageContentBootstrap.PinPrepared(manager.TakePackages());
    }

    internal static Summary Run(
        string gameDir,
        string dataDir,
        string configDir,
        string? runtimeKilnVersion,
        ModManager manager,
        Action<LogLevel, string> log,
        ServerCookPython.EnvironmentOverrides? envOverrides = null,
        ServerCookPool.Budget? budgetOverride = null,
        ServerCookPool.CookOneDelegate? cookOneOverride = null,
        CancellationToken ct = default)
    {
        var candidates = manager.ServerCookCandidates();
        if (candidates.Count == 0) return new Summary(0, 0, 0, new(StringComparer.Ordinal), false, false);

        var gameBuild = ServerCookHash.GameBuild(gameDir);
        var cookedState = ServerCookHash.ReadCookedState(gameDir);
        var due = new List<ServerCookJob>();
        var clientOnlyCount = 0;

        foreach (var c in candidates)
        {
            if (c.Manifest is not { } m) continue;
            if (m.Side == ManifestSide.Client) continue;
            var kilnDep = m.Dependencies.FirstOrDefault(d => d.Id == Manifest.KilnId)?.Range.Text;
            var shipsCooked = c.Package is not null &&
                c.Package.Names.Any(n => n.StartsWith("assets/cooked/", StringComparison.OrdinalIgnoreCase));
            var contentDir = c.PhysicalDirectory;
            var inspection = ServerCookAnalyzer.Inspect(
                gameDir, m.Id, m.Name, contentDir,
                packagePath: c.Package is not null ? c.SourcePath : null,
                packageShipsCooked: shipsCooked,
                kilnRange: kilnDep,
                runtimeKilnVersion: runtimeKilnVersion,
                gameBuild: gameBuild,
                cookedState: cookedState);

            if (inspection.Kind == ServerCookKind.ClientOnly)
            {
                clientOnlyCount++;
                continue;
            }
            if (inspection.WaitForKilnReason is { } waitWhy)
            {
                log(LogLevel.Warn, $"cook: mod {m.Id}: not cooked yet ({waitWhy})");
                continue;
            }
            if (inspection.DueJob is { } job)
                due.Add(job);
        }

        if (due.Count == 0)
            return new Summary(0, 0, clientOnlyCount, new(StringComparer.Ordinal), false, false);

        var config = ServerCookConfig.Read(configDir, log);

        // Off switch in kiln/config/cook.json -> Point 1 only.
        if (!config.Enabled)
        {
            var action = config.Unreadable
                ? "fix kiln/config/cook.json or cook the mod with kiln cook <mod> --game <server>"
                : "server cooking is off in kiln/config/cook.json (set \"enabled\": true, or run kiln cook <mod> --game <server>)";
            foreach (var job in due)
                log(LogLevel.Warn, ServerCookAnalyzer.FormatDueLine(job, action));
            return new Summary(due.Count, 0, clientOnlyCount, new(StringComparer.Ordinal), false, false);
        }

        // Resolve cooktools + Python (never downloads unless config.Download == true).
        var resolution = ServerCookPython.Resolve(gameDir, dataDir, config, log, envOverrides);
        if (resolution.Status != PythonResolutionStatus.Ok)
        {
            var action = resolution.Status switch
            {
                PythonResolutionStatus.SpawnForbidden =>
                    $"this host forbids starting another program ({resolution.Message}); cook the mod on a PC with the same game build and copy assets/cooked to the server",
                PythonResolutionStatus.HashMismatch =>
                    $"{resolution.Message}; replace it with the official python-{ServerCookConfig.PinnedPythonVersion}-embed-amd64.zip or cook on a PC",
                PythonResolutionStatus.CookToolsMissing =>
                    $"{resolution.Message}, or run kiln cook <mod> --game <server>",
                _ => resolution.Message,
            };
            foreach (var job in due)
                log(LogLevel.Warn, ServerCookAnalyzer.FormatDueLine(job, action));
            return new Summary(due.Count, 0, clientOnlyCount, new(StringComparer.Ordinal), false,
                resolution.Status == PythonResolutionStatus.SpawnForbidden);
        }

        var tools = resolution.Tools!;
        var python = resolution.Python!;
        foreach (var job in due)
            log(LogLevel.Info, ServerCookAnalyzer.FormatDueLine(job, $"cooking now ({resolution.Message})"));

        var sw = Stopwatch.StartNew();
        var budget = budgetOverride ?? ServerCookPool.Budget.Detect(config.MaxJobs);
        var cookOne = cookOneOverride ?? ((job, places, token) =>
            ServerCookPool.CookOneMod(gameDir, gameBuild, job, tools, python, config, places, log, token, envOverrides?.ExtraToolEnv));

        var outcomes = ServerCookPool.Run(due, budget, cookOne, log, ct);
        var failedCooks = new Dictionary<string, string>(StringComparer.Ordinal);
        var cookedCount = 0;
        var spawnForbidden = false;

        foreach (var o in outcomes)
        {
            if (o.SpawnForbidden)
            {
                spawnForbidden = true;
                var job = due.First(j => j.Id == o.ModId);
                log(LogLevel.Warn, ServerCookAnalyzer.FormatDueLine(job,
                    $"this host forbids starting another program ({o.Error}); cook the mod on a PC with the same game build and copy assets/cooked to the server"));
                continue;
            }
            if (o.Ok)
            {
                cookedCount++;
            }
            else
            {
                var reason = $"server cook failed: {o.Error ?? "unknown error"}";
                failedCooks[o.ModId] = reason;
                log(LogLevel.Error, $"cook: mod {o.ModId} switched off for this start: {reason} (the server continues without it)");
            }
        }

        log(failedCooks.Count > 0 ? LogLevel.Warn : LogLevel.Info,
            $"cook: finished {due.Count} due mod(s) in {sw.Elapsed.TotalSeconds:F1} s: {cookedCount} cooked, {failedCooks.Count} failed");

        return new Summary(due.Count, cookedCount, clientOnlyCount, failedCooks, true, spawnForbidden);
    }
}
