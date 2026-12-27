// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// Kiln's world backups: <c>kiln/backups/&lt;UTC stamp&gt;-&lt;name&gt;/</c> with <c>backup.json</c>,
/// <c>savegame/world&lt;N&gt;.ksd</c> and <c>worlds/&lt;world id&gt;/{manifests,blobs}</c> (the sidecar generation of
/// that world file). Restores are staged in <c>kiln/backups/restore.json</c> and applied by the native service at the
/// next server start, before the game opens its save.
/// </summary>
internal static class SavesBackups
{
    internal static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 64 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) || name.StartsWith('.'))
            throw new ArgumentException("backup names are 1-64 characters of A-Z a-z 0-9 - _ .", nameof(name));
    }

    private static string Dir => SavesNative.GetPath(SavesNative.PathBackups) ?? throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");

    /// <summary>Copies the world file (revision <paramref name="rev"/>, just written) and its sidecar generation. Tick
    /// thread, right after the write: the game cannot start another save before this returns. It reads the sidecar only
    /// once Kiln.Saves' writer has written everything it was handed, and while it writes nothing (review 1: a backup that
    /// went on while a confirmation was still being written could miss it). It fails instead (review 2) when the writer
    /// is still busy after <see cref="SaveWriter.DrainLimit"/> (a disk that does not answer: the tick thread must not wait
    /// for good), and when the generation of that world file has no usable manifest on disk: a backup that brings a world
    /// back without its mods' data is no backup.</summary>
    internal static BackupInfo Create(string name, uint rev, uint unix, SaveReason reason)
    {
        if (SavesRuntime.Store.Writer.TryExclusive($"backup '{name}'", SaveWriter.DrainLimit, () => CreateNow(name, rev, unix, reason), out var info))
            return info;
        throw new InvalidOperationException($"backup '{name}' not made: Kiln.Saves' writer has not finished the files of mod data generation " +
                                            $"{rev} after {SaveWriter.DrainLimit.TotalSeconds:F0} s (the disk does not answer)");
    }

    private static BackupInfo CreateNow(string name, uint rev, uint unix, SaveReason reason)
    {
        var store = SavesRuntime.Store;
        var world = SavesRuntime.WorldFile ?? throw new InvalidOperationException("the world file is not known");
        var h = WorldStore.ReadHeader(world) ?? throw new InvalidOperationException($"{world} is not readable");
        if (h.Revision != rev) throw new InvalidOperationException($"{Path.GetFileName(world)} is at revision {h.Revision}, expected {rev}");
        var id = h.Guid.ToString();
        if (h.Guid == Guid.Empty || store.WorldId != id || store.Root is not { } root || (unix != 0 && h.Unix != unix))
            throw new InvalidOperationException($"backup '{name}' not made: the world file does not match the completed save");
        if (store.Writer.WriteFailed(root, rev))
            throw new InvalidOperationException($"backup '{name}' not made: Kiln.Saves could not write mod data generation {rev} (kiln.log has " +
                                                "the error); the backup would bring the world back without its mods' data");
        // During a deferred load neither Stage nor Commit writes this generation. A
        // previous timeline can still match every field of the current world header.
        var expected = store.Writer.LatestBundles(store.Session, rev)
                       ?? throw new InvalidOperationException($"backup '{name}' not made: generation {rev} was not staged in this session");
        var manifest = store.UsableManifest(rev, h.Unix, expected)
                       ?? throw new InvalidOperationException($"backup '{name}' not made: mod data generation {rev} has no usable manifest on disk");
        var created = DateTimeOffset.UtcNow;
        var folder = $"{created:yyyyMMdd-HHmmss}-{name}";
        // Keep completed names distinct from the marker for interrupted backups. Never
        // resume a previous attempt's scratch directory, even after a clock rollback.
        if (folder.EndsWith('.') || folder.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)) folder += "-1";
        var dest = Path.Combine(Dir, folder);
        for (var n = 2; Directory.Exists(dest); n++) dest = Path.Combine(Dir, folder = $"{created:yyyyMMdd-HHmmss}-{name}-{n}");
        SweepScratch();
        var tmp = Path.Combine(Dir, $"_{Guid.NewGuid():N}.partial");
        var journal = Path.Combine(tmp, ".kiln-copy");
        var ours = new List<string>();
        // whatever stops it (a file it cannot read, a full disk, a check of the copy, the move), the scratch copy goes:
        // nothing else ever deletes one, and each is a whole world
        try
        {
            Directory.CreateDirectory(Path.Combine(tmp, "savegame"));
            using var copy = new StreamWriter(new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { AutoFlush = true };
            ours.Add(journal);
            copy.WriteLine(Path.GetFileName(tmp));
            var files = new JsonArray();
            long bytes = 0;
            void WriteNew(string path, byte[] data)
            {
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                ours.Add(path);
                output.Write(data);
            }
            void Add(string src, string rel)
            {
                var to = Path.Combine(tmp, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                var data = File.ReadAllBytes(src);
                var hash = Convert.ToHexStringLower(SHA256.HashData(data));
                rel = rel.Replace('\\', '/');
                copy.WriteLine($"{hash} {rel}");
                WriteNew(to, data);
                bytes += data.Length;
                files.Add(new JsonObject { ["path"] = rel, ["size"] = data.Length, ["sha256"] = hash });
            }
            var worldName = Path.GetFileName(world);
            Add(world, Path.Combine("savegame", worldName));
            var copied = WorldStore.ReadHeader(Path.Combine(tmp, "savegame", worldName));
            if (copied != h) throw new InvalidOperationException("the world file changed while it was copied");
            var bundles = 0;
            Add(manifest, Path.Combine("worlds", id, "manifests", Path.GetFileName(manifest)));
            var copiedBlobs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var blob in store.BlobsOf(manifest))
            {
                bundles++;
                if (!copiedBlobs.Add(blob)) continue;
                Add(blob, Path.Combine("worlds", id, "blobs", Path.GetFileName(Path.GetDirectoryName(blob))!, Path.GetFileName(blob)));
            }
            ServerCharacterStore.Backup(root, id, Add);
            var info = new JsonObject
            {
                ["format"] = 1,
                ["name"] = name,
                ["created"] = created.ToString("O"),
                ["worldId"] = id,
                ["revision"] = rev,
                ["worldUnix"] = h.Unix,
                ["reason"] = Saves.Text(reason),
                ["saveFiles"] = new JsonArray(worldName),
                ["dataManifest"] = Path.GetFileName(manifest),
                ["dataBundles"] = bundles,
                ["files"] = files,
                ["bytes"] = bytes,
                ["kiln"] = Game.KilnVersion,
            };
            WriteNew(Path.Combine(tmp, "backup.json"), JsonSerializer.SerializeToUtf8Bytes(info, new JsonSerializerOptions { WriteIndented = true }));
            // Check the finished copy. A source that changed between selection and copying
            // must not turn into a completed but unusable backup.
            copy.Dispose();
            File.Delete(journal);
            ours.RemoveAt(0);
            ValidateRestore(Read(tmp) ?? throw new InvalidDataException("Unreadable backup index"));
            Directory.Move(tmp, dest);
            ours.Clear();
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: backup {folder}: {worldName} revision {rev} + mod data generation " +
                                            $"{rev} ({bundles} bundles), {files.Count} files, {bytes / 1024} KB");
            return Read(dest)!;
        }
        catch
        {
            try
            {
                if (ours.Count != 0) RemoveCopy(tmp, ours);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: backup '{name}' failed and its scratch folder {tmp} could not be deleted: {e.Message}");
            }
            throw;
        }
    }

    // Delete only files we created. A directory that gained another file stays.
    private static void RemoveCopy(string dir, List<string> files)
    {
        foreach (var file in files.AsEnumerable().Reverse()) File.Delete(file);
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).OrderByDescending(p => p.Length))
            Directory.Delete(sub);
        Directory.Delete(dir);
    }

    // A name and age alone cannot tell us who owns a folder. No journal, an open writer, a finished index,
    // a link, or a file different from the one we copied means leave the whole folder alone.
    private static bool Abandoned(string dir)
    {
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) || File.Exists(Path.Combine(dir, "backup.json"))) return false;
        var journal = Path.Combine(dir, ".kiln-copy");
        if (!File.Exists(journal) || File.GetAttributes(journal).HasFlag(FileAttributes.ReparsePoint)) return false;
        var files = new List<string> { journal };
        using (var reader = new StreamReader(new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None)))
        {
            if (reader.ReadLine() != Path.GetFileName(dir)) return false;
            var copied = new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line) copied.Add(line);
            // Never follow a path from the journal. Compare against the directory entries themselves.
            foreach (var path in Inventory(dir))
            {
                if (path == journal) continue;
                using var input = File.OpenRead(path);
                var hash = Convert.ToHexStringLower(SHA256.HashData(input));
                if (!copied.Contains($"{hash} {Path.GetRelativePath(dir, path).Replace('\\', '/')}")) return false;
                files.Add(path);
            }
        }
        RemoveCopy(dir, files);
        return true;
    }

    private static void SweepScratch()
    {
        string[] candidates;
        try { candidates = Directory.Exists(Dir) ? Directory.GetDirectories(Dir, "_*.partial") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var before = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var d in candidates)
        {
            var n = Path.GetFileName(d);
            if (n.Length != 41 || n.AsSpan(1, 32).IndexOfAnyExcept("0123456789abcdef") >= 0) continue;
            try
            {
                if (Directory.GetLastWriteTimeUtc(d) > before || !Abandoned(d)) continue;
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: deleted {n}, the scratch copy of a backup that never finished");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: the scratch copy {d} of a backup that never finished could not be deleted: {e.Message}");
            }
        }
    }

    internal static BackupInfo? Read(string dir)
    {
        try
        {
            var j = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "backup.json")))!.AsObject();
            Saves.TryParse(j["reason"]?.GetValue<string>(), out var reason);
            return new BackupInfo(j["name"]!.GetValue<string>(), dir, DateTimeOffset.Parse(j["created"]!.GetValue<string>()),
                j["worldId"]!.GetValue<string>(), j["revision"]!.GetValue<uint>(), j["worldUnix"]?.GetValue<uint>() ?? 0,
                reason ?? SaveReason.Unknown, (j["files"] as JsonArray)?.Count ?? 0, j["bytes"]?.GetValue<long>() ?? 0,
                j["dataBundles"]?.GetValue<int>() ?? 0);
        }
        catch (Exception e) when (WorldStore.Unreadable(e) || e is NullReferenceException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<BackupInfo> List()
    {
        var d = SavesNative.GetPath(SavesNative.PathBackups);
        if (d == null || !Directory.Exists(d)) return [];
        return Directory.EnumerateDirectories(d).Where(p => !Path.GetFileName(p).StartsWith('_') && !p.EndsWith(".partial"))
            .Select(Read).OfType<BackupInfo>().OrderBy(b => b.Created).ToList();
    }

    // Check for missing and extra files throughout the backup before publishing it or replacing a request.
    private static IEnumerable<string> Inventory(string dir, int depth = 0)
    {
        if (depth > 4) throw new InvalidDataException("Unexpected backup folder");
        foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked backup entry");
            if (item is DirectoryInfo sub)
            {
                foreach (var path in Inventory(sub.FullName, depth + 1)) yield return path;
            }
            else yield return item.FullName;
        }
    }

    private static string ValidateRestore(BackupInfo backup)
    {
        var dir = backup.Directory;
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked backup");
        var index = File.ReadAllBytes(Path.Combine(dir, "backup.json"));
        var doc = JsonNode.Parse(index,
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })!.AsObject();
        if (doc["format"]?.GetValue<int>() != 1 || doc["worldId"]?.GetValue<string>() != backup.WorldId ||
            backup.Revision == 0 || doc["revision"]?.GetValue<uint>() != backup.Revision ||
            doc["worldUnix"]?.GetValue<uint>() != backup.WorldUnix || doc["dataBundles"]?.GetValue<int>() != backup.DataBundles ||
            !Guid.TryParseExact(backup.WorldId, "D", out var world) || world == Guid.Empty || world.ToString() != backup.WorldId ||
            doc["saveFiles"] is not JsonArray { Count: 1 } saves || saves[0]?.GetValue<string>() is not { Length: > 0 } name ||
            name.Length != 10 || !name.StartsWith("world", StringComparison.Ordinal) || !char.IsAsciiDigit(name[5]) ||
            !name.EndsWith(".ksd", StringComparison.Ordinal) || doc["files"] is not JsonArray files)
            throw new InvalidDataException("Incomplete world backup");
        var expected = new Dictionary<string, (long Size, string Hash)>(StringComparer.Ordinal);
        foreach (var row in files)
        {
            var rel = row!["path"]!.GetValue<string>();
            var value = (row["size"]!.GetValue<long>(), row["sha256"]!.GetValue<string>());
            if (!expected.TryAdd(rel, value)) throw new InvalidDataException($"Duplicate backup entry {rel}");
        }
        var side = Path.Combine(dir, "worlds", backup.WorldId);
        var save = Path.Combine(dir, "savegame", name);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var path in Inventory(dir))
        {
            var rel = Path.GetRelativePath(dir, path).Replace('\\', '/');
            if (rel == "backup.json") continue;
            if (!seen.Add(rel) || !expected.TryGetValue(rel, out var recorded)) throw new InvalidDataException($"Unexpected backup file {rel}");
            using var stream = File.OpenRead(path);
            total += stream.Length;
            if (stream.Length != recorded.Size || Convert.ToHexStringLower(SHA256.HashData(stream)) != recorded.Hash)
                throw new InvalidDataException($"Damaged backup file {rel}");
        }
        if (seen.Count != expected.Count || doc["bytes"]?.GetValue<long>() != total || !expected.Remove($"savegame/{name}") ||
            WorldStore.ReadHeader(save) != new WorldStore.Header(world, backup.Revision, backup.WorldUnix))
            throw new InvalidDataException("Missing backup files or mismatched world header");
        var manifests = WorldStore.ListManifests(Path.Combine(side, "manifests"));
        if (manifests.Count != 1 || Path.GetFileName(manifests[0].Path) != doc["dataManifest"]?.GetValue<string>() ||
            !WorldStore.Candidates(manifests, backup.Revision, backup.WorldUnix).Any() ||
            manifests[0].Path != (manifests[0].Pending ? WorldStore.PendingPath(side, backup.Revision) :
                WorldStore.CommittedPath(side, backup.Revision, manifests[0].Unix)) ||
            !expected.Remove($"worlds/{backup.WorldId}/manifests/{Path.GetFileName(manifests[0].Path)}"))
            throw new InvalidDataException("Missing or mismatched sidecar manifest");
        var man = WorldStore.ReadManifest(File.ReadAllBytes(manifests[0].Path), manifests[0], backup.WorldId);
        if (man["world"] is { } id && id.GetValue<string>() != backup.WorldId)
            throw new InvalidDataException("Noncanonical backup world id");
        var bundles = man["bundles"]!.AsObject();
        if (bundles.Count != backup.DataBundles) throw new InvalidDataException("Wrong number of sidecar bundles");
        var blobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (scope, entry) in bundles)
        {
            var sha = WorldStore.BlobHash(scope, entry);
            if (blobs.Add(sha) && !expected.Remove($"worlds/{backup.WorldId}/blobs/{sha[..2]}/{sha}.json"))
                throw new InvalidDataException("Unindexed sidecar blob");
            WorldStore.ReadBlob(scope, entry, File.ReadAllBytes(WorldStore.BlobPath(side, sha)));
        }
        var prefix = $"worlds/{backup.WorldId}/{ServerCharacterStore.Folder}/";
        foreach (var rel in expected.Keys)
        {
            if (!rel.StartsWith(prefix, StringComparison.Ordinal) || rel.AsSpan(prefix.Length).Contains('/'))
                throw new InvalidDataException($"Missing or unexpected backup entry {rel}");
            ServerCharacterStore.ValidateCopy(Path.Combine(dir, rel));
        }
        return Convert.ToHexStringLower(SHA256.HashData(index));
    }

    internal static BackupInfo StageRestore(string name)
    {
        // a late call (code of a mod that already unloaded: its thread, a timer, an await; a boot author's after its OnBoot)
        // stages nothing: after the checks below, each throwing as in 0.2.0-dev.33.23, it answers the backup that would have
        // been restored and the staged restore stays as it was, logged once. So does the retired instance's own call (Kiln
        // running its code as it unloads; R6, rule (b)). A live mod's call from its own thread, a timer or an await is its
        // own ("by"; R6, decision 3). (R6, the R3a review 2 note on Backups.cs:263.)
        var late = !ModContext.TryCallerOrRetired("Saves.RestoreOnNextStart", null, out var caller);
        if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        if (SavesNative.ReadStatus() is { } st && (st.Features & SavesNative.ClientHosted) != 0)
            throw new NotSupportedException("restores are for dedicated servers: a game client's worlds live in its Steam " +
                                            "cloud or local save folder, which Kiln never writes");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var all = List();
        var b = all.LastOrDefault(x => Path.GetFileName(x.Directory) == name) ?? all.LastOrDefault(x => x.Name == name)
                ?? throw new ArgumentException($"no backup '{name}' in {Dir}", nameof(name));
        string indexHash;
        try
        {
            // The native reader accepts a single portable directory name. Reject
            // a renamed or imported backup it cannot consume before superseding a request.
            var leaf = Path.GetFileName(b.Directory);
            if (leaf.Length == 0 || leaf[0] is '.' or '_' || leaf.EndsWith('.') ||
                leaf.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
                throw new InvalidDataException("Unsupported backup folder name");
            indexHash = ValidateRestore(b);
        }
        catch (Exception e) when (WorldStore.Unreadable(e) || e is NullReferenceException)
        {
            throw new InvalidDataException($"Cannot restore backup '{name}': {e.Message}", e);
        }
        if (late || ModContext.LateCall("Saves.RestoreOnNextStart", caller)) return b;  // the late shapes and the retired instance
        var req = new JsonObject
        {
            ["backup"] = Path.GetFileName(b.Directory),
            ["indexSha256"] = indexHash,
            ["worldId"] = b.WorldId,
            ["revision"] = b.Revision,
            ["staged"] = DateTimeOffset.UtcNow.ToString("O"),
            ["by"] = caller?.Info.Id,
        };
        WorldStore.WriteAtomic(Path.Combine(Dir, "restore.json"), System.Text.Encoding.UTF8.GetBytes(req.ToJsonString()));
        SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: restore of {Path.GetFileName(b.Directory)} (revision {b.Revision}) staged for the next server start");
        return b;
    }

    internal static bool CancelRestore()
    {
        var p = Path.Combine(Dir, "restore.json");
        if (!File.Exists(p)) return false;
        File.Delete(p);
        return true;
    }

    internal static string? PendingRestore()
    {
        var d = SavesNative.GetPath(SavesNative.PathBackups);
        if (d == null) return null;
        var p = Path.Combine(d, "restore.json");
        try
        {
            return File.Exists(p) ? JsonNode.Parse(File.ReadAllText(p),
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })?["backup"]?.GetValue<string>() : null;
        }
        catch (Exception e) when (WorldStore.Unreadable(e))
        {
            return null;
        }
    }
}
