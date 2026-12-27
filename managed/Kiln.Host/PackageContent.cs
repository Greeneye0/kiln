// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln.Host;

internal sealed partial class ModManager
{
    internal void PreparePackageFiles() => PublishContentSources(preflight: true);

    // A startup fingerprint is a refusal guard, never a grant. Resolve again with the actual host's
    // capabilities. Keep the verified bytes used by the loader independent of a later open by path.
    internal sealed record SourcePin(string Id, string Digest, ManifestSide Process, bool Hosted, string? Refusal);
    private bool _startComplete;

    // This state moves from file-only preflight into the real manager. It has no reference to a mod
    // instance or load context. Its packages are unpacked: names, sizes and digests stay, not their bytes.
    internal sealed class PreparedPackages
    {
        internal readonly Dictionary<string, ModCandidate> Recovery = new(SourceComparer);
        internal readonly Dictionary<string, ModFiles> Files = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, ModCandidate> Sources = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, FileStream> Leases = new(StringComparer.Ordinal);
        internal Dictionary<string, SourcePin>? Preflight;
        internal Dictionary<string, SourcePin>? Hosted;
        internal Dictionary<string, LibraryDataPack>? LibraryPacks;
        // For the state file only. Cook availability never changes mod selection.
        internal Dictionary<string, string>? CookWarnings;
    }
    private PreparedPackages _packages = new();
    internal PreparedPackages TakePackages() => Interlocked.Exchange(ref _packages, new());
    internal void AdoptPrepared(PreparedPackages prepared) => _packages = prepared;
    internal Dictionary<string, string> BeginCookReport() => _packages.CookWarnings = new(StringComparer.Ordinal);

    internal sealed record ServerCookCandidate(Manifest? Manifest, ModPackage? Package, string SourcePath, string PhysicalDirectory);

    internal List<ServerCookCandidate> ServerCookCandidates(Action<string, string> report)
    {
        var list = new List<ServerCookCandidate>();
        foreach (var c in ResolveProcess(EnabledCandidates(), selectingLibraryFiles: true).Order)
        {
            if (c.Manifest is null) continue;
            string physical;
            try { physical = c.Package is not null ? ContentFiles(c).PhysicalDirectory : c.Directory; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                report(c.Id, $"Cannot read package content. {e.Message} Check folder permissions and restart.");
                continue;
            }
            list.Add(new ServerCookCandidate(c.Manifest, c.Package, c.Directory, physical));
        }
        return list;
    }

    // A step of the start (the boot section, the look before the load) lists the mods many times over, and each look hashed
    // every package's whole file. Within a step each file is looked at once. A mod's code ends that (ModCodeRan): the next
    // look opens the files again, as every look outside a step does. Null: no step runs.
    private Dictionary<string, (ModPackage Package, bool Looked)>? _step;
    private bool _once;

    internal IDisposable ReadPackagesOnce() => new Step(this, once: true);

    // A reload in a running game lists the mods several times too, with mods' code in between: every look opens the file. But
    // the new version is read and checked once, and in memory once: the later looks only compare the whole file with it.
    private IDisposable KeepPackagesRead() => new Step(this, once: false);

    private sealed class Step : IDisposable
    {
        private readonly ModManager _mods;
        private readonly Dictionary<string, (ModPackage, bool)>? _outer;
        private readonly bool _outerOnce;
        private bool _ended;
        internal Step(ModManager mods, bool once)
        {
            _mods = mods;
            (_outer, _outerOnce) = (mods._step, mods._once);
            mods._step ??= new(SourceComparer);
            mods._once = once;
        }
        public void Dispose()
        {
            if (_ended) return;  // ended by hand before its scope: a later step is not this one's to end
            _ended = true;
            (_mods._step, _mods._once) = (_outer, _outerOnce);
        }
    }

    internal void ModCodeRan()
    {
        if (_step is null) return;
        foreach (var (path, seen) in _step.ToArray()) _step[path] = (seen.Package, false);
    }

    // Hash a previously accepted snapshot rather than repeatedly allocating and inflating the entire
    // archive in each boot/registry scan. Never use size/mtime as identity for a replacement.
    private ModCandidate ReadCandidate(string path)
    {
        var package = ModPackage.IsPackage(path);
        if (!_startComplete && package && _packages.Recovery.TryGetValue(path, out var cached))
            return CheckSource(cached, _packages.Preflight);
        var seen = package && _step is not null ? _step.GetValueOrDefault(path) : default;
        if (seen.Package is { Retired: true }) seen = default;  // given up in this step (a load that failed): its folder is gone
        var c = ModCandidate.Read(path, !package ? null : seen.Package ??
            _packages.Sources.Values.FirstOrDefault(s => SourceComparer.Equals(s.Directory, path))?.Package,
            allowTestProvider: _options.Libraries?.AllowTestProviders == true, taken: seen.Looked ? seen.Package : null,
            receipt: package && !_startComplete && seen.Package == null ? ReceiptFor(path) : null);
        if (!_startComplete && package && c.ArchiveError && File.Exists(path))
        {
            var old = RecoverPackage(path, c.Error!);
            if (old.Manifest != null) _packages.Recovery[path] = c = old;
        }
        if (_step is not null && c.Package is not null) _step[path] = (c.Package, _once);
        // A server pack can first load long after the menu preflight. Keep the cold
        // reservation until restart, including when the replacement is a legacy DLL
        // with no library declaration and therefore no LibraryDigest.
        if (c.Manifest is { HasCode: true } && _packages.LibraryPacks is { Count: > 0 } packs)
            foreach (var pack in packs.Values)
                if (pack.Id == c.Id || SourceComparer.Equals(pack.Directory, path))
                    return new ModCandidate { Directory = path, Error =
                        $"libraries: {pack.Id} changed from a JSON-only data pack to code. Verify the package and restart." };
        return CheckSource(c, _packages.Preflight);
    }

    // A hosted world is the deferred activation of a server set selected in the menu.
    // Only successful explicit activation can advance its pins between worlds. Keep
    // normal runtime update previews independent, so they can stage a candidate.
    private ModCandidate ReadHostedCandidate(string path) => CheckSource(ReadCandidate(path), _packages.Hosted);

    private ModCandidate CheckSource(ModCandidate c, Dictionary<string, SourcePin>? pins)
    {
        if (pins is null) return c;
        var path = c.Directory;
        var pin = pins.GetValueOrDefault(path);
        if (pin is null && c.LibraryDigest is null && !pins.Values.Any(p => p.Id == c.Id)) return c;
        if (pin is not null && pin.Id == c.Id && pin.Digest == c.LibraryDigest &&
            pin.Process == _options.Side && pin.Hosted == _options.HostedServerMods)
            return pin.Refusal is null ? c : new ModCandidate { Directory = path,
                Error = $"libraries: {c.Id} was refused at preflight. {pin.Refusal}" };
        return new ModCandidate { Directory = path,
            Error = $"libraries: {pin?.Id ?? c.Id} changed since preflight. Restart with one consistent package and role." };
    }

    // Only roots first opened by a hot activation are disposable on failure.
    // Cold preflight, previous generations and other processes keep their leases.
    private HashSet<string>? _provisionalRoots;
    private int _activationDepth;

    private string PrepareTree(ModCandidate candidate, ModPackage package, bool staging = false)
    {
        var root = Path.Combine(_dataDirectory, candidate.Id, ModPackageCache.Folder, package.Hash);
        if (!_packages.Leases.ContainsKey(root))
        {
            _packages.Leases[root] = ModPackageCache.Materialize(package, root);
            if (staging && _startComplete) (_provisionalRoots ??= new(StringComparer.Ordinal)).Add(root);
        }
        package.Warn = why => _host.Log(LogLevel.Warn, why);
        package.ReadFrom(root);  // the unpacked files are what is read from now on; the package's bytes go
        return root;
    }

    private ModFiles ContentFiles(ModCandidate candidate, bool staging = false)
    {
        if (candidate.Package is not { } package)
        {
            var folder = new ModFiles(candidate.Directory, candidate.Manifest!.Name);
            if (Find(candidate.Id) is null) folder.Register();
            return folder;
        }
        var root = PrepareTree(candidate, package, staging);
        if (!_packages.Files.TryGetValue(root, out var files) || !SourceComparer.Equals(_packages.Sources[root].Directory, candidate.Directory))
        {
            _packages.Sources[root] = candidate;
            files = package.CreateFiles(candidate.Directory, candidate.Manifest!.Name);
            files.PhysicalDirectory = root;
            _packages.Files[root] = files;
        }
        // Reading a replacement for admission checks must not switch the running mod's service readers to it.
        files.Register(physicalOnly: Find(candidate.Id) is not null);
        return files;
    }

    private string CurrentContentDirectory(string directory)
    {
        if (_packages.Sources.ContainsKey(directory)) return directory;
        var candidate = ReadCandidate(directory);
        return candidate.Manifest is not null ? ContentFiles(candidate).PhysicalDirectory : directory;
    }

    /// <summary>For the memory line: the package snapshot bytes held, by mod id, each snapshot once. On the thread that
    /// loads the mods. Sizes only: a kept snapshot could never be freed.</summary>
    internal List<(string Id, long Bytes)> HeldPackages()
    {
        var seen = new HashSet<ModPackage>(ReferenceEqualityComparer.Instance);
        var held = new List<(string, long)>();
        foreach (var candidate in _packages.Sources.Values)
            if (candidate.Package is { } package && seen.Add(package)) held.Add((candidate.Id, package.HeldBytes));
        return held;
    }

    private void ForgetRoot(string root)
    {
        _provisionalRoots?.Remove(root);
        if (_packages.Files.Remove(root, out var files)) files.RetirePackage();
        if (_packages.Sources.TryGetValue(root, out var source)) source.Package?.Retire();
        _packages.Sources.Remove(root);
        if (_packages.Leases.Remove(root, out var lease)) lease.Dispose();
    }

    private void DiscardFailedContent()
    {
        if (_activationDepth != 0 || _provisionalRoots is not { Count: > 0 }) return;
        foreach (var root in _provisionalRoots.ToArray())
        {
            if (_mods.Exists(m => m.ModContext.Files.PhysicalDirectory == root)) continue; // may still be draining
            ForgetRoot(root);
            try { ModPackageCache.DiscardUnpublished(root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { _host.Log(LogLevel.Warn, $"package cache: unpublished content could not be removed: {e.Message}"); }
        }
    }

    private void RetireContent(string root)
    {
        _provisionalRoots?.Remove(root);
        if (_packages.Sources.TryGetValue(root, out var source))
        {
            if (source.Package is { Recovered: false }) _packages.Recovery.Remove(source.Directory);
            try { source.Package?.SaveReceipt(ReceiptFor(source.Directory), source.Id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { _host.Log(LogLevel.Warn, $"mod {source.Id}: could not save the package record: {e.Message}"); }
        }
        try
        {
            foreach (var old in _packages.Files.Keys.Where(k => Path.GetDirectoryName(k) == Path.GetDirectoryName(root) && k != root).ToArray())
                ForgetRoot(old);
            ModPackageCache.RetireOtherHashes(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { _host.Log(LogLevel.Warn, $"package cache: old content could not be removed: {e.Message}"); }
    }

    /// <summary>One process-bound source list for native readers that otherwise scan folders independently. Publish before
    /// HostReady (the native program reservation pass), before boot collectors, and after source changes. No stale-process fallback.</summary>
    private sealed record NativeContentRow(string Id, string Directory, string Source);

    private void PublishContentSources(IReadOnlyList<ModCandidate>? replacements = null, bool preflight = false)
    {
        var state = Path.Combine(Path.GetDirectoryName(_modsDirectory)!, "state");
        var file = ModFilesIndex.PathFor(state, Environment.ProcessId);
        // Every game start left its own index behind. Earlier processes' files go (a running game's and this one's stay);
        // before the folder-only return below, so an install that dropped its packages still sheds the old files.
        var pruned = ModFilesIndex.Prune(state, Environment.ProcessId);
        if (pruned > 0) _host.Log(LogLevel.Info, $"mod file index: removed {pruned} file(s) left by earlier game starts");
        // Ordinary folder-only installations keep their discovery. Two folders for one id need the
        // process index as well, otherwise native readers can independently pick a rejected author.
        var candidates = EnabledCandidates();
        var resolved = ResolveProcess(candidates, selectingLibraryFiles: preflight);
        // A failed unpack changes admission, including dependents. Resolve again before freezing pins or
        // publishing the native file list. Hold this choice across the rest of this start only.
        if (!_startComplete)
        {
            while (true)
            {
                ModCandidate? failed = null;
                foreach (var candidate in resolved.Order)
                {
                    if (candidate.Package == null) continue;
                    try { PrepareTree(candidate, candidate.Package); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        failed = candidate;
                        var path = candidate.Directory;
                        _packages.Recovery[path] = RecoverPackage(path, e.Message, candidate.Id);
                        break;
                    }
                }
                if (failed == null) break;
                candidates = EnabledCandidates();
                resolved = ResolveProcess(candidates, selectingLibraryFiles: preflight);
            }
        }
        if (!preflight && !_startComplete) _libraries?.FreezeNumbers(resolved.Order, _packages.LibraryPacks);
        if (preflight && _packages.Preflight is null)
        {
            var pins = new Dictionary<string, SourcePin>(SourceComparer);
            var reasons = resolved.Rejected.ToDictionary(r => r.Candidate, r => r.Reason);
            foreach (var c in candidates)
                if (c.LibraryDigest is { } digest) pins[c.Directory] = new(c.Id, digest, _options.Side,
                    _options.HostedServerMods, reasons.GetValueOrDefault(c));
            _packages.Preflight = pins;
            if (_options.Side == ManifestSide.Client && _options.HostedServerMods) _packages.Hosted = pins;
            if (pins.Count != 0) _packages.LibraryPacks = LibraryDataPack.Capture(resolved.Order);
        }
        if (_packages.Sources.Count == 0 && !File.Exists(file) && !Discover().Any(p => ModPackage.IsPackage(p) && !Directory.Exists(p))
            && !candidates.Any(c => c.Manifest?.Libraries is not null || c.Error?.Contains("libraries:", StringComparison.Ordinal) == true)
            && !candidates.GroupBy(c => c.Id, StringComparer.Ordinal).Any(g => g.Skip(1).Any())) return;
        var rows = new List<NativeContentRow>();
        HashSet<string>? managed = null;
        bool RequiresPublication(ModCandidate c)
        {
            if (!_startComplete) return false;
            var manifest = c.Manifest!;
            if (manifest.Libraries is null &&
                (managed is null || !manifest.Dependencies.Any(d => !d.Optional && managed.Contains(d.Id)))) return false;
            (managed ??= new(StringComparer.Ordinal)).Add(c.Id);
            return true;
        }
        foreach (var c in resolved.Order)
        {
            // Disk eligibility alone cannot publish a library or its required dependents.
            if (RequiresPublication(c)) continue;
            if (_startComplete && (Find(c.Id) != null || _packages.Recovery.ContainsKey(c.Directory))) continue;
            try { rows.Add(new(c.Id, ContentFiles(c).PhysicalDirectory, c.Directory)); }
            catch (Exception e) when (_startComplete && (e is IOException or UnauthorizedAccessException))
            { ReportPackageFailure(c.Directory, $"mod package {c.Folder}: {e.Message}"); }
        }
        void Set(NativeContentRow row)
        {
            var at = rows.FindIndex(r => r.Id == row.Id);
            if (at < 0) rows.Add(row); else rows[at] = row;
        }
        // Disk can already contain a later update. Active instances keep their snapshot until the accepted reload replaces them.
        foreach (var mod in _mods)
            if (mod.Library is not { Published: false } &&
                !mod.ResolvedDependencies.Any(id => Find(id)?.Library is { Published: false }))
                Set(new(mod.Id, mod.ModContext.Files.PhysicalDirectory, mod.Directory));
        if (replacements is not null)
            foreach (var c in ResolveRuntime(replacements).Order)
            {
                if (RequiresPublication(c)) continue;
                try { Set(new(c.Id, ContentFiles(c).PhysicalDirectory, c.Directory)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { _host.Log(LogLevel.Error, $"mod {c.Id}: package cache: {e.Message}"); }
            }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var json = JsonSerializer.Serialize(new {
                format = 1, pid = Environment.ProcessId,
                mods = rows.Select(r => new { id = r.Id, directory = r.Directory, source = r.Source }),
            });
            File.WriteAllText(file + ".tmp", json);
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never let native readers silently omit admitted package content.
            throw new IOException("the native mod file index could not be published: " + e.Message, e);
        }
    }

}
