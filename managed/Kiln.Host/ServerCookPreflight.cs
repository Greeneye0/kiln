// SPDX-License-Identifier: MIT
using System.Text.Json;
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
/// the server. Report errors in the log and mod state while keeping ordinary mod selection.</item>
/// <item>Point 3: skips purely client-only recipes/blocks (meshes, worn looks, regions, bone sets/clips) cleanly without
/// refusing the mod.</item>
/// </list></summary>
internal static unsafe class ServerCookPreflight
{
    internal sealed record Summary(
        int DueCount,
        int CookedCount,
        int ClientOnlyCount,
        Dictionary<string, string> CookWarnings,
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
        // Host.Init has not bound the managed backend yet. Use the already registered core service.
        if (api->Service != null)
        {
            var table = NativeCalls.WithUtf8(StartProgress.Service, s => (nint)api->Service(s, 1));
            if (table != 0) StartProgress.Use(table);
        }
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

        using var manager = new ModManager(host, modsDir, dataDir, options);
        if (PackageContentBootstrap.TakePrepared() is { } prepared) manager.AdoptPrepared(prepared);
        try { Run(gameDir, dataDir, configDir, kilnVersion, manager, host.Log); }
        finally
        {
            // Even if the preflight itself fails, keep package pins and leases for the ordinary loader.
            PackageContentBootstrap.PinPrepared(manager.TakePackages());
        }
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
        var warnings = manager.BeginCookReport();
        var due = new List<ServerCookJob>();
        var clientOnly = 0;
        var spawnForbidden = false;
        Summary Done(int cooked = 0, bool ran = false) => new(due.Count, cooked, clientOnly, warnings, ran, spawnForbidden);

        void Report(string id, string reason)
        {
            var line = $"cook: {id} stays enabled. Features that need missing cooked files may be unavailable. {reason}";
            line = line.Replace('\r', ' ').Replace('\n', ' ');
            if (warnings.TryAdd(id, line)) log(LogLevel.Error, line);
        }

        void ReportDue(ServerCookJob job, string reason)
        {
            var source = job.Recipes.Count == 1 ? Path.GetRelativePath(job.Folder, job.Recipes[0]).Replace('\\', '/')
                : job.Recipes.Count == 0 ? "block assets" : "mod recipes";
            Report(job.Id, $"Cannot cook {source} ({ServerCookAnalyzer.ReasonText(job.Reason)}). {reason}");
        }

        ServerCookPython.CleanInterrupted(gameDir);
        var candidates = manager.ServerCookCandidates(Report);
        if (candidates.Count == 0) return Done();

        var gameBuild = ServerCookHash.GameBuild(gameDir);
        var cookedState = ServerCookHash.ReadCookedState(gameDir);
        using var locks = new FolderLocks(manager);
        foreach (var c in candidates)
        {
            if (c.Manifest is not { } m || m.Side == ManifestSide.Client) continue;
            var folder = c.PhysicalDirectory;
            var recovering = false;
            try
            {
                var transaction = new ServerCookTransaction(gameDir, folder);
                if (transaction.Pending)
                {
                    recovering = true;
                    locks.Acquire(folder);
                    // A stop after writing cooked.json but before deleting pending.json leaves a
                    // success record for the new tree. It must never certify the restored old bytes.
                    transaction.Recover(() => ServerCookHash.RecordCookedMod(gameDir, m.Id, new()
                    {
                        GameBuild = gameBuild, Ok = false, Error = "interrupted server cook",
                    }));
                    cookedState.Mods.Remove(m.Id);
                    recovering = false;
                }
                var kilnDep = m.Dependencies.FirstOrDefault(d => d.Id == Manifest.KilnId)?.Range.Text;
                var shipsCooked = c.Package is not null &&
                    c.Package.Names.Any(n => n.StartsWith("assets/cooked/", StringComparison.OrdinalIgnoreCase) && !n.EndsWith('/'));
                var inspection = ServerCookAnalyzer.Inspect(gameDir, m.Id, m.Name, folder,
                    c.Package is not null ? c.SourcePath : null, shipsCooked, kilnDep, runtimeKilnVersion, gameBuild, cookedState, c.Package);
                if (inspection.Kind == ServerCookKind.ClientOnly) { clientOnly++; continue; }
                if (inspection.DueJob is not { } job) continue;
                locks.Acquire(folder);
                transaction.CheckLocation();
                due.Add(job);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
            {
                var problem = recovering ? "Cook recovery failed. Kept the journal for the next start." : "Cannot prepare its cook.";
                Report(m.Id, $"{problem} {e.Message} Check write access and free space, then restart.");
            }
        }
        if (due.Count == 0) return Done();

        var config = ServerCookConfig.Read(configDir, log);
        // A sound namespace also works without the optional cue index. A stale index or a
        // server voice-over needs a complete cook like any other server output.
        bool Optional(ServerCookJob job) => job.SoundsOnly && !ServerCookHash.HasCookedFiles(job.Folder);
        if (!config.Enabled)
        {
            foreach (var job in due.Where(j => !Optional(j)))
                ReportDue(job, config.Unreadable
                    ? "Fix kiln/config/cook.json." : "Automatic server cooking is off. Set \"enabled\": true in kiln/config/cook.json.");
            return Done();
        }

        var retry = RetryKey(gameDir, configDir, runtimeKilnVersion, config, envOverrides);
        var jobs = new List<ServerCookJob>();
        foreach (var job in due)
        {
            if (job.Reason == ServerCookReason.LastFailed && job.Last is { Ok: false, RetryKey: { } key } last)
            {
                // The launcher already tried this exact mod and game. Remember both environments
                // so neither side retries on every restart. A custom cook.json belongs to the host.
                var launcher = key.StartsWith("launcher:", StringComparison.Ordinal);
                var firstCheck = launcher && key.Length == "launcher:".Length + 64
                    && !File.Exists(Path.Combine(configDir, ServerCookConfig.FileName));
                if (firstCheck || key == retry || (launcher && key.EndsWith(":" + retry, StringComparison.Ordinal)))
                {
                    if (firstCheck) ServerCookPool.RecordFailure(gameDir, gameBuild, job, last.Kiln,
                        last.Error ?? "The previous cook failed.", key + ":" + retry);
                    ReportDue(job, $"{last.Error} Change the mod or save kiln/config/cook.json to retry.");
                    continue;
                }
            }
            jobs.Add(job);
        }
        if (jobs.Count == 0) return Done();

        using var progress = new ServerCookPool.Progress(jobs, log,
            (detail, done, total) => StartProgress.Step("services", "", detail, done, total));
        var resolution = ServerCookPython.Resolve(gameDir, dataDir, config, log, envOverrides);
        if (resolution.Status != PythonResolutionStatus.Ok)
        {
            spawnForbidden = resolution.Status == PythonResolutionStatus.SpawnForbidden;
            var action = resolution.Status switch
            {
                PythonResolutionStatus.SpawnForbidden =>
                    "This host forbids starting another program. Ask the host to allow Kiln to start Python.",
                PythonResolutionStatus.HashMismatch =>
                    $"Python verification failed. Reinstall the server pack or upload python-{ServerCookConfig.PinnedPythonVersion}-embed-amd64.zip as kiln/cook/python.zip.",
                PythonResolutionStatus.CookToolsMissing => "Missing cook tools. Install the complete Kiln server pack.",
                PythonResolutionStatus.DownloadFailed => $"{resolution.Message}. Check write access to kiln/cook and reinstall the server pack or upload python-{ServerCookConfig.PinnedPythonVersion}-embed-amd64.zip as kiln/cook/python.zip.",
                _ => resolution.Message,
            };
            foreach (var job in jobs.Where(j => !Optional(j)))
            {
                ReportDue(job, action);
                if (resolution.Status == PythonResolutionStatus.DownloadFailed)
                    ServerCookPool.RecordFailure(gameDir, gameBuild, job, runtimeKilnVersion, action, retry);
            }
            return Done();
        }

        var tools = resolution.Tools!;
        using var python = resolution.Python!;
        var budget = budgetOverride ?? ServerCookPool.Budget.Detect(config.MaxJobs);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (config.TimeoutSeconds > 0) deadline.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
        var cookOne = cookOneOverride ?? ((job, places, token) =>
            ServerCookPool.CookOneMod(gameDir, gameBuild, job, tools, python, config, places, log, token, envOverrides?.ExtraToolEnv));

        var outcomes = ServerCookPool.Run(jobs, budget, cookOne, log, deadline.Token, progress);
        var cooked = 0;
        for (var i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (outcome.Ok) { cooked++; continue; }
            spawnForbidden |= outcome.SpawnForbidden;
            if (Optional(jobs[i])) continue;
            var interrupted = outcome.Interrupted;
            var reason = interrupted && deadline.IsCancellationRequested && !ct.IsCancellationRequested
                ? $"Server cook reached timeoutSeconds ({config.TimeoutSeconds} s)."
                : $"Server cook failed. {outcome.Error ?? "Unknown error"}";
            var transient = interrupted || outcome.Error is ServerCookTransaction.PublicationBusy or "no cook slot available" or "not enough free memory to cook safely" or "cook did not run";
            var action = outcome.SpawnForbidden ? "Ask the host to allow Kiln to start Python."
                : outcome.Error == ServerCookTransaction.PublicationBusy ? "Stop other servers using this mod and restart to retry."
                : interrupted ? "Check the time limits in kiln/config/cook.json and restart to retry."
                : transient ? "Restart when the server has enough free resources to retry."
                : "Fix the problem and save kiln/config/cook.json to retry.";
            ReportDue(jobs[i], $"{reason}. {action}");
            if (!transient && !outcome.SpawnForbidden)
                ServerCookPool.RecordFailure(gameDir, gameBuild, jobs[i], tools.Version, reason, retry);
        }
        return Done(cooked, true);
    }

    private static string RetryKey(string game, string configDir, string? version, ServerCookConfig config,
        ServerCookPython.EnvironmentOverrides? env)
    {
        var stamps = new List<string?> { version, config.ToString(), env?.PathEnv ?? Environment.GetEnvironmentVariable("PATH"),
            env?.EnvPython ?? Environment.GetEnvironmentVariable("KILN_PYTHON"), env?.EnvRepo ?? Environment.GetEnvironmentVariable("KILN_REPO") };
        foreach (var path in new[] { Path.Combine(configDir, ServerCookConfig.FileName),
            Path.Combine(game, "kiln", "cooktools", "VERSION"), Path.Combine(game, "kiln", "cooktools", "python.zip"), Path.Combine(game, "kiln", "cook", "python.zip"),
            Path.Combine(game, "kiln", "python", OperatingSystem.IsWindows() ? "python.exe" : "python3"),
            config.Python, env?.EnvPython ?? Environment.GetEnvironmentVariable("KILN_PYTHON") })
            if (path is not null && File.Exists(path)) stamps.Add(File.GetLastWriteTimeUtc(path).Ticks.ToString());
        return ServerCookHash.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', stamps)));
    }

    private sealed class FolderLocks(ModManager manager) : IDisposable
    {
        private readonly Dictionary<string, ServerCookPool.PlacesLock> _held = new();
        public void Acquire(string folder)
        {
            if (_held.ContainsKey(folder)) return;
            var held = ServerCookPool.PlacesLock.TryAcquireFolder(folder);
            if (held is null)
            {
                manager.PinCookedFiles(folder);
                throw new IOException("Another cook is using this folder or its lock is unavailable. Restart after it finishes.");
            }
            _held.Add(folder, held);
        }
        public void Dispose()
        {
            foreach (var held in _held.Values) held.Dispose();
        }
    }
}

internal sealed partial class ModManager
{
    // The same handoff as the package leases keeps this read lock alive through native and managed use.
    internal void PinCookedFiles(string folder)
    {
        var reader = ServerCookPool.PlacesLock.OpenPublication(folder, writer: false)
            ?? throw new IOException("Could not secure the current cooked files. Check other servers using this folder.");
        if (!_packages.Leases.TryAdd(reader.Name, reader)) reader.Dispose();
    }
}
