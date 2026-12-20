// SPDX-License-Identifier: MIT
namespace Kiln.Host;

internal sealed partial class ModManager
{
    // Holds only verified archive snapshots and manifest data, never an instance, ALC, delegate or
    // owner. A fallible recovery runs normal activation again with new generations.
    private sealed record LibraryReplacement(ModCandidate[] Previous, ModCandidate[] Next, Rejection[] Retry, WaitingConsumer[] Waiting);
    private sealed record WaitingConsumer(Rejection Previous, string NextBlocker);

    private static bool SameDependencyMode(Manifest prior, Manifest current, string id) =>
        prior.Dependencies.Any(old => old.Id == id &&
            current.Dependencies.Any(d => d.Id == id && d.Optional == old.Optional));

    private void ReportSkippedRetry(Manifest prior, ModCandidate provider, Manifest? current)
    {
        var reason = current is not null && prior.Side != current.Side
            ? $"The package side changed from {prior.Side} to {current.Side}."
            : "The enabled selection no longer matches the waiting package.";
        LogLibraryDiagnostic(LogLevel.Warn, $"Skipped automatic retry of {prior.Id} {prior.Version} while loading {provider}. " +
            $"{reason} Review the profile and load the intended consumer explicitly.");
    }

    private bool StillWaiting(Rejection prior) =>
        prior.BlockedBy is not null &&
        RecordById(prior.Candidate.Id) is { State: ModState.Failed, Mod: null, Manifest.Libraries: not null } row &&
        row.BlockedBy == prior.BlockedBy && SourceComparer.Equals(row.Directory, prior.Candidate.Directory);

    // From the start of retirement through publication or recovery, the
    // approved archives own their ids and paths. Some have no live owner
    // yet and others have already finished unloading.
    private HashSet<LibraryReplacement>? _pendingLibraryUpdates;

    // The host may confirm startup records before a reload request arrives.
    // A clean current directory cannot retrospectively qualify such a boot.
    private readonly bool _idleLibraryStartup;
    private bool StagingBlocksLibraryReload() => _options.Probation is { } tracker &&
        (!_idleLibraryStartup || !tracker.IdleForLibraryReload());

    private string? PendingLibraryUpdate(string id, string? directory)
    {
        if (_pendingLibraryUpdates is null) return null;
        foreach (var plan in _pendingLibraryUpdates)
        {
            foreach (var candidate in plan.Next)
                if (candidate.Id == id || SourceComparer.Equals(candidate.Directory, directory))
                    return $"Unavailable: {candidate} is part of the pending update of {plan.Next[0]}. Wait for it to finish and retry.";
            foreach (var (prior, nextBlocker) in plan.Waiting)
                if (nextBlocker == id || prior.Candidate.Id == id || SourceComparer.Equals(prior.Candidate.Directory, directory))
                    return $"Unavailable: the update of {plan.Next[0]} is rechecking {prior.Candidate} against {nextBlocker}. Wait for it to finish and retry.";
        }
        return null;
    }

    private string? PrepareLibraryReplacement(LoadedMod root, List<LoadedMod> dependents, List<string> directories,
        IReadOnlyDictionary<string, ModCandidate> snapshots, out LibraryReplacement? plan)
    {
        plan = null;
        LoadedMod[] leaving = [root, .. dependents];
        if (_libraries is not null && leaving.FirstOrDefault(m => _libraries.ProtectsPackage(m.Id)) is { } protectedMod)
            return $"RestartRequired: {protectedMod.Id} is in the active peer agreement. Stop the world before replacing the selected packages.";
        // A dependent that is gone from disk only unloads: it is neither in the new set nor in the one a failure restores.
        var staying = Enumerable.Range(0, leaving.Length).Where(i => i == 0 || !SourceGone(directories[i], snapshots)).ToArray();
        var closure = staying.Select(i => leaving[i]).ToArray();
        directories = staying.Select(i => directories[i]).ToList();
        if (!closure.Any(m => m.Library is not null) && !snapshots.Values.Any(c => c.Manifest?.Libraries is not null)
            && !directories.Any(d => Directory.Exists(d) && ReadCandidate(d).Manifest?.Libraries is not null)) return null;

        var previous = new ModCandidate[closure.Length];
        var next = new ModCandidate[closure.Length];
        for (var i = 0; i < closure.Length; ++i)
        {
            var old = closure[i];
            if (old.LibraryPackage is not { } prior || !snapshots.TryGetValue(directories[i], out var replacement)
                || !SourceComparer.Equals(old.Directory, replacement.Directory) || old.Id != replacement.Id
                || !Stageable(prior) || !Stageable(replacement))
                return $"RestartRequired: the update of {root.Id} includes {old.Id} without an isolated, recoverable library package. Restart with a verified set.";
            if (UnloadWaiting(old.Id))
                return $"Unavailable: {old.Id} is still retiring. Wait for retirement before another update.";
            if (GateGeneration.Of(replacement.Manifest!) != old.ModContext.GateGeneration)
                return $"RestartRequired: {old.Id} changes the Gate generation frozen at startup. Check the composition diff and restart.";
            if (old.Library is { } participant && !_libraries!.CompatibleMappings(participant, replacement))
                return $"RestartRequired: {old.Id} {old.Manifest.Version} cannot verify a compatible observation mapping for {replacement.Manifest!.Version}. Keep the current provider or restart with a verified mapping.";
            previous[i] = prior;
            next[i] = replacement;
        }

        // Resolve twice over the *same* inventory. Newly installed user additions participate even
        // if they have not loaded yet. A pre-existing independent refusal does not veto an update.
        var paths = directories.Select((directory, i) => (directory, i))
            .ToDictionary(pair => pair.directory, pair => pair.i, SourceComparer);
        var actual = EnabledCandidates();
        ModCandidate[] With(ModCandidate[] set) =>
            actual.Select(c => paths.TryGetValue(c.Directory, out var i) ? set[i] : c).ToArray();
        var before = With(previous);
        var after = With(next);
        if (next.Any(c => !after.Contains(c)))
            return $"RestartRequired: the allowed sources for {root.Id} changed. Check the enabled profile and restart.";
        var diagnostics = new SortedSet<string>(StringComparer.Ordinal);
        Rejection[] retry = [];
        WaitingConsumer[] waiting = [];
        void VerifyRole(bool hosted)
        {
            var env = EnvironmentFor(hosted);
            var was = Resolver.Resolve(before, env);
            var now = Resolver.Resolve(after, env);
            foreach (var selected in was.Order)
            {
                var target = now.Order.FirstOrDefault(c => c.Id == selected.Id);
                if (target is not null && SourceComparer.Equals(target.Directory, selected.Directory)) continue;
                var why = now.Rejected.FirstOrDefault(r => SourceComparer.Equals(r.Candidate.Directory, selected.Directory))?.Reason
                    ?? "the selected source changed";
                diagnostics.Add($"{selected.Id} {selected.Manifest!.Version}: {why}");
            }
            if (hosted != Hosting) return;
            foreach (var candidate in next.Where(c => !now.Order.Contains(c)))
                diagnostics.Add($"{candidate.Id} {candidate.Manifest!.Version}: " +
                    (now.Rejected.FirstOrDefault(r => r.Candidate == candidate)?.Reason ?? "different selected source"));

            (retry, waiting) = PlanWaitingConsumers(actual, next, now, diagnostics);
        }
        VerifyRole(false);
        if (_options.Side == ManifestSide.Client && _options.HostedServerMods) VerifyRole(true);
        if (retry.Length > 0) next = [.. next, .. retry.Select(r => r.Candidate)];
        foreach (var candidate in next)
            if (PendingLibraryUpdate(candidate.Id, candidate.Directory) is { } pending) return pending;

        // The live graph may have different versions from disk. Check it as well before the
        // first revocation, then recheck at activation if a deferred drain let the graph change.
        var stable = _mods.Except(leaving).ToDictionary(m => m.Id, m => m.Manifest, StringComparer.Ordinal);
        var result = Resolver.Resolve(next, EnvironmentFor(Hosting, stable));
        foreach (var rejection in result.Rejected) diagnostics.Add($"{rejection.Candidate}: {rejection.Reason}");
        if (diagnostics.Count != 0)
            return $"Library update refused for {root.Id}. {string.Join(" | ", diagnostics)}. Install compatible packages or migrate the affected consumers.";
        if (StagingBlocksLibraryReload())
            return $"RestartRequired: cannot verify idle server staging for {root.Id}. Finish staged updates and restart with a verified set.";
        plan = new(previous, next, retry, waiting);
        return null;
    }

    // Only this closure is changing in memory. An installation can already
    // contain another provider's next version, while its old one still runs.
    private (Rejection[] Retry, WaitingConsumer[] Waiting) PlanWaitingConsumers(
        List<ModCandidate> enabled, ModCandidate[] updates, ResolveResult installed, SortedSet<string> diagnostics)
    {
        var rows = _records.Where(r => r is
                { State: ModState.Failed, Mod: null, BlockedBy: not null, Manifest.Libraries: not null })
            .ToDictionary(r => r.Key, StringComparer.Ordinal);
        if (rows.Count == 0) return ([], []);
        var candidates = enabled.Where(c => c.Manifest?.Libraries is not null && rows.TryGetValue(c.Id, out var row)
            && SourceComparer.Equals(c.Directory, row.Directory)).ToArray();
        var blocked = ResolveRuntime(candidates).Rejected.Where(r =>
            r.BlockedBy is { } dependency && dependency == rows[r.Candidate.Id].BlockedBy &&
            SameDependencyMode(rows[r.Candidate.Id].Manifest!, r.Candidate.Manifest!, dependency))
            .ToDictionary(r => r.Candidate);
        if (blocked.Count == 0) return ([], []);

        var running = _mods.ToDictionary(m => m.Id, m => m.Manifest, StringComparer.Ordinal);
        foreach (var candidate in updates) running[candidate.Id] = candidate.Manifest!;
        var proposed = Resolver.Resolve(candidates, EnvironmentFor(Hosting, running));
        var affected = updates.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var retry = new List<Rejection>();
        foreach (var candidate in proposed.Order)
        {
            // Only a refusal actually lifted by this update may add a consumer.
            // Dependency order lets each eligible consumer unblock the next.
            if (!blocked.TryGetValue(candidate, out var refusal) || !affected.Contains(refusal.BlockedBy!) ||
                !installed.Order.Contains(candidate)) continue;
            var manifest = candidate.Manifest!;
            var prior = rows[candidate.Id].Manifest!;
            if (manifest.Side != prior.Side)
            {
                ReportSkippedRetry(prior, updates[0], manifest);
                continue;
            }
            if (!Stageable(candidate) || manifest.Libraries!.Members.Any(m => m.Kind == "function") ||
                GateGeneration.Of(prior) != GateGeneration.Of(manifest))
            {
                diagnostics.Add($"RestartRequired: {candidate.Id} now satisfies its dependencies but requires a fresh start.");
                continue;
            }
            retry.Add(refusal);
            affected.Add(candidate.Id);
        }
        var waiting = new List<WaitingConsumer>();
        foreach (var pending in proposed.Rejected)
            if (pending.BlockedBy is not null && blocked.TryGetValue(pending.Candidate, out var prior) &&
                rows[pending.Candidate.Id].Manifest!.Side == pending.Candidate.Manifest!.Side &&
                pending.Candidate.Manifest!.Dependencies.Any(d => affected.Contains(d.Id)))
                waiting.Add(new(prior, pending.BlockedBy));
        return ([.. retry], [.. waiting]);
    }

    // Binding 1 can restore local, stateless code packages. Changes to other surfaces, including
    // arbitrary data files, require their own readiness and recovery policy.
    private bool Stageable(ModCandidate candidate) =>
        candidate is { Manifest: { Libraries: { } libraries, Boot: ManifestBoot.None, Clients: ManifestClients.None } m,
            LibraryImage: not null, Package: { } package } &&
        m.Exports.Count == 0 && !m.SteamMessages && libraries.Numbers.Count == 0 &&
        // A game function's effect applies to each invocation. Replacing an idle, code-only
        // registry entry restores its handlers, never replays a call or undoes its world effects.
        // Keep the existing query-only policy for all other endpoints and file checks below.
        libraries.Members.All(member => member.Kind == LibraryGameHooks.Kind ||
            (member.Effect == "query" && (member.Kind != "function" ||
                _options.Side == ManifestSide.Server && _options.Observations is not null))) &&
        // The SDK includes this root menu icon by convention. Unlike an
        // arbitrary manifest icon path, it cannot name a game asset folder.
        // launcher-icon.png (kiln#345) is the launcher's own art at the root:
        // the game never reads it, so it cannot change what a reload restores.
        package.Names.All(file => file == Manifest.FileName || file == m.EntryAssembly
            || file == "mod-icon.png" || file == "launcher-icon.png"
            || candidate.LibraryImage.Functions is not null && file is "gameFunctions.json" or "sigdb/server.json"
            || file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".md", StringComparison.OrdinalIgnoreCase));

    private ModOperationResult ActivateReplacement(string id, LibraryReplacement plan)
    {
        var ids = plan.Next.Select(c => c.Id).ToArray();
        // Retirement may have drained asynchronously. If staging began while
        // we waited, recover the old in-memory closure without loading new code.
        var staging = StagingBlocksLibraryReload();
        if (!staging && LoadSet(plan.Next, joint: true).Count == ids.Length)
        {
            // Only a successful publication can advance a waiting row.
            // A deferred drain can change other members of the running set.
            if (plan.Waiting.Length > 0)
            {
                var pending = plan.Waiting.Select(w => w.Previous).Where(StillWaiting).Select(r => r.Candidate).ToArray();
                foreach (var r in ResolveRuntime(pending).Rejected)
                    if (r.BlockedBy is not null && RecordById(r.Candidate.Id) is { } row)
                    {
                        row.Error = r.Reason;
                        row.BlockedBy = r.BlockedBy;
                    }
                PublishSnapshot();
            }
            return new(true, $"reloaded {id} {Find(id)!.Manifest.Version} with one library activation for {string.Join(", ", ids)}", ids);
        }
        var reason = staging ? "RestartRequired: cannot verify idle server staging" :
            ids.Select(name => RecordById(name)?.Error).FirstOrDefault(why => why is not null)
            ?? "an affected participant failed setup";
        // Never overwrite a draining generation. A failed recovery leaves every member closed.
        if (ids.All(name => !UnloadWaiting(name) && Find(name) is null)
            && LoadSet(plan.Previous, joint: true).Count == plan.Previous.Length)
        {
            // Restore the blocked rows as well as the old active packages.
            // A repaired update must still be able to retry this chain.
            foreach (var prior in plan.Retry)
                SetRecord(prior.Candidate, prior.State, prior.Reason, blockedBy: prior.BlockedBy);
            if (plan.Retry.Length > 0) PublishSnapshot();
            return new(false, $"Library update of {id} failed. {reason}. The previous packages were restored under fresh generations. Repair the update on disk.", ids);
        }
        return new(false, $"RestartRequired: library update of {id} failed and the previous set could not be restored. Stop and repair the packages before restarting.", ids);
    }

    // Inherit the dependencies a running package selected when it loaded.
    // Walking its manifest again would attach optional providers installed later.
    private HashSet<string> LibraryDependencies(Manifest manifest, HashSet<string>? retained = null)
    {
        var closure = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dependency in manifest.Dependencies)
        {
            if (retained is not null && !retained.Contains(dependency.Id)) continue;
            if (!_byId.TryGetValue(dependency.Id, out var selected)) continue;
            closure.Add(selected.Id);
            closure.UnionWith(selected.ResolvedDependencies);
        }
        return closure;
    }

    // A refused activation leaves the same optional survivors as an explicit
    // withdrawal. Consumers are in load order, so each dependency has already
    // dropped the paths it lost before we check for another path through it.
    private void DropLibraryDependencies(List<LoadedMod> consumers, string[] withdrawn)
    {
        if (withdrawn.Length == 0) return;
        foreach (var consumer in consumers)
        {
            if (consumer.Library is { Closing: true }) continue;
            var retained = consumer.ResolvedDependencies;
            int before = retained.Count;
            retained.ExceptWith(withdrawn);
            if (retained.Count != before)
                retained.IntersectWith(LibraryDependencies(consumer.Manifest, retained));
        }
    }

    private ModOperationResult? UnloadLibraryByRequest(string id)
    {
        if (Find(id) is not { } provider) return null;
        var dependents = Dependents(id);
        if (provider.Library is null && dependents.All(mod => mod.Library is null)) return null;
        var required = dependents.Where(m => m.Library is null || m.Manifest.Dependencies.Any(d => d.Id == id && !d.Optional))
            .Select(m => m.Id).Order(StringComparer.Ordinal).ToArray();
        if (required.Length > 0)
            return new(false, $"Cannot unload {id}. Required by {string.Join(", ", required)}. Remove the consumers first or install a compatible adapter.", []);
        // No CLR references in portable consumers. Closing the provider detaches their rights and
        // subscriptions. Their base functionality stays active until an explicit reactivation.
        DropLibraryDependencies(dependents, [id]);
        if (RecordById(id) is { } record) record.UnloadedPackageHash = provider.PackageHash;
        UnloadOne(provider, ModState.Unloaded, "unloaded by request");
        UnloadCaches.Clear(_host.Log);
        PublishSnapshot();
        PublishContentSources();
        return new(true, $"unloaded {id}", [id]);
    }
}
