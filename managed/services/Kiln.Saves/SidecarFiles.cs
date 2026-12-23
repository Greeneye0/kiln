// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static Kiln.SaveWriter;

namespace Kiln;

/// <summary>
/// What Kiln.Saves' writer jobs do to the sidecar folder (since 0.2.0-dev.29.3): a staging's new blobs and pending
/// manifest, a confirmation (and the pending manifest's delete), pruning. One job at a time, on whatever thread
/// <see cref="SaveWriter"/> runs it on; it keeps what one world session needs to know between jobs (the generation it
/// confirmed last, the newest confirmation forced to disk, the stagings waiting for their confirmation).
/// </summary>
internal sealed class SidecarFiles(Func<bool> stagingWaiting)
{
    /// <summary>Generations whose staging is kept for their confirmation (the newest; usually one).</summary>
    private const int KeepStaged = 4;

    private int _epoch = -1;
    private readonly Dictionary<uint, StageJob> _byGen = [];
    private (uint Revision, string Bundles)? _latest;
    private (uint Revision, uint Unix, string Bundles)? _confirmed;  // the newest generation this session confirmed
    private (uint Revision, uint Unix)? _forced;                     // the newest confirmation forced to disk
    private bool _pruneDue;                                          // retry a deferred pruning at the next confirmation
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);  // sidecar folders made in this session

    /// <summary>What a pruning read, per version of the file (its size and last write time): the world files' and backups'
    /// headers, the kept manifests' blob names. The next pruning reads only files that changed (inbox 50, a hard disk:
    /// "165 read in 18392.0 ms" at the first pruning, 13324.9 ms again at the 11th, the save folder on the game's disk).
    /// Within one world session. Refresh before retiring manifests even if a backup rotated with the same stamps.</summary>
    private readonly Dictionary<string, (long Size, DateTime Written, WorldStore.Header Header)> _headers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Size, DateTime Written, string[] Blobs)> _blobLists = new(StringComparer.Ordinal);

    /// <summary>Generations whose newest staging is not on disk because every try to write it failed (review 2: a backup
    /// of such a generation would carry no mod data, or an older staging's). Process-wide, by folder; under its own lock
    /// (read by a backup while the writer is idle).</summary>
    private readonly HashSet<(string Root, uint Gen)> _failed = [];

    public bool Failed(string root, uint gen)
    {
        lock (_failed) return _failed.Contains((root, gen));
    }

    private void MarkFailed(string root, uint gen, bool failed)
    {
        lock (_failed)
            if (failed) _failed.Add((root, gen));
            else _failed.Remove((root, gen));
    }

    // Read only by an exclusive backup after draining the queue. Same-second replays
    // can have a different timeline's confirmation at exactly the expected path.
    public string? LatestBundles(int session, uint gen) =>
        _epoch == session && _latest is { } s && s.Revision == gen ? s.Bundles : null;

    public void Run(Job job)
    {
        if (job.Epoch != _epoch)
        {
            _epoch = job.Epoch;  // another world session: nothing of the last one counts here
            _byGen.Clear();
            _latest = null;
            _confirmed = null;
            _forced = null;
            _pruneDue = false;
            _folders.Clear();
            _headers.Clear();
            _blobLists.Clear();
        }
        if (job is StageJob s)
        {
            try { WriteStaging(s); }
            catch
            {
                // The writer logs unexpected failures (including instance encoding). Its
                // confirmation must not promote the preceding snapshot from memory or disk.
                _byGen.Remove(s.Gen);
                MarkFailed(s.Root, s.Gen, true);
                throw;
            }
        }
        else if (job is CommitJob c) WriteConfirmation(c);
    }

    private static double Since(long timestamp) => Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;

    private void WriteStaging(StageJob job)
    {
        var queued = Since(job.Queued);
        var t0 = Stopwatch.GetTimestamp();
        if (job.PrepareBundles is { } prepare)
        {
            job.Bundles.AddRange(prepare());
            job.PrepareBundles = null;  // retries and the confirmation keep exactly these bytes
        }
        var disk = new DiskTime();
        _byGen.TryGetValue(job.Gen, out var before);
        bool unchanged = false, same = false;
        int fresh = 0;
        long bytes = 0;
        string? retried = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                (fresh, bytes) = WriteBlobsAndManifest(job, before, ref disk, out unchanged, out same);
                break;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < WriteAttempts)
            {
                // A file held for a moment (an antivirus scan on Windows): the world write waits for this staging, so try
                // again before giving up (review 1). At most about a second, inside the barrier's shortest wait.
                retried = e.Message;
                Thread.Sleep(RetryMs * attempt);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Remember(job);
                MarkFailed(job.Root, job.Gen, true);
                SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: writing mod data generation {job.Gen} failed {attempt} times: {e.Message} (the world " +
                                                 "write goes ahead without it; its confirmation writes it again; a crash before then loads an older generation)");
                SavesIoNative.Report(SavesIoNative.Staging, disk, queued, Since(t0), job.Inline, failed: true);
                SaveFailures.Failed(e);
                return;
            }
        }
        Remember(job);
        MarkFailed(job.Root, job.Gen, false);
        job.QueuedMs = queued;
        job.WorkMs = Since(t0);
        job.DiskText = disk.Text(job.WorkMs);
        SavesIoNative.Report(SavesIoNative.Staging, disk, queued, job.WorkMs, job.Inline, failed: false);  // tick-stats "saves"
        job.Head = $"Kiln.Saves: staged mod data generation {job.Gen} ({Saves.Text(job.Reason)}{(job.Late ? ", late: after the world write" : "")}" +
                   $"{(job.Snapshot ? ", snapshot staging" : "")}): {job.Manifest!["bundles"]!.AsObject().Count} bundles, {fresh} new blobs ({bytes} bytes)" +
                   $"{(job.Replaced > 0 ? $", replacing {(job.Replaced == 1 ? "the earlier staging" : $"{job.Replaced} earlier stagings")} of this save before it was written (one write per save)" : "")}" +
                   $"{(job.Held ? $", written after waiting {SaveWriter.HoldLimit.TotalMilliseconds:F0} ms for a later staging of this save that did not come" : "")}" +
                   $"{(unchanged ? ", manifest unchanged: nothing written" : "")}" +
                   $"{(same ? $", bundles as in generation {job.Gen - 1}: manifest not forced to disk" : "")}" +
                   $"{(retried != null ? $", written after a failed attempt ({retried})" : "")}";
    }

    /// <summary>How often a staging is written before the world write goes ahead without it, and the first pause between
    /// two tries (then twice that): 3 tries with 0.25 s and 0.5 s between them, plus the tries' own file time.</summary>
    internal static int WriteAttempts = 3, RetryMs = 250;

    /// <summary>New or damaged blobs, then the pending manifest (unless the same manifest is already in its file).</summary>
    private (int Fresh, long Bytes) WriteBlobsAndManifest(StageJob job, StageJob? before, ref DiskTime disk, out bool unchanged, out bool same)
    {
        var entries = new SortedDictionary<string, (string Sha, int Size)>(StringComparer.Ordinal);
        int fresh = 0;
        long bytes = 0;
        if (_folders.Add(job.Root))
        {
            disk.CreateFolder(Path.Combine(job.Root, "manifests"));
            disk.CreateFolder(Path.Combine(job.Root, "blobs"));
        }
        foreach (var (scope, data) in job.Bundles)
        {
            var t = Stopwatch.GetTimestamp();
            var sha = Convert.ToHexStringLower(SHA256.HashData(data));
            disk.CpuMs += Since(t);
            var path = WorldStore.BlobPath(job.Root, sha);
            if (!disk.Exists(path) || !disk.Matches(path, data))
            {
                disk.CreateFolder(Path.GetDirectoryName(path)!);
                // Written through, not forced (saves-io): the pending manifest's forced write after them is the save's one
                // FlushFileBuffers. A blob is content-addressed and checked (sha256) by every load, so one the disk lost
                // makes its manifest unusable, never wrong, and no older manifest names a blob new in this one.
                WorldStore.WriteAtomic(path, data, ref disk, WorldStore.Durability.Through);
                fresh++;
                bytes += data.Length;
            }
            entries[scope] = (sha, data.Length);
        }
        var t1 = Stopwatch.GetTimestamp();
        var man = new JsonObject
        {
            ["format"] = 1,
            ["world"] = job.WorldId,
            ["revision"] = job.Gen,
            ["state"] = "pending",
            ["reason"] = Saves.Text(job.Reason),
            ["late"] = job.Late,
            ["createdUnixMs"] = job.CreatedUnixMs,
            ["kiln"] = job.Kiln,
        };
        var list = new JsonObject();
        foreach (var (scope, (sha, size)) in entries) list[scope] = new JsonObject { ["sha256"] = sha, ["size"] = size };
        man["bundles"] = list;
        job.Manifest = man;
        job.Content = WorldStore.ManifestContent(man);
        job.Key = WorldStore.BundlesKey(list);
        var text = Encoding.UTF8.GetBytes(man.ToJsonString());
        disk.CpuMs += Since(t1);
        var pending = WorldStore.PendingPath(job.Root, job.Gen);
        // The same manifest is already in that file (the save request's staging, one simulation step before the snapshot
        // staging, found nothing changed): writing it again would only change its creation time, which nothing reads.
        // Blobs are content-addressed (compare the actual bytes before reuse). So a crash at any point finds the same
        // files as after a rewrite: that manifest was renamed into place before this staging, as before.
        unchanged = before is { Written: true } b && b.Content == job.Content && disk.Exists(pending) &&
                    disk.Matches(pending, Encoding.UTF8.GetBytes(b.Manifest!.ToJsonString()));
        if (unchanged) job.Manifest = before!.Manifest;
        // The save request's staging of a generation with the bundles of the previous one (confirmed by this process, still
        // on disk) and no new blob: not forced to disk (WorldStore's remarks). The snapshot staging, a late staging and every
        // staging with a change force their write as before.
        same = !unchanged && !job.Snapshot && !job.Late && fresh == 0 && _confirmed is { } c && c.Revision == job.Gen - 1 &&
               c.Bundles == job.Key && disk.Exists(WorldStore.CommittedPath(job.Root, c.Revision, c.Unix));
        if (!unchanged)
        {
            if (before is not { Written: true }) PreserveCollision(pending, ref disk);
            _blobLists.Remove(pending);
            WorldStore.WriteAtomic(pending, text, ref disk, same ? WorldStore.Durability.Lazy : WorldStore.Durability.Forced);
        }
        _latest = (job.Gen, job.Key);
        job.Written = true;
        return (fresh, bytes);
    }

    // Restaging in the same save replaces its request snapshot. A pre-existing name on
    // the first staging, or a repeated confirmation name, can be a different timeline's
    // only manifest. Preserve the complete bytes before replacing it. Repeated attempts
    // use the same name. The normal retention pass accounts for the referenced blobs.
    private static void PreserveCollision(string path, ref DiskTime disk)
    {
        if (!disk.Exists(path)) return;
        var bytes = disk.ReadAll(path);
        var saved = path[..^5] + ".saved-" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".json";
        WorldStore.WriteAtomic(saved, bytes, ref disk, WorldStore.Durability.Through);
    }

    /// <summary>Keeps the generation's staging for its confirmation (its manifest; its bundles only while not written).</summary>
    private void Remember(StageJob job)
    {
        if (job.Written) job.Bundles = [];
        _byGen[job.Gen] = job;
        while (_byGen.Count > KeepStaged) _byGen.Remove(_byGen.Keys.Min());
    }

    private void WriteConfirmation(CommitJob job)
    {
        var queued = Since(job.Queued);
        var t0 = Stopwatch.GetTimestamp();
        var disk = new DiskTime();
        var unix = job.Unix;
        if (unix == 0 && job.WorldFile != null && disk.ReadHeader(job.WorldFile) is { } h && h.Revision == job.Rev &&
            (!Guid.TryParse(job.WorldId, out var world) || h.Guid == world))
            unix = h.Unix;
        var pending = WorldStore.PendingPath(job.Root, job.Rev);
        var same = false;
        var retried = false;
        var exactOwnedStage = false;
        try
        {
            JsonObject man;
            if (_byGen.Remove(job.Rev, out var staged))
            {
                if (!staged.Written)
                {
                    // Its staging could not be written before the world write: now, forced, before the confirmation.
                    staged.Late = true;
                    try
                    {
                        WriteBlobsAndManifest(staged, null, ref disk, out _, out _);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        MarkFailed(job.Root, job.Rev, true);  // still not on disk: no backup may claim this generation
                        throw;
                    }
                    MarkFailed(job.Root, job.Rev, false);
                    retried = true;
                }
                man = (JsonObject)staged.Manifest!.DeepClone();
                exactOwnedStage = ReferenceEquals(staged.OwnedRecords, job.OwnedRecords);
            }
            else
            {
                // Beyond the in-memory window. Never promote a failed staging's predecessor
                // or a damaged pending file, even when it happens to parse as a JSON object.
                if (Failed(job.Root, job.Rev) || !disk.Exists(pending))
                {
                    SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: generation {job.Rev} has no current pending manifest; not confirmed");
                    return;
                }
                man = WorldStore.ReadManifest(disk.ReadAll(pending), new(pending, job.Rev, 0, true), job.WorldId);
            }
            // A receipt confirms a usable generation. A damaged or missing blob
            // between staging and confirmation must leave the change pending.
            if (staged == null || (exactOwnedStage && job.OwnedRecords != null))
            {
                foreach (var (scope, entry) in man["bundles"]!.AsObject())
                {
                    var sha = WorldStore.BlobHash(scope, entry);
                    var path = WorldStore.BlobPath(job.Root, sha);
                    WorldStore.ReadBlob(scope, entry, disk.ReadAll(path));
                }
            }
            if (unix == 0 && job.OwnedRecords != null)
            {
                SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: generation {job.Rev} has no matching world file header; its owned records stay staged");
                return;
            }
            var t1 = Stopwatch.GetTimestamp();
            man["state"] = "committed";
            man["worldUnix"] = unix;
            man["committedUnixMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // The bundles of the generation confirmed before it (still on disk), so no new blob: not forced to disk, as
            // its pending manifest was not (WorldStore's remarks). The first confirmation of a session and every change force.
            var bundles = WorldStore.BundlesKey(man["bundles"] as JsonObject);
            var text = Encoding.UTF8.GetBytes(man.ToJsonString());
            disk.CpuMs += Since(t1);
            same = !retried && _forced != null && _confirmed is { } c && c.Revision == job.Rev - 1 && c.Bundles == bundles &&
                   disk.Exists(WorldStore.CommittedPath(job.Root, c.Revision, c.Unix));
            // Written through, not explicitly flushed (saves-io): its data AND final name (MOVEFILE_WRITE_THROUGH on
            // Windows) precede the pending manifest's delete. The pending manifest's flush is not a volume-wide barrier.
            var committed = WorldStore.CommittedPath(job.Root, job.Rev, unix);
            PreserveCollision(committed, ref disk);
            _blobLists.Remove(committed);
            WorldStore.WriteAtomic(committed, text, ref disk,
                                   same ? WorldStore.Durability.Lazy : WorldStore.Durability.Through);
            if (exactOwnedStage) job.OwnedWorldUnix = unix;
            disk.Delete(pending);
            _confirmed = (job.Rev, unix, bundles);
            if (!same) _forced = (job.Rev, unix);
        }
        catch (Exception e) when (WorldStore.Unreadable(e))
        {
            _confirmed = null;
            SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: confirming generation {job.Rev} failed: {e.Message} (pending file left in place)");
            SavesIoNative.Report(SavesIoNative.Confirmation, disk, queued, Since(t0), job.Inline, failed: true);
            SaveFailures.Failed(e);
            return;
        }
        var work = Since(t0);
        var pruning = "";
        double pm = 0;
        var due = job.Prune || _pruneDue;
        if (due || job.PruneIfCrowded)
        {
            var p = Stopwatch.GetTimestamp();
            var pd = new DiskTime();
            var result = PruneResult.Done;
            var crowded = -1;
            // pruning is clean-up: its reads and deletes go behind the game's own (it streams sounds, icons and models from
            // the same disk; HTR, 2026-12-10): this thread's I/O priority is very low until the end (only its I/O priority)
            var before = SaveWriter.BeginLowIo();
            try
            {
                if (!due && (crowded = CommittedManifests(job.Root, ref pd)) > WorldStore.CrowdedManifests) due = true;
                if (due) result = Prune(job, unix, ref pd);
            }
            finally
            {
                SaveWriter.EndLowIo(before);
            }
            pm = Since(p);  // the crowded look's listing counts as the confirmation's work too
            if (due)
            {
                _pruneDue = result != PruneResult.Done;
                var notes = new List<string>();
                if (crowded >= 0) notes.Add($"at the 1st confirmation: {crowded} manifests, more than {WorldStore.CrowdedManifests}");
                if (result == PruneResult.Staging) notes.Add("stopped for a staging; it runs again at the next confirmation");
                if (result == PruneResult.Unverified) notes.Add("save folder or backups unverified; it runs again at the next confirmation");
                if (result == PruneResult.IoError) notes.Add("I/O error; it runs again at the next confirmation");
                pruning = $"; pruning {pm:F1} ms{(notes.Count > 0 ? $" ({string.Join("; ", notes)})" : "")}: {pd.Text(pm)}";
            }
        }
        SavesIoNative.Report(SavesIoNative.Confirmation, disk, queued, work + pm, job.Inline, failed: false);  // tick-stats "saves"
        var (tick, total) = job.TickPart(queued, work + pm);
        SavesRuntime.Log(WorldStore.TimingLevel(total), $"Kiln.Saves: confirmed mod data generation {job.Rev} ({Saves.Text(job.Reason)})" +
                                                         $"{(retried ? ", its staging written only now" : "")}" +
                                                         $"{(same ? $", bundles as in generation {job.Rev - 1}: not forced to disk" : "")} in {total:F1} ms " +
                                                         $"({tick} {work:F1} ms: " +
                                                         $"{disk.Text(work)}{pruning})");
    }

    // The committed manifests in the folder (one listing; no file is read). -1 when it cannot be listed.
    private static int CommittedManifests(string root, ref DiskTime disk)
    {
        try
        {
            var dir = Path.Combine(root, "manifests");
            return disk.List(() => WorldStore.ListManifestFiles(dir)).Count(m => !m.Name.Pending);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return -1;
        }
    }

    private enum PruneResult { Done, Staging, Unverified, IoError }

    // A missing account folder, a stale slot and an unreadable backup are not evidence that a generation is unused.
    // Enumerate the parent so an absent backup/ is distinguishable from an existing one we cannot list.
    private PruneResult Inventory(CommitJob job, uint unix, HashSet<(uint Revision, uint Unix)> wanted, ref DiskTime disk)
    {
        if (string.IsNullOrWhiteSpace(job.SaveDir) || !Guid.TryParse(job.WorldId, out var world) || world == Guid.Empty)
            return PruneResult.Unverified;
        var dir = new DirectoryInfo(job.SaveDir);
        var files = disk.List(() =>
        {
            var found = new List<(FileInfo File, bool Live, bool Active)>();
            IEnumerable<DirectoryInfo> folders = job.Hosted ? HostedSaveFolders.Inventory(dir) : [dir];
            foreach (var folder in folders)
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (entry.Name.Equals("backup", StringComparison.OrdinalIgnoreCase))
                {
                    if (entry is not DirectoryInfo backup) throw new IOException($"{entry.FullName} is not a backup folder");
                    foreach (var copy in backup.EnumerateFiles()) found.Add((copy, false, false));
                }
                else if (entry is FileInfo file && file.Name.StartsWith("world", StringComparison.OrdinalIgnoreCase) &&
                         file.Name.EndsWith(".ksd", StringComparison.OrdinalIgnoreCase)) found.Add((file, true, ReferenceEquals(dir, folder)));
            }
            return found;
        });
        if (_headers.Count > 4096) _headers.Clear();
        var current = false;
        foreach (var (file, live, active) in files)
        {
            if (stagingWaiting()) return PruneResult.Staging;
            var path = file.FullName;
            WorldStore.Header header;
            if (_headers.TryGetValue(path, out var known) && known.Size == file.Length && known.Written == file.LastWriteTimeUtc)
                header = known.Header;
            else if (disk.ReadHeader(path) is { } read)
            {
                _headers[path] = (file.Length, file.LastWriteTimeUtc, read);
                header = read;
            }
            else
            {
                _headers.Remove(path);
                if (live || file.Name.StartsWith("world", StringComparison.OrdinalIgnoreCase)) return PruneResult.Unverified;
                continue; // unrelated files such as character backups
            }
            if (header.Guid == Guid.Empty && (live || file.Name.StartsWith("world", StringComparison.OrdinalIgnoreCase)))
                return PruneResult.Unverified;
            if (header.Guid != world) continue;
            if (header.Revision == 0 || header.Unix == 0) return PruneResult.Unverified;
            if (active && header.Revision == job.Rev && (unix == 0 || unix == header.Unix)) current = true;
            wanted.Add((header.Revision, header.Unix));
        }
        return current ? PruneResult.Done : PruneResult.Unverified;
    }

    private string[] ReadReferences(WorldStore.ManifestName file, (long Size, DateTime Written) stamp, string? world, ref DiskTime disk, out JsonObject bundles)
    {
        _blobLists.Remove(file.Path);
        var man = WorldStore.ReadManifest(disk.ReadAll(file.Path), file, world);
        bundles = man["bundles"]!.AsObject();
        var names = bundles.Select(kv => WorldStore.BlobHash(kv.Key, kv.Value)).ToArray();
        _blobLists[file.Path] = (stamp.Size, stamp.Written, names);
        return names;
    }

    /// <summary>Drops manifests no world file needs any more, then blobs no kept manifest names.</summary>
    private PruneResult Prune(CommitJob job, uint unix, ref DiskTime disk)
    {
        var root = job.Root;
        try
        {
            var dir = Path.Combine(root, "manifests");
            var files = disk.List(() => WorldStore.ListManifestFiles(dir));
            if (stagingWaiting()) return PruneResult.Staging;
            var all = files.Select(m => m.Name).ToList();
            var stamps = files.ToDictionary(m => m.Name.Path, m => (m.Size, m.Written), StringComparer.Ordinal);
            var keep = new HashSet<string>(StringComparer.Ordinal);
            var confirmed = all.Where(m => !m.Pending && !m.Displaced).OrderByDescending(m => m.Revision).ToList();
            // A replay can have many dates for one revision. Count each revision once
            // and keep all of its dates, including in the active rollback window.
            var generations = confirmed.Select(m => m.Revision).Distinct().ToArray();
            var window = generations.Take(WorldStore.KeepGenerations).ToHashSet();
            window.UnionWith(generations.Where(r => r <= job.Rev).Take(WorldStore.KeepGenerations));
            foreach (var m in confirmed.Where(m => window.Contains(m.Revision))) keep.Add(m.Path);
            // Reusing an unchanged header is fine until a manifest could actually be deleted.
            // A backup slot can rotate in place, including on a coarse or reset clock.
            var retiring = all.Any(m => !keep.Contains(m.Path) && (!m.Pending || m.Revision <= job.Rev));
            if (retiring) _headers.Clear();
            var wanted = new HashSet<(uint Revision, uint Unix)>();
            var inventory = Inventory(job, unix, wanted, ref disk);
            if (inventory != PruneResult.Done) return inventory;
            if (_blobLists.Count > 4096) _blobLists.Clear();
            if (_forced is { } fb) keep.Add(WorldStore.CommittedPath(root, fb.Revision, fb.Unix));  // what the unforced generations after it fall back to
            // An unresolved folder can also leave a confirmation with no file time, or only a pending manifest.
            // Once the path returns, keep those candidates for revisions still in the backup rotation.
            var revisions = wanted.Select(w => w.Revision).ToHashSet();
            foreach (var m in all)
                if (wanted.Contains((m.Revision, m.Unix)) || (m.Unix == 0 && revisions.Contains(m.Revision))) keep.Add(m.Path);
            var retained = confirmed.Where(m => keep.Contains(m.Path)).Select(m => m.Revision).ToHashSet();
            foreach (var m in all.Where(m => m.Displaced && (retained.Contains(m.Revision) || revisions.Contains(m.Revision))))
                keep.Add(m.Path);
            // The writer prioritizes stagings over confirmations. After rollback a higher revision
            // on disk can belong to the old timeline, even while this world's next write is pending.
            foreach (var m in all.Where(m => m.Pending && m.Revision > job.Rev)) keep.Add(m.Path);
            // Plan the entire sweep before the first delete. A world saved without Kiln may have no
            // matching manifest at all. Protect what Load would use, including an older fallback. If a
            // kept manifest is unreadable we cannot know which blobs are free, so defer the sweep.
            var check = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (rev, time) in wanted)
            {
                if (!confirmed.Any(m => m.Revision < rev && !keep.Contains(m.Path))) continue;
                foreach (var (candidate, _) in WorldStore.Candidates(all, rev, time, older: true))
                {
                    keep.Add(candidate.Path);
                    check.Add(candidate.Path);
                    break; // if this candidate is damaged the validation below stops all deletion
                }
            }
            if (!stamps.ContainsKey(WorldStore.CommittedPath(root, job.Rev, unix))) return PruneResult.Unverified;
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            var verified = new HashSet<(string Scope, string Sha, int? Size)>();
            var cached = new List<WorldStore.ManifestName>();
            foreach (var m in all.Where(m => keep.Contains(m.Path)))
            {
                if (stagingWaiting()) return PruneResult.Staging;
                var p = m.Path;
                var stamp = stamps[p];
                if (!check.Contains(p) && _blobLists.TryGetValue(p, out var known) && known.Size == stamp.Size && known.Written == stamp.Written)
                {
                    referenced.UnionWith(known.Blobs);
                    cached.Add(m);
                    continue;
                }
                var names = ReadReferences(m, stamp, job.WorldId, ref disk, out var bundles);
                referenced.UnionWith(names);
                if (!check.Contains(p)) continue;
                foreach (var (scope, entry) in bundles)
                {
                    if (stagingWaiting()) return PruneResult.Staging;
                    var sha = WorldStore.BlobHash(scope, entry);
                    if (!verified.Add((scope, sha, entry!["size"]?.GetValue<int>()))) continue;
                    var path = WorldStore.BlobPath(root, sha);
                    WorldStore.ReadBlob(scope, entry, disk.ReadAll(path));
                }
            }
            var cutoff = DateTime.UtcNow - WorldStore.OrphanAge;
            var blobs = disk.List(() => Directory.EnumerateFiles(Path.Combine(root, "blobs"), "*", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) < cutoff).ToList());
            // A restored manifest can have the same size and timestamp as its predecessor.
            // A cache hit may spare a blob, but a miss must never authorize its deletion.
            if (blobs.Any(f => !Path.GetFileName(f).Contains(".tmp-", StringComparison.Ordinal) &&
                               !referenced.Contains(Path.GetFileNameWithoutExtension(f))))
            {
                foreach (var m in cached)
                {
                    if (stagingWaiting()) return PruneResult.Staging;
                    referenced.UnionWith(ReadReferences(m, stamps[m.Path], job.WorldId, ref disk, out _));
                }
            }
            int dropped = 0, blobsDropped = 0;
            foreach (var m in all.Where(m => !keep.Contains(m.Path)))
            {
                if (stagingWaiting()) return PruneResult.Staging;
                disk.Delete(m.Path);
                dropped++;
            }
            foreach (var f in blobs)
            {
                var name = Path.GetFileName(f);
                var tmp = name.Contains(".tmp-", StringComparison.Ordinal);
                var sha = tmp ? "" : Path.GetFileNameWithoutExtension(name);
                if (tmp || !referenced.Contains(sha))
                {
                    if (stagingWaiting()) return PruneResult.Staging;
                    disk.Delete(f);
                    blobsDropped++;
                }
            }
            var tmps = disk.List(() => Directory.EnumerateFiles(dir, "*.tmp-*").Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList());
            foreach (var (f, written) in tmps)
            {
                if (written >= cutoff) continue;
                if (stagingWaiting()) return PruneResult.Staging;  // review 1: this loop too
                disk.Delete(f);
            }
            if (dropped + blobsDropped > 0)
                SavesRuntime.Log(LogLevel.Debug, $"Kiln.Saves: pruned {dropped} manifests and {blobsDropped} blobs; {keep.Count} manifests kept");
            return PruneResult.Done;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: pruning the sidecar failed: {e.Message}");
            return PruneResult.IoError;
        }
        catch (Exception e) when (WorldStore.Unreadable(e))
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: deferring pruning because a retained generation could not be verified: {e.Message}");
            return PruneResult.Unverified;
        }
    }
}
