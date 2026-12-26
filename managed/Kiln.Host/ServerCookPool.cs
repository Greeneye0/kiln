// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Kiln.Host;

/// <summary>Shared cook pool for dedicated-server startup cooking: interops with <c>kiln-manage::cook_pool</c> and
/// <c>tools/modelcook/cook/places.py</c> through the same kernel-locked <c>kiln-cook-slots</c> folder
/// (<c>slot0..slotN</c>, <c>peer0..peer63</c>, <c>play</c>, <c>wait</c>), orders mods smallest-first, bounds
/// concurrent memory (<see cref="ReserveBytes"/> + per-mod peak estimate + warmup), isolates each mod with SetAside
/// rollback on failure, and never stops server startup when a mod's cook fails.</summary>
internal sealed class ServerCookPool
{
    internal const long ReserveBytes = 1536L << 20;      // 1.5 GiB (matches cook_pool.rs RESERVE_BYTES)
    internal const long PerModMinBytes = 700L << 20;     // 700 MiB (matches cook_pool.rs PER_MOD_MIN_BYTES)
    internal const long PerModMaxBytes = 2048L << 20;    // 2 GiB   (matches cook_pool.rs PER_MOD_MAX_BYTES)
    internal const long SmallMachineRam = 9L << 30;      // <= 9 GiB
    internal const int MaxPeers = 64;
    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan FirstWaitMax = TimeSpan.FromSeconds(2);
    private const string PrevPrefix = ".kiln-cooked-prev-";

    internal sealed record ModOutcome(string ModId, bool Ok, bool FilesWritten, string? Error, bool SpawnForbidden);

    internal sealed class Budget
    {
        public int Threads { get; init; } = Math.Max(1, Environment.ProcessorCount);
        public long? FreeMemoryOverride { get; init; }
        public long? TotalMemory { get; init; }
        public int MaxJobsOverride { get; init; }
        public string? PlacesDir { get; init; }

        internal static Budget Detect(int maxJobsOverride = 0, string? placesDir = null)
        {
            var (_, total) = HostMemory();
            return new Budget
            {
                Threads = Math.Max(1, Environment.ProcessorCount),
                TotalMemory = total,
                MaxJobsOverride = maxJobsOverride,
                PlacesDir = placesDir ?? DefaultPlacesDir(),
            };
        }

        internal int PlacesCap() => Math.Max(1, Threads - 1);

        internal int MaxMods()
        {
            var cap = PlacesCap();
            if (TotalMemory is { } tm && tm <= SmallMachineRam) cap = Math.Min(cap, 3);
            if (MaxJobsOverride > 0) cap = Math.Min(cap, MaxJobsOverride);
            return Math.Max(1, cap);
        }

        internal long? FreeMemory() => FreeMemoryOverride ?? HostMemory().Available;
    }

    internal delegate ModOutcome CookOneDelegate(ServerCookJob job, string placesDir, CancellationToken ct);

    /// <summary>Cooks <paramref name="due"/> mods side by side under <paramref name="budget"/>, returning one outcome
    /// per job in <paramref name="due"/>'s original order.</summary>
    internal static List<ModOutcome> Run(
        IReadOnlyList<ServerCookJob> due,
        Budget budget,
        CookOneDelegate cookOne,
        Action<LogLevel, string> log,
        CancellationToken ct = default)
    {
        if (due.Count == 0) return [];
        var placesDir = budget.PlacesDir ?? DefaultPlacesDir();
        using var playHold = PlacesLock.TryAcquireShared(placesDir, "play");

        var ordered = OrderSmallestFirst(due);
        var pending = new LinkedList<(int PlanIdx, long SourceBytes, long PeakMem)>(ordered);
        var results = new ModOutcome?[due.Count];
        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        var activeFolders = new HashSet<string>(StringComparer.Ordinal);
        var heldSlots = new HashSet<int>();
        var heldPeers = new HashSet<int>();
        var running = new Dictionary<int, RunningWorker>();
        var doneQueue = new ConcurrentQueue<(int PlanIdx, ModOutcome Outcome)>();
        using var doneSignal = new SemaphoreSlim(0);
        PlacesLock? waitHold = null;

        try
        {
            var cap = budget.PlacesCap();
            var maxMods = budget.MaxMods();

            while (pending.Count > 0 || running.Count > 0)
            {
                if (!ct.IsCancellationRequested && pending.Count > 0)
                {
                    while (pending.Count > 0 && running.Count < maxMods)
                    {
                        var node = FindNextEligible(pending, due, activeIds, activeFolders);
                        if (node is null) break;
                        var (planIdx, _, peakMem) = node.Value;
                        var job = due[planIdx];

                        // Memory gate for any second (or later) concurrent mod; the first mod always starts.
                        if (running.Count > 0)
                        {
                            var free = budget.FreeMemory();
                            var now = DateTime.UtcNow;
                            long unwarmed = 0;
                            foreach (var w in running.Values)
                                if (now - w.StartedAt < Warmup) unwarmed += w.PeakMem;
                            var needed = ReserveBytes + unwarmed + peakMem;
                            if (free is null || free.Value < needed) break;
                        }

                        var place = PlacesLock.TryAcquireSlot(placesDir, cap, heldSlots, out var slotIdx, out var busy);
                        if (place is null && busy)
                        {
                            if (running.Count == 0)
                            {
                                using var briefWait = PlacesLock.TryAcquireShared(placesDir, "wait");
                                var until = DateTime.UtcNow + FirstWaitMax;
                                while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
                                {
                                    Thread.Sleep(25);
                                    place = PlacesLock.TryAcquireSlot(placesDir, cap, heldSlots, out slotIdx, out busy);
                                    if (place is not null || !busy) break;
                                }
                            }
                            else
                            {
                                waitHold ??= PlacesLock.TryAcquireShared(placesDir, "wait");
                                break;
                            }
                        }

                        var peer = PlacesLock.TryAcquirePeer(placesDir, Math.Max(MaxPeers, cap), heldPeers, out var peerIdx);
                        pending.Remove(node);

                        var folderKey = ServerCookHash.NormalizeFolderKey(job.Folder);
                        activeIds.Add(job.Id);
                        activeFolders.Add(folderKey);
                        if (slotIdx >= 0) heldSlots.Add(slotIdx);
                        if (peerIdx >= 0) heldPeers.Add(peerIdx);

                        var worker = new RunningWorker(DateTime.UtcNow, peakMem, job.Id, folderKey, slotIdx, peerIdx, place, peer);
                        running[planIdx] = worker;

                        _ = Task.Run(() =>
                        {
                            ModOutcome outcome;
                            try { outcome = cookOne(job, placesDir, ct); }
                            catch (Exception e)
                            {
                                outcome = new ModOutcome(job.Id, false, false, $"internal cook error: {e.Message}", false);
                            }
                            doneQueue.Enqueue((planIdx, outcome));
                            doneSignal.Release();
                        });
                    }

                    if (pending.Count == 0)
                    {
                        waitHold?.Dispose();
                        waitHold = null;
                    }
                }
                else if (ct.IsCancellationRequested)
                {
                    pending.Clear();
                    waitHold?.Dispose();
                    waitHold = null;
                }

                if (running.Count == 0)
                {
                    // Pending items exist but none could launch (e.g. tight memory/slot wait without active workers).
                    if (pending.Count > 0) Thread.Sleep(50);
                    continue;
                }

                doneSignal.Wait(100);
                while (doneQueue.TryDequeue(out var finished))
                {
                    if (running.Remove(finished.PlanIdx, out var w))
                    {
                        activeIds.Remove(w.ModId);
                        activeFolders.Remove(w.FolderKey);
                        if (w.SlotIdx >= 0) heldSlots.Remove(w.SlotIdx);
                        if (w.PeerIdx >= 0) heldPeers.Remove(w.PeerIdx);
                        w.Slot?.Dispose();
                        w.Peer?.Dispose();
                    }
                    results[finished.PlanIdx] = finished.Outcome;
                    if (finished.Outcome.SpawnForbidden)
                    {
                        // Host forbids starting child processes: stop queuing more work so we fall back cleanly.
                        pending.Clear();
                    }
                }
            }
        }
        finally
        {
            waitHold?.Dispose();
            foreach (var w in running.Values)
            {
                w.Slot?.Dispose();
                w.Peer?.Dispose();
            }
        }

        var output = new List<ModOutcome>(due.Count);
        for (var i = 0; i < due.Count; i++)
            output.Add(results[i] ?? new ModOutcome(due[i].Id, false, false, "cook did not run", false));
        return output;
    }

    private sealed record RunningWorker(DateTime StartedAt, long PeakMem, string ModId, string FolderKey, int SlotIdx, int PeerIdx,
        PlacesLock? Slot, PlacesLock? Peer);

    private static LinkedListNode<(int PlanIdx, long SourceBytes, long PeakMem)>? FindNextEligible(
        LinkedList<(int PlanIdx, long SourceBytes, long PeakMem)> pending,
        IReadOnlyList<ServerCookJob> due,
        HashSet<string> activeIds,
        HashSet<string> activeFolders)
    {
        for (var node = pending.First; node is not null; node = node.Next)
        {
            var job = due[node.Value.PlanIdx];
            var fkey = ServerCookHash.NormalizeFolderKey(job.Folder);
            if (!activeIds.Contains(job.Id) && !activeFolders.Contains(fkey)) return node;
        }
        return null;
    }

    internal static List<(int PlanIdx, long SourceBytes, long PeakMem)> OrderSmallestFirst(IReadOnlyList<ServerCookJob> jobs)
    {
        var items = new List<(int PlanIdx, long SourceBytes, long PeakMem)>(jobs.Count);
        for (var i = 0; i < jobs.Count; i++)
        {
            var (sz, mem) = EstimateSizeAndMemory(jobs[i]);
            items.Add((i, sz, mem));
        }
        items.Sort(static (a, b) =>
        {
            var cmp = a.SourceBytes.CompareTo(b.SourceBytes);
            return cmp != 0 ? cmp : a.PlanIdx.CompareTo(b.PlanIdx);
        });
        return items;
    }

    internal static (long SourceBytes, long PeakMem) EstimateSizeAndMemory(ServerCookJob job)
    {
        if (job.PackagePath is { } pkg && File.Exists(pkg))
        {
            var size = new FileInfo(pkg).Length;
            var peak = size > 20L * 1024 * 1024
                ? Math.Clamp(400L * 1024 * 1024 + size * 4, PerModMinBytes, PerModMaxBytes)
                : PerModMinBytes;
            return (size, peak);
        }
        long total = 0, largestGlb = 0;
        WalkSizes(job.Folder, 0, ref total, ref largestGlb);
        var fromGlb = largestGlb > 0 ? 200L * 1024 * 1024 + largestGlb * 20 : 0;
        var est = Math.Clamp(Math.Max(fromGlb, PerModMinBytes), PerModMinBytes, PerModMaxBytes);
        return (total, est);

        static void WalkSizes(string dir, int depth, ref long total, ref long largestGlb)
        {
            if (depth >= 16 || !Directory.Exists(dir)) return;
            try
            {
                var dirName = Path.GetFileName(dir);
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    var name = Path.GetFileName(entry);
                    if (name.StartsWith('.')) continue;
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (name == "cooked" && dirName == "assets") continue;
                        WalkSizes(entry, depth + 1, ref total, ref largestGlb);
                    }
                    else
                    {
                        var len = new FileInfo(entry).Length;
                        total += len;
                        if (name.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
                            largestGlb = Math.Max(largestGlb, len);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Executes all cook stages for one mod folder with clean SetAside backup/restore and writes its record to
    /// <c>kiln/state/cooked.json</c>.</summary>
    internal static ModOutcome CookOneMod(
        string gameDir,
        string gameBuild,
        ServerCookJob job,
        ResolvedCookTools tools,
        ResolvedPython python,
        ServerCookConfig config,
        string placesDir,
        Action<LogLevel, string> log,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? extraEnv = null)
    {
        var runTimeout = TimeSpan.FromSeconds(config.TimeoutSeconds);
        var quietTimeout = TimeSpan.FromSeconds(config.QuietTimeoutSeconds);
        var stepTimeout = TimeSpan.FromSeconds(Math.Clamp(config.QuietTimeoutSeconds, 60, 180));
        var memBytes = config.MemoryLimitMb > 0 ? (long)config.MemoryLimitMb << 20 : 0L;

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["KILN_COOK_RECEIPT"] = "1",
            ["KILN_COOK_LEAVE_OUT"] = "1",
            ["KILN_COOK_PLAY"] = "1",
            ["KILN_COOK_PLACES"] = placesDir,
            ["KILN_SOUNDCOOK_NO_BUILD"] = "1",
            ["KILN_COOK_SKIP"] = null,
            ["PYTHONUTF8"] = "1",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
        };
        if (tools.Version is not null) env["KILN_COOK_VERSION"] = tools.Version;
        if (tools.ToolId is not null) env["KILN_COOK_TOOL_ID"] = tools.ToolId;
        if (tools.SoundHelper is not null) env["KILN_SOUNDCOOK"] = tools.SoundHelper;
        if (config.MaxJobs > 0) env["KILN_COOK_JOBS"] = config.MaxJobs.ToString();
        if (extraEnv is not null)
            foreach (var (k, v) in extraEnv) env[k] = v;

        SetAside? kept = null;
        try
        {
            kept = SetAside.Begin(job.Folder, gameDir);
            env["KILN_COOK_REPLACED"] = kept.ReplacedDir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var err = $"could not prepare clean cook folder: {e.Message}";
            RecordOutcome(gameDir, gameBuild, job, tools.Version, ok: false, files: false, error: err);
            return new ModOutcome(job.Id, false, false, err, false);
        }

        var allOk = true;
        var spawnForbidden = false;
        string? firstFailure = null;
        var lastLines = new Queue<string>();

        void NoteLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lastLines.Enqueue(line.Trim());
            while (lastLines.Count > 12) lastLines.Dequeue();
        }

        try
        {
            // 1. Sound blocks (blocks/*.json "sounds" -> assets/cook.json)
            if (job.HasSoundBlocks && !ct.IsCancellationRequested)
            {
                var sc = Path.Combine(tools.Root, "tools", "soundcook", "soundcook.py");
                var res = ServerCookJobRunner.RunProcess(
                    python.Program, ["-B", "-I", "-X", "utf8", sc, "blocks", job.Folder],
                    tools.Root, env, stepTimeout, stepTimeout, memBytes, (_, l) => NoteLine(l), ct);
                if (res.SpawnForbidden) { spawnForbidden = true; allOk = false; firstFailure = res.StoppedReason; }
                else if (!res.Succeeded)
                {
                    allOk = false;
                    firstFailure ??= SummarizeFailure("sound blocks", res);
                }
            }

            // Re-scan recipes after sound blocks may have created assets/cook.json.
            var recipes = ServerCookAnalyzer.FindRecipes(job.Folder);

            // 2. Each */cook.json recipe
            foreach (var recipe in recipes)
            {
                if (!allOk || ct.IsCancellationRequested) break;
                var toolName = ReadRecipeTool(recipe);
                var entry = Array.Find(ServerCookPython.Tools, t => t.Name == toolName);
                if (string.IsNullOrEmpty(entry.Script))
                {
                    allOk = false;
                    firstFailure ??= $"{Path.GetFileName(Path.GetDirectoryName(recipe))}/cook.json: unknown cook tool '{toolName}'";
                    continue;
                }
                var script = Path.Combine(tools.Root, entry.Script.Replace('/', Path.DirectorySeparatorChar));
                var args = new List<string> { "-B", "-I", "-X", "utf8", script, "--game", gameDir };
                if (toolName == "soundcook" && tools.SoundHelper is null) args.Add("--no-native");
                args.Add(entry.Verb);
                args.Add(recipe);
                args.Add("--update-manifest");

                log(LogLevel.Info, $"cook: cooking {job.Id} ({toolName}: {Path.GetRelativePath(job.Folder, recipe).Replace('\\', '/')})");
                var res = ServerCookJobRunner.RunProcess(
                    python.Program, args, tools.Root, env, runTimeout, quietTimeout, memBytes, (_, l) => NoteLine(l), ct);
                if (res.SpawnForbidden)
                {
                    spawnForbidden = true;
                    allOk = false;
                    firstFailure = res.StoppedReason;
                    break;
                }
                if (!res.Succeeded)
                {
                    allOk = false;
                    firstFailure ??= SummarizeFailure($"{toolName} ({Path.GetRelativePath(job.Folder, recipe).Replace('\\', '/')})", res);
                }
            }

            // 3. Server-needed body looks when there is no top-level modelcook recipe.
            if (allOk && job.HasServerLooks && !ct.IsCancellationRequested)
            {
                var mc = Path.Combine(tools.Root, "tools", "modelcook", "modelcook.py");
                log(LogLevel.Info, $"cook: cooking {job.Id} (blocks bodies)");
                var res = ServerCookJobRunner.RunProcess(
                    python.Program, ["-B", "-I", "-X", "utf8", mc, "--game", gameDir, "looks", job.Folder, "--update-manifest"],
                    tools.Root, env, runTimeout, quietTimeout, memBytes, (_, l) => NoteLine(l), ct);
                if (res.SpawnForbidden)
                {
                    spawnForbidden = true;
                    allOk = false;
                    firstFailure = res.StoppedReason;
                }
                else if (!res.Succeeded)
                {
                    allOk = false;
                    firstFailure ??= SummarizeFailure("modelcook looks", res);
                }
            }

            if (ct.IsCancellationRequested && allOk)
            {
                allOk = false;
                firstFailure = "stopped: the cook was canceled";
            }

            // A .kiln package is read-only: its own shipped files must not have been altered by the cook.
            if (allOk && job.PackagePath is not null && kept.OwnFilesChanged(job.Folder) is { Count: > 0 } altered)
            {
                allOk = false;
                firstFailure = $"the cook changed files shipped inside the .kiln package ({string.Join(", ", altered)}): " +
                               "ship assets/assets.json, assets/cook.json and blocks/*.materials.json as the cook writes them";
            }

            if (allOk)
            {
                kept.Commit(job.Folder, gameDir);
                var (listed, _) = ServerCookHash.CheckReceipts(gameDir, job.Folder);
                var filesWritten = listed > 0 || ServerCookHash.HasCookedFiles(job.Folder);
                RecordOutcome(gameDir, gameBuild, job, tools.Version, ok: true, files: filesWritten, error: null);
                return new ModOutcome(job.Id, true, filesWritten, null, false);
            }

            kept.Restore(job.Folder, gameDir);
            var errSummary = firstFailure ?? (lastLines.Count > 0 ? string.Join(" | ", lastLines.TakeLast(3)) : "cook failed");
            if (!spawnForbidden)
                RecordOutcome(gameDir, gameBuild, job, tools.Version, ok: false, files: false, error: errSummary);
            return new ModOutcome(job.Id, false, false, errSummary, spawnForbidden);
        }
        finally
        {
            kept?.Dispose();
        }
    }

    private static string ReadRecipeTool(string recipePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(recipePath), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("tool", out var tv) && tv.ValueKind == JsonValueKind.String)
                return tv.GetString()!;
        }
        catch { }
        return "modelcook";
    }

    private static string SummarizeFailure(string step, ToolRunResult res)
    {
        if (!string.IsNullOrWhiteSpace(res.StoppedReason)) return $"{step}: {res.StoppedReason}";
        if (!string.IsNullOrWhiteSpace(res.FirstErrorLine)) return $"{step}: {res.FirstErrorLine}";
        var last = res.Tail.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(last) ? $"{step}: exited with code {res.ExitCode}" : $"{step}: {last}";
    }

    private static void RecordOutcome(string gameDir, string gameBuild, ServerCookJob job, string? toolsVersion,
        bool ok, bool files, string? error)
    {
        try
        {
            // Recompute post-cook identity (mirrors kiln-manage cook.rs): --update-manifest may write assets/assets.json
            // or blocks/*.materials.json inside a folder mod, so recording the post-cook kdh1 prevents a second start
            // from re-cooking an already-fresh mod.
            var identity = job.Identity;
            if (ok && job.PackagePath is null)
            {
                try { identity = ServerCookHash.ModIdentity(job.Folder); } catch { }
            }
            ServerCookHash.RecordCookedMod(gameDir, job.Id, new ServerCookHash.CookedModRecord
            {
                Identity = identity,
                GameBuild = gameBuild,
                At = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Ok = ok,
                Files = files,
                Error = error,
                Kiln = toolsVersion,
            });
        }
        catch { }
    }

    /// <summary>Moves existing <c>assets/cooked</c> aside before a clean cook and restores it + receipts + own files
    /// if the cook fails.</summary>
    private sealed class SetAside : IDisposable
    {
        private readonly string? _prevDir;
        private readonly List<(string Path, byte[] Bytes, DateTime Mtime)> _receipts;
        private readonly List<(string Path, byte[]? Bytes)> _own;
        internal readonly string ReplacedDir;

        private SetAside(string? prevDir, List<(string, byte[], DateTime)> receipts, List<(string, byte[]?)> own, string replacedDir)
        {
            _prevDir = prevDir;
            _receipts = receipts;
            _own = own;
            ReplacedDir = replacedDir;
        }

        internal static SetAside Begin(string modDir, string gameDir)
        {
            var assets = Path.Combine(modDir, "assets");
            var cooked = Path.Combine(assets, "cooked");
            if (Path.Exists(cooked) && !ServerCookHash.PlainPathUnder(modDir, cooked))
                throw new IOException($"{cooked}: refuses symlink in mod assets/cooked");

            var receipts = new List<(string, byte[], DateTime)>();
            foreach (var r in ServerCookHash.ReceiptsOf(gameDir, modDir))
            {
                if (File.Exists(r.FilePath))
                    receipts.Add((r.FilePath, File.ReadAllBytes(r.FilePath), File.GetLastWriteTimeUtc(r.FilePath)));
            }

            var own = new List<(string, byte[]?)>();
            foreach (var f in OwnFiles(modDir))
                own.Add((f, File.Exists(f) && !ServerCookHash.IsLinkOrReparse(f) ? File.ReadAllBytes(f) : null));

            var replacedDir = Path.Combine(Path.GetTempPath(), ".kiln-server-cook-replaced-" + RandomNumberGenerator.GetHexString(8, lowercase: true));
            Directory.CreateDirectory(replacedDir);

            string? prevDir = null;
            if (Directory.Exists(cooked))
            {
                prevDir = Path.Combine(assets, PrevPrefix + RandomNumberGenerator.GetHexString(6, lowercase: true));
                Directory.CreateDirectory(prevDir);
                try { Directory.Move(cooked, Path.Combine(prevDir, "cooked")); }
                catch
                {
                    try { Directory.Delete(prevDir, recursive: true); } catch { }
                    throw;
                }
            }
            else if (File.Exists(cooked))
            {
                File.Delete(cooked);
            }
            return new SetAside(prevDir, receipts, own, replacedDir);
        }

        internal List<string> OwnFilesChanged(string modDir)
        {
            var changed = new List<string>();
            var before = _own.ToDictionary(x => x.Path, x => x.Bytes, StringComparer.Ordinal);
            foreach (var f in OwnFiles(modDir).Union(before.Keys, StringComparer.Ordinal))
            {
                var prev = before.GetValueOrDefault(f);
                byte[]? now = File.Exists(f) && !ServerCookHash.IsLinkOrReparse(f) ? File.ReadAllBytes(f) : null;
                var same = (prev is null && now is null) || (prev is not null && now is not null && prev.AsSpan().SequenceEqual(now));
                if (!same) changed.Add(Path.GetRelativePath(modDir, f).Replace('\\', '/'));
            }
            return changed;
        }

        internal void Commit(string modDir, string gameDir)
        {
            // Remove receipts that were NOT rewritten by this cook (same bytes and timestamp).
            foreach (var r in ServerCookHash.ReceiptsOf(gameDir, modDir))
            {
                if (_receipts.Exists(old => old.Path == r.FilePath && File.Exists(r.FilePath) &&
                    File.GetLastWriteTimeUtc(r.FilePath) == old.Mtime && File.ReadAllBytes(r.FilePath).AsSpan().SequenceEqual(old.Bytes)))
                {
                    try { File.Delete(r.FilePath); } catch { }
                }
            }
            RemoveLeftOvers(modDir);
        }

        internal void Restore(string modDir, string gameDir)
        {
            var cooked = Path.Combine(modDir, "assets", "cooked");
            try
            {
                if (Directory.Exists(cooked) && !ServerCookHash.IsLinkOrReparse(cooked)) Directory.Delete(cooked, recursive: true);
                else if (File.Exists(cooked)) File.Delete(cooked);
            }
            catch { }

            if (_prevDir is not null)
            {
                var before = Path.Combine(_prevDir, "cooked");
                try
                {
                    if (Directory.Exists(before)) Directory.Move(before, cooked);
                    if (Directory.Exists(_prevDir) && !Directory.EnumerateFileSystemEntries(_prevDir).Any())
                        Directory.Delete(_prevDir);
                }
                catch { }
            }

            // Restore receipts
            var oldPaths = _receipts.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var cur in ServerCookHash.ReceiptsOf(gameDir, modDir))
                if (!oldPaths.Contains(cur.FilePath))
                    try { File.Delete(cur.FilePath); } catch { }
            foreach (var (path, bytes, _) in _receipts)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, bytes);
                }
                catch { }
            }

            // Restore own files that this cook touched
            var allOwn = OwnFiles(modDir).Union(_own.Select(o => o.Path), StringComparer.Ordinal);
            var map = _own.ToDictionary(o => o.Path, o => o.Bytes, StringComparer.Ordinal);
            foreach (var file in allOwn)
            {
                if (!ServerCookHash.PlainPathUnder(modDir, file)) continue;
                var prev = map.GetValueOrDefault(file);
                try
                {
                    if (prev is null) { if (File.Exists(file)) File.Delete(file); }
                    else File.WriteAllBytes(file, prev);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            try { if (Directory.Exists(ReplacedDir)) Directory.Delete(ReplacedDir, recursive: true); } catch { }
        }

        private static List<string> OwnFiles(string modDir)
        {
            var list = new List<string>
            {
                Path.Combine(modDir, "assets", "assets.json"),
                Path.Combine(modDir, "assets", "cook.json"),
            };
            var blocksDir = Path.Combine(modDir, "blocks");
            if (Directory.Exists(blocksDir))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(blocksDir, "*.materials.json"))
                        list.Add(f);
                }
                catch { }
            }
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        private static void RemoveLeftOvers(string modDir)
        {
            var assets = Path.Combine(modDir, "assets");
            if (!Directory.Exists(assets) || !ServerCookHash.PlainPathUnder(modDir, assets)) return;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(assets))
                {
                    if (!Path.GetFileName(entry).StartsWith(PrevPrefix, StringComparison.Ordinal)) continue;
                    try
                    {
                        if (ServerCookHash.IsLinkOrReparse(entry) || File.Exists(entry)) File.Delete(entry);
                        else if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    // ---- Shared places directory & OS locking (interoperates with places.py & cook_pool.rs) ----

    internal static string DefaultPlacesDir()
    {
        var env = Environment.GetEnvironmentVariable("KILN_COOK_PLACES")?.Trim();
        if (!string.IsNullOrEmpty(env)) return env;
        var suffix = OperatingSystem.IsWindows() ? "" : GetUnixUid();
        return Path.Combine(Path.GetTempPath(), "kiln-cook-slots" + suffix);
    }

    private static string GetUnixUid()
    {
        if (OperatingSystem.IsWindows()) return "";
        try { return UnixGetUid().ToString(); } catch { return ""; }
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint UnixGetUid();

    internal static (long? Available, long? Total) HostMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status) != 0)
            {
                var avail = (long)Math.Min(status.AvailPhys, status.AvailPageFile);
                return (avail, (long)status.TotalPhys);
            }
            return (null, null);
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                long? avail = null, total = null;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        avail = ParseMemInfoKb(line) * 1024L;
                    else if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        total = ParseMemInfoKb(line) * 1024L;
                }
                return (avail, total);
            }
            catch { return (null, null); }
        }
        return (null, null);

        static long? ParseMemInfoKb(string line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && long.TryParse(parts[1], out var kb) ? kb : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    /// <summary>Kernel byte-0 lock on a file inside the shared <c>kiln-cook-slots</c> directory.</summary>
    internal sealed class PlacesLock : IDisposable
    {
        private FileStream? _stream;
        private PlacesLock(FileStream stream) => _stream = stream;

        internal static PlacesLock? TryAcquireShared(string dir, string name)
        {
            if (!PrepareDir(dir)) return null;
            var path = Path.Combine(dir, name);
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (attempt > 0) Thread.Sleep(5);
                var st = TryOpenAndLock(path, exclusive: false, out var fs);
                if (st == LockState.Ok && fs is not null) return new PlacesLock(fs);
                if (st == LockState.Unsupported) return null;
            }
            return null;
        }

        internal static PlacesLock? TryAcquireSlot(string dir, int cap, HashSet<int> skip, out int index, out bool busy)
        {
            index = -1;
            busy = false;
            if (!PrepareDir(dir)) return null;
            for (var i = 0; i < cap; i++)
            {
                if (skip.Contains(i)) continue;
                var st = TryOpenAndLock(Path.Combine(dir, $"slot{i}"), exclusive: true, out var fs);
                if (st == LockState.Ok && fs is not null) { index = i; return new PlacesLock(fs); }
                if (st == LockState.Unsupported) return null;
            }
            busy = true;
            return null;
        }

        internal static PlacesLock? TryAcquirePeer(string dir, int limit, HashSet<int> skip, out int index)
        {
            index = -1;
            if (!PrepareDir(dir)) return null;
            for (var i = 0; i < limit; i++)
            {
                if (skip.Contains(i)) continue;
                var st = TryOpenAndLock(Path.Combine(dir, $"peer{i}"), exclusive: true, out var fs);
                if (st == LockState.Ok && fs is not null) { index = i; return new PlacesLock(fs); }
                if (st == LockState.Unsupported) return null;
            }
            return null;
        }

        private static bool PrepareDir(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                return !ServerCookHash.IsLinkOrReparse(dir);
            }
            catch { return false; }
        }

        private enum LockState { Ok, Busy, Unsupported }

        private static LockState TryOpenAndLock(string path, bool exclusive, out FileStream? stream)
        {
            stream = null;
            try
            {
                if (Path.Exists(path) && ServerCookHash.IsLinkOrReparse(path)) return LockState.Unsupported;
                var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                var st = LockByte0(fs.SafeFileHandle, exclusive);
                if (st == LockState.Ok) { stream = fs; return LockState.Ok; }
                fs.Dispose();
                return st;
            }
            catch { return LockState.Unsupported; }
        }

        private static LockState LockByte0(SafeFileHandle handle, bool exclusive)
        {
            if (OperatingSystem.IsWindows())
            {
                const uint FailImmediately = 0x00000001;
                const uint ExclusiveLock = 0x00000002;
                var ov = new NativeOverlapped();
                var flags = FailImmediately | (exclusive ? ExclusiveLock : 0u);
                if (LockFileEx(handle, flags, 0, 1, 0, ref ov) != 0) return LockState.Ok;
                var err = Marshal.GetLastWin32Error();
                return err is 32 or 33 ? LockState.Busy : LockState.Unsupported;
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                const int LockSh = 1, LockEx = 2, LockNb = 4;
                var fd = (int)handle.DangerousGetHandle();
                if (UnixFlock(fd, (exclusive ? LockEx : LockSh) | LockNb) == 0) return LockState.Ok;
                var err = Marshal.GetLastPInvokeError();
                // EAGAIN/EWOULDBLOCK = 11 on Linux, 35 on macOS; EACCES = 13
                return err is 11 or 13 or 35 ? LockState.Busy : LockState.Unsupported;
            }
            return LockState.Unsupported;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int LockFileEx(SafeFileHandle hFile, uint dwFlags, uint dwReserved, uint nNumberOfBytesToLockLow,
            uint nNumberOfBytesToLockHigh, ref NativeOverlapped lpOverlapped);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int UnixFlock(int fd, int operation);

        public void Dispose()
        {
            var s = Interlocked.Exchange(ref _stream, null);
            s?.Dispose();
        }
    }
}
