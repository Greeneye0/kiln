// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Kiln.Host;

internal sealed partial class ModManager
{
    private static readonly StringComparer SourceComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, FileSystemWatcher> _packageWatchers = new(SourceComparer);
    private readonly ConcurrentDictionary<string, long> _packageChanges = new(SourceComparer);
    private readonly Dictionary<string, string> _packageFailures = new(SourceComparer);
    private volatile bool _packageWatchingStopped;
    private int _rescanPackages;

    private string ReloadSource(string id, string fallback)
    {
        var candidates = EnabledCandidates();
        // Preserve folder precedence. If there are duplicates, follow the resolved source including
        // API, side and dependency checks. A rejected earlier copy never shadows the chosen one.
        var matches = candidates.Where(c => c.Manifest?.Id == id).ToList();
        if (matches.Count > 1)
            return ResolveProcess(candidates).Order.FirstOrDefault(c => c.Id == id)?.Directory ?? fallback;
        if (matches.Count == 1) return matches[0].Directory;
        if (_options.Profile.Folders.FirstOrDefault(f => f.Id == id) is { } profile) return profile.Directory;
        if (File.Exists(fallback) || Directory.Exists(fallback)) return fallback;
        return fallback;
    }

    /// <summary>The packages a reload loads from: <paramref name="directories"/> is the mod's source, then its dependents'.</summary>
    private Dictionary<string, ModCandidate> PackageReloadSnapshot(IReadOnlyList<string> directories, out string? error)
    {
        var snapshots = new Dictionary<string, ModCandidate>(SourceComparer);
        error = null;
        foreach (var directory in directories)
        {
            if (Directory.Exists(directory) || !ModPackage.IsPackage(directory)) continue;
            if (directory != directories[0] && SourceGone(directory)) continue;  // a dependent someone removed: it just unloads
            var candidate = ReadCandidate(directory);
            var previous = _mods.FirstOrDefault(m => SourceComparer.Equals(m.Directory, directory));
            if (candidate.Manifest is null) error = candidate.Error ?? "unreadable package manifest";
            else if (previous is not null && candidate.Id != previous.Id) error = $"the replacement declares id '{candidate.Id}', not '{previous.Id}'";
            else
            {
                try
                {
                    // A valid zip can still be an incomplete deploy. Check the entry image without loading any
                    // assembly or running constructors, before unloading this mod and its dependents.
                    if (candidate.Manifest.HasCode)
                    {
                        using var image = new PEReader(new MemoryStream(candidate.Package!.ReadBytes(candidate.Manifest.EntryAssembly)));
                        if (!image.HasMetadata || !image.GetMetadataReader().IsAssembly)
                            throw new BadImageFormatException("entry is not a managed assembly");
                        _ = image.GetMetadataReader().GetAssemblyDefinition();
                    }
                    snapshots[directory] = candidate;
                }
                catch (BadImageFormatException e) { error = "unreadable entry assembly: " + e.Message; }
                catch (Exception e) when (e is IOException or InvalidOperationException) { error = "unreadable entry assembly: " + e.Message; }
            }
            if (error is null) continue;
            error = $"mod package {Path.GetFileName(directory)} refused: {error}";
            ReportPackageFailure(directory, error);
            return snapshots;
        }
        return snapshots;
    }

    private void ReportPackageFailure(string path, string error)
    {
        if (_packageFailures.TryGetValue(path, out var previous) && previous == error) return;
        _packageFailures[path] = error;
        // Also covers a participant that failed setup and no longer has a live owner.
        // Do not lose the rest of the rollback to a failure in its status log.
        LogLifecycle(_records.Find(r => SourceComparer.Equals(r.Directory, path))?.Manifest, LogLevel.Error, error);
        // Retain the running instance, but show why its update did not take effect.
        if (_records.Find(r => SourceComparer.Equals(r.Directory, path) && r.Mod is not null) is { } record)
        { record.Error = error; PublishSnapshot(); }
        if (!_reportStart && _options.Side == ManifestSide.Client) PackageFileNotices.Pending.Enqueue(error);
    }

    private void RefreshPackageConflicts()
    {
        var folders = Discover().Where(Directory.Exists).Select(ReadCandidate).Where(c => c.Manifest is not null)
            .Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (folders.Count == 0) return;
        foreach (var path in Discover().Where(p => !Directory.Exists(p) && ModPackage.IsPackage(p)))
        {
            var candidate = ReadCandidate(path);
            if (candidate.Manifest is null || !folders.Contains(candidate.Id)) continue;
            var reason = PackageConflict(candidate.Id);
            SetRecord(candidate, ModState.Skipped, reason);
            _host.Log(LogLevel.Warn, $"mod package {candidate.Folder} skipped: {reason}");
        }
        PublishSnapshot();
    }

    private void EnsurePackageWatchers()
    {
        if (_packageWatchingStopped || _options.Profile.LoadsNothing) return;
        var directories = _options.Profile.Folders.Where(f => f.Enabled && ModPackage.IsPackage(f.Directory) && !Directory.Exists(f.Directory))
            .Select(f => Path.GetDirectoryName(Path.GetFullPath(f.Directory))!);
        if (_options.Profile.Dropins) directories = directories.Append(Path.GetFullPath(_modsDirectory));
        foreach (var directory in directories.Distinct(SourceComparer))
        {
            if (_packageWatchers.ContainsKey(directory) || !Directory.Exists(directory)) continue;
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory) { Filter = "*", NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                watcher.Changed += (_, e) => PackageChanged(e.FullPath);
                watcher.Created += (_, e) => PackageChanged(e.FullPath);
                watcher.Deleted += (_, e) => PackageChanged(e.FullPath);
                watcher.Renamed += (_, e) => { PackageChanged(e.OldFullPath); PackageChanged(e.FullPath); };
                watcher.Error += (_, _) => Interlocked.Exchange(ref _rescanPackages, 1);
                watcher.EnableRaisingEvents = true;
                _packageWatchers.Add(directory, watcher);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { watcher?.Dispose(); _host.Log(LogLevel.Warn, $"package watch: {directory}: {e.Message}"); }
        }
    }

    private void PackageChanged(string path)
    {
        if (!_packageWatchingStopped && ModPackage.IsPackage(path)) _packageChanges[path] = Stopwatch.GetTimestamp();
    }

    private bool PackageSourceAllowed(string path) =>
        _options.Profile.Folders.Any(f => f.Enabled && SourceComparer.Equals(Path.GetFullPath(f.Directory), path)) ||
        (_options.Profile.Dropins && !_options.Profile.LoadsNothing && SourceComparer.Equals(Path.GetDirectoryName(path), Path.GetFullPath(_modsDirectory)));

    private void PollPackageChanges()
    {
        if (_packageWatchingStopped) return;
        if (Interlocked.Exchange(ref _rescanPackages, 0) != 0)
            foreach (var path in Discover().Concat(_mods.Select(m => m.Directory)).Where(ModPackage.IsPackage)) PackageChanged(Path.GetFullPath(path));
        foreach (var change in _packageChanges.ToArray())
        {
            // Only marshal paths on the watcher thread. All validation, code and registry work stays on the tick thread.
            if (Stopwatch.GetElapsedTime(change.Value) < TimeSpan.FromMilliseconds(200) || !_packageChanges.TryRemove(change)) continue;
            var path = change.Key;
            if (!PackageSourceAllowed(path)) continue;
            using var step = KeepPackagesRead();
            var previous = _mods.FirstOrDefault(m => SourceComparer.Equals(m.Directory, path));
            // An update of a mod this one depends on can have been refused for this one's sake. It gets another try after this change
            // (a reload takes both), also when this package is gone now. Dependencies only lead one way, so this ends.
            if (previous is not null && _packageFailures.Count > 0)
                foreach (var id in previous.ResolvedDependencies)
                    if (Find(id) is { } provider && ReloadSource(id, provider.Directory) is var source && _packageFailures.ContainsKey(source))
                        PackageChanged(Path.GetFullPath(source));
            if (!File.Exists(path))
            {
                // A rename also queues the new filename. Keep serving accepted bytes until that path is admitted.
                if (previous is not null) ReportPackageFailure(path, $"mod package {Path.GetFileName(path)} was removed; the loaded version stays in use");
                else if (_records.RemoveAll(r => r.Mod is null && SourceComparer.Equals(r.Directory, path)) > 0) PublishSnapshot();
                continue;
            }
            var candidate = ReadCandidate(path);
            var profile = _options.Profile.Folders.FirstOrDefault(f => SourceComparer.Equals(Path.GetFullPath(f.Directory), path));
            if (profile is { Enabled: false }) continue;
            if (profile is not null && candidate.Manifest is not null && profile.Id != candidate.Id)
            {
                ReportPackageFailure(path, $"mod package {candidate.Folder} refused: the profile lists '{profile.Id}', not '{candidate.Id}'");
                continue;
            }
            if (profile is null && _options.Profile.Folders.Any(f => f.Id == candidate.Manifest?.Id)) continue;
            if (previous is not null && candidate.Manifest?.Id != previous.Id)
            {
                ReportPackageFailure(path, $"mod package {Path.GetFileName(path)} refused: {candidate.Error ?? $"the replacement declares a different id (expected '{previous.Id}')"}");
                continue;
            }
            if (candidate.Manifest is null) { TryLoad(path, out _); continue; }
            // A copied archive can be loaded and explicitly unloaded before
            // its Created/Renamed notification reaches this tick. Ignore only
            // that exact source and image, including delayed rescans.
            if (previous is null && RecordById(candidate.Id) is { UnloadedPackageHash: { } hash } stopped &&
                SourceComparer.Equals(stopped.Directory, path) && candidate.Package?.Hash == hash) continue;
            if (Discover().Where(Directory.Exists).Select(ReadCandidate).Any(c => c.Manifest?.Id == candidate.Id))
            {
                if (Find(candidate.Id) is { PackageHash: not null })
                {
                    var switched = ReloadCore(candidate.Id);
                    if (!switched.Ok) ReportPackageFailure(path, switched.Message);
                    continue;
                }
                SetRecord(candidate, ModState.Skipped, PackageConflict(candidate.Id)); PublishSnapshot();
                _host.Log(LogLevel.Warn, $"mod package {candidate.Folder} skipped: {PackageConflict(candidate.Id)}");
                continue;
            }
            if (Find(candidate.Id) is { } loaded)
            {
                if (SourceComparer.Equals(loaded.Directory, path) && loaded.PackageHash == candidate.Package?.Hash)
                {
                    if (_packageFailures.Remove(path) && RecordById(loaded.Id) is { } record) { record.Error = null; PublishSnapshot(); }
                    continue;
                }
                var result = ReloadCore(candidate.Id);
                if (!result.Ok) ReportPackageFailure(path, result.Message);
            }
            else TryLoad(path, out _);
        }
    }

    private void StopPackageWatchers()
    {
        _packageWatchingStopped = true;
        foreach (var watcher in _packageWatchers.Values) watcher.Dispose();
        _packageWatchers.Clear();
        _packageChanges.Clear();
    }
}
