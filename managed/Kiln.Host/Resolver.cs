// SPDX-License-Identifier: MIT
// Decides which mods load and in which order (Forge: ModSorter + dependency checks). Pure: no I/O, no loading.
namespace Kiln.Host;

/// <summary>A mod folder found in <c>kiln/mods</c>: its manifest, or why the manifest could not be read.</summary>
internal sealed class ModCandidate
{
    public required string Directory { get; init; }
    public Manifest? Manifest { get; init; }
    public ModPackage? Package { get; init; }
    public LibraryImage? LibraryImage { get; init; }
    // The offline checker keeps metadata without retaining every DLL in the selection.
    public Version? RequiredBlocks { get; init; }
    public Version? RequiredHooks { get; init; }
    public string? LibraryDigest { get; init; }
    public string? Error { get; init; }
    internal bool ArchiveError { get; init; }
    public string Folder => System.IO.Path.GetFileName(Directory.TrimEnd('/', '\\'));
    public string Id => Manifest?.Id ?? Folder;

    public static ModCandidate Read(string directory) => Read(directory, null);

    /// <param name="taken">The package as an earlier look of this same step read it (ModManager.ReadPackagesOnce): the file
    /// is not opened again.</param>
    internal static ModCandidate Read(string directory, ModPackage? previous, bool allowTestProvider = false, ModPackage? taken = null, string? receipt = null, bool retry = true)
    {
        var reading = !System.IO.Directory.Exists(directory) && ModPackage.IsPackage(directory);
        try
        {
            var package = reading ? taken ?? ModPackage.Read(directory, previous, receipt) : null;
            var json = package is null ? File.ReadAllText(Path.Combine(directory, Manifest.FileName)) : package.ReadText(Manifest.FileName);
            reading = false;
            var manifest = Manifest.Parse(json);
            var image = manifest.Libraries is null ? null : package is null
                ? LibraryImage.FromDirectory(manifest, directory, allowTestProvider)
                : LibraryImage.Read(manifest, package.Names, package.ReadBytes, package.Open);
            var digest = image is null ? null : package?.Hash ?? Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))) + "/" + image.Hash
                + (image.Functions is { } map ? "/" + map.Digest : "")
                + (image.Registries.Count == 0 ? "" : "/" + string.Join("/", image.Registries
                    .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value)));
            return new ModCandidate { Directory = directory, Package = package, Manifest = manifest, LibraryImage = image,
                LibraryDigest = digest };
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (reading && retry && taken == null && PackageInput.WasChanged(e))
            {
                var fresh = Read(directory, null, allowTestProvider, retry: false);
                if (!fresh.ArchiveError) return fresh;
                return new ModCandidate { Directory = directory, Error = PackageInput.ChangedMessage, ArchiveError = true };
            }
            return new ModCandidate { Directory = directory, Error = e.Message, ArchiveError = reading };
        }
        catch (InvalidOperationException e)
        {
            // A string the JSON parser accepted and the decoder refuses (an escape that is half a surrogate pair): one
            // mod's bad manifest is that mod's error, never the end of the scan of all mods.
            return new ModCandidate { Directory = directory, Error = $"kiln.mod.json holds a string that is not text: {e.Message}" };
        }
    }

    public override string ToString() => Manifest is { } m ? $"{m.Id} {m.Version}" : $"folder {Folder}";

    /// <summary>A <c>.kiln</c>'s id and version as the loader reads them (<see cref="Kiln.ModPackageReader"/>).</summary>
    internal static (string Id, string Version) ReadPackageManifest(string path)
    {
        var c = Read(path);
        if (c.Package is null || c.Manifest is not { } m) throw new InvalidDataException(c.Error ?? $"{System.IO.Path.GetFileName(path)} is not a .kiln file");
        return (m.Id, m.Version);
    }
}

/// <summary>What the resolver checks against.</summary>
/// <param name="Loaded">Mods already running (a runtime load or reload resolves against them; they are not reordered).</param>
internal sealed record ResolveEnvironment(
    SemVersion KilnVersion, SemVersion ApiVersion, ManifestSide Side, Func<string, bool> HasFeature,
    IReadOnlyDictionary<string, Manifest> Loaded)
{
    public static readonly IReadOnlyDictionary<string, Manifest> NoneLoaded = new Dictionary<string, Manifest>();

    /// <summary>A client that hosts a world right now: its server world runs here, so <c>side: "server"</c> mods load
    /// too (docs/kiln/client.md, "Mods and sides"). Off by default (the launcher's Rust port and the parity fixtures
    /// resolve the menu state).</summary>
    public bool Hosting { get; init; }
    public bool ShareHostedSources { get; init; }
    public LibraryTarget? Libraries { get; init; }
    // The content service needs the file index before it can stage a schema.
    // This phase never constructs a mod or produces a callable grant.
    internal bool SelectingLibraryFiles { get; init; }

    /// <summary>The capability registry (<see cref="Kiln.Capabilities.Get"/> in the game): a manifest's <c>features</c>
    /// are checked against it and a refusal carries the row's reason; a session row cannot be required. Null: only
    /// <see cref="HasFeature"/> is asked, with the text the launcher's Rust port and the parity fixtures pin.</summary>
    public Func<string, Capability>? Capability { get; init; }
}

internal sealed record Rejection(ModCandidate Candidate, ModState State, string Reason)
{
    // Keep the actual edge selected by the fixpoint, separate from human-readable
    // rejection text (which can contain a folder name or a provider message).
    internal string? BlockedBy { get; init; }
}

internal sealed class ResolveResult
{
    /// <summary>Mods to load, dependencies first.</summary>
    public List<ModCandidate> Order { get; } = [];

    /// <summary>Mods that will not load (<see cref="ModState.Failed"/> or <see cref="ModState.Skipped"/>) and why.</summary>
    public List<Rejection> Rejected { get; } = [];
    public List<(ModCandidate Consumer, string Id, string Reason)> OptionalLibraries { get; } = [];
}

internal static class Resolver
{
    public static bool SideMatches(ManifestSide mod, ManifestSide current) => mod == ManifestSide.Both || mod == current;

    /// <summary>Side check with a hosting client: server mods match too.</summary>
    public static bool SideMatches(ManifestSide mod, ResolveEnvironment env) =>
        SideMatches(mod, env.Side) || (env.Hosting && env.Side == ManifestSide.Client && mod == ManifestSide.Server);

    public static ResolveResult Resolve(IReadOnlyList<ModCandidate> candidates, ResolveEnvironment env)
    {
        if (candidates.Count == 0) return new();
        if (!env.ShareHostedSources || env.Side != ManifestSide.Client ||
            !candidates.Where(c => c.Manifest is not null).GroupBy(c => c.Id, StringComparer.Ordinal).Any(g => g.Skip(1).Any()))
            return ResolveOnce(candidates, env, null);

        // Boot, collectors and registries have one process-wide owner. Never let a server source
        // replace a different client's source behind those readers. Preserve ordinary duplicate
        // precedence when the same candidate survives. Re-run the normal dependency fixpoint.
        var split = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var menu = ResolveOnce(candidates, env with { Hosting = false }, split);
            var world = ResolveOnce(candidates, env with { Hosting = true }, split);
            var selected = menu.Order.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var before = split.Count;
            foreach (var c in world.Order)
                if (selected.TryGetValue(c.Id, out var other) && other != c)
                    split.Add(c.Id);
            if (split.Count == before) return env.Hosting ? world : menu;
        }
    }

    private static ResolveResult ResolveOnce(IReadOnlyList<ModCandidate> candidates, ResolveEnvironment env,
        IReadOnlySet<string>? split)
    {
        var result = new ResolveResult();
        var active = new Dictionary<string, ModCandidate>(StringComparer.Ordinal);
        var rejected = new Dictionary<string, Rejection>(StringComparer.Ordinal);
        void Reject(ModCandidate c, ModState state, string reason, string? blockedBy = null)
        {
            var r = new Rejection(c, state, reason) { BlockedBy = blockedBy };
            result.Rejected.Add(r);
            rejected.TryAdd(c.Id, r);
        }

        // 1. per-mod checks: manifest, duplicates, side, API, features
        foreach (var c in candidates)
        {
            if (c.Manifest is not { } m)
            {
                Reject(c, ModState.Failed, OwnRefusal(c, env)!);
                continue;
            }
            if (split?.Contains(m.Id) == true)
            {
                Reject(c, ModState.Failed, $"duplicate mod id '{m.Id}': client and hosted server select different sources. Keep one compatible copy for this process.");
                continue;
            }
            if (active.TryGetValue(m.Id, out var first))
            {
                Reject(c, ModState.Failed, $"duplicate mod id '{m.Id}' (also in folder {first.Folder}); only the first loads");
                continue;
            }
            if (env.Loaded.ContainsKey(m.Id))
            {
                Reject(c, ModState.Failed, $"mod {m.Id} is already loaded");
                continue;
            }
            if (!SideMatches(m.Side, env))
            {
                Reject(c, ModState.Skipped, $"side '{Lower(m.Side)}': not loaded on a {(env.Side == ManifestSide.Client ? "client" : "server")}");
                continue;
            }
            if (OwnRefusal(c, env) is { } refusal)
            {
                Reject(c, ModState.Failed, refusal);
                continue;
            }
            active[m.Id] = c;
        }

        if (env.Libraries is not null && env.Loaded.Count != 0)
        {
            // Reject after duplicate selection, before the dependency fixpoint.
            // A later copy must not become the winner when the first conflicts.
            foreach (var c in active.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToArray())
                if (RunningLibraryConflict(c.Manifest!, env.Loaded) is { } conflict)
                {
                    active.Remove(c.Id);
                    Reject(c, ModState.Failed, conflict);
                }
        }

        while (true)
        {
            // 2. dependencies and incompatibilities, to a fixpoint (a failure can break a dependent)
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var c in active.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray())
                {
                    var reason = CheckDependencies(c.Manifest!, active, rejected, env, out var blockedBy);
                    if (reason is null) continue;
                    active.Remove(c.Id);
                    Reject(c, ModState.Failed, reason, blockedBy);
                    changed = true;
                }
            }

            // 3. order (Kahn, ties by id); what is left sits in or behind a cycle
            var edges = Edges(active);
            var order = TopologicalOrder(active, edges, out var leftover);
            if (leftover.Count == 0)
            {
                result.Order.AddRange(order.Select(id => active[id]));
                foreach (var c in result.Order)
                    if (c.Manifest!.Libraries is { } libraries)
                        foreach (var use in libraries.Uses.Values.Where(u => u.Optional))
                            if (use.Mismatch(c.Manifest, active.GetValueOrDefault(use.Owner)?.Manifest ?? env.Loaded.GetValueOrDefault(use.Owner)) is { } reason)
                                result.OptionalLibraries.Add((c, use.Id, reason));
                return result;
            }
            var cycles = Cycles(leftover, edges);
            if (cycles.Count == 0)  // cannot happen; never loop forever
                cycles = [leftover.Order(StringComparer.Ordinal).ToList()];
            foreach (var cycle in cycles)
            {
                var text = string.Join(" -> ", cycle.Append(cycle[0]));
                foreach (var id in cycle.Distinct())
                {
                    if (!active.Remove(id, out var c)) continue;
                    Reject(c, ModState.Failed, $"dependency cycle: {text} (each must load after the next)");
                }
            }
        }
    }

    // On an incremental load the existing mods are absent from the dependency
    // fixpoint. Preserve their accepted package ranges and hard exclusions.
    // A missing optional member is a separate, non-fatal binding diagnostic.
    private static string? RunningLibraryConflict(Manifest candidate, IReadOnlyDictionary<string, Manifest> loaded)
    {
        List<string>? issues = null;
        foreach (var running in loaded.Values)
        {
            if (running.Libraries is null && candidate.Libraries is null) continue;
            foreach (var edge in running.Dependencies)
                if (edge.Id == candidate.Id && !edge.Range.Satisfies(candidate.ParsedVersion))
                    (issues ??= []).Add($"{running.Id} {running.Version} needs {edge.Id} {edge.RangeText}");
            foreach (var edge in running.Incompatible)
                if (edge.Id == candidate.Id && edge.Range.Satisfies(candidate.ParsedVersion))
                    (issues ??= []).Add($"{running.Id} {running.Version} is incompatible with {edge.Id} {edge.RangeText}");
        }
        if (issues is null) return null;
        issues.Sort(StringComparer.Ordinal);
        return $"Cannot add {candidate.Id} {candidate.Version}. {string.Join(". ", issues)}. Choose a compatible package or unload the affected mods.";
    }

    // Check the full visible closure, including already loaded dependencies. Legacy-only imports retain
    // their existing resolution. An opt-in importer can never depend on which conflicting export wins.
    private static string? AmbiguousExport(Manifest root, Dictionary<string, ModCandidate> active, ResolveEnvironment env)
    {
        var seen = new SortedDictionary<string, Manifest>(StringComparer.Ordinal) { [root.Id] = root };
        var pending = new Queue<Manifest>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var next))
            foreach (var edge in next.Dependencies)
                if ((active.GetValueOrDefault(edge.Id)?.Manifest ?? env.Loaded.GetValueOrDefault(edge.Id)) is { } dep
                    && seen.TryAdd(dep.Id, dep)) pending.Enqueue(dep);

        var exports = new Dictionary<string, Manifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in seen.Values)
        {
            var files = owner == root && owner.HasCode ? owner.Exports.Append(owner.EntryAssembly) : owner.Exports;
            foreach (var file in files)
                if (!exports.TryAdd(file, owner) && exports[file] is { } other && other != owner)
                    return $"AmbiguousExport: {root.Id} {root.Version} sees {file} from {other.Id} {other.Version} and {owner.Id} {owner.Version}. Remove the duplicate or use a separate adapter.";
        }
        return null;
    }

    private static string Lower(ManifestSide s) => s.ToString().ToLowerInvariant();

    /// <summary>Why <paramref name="c"/> cannot load whatever else is installed: its manifest does not read, or this runtime's API,
    /// libraries or capabilities are not what it needs. Null: nothing of its own stops it. A reload asks this before the running
    /// version unloads (ModManager.NewLoadRefusal), so both give the same answer in the same words.</summary>
    internal static string? OwnRefusal(ModCandidate c, ResolveEnvironment env)
    {
        if (c.Manifest is not { } m) return c.Error ?? "unreadable manifest";
        if (!ApiRequirement.Admits(m, env.ApiVersion))
            return $"needs Kiln API {m.ApiVersion}; this Kiln provides API {env.ApiVersion}{ApiRequirement.Advice(m, env.ApiVersion, ApiRequirement.LastZeroApi)}";
        if ((LibraryTarget.Refusal(m, env.ApiVersion, env.Libraries, env.SelectingLibraryFiles, env.Side) ??
            LibraryTarget.BlockRefusal(c.LibraryImage?.BlocksVersion ?? c.RequiredBlocks, env.Libraries) ??
            LibraryTarget.HooksRefusal(c.LibraryImage?.HooksVersion ?? c.RequiredHooks, env.Libraries)) is { } refusal) return refusal;
        if (env.Capability is { } capability) return FeatureProblems(m, capability);
        var missing = m.Features.Where(f => !env.HasFeature(f)).ToArray();
        return missing.Length == 0 ? null
            : $"needs feature{(missing.Length > 1 ? "s" : "")} {string.Join(", ", missing)}, unavailable on this game build";
    }

    /// <summary>The manifest's <c>"kiln"</c> dependency when this Kiln is outside its range, else null. The other dependencies are
    /// mods, which can still come and go; this one is fixed for the process.</summary>
    internal static string? KilnRefusal(Manifest m, ResolveEnvironment env) =>
        m.Dependencies.FirstOrDefault(d => d.Id == Manifest.KilnId) is { } kiln ? KilnProblem(kiln, env) : null;

    private static string? KilnProblem(ManifestDependency d, ResolveEnvironment env) =>
        d.Range.SatisfiesKiln(env.KilnVersion) ? null : $"needs Kiln {d.RangeText}; this is Kiln {env.KilnVersion}";

    /// <summary>Each of the manifest's <c>features</c> that the registry says is off, or that depends on the session,
    /// in manifest order and joined with "; "; null when all of them are fixed and available.</summary>
    private static string? FeatureProblems(Manifest m, Func<string, Capability> capability)
    {
        List<string>? problems = null;
        foreach (var f in m.Features)
        {
            var row = capability(f);
            string? problem = null;
            if (row.Reason == CapabilityReason.Unknown && !f.StartsWith("kiln.", StringComparison.Ordinal) &&
                f.IndexOf('.') is var dot && dot > 0 && dot < f.Length - 1)
                problem = $"needs feature {f}, unavailable: no capability of this name is registered [unknown]; " +
                          "for a managed <service>.<thing> row, the service registers it only after manifests are checked. " +
                          $"Check Capabilities.Is(\"{f}\") at run time instead";
            else if (row.State == CapabilityState.Unavailable)
                problem = row.ReasonText is { Length: > 0 } text
                    ? $"needs feature {f}, unavailable: {text} [{Kiln.Capabilities.CodeName(row.Reason)}]"
                    : $"needs feature {f}, unavailable [{Kiln.Capabilities.CodeName(row.Reason)}]";
            else if (row.SessionDependent || row.State == CapabilityState.Pending)
                problem = $"requires {f}, which depends on the session ({Kiln.Capabilities.StateName(row.State)}" +
                          (row.ReasonText is { Length: > 0 } t ? ": " + t : "") +
                          $"); a manifest may only require capabilities that are fixed at boot. Check Capabilities.Is(\"{f}\") at run time instead";
            if (problem is not null) (problems ??= []).Add(problem);
        }
        return problems is null ? null : string.Join("; ", problems);
    }

    private static string? CheckDependencies(Manifest m, Dictionary<string, ModCandidate> active,
        Dictionary<string, Rejection> rejected, ResolveEnvironment env, out string? blockedBy)
    {
        blockedBy = null;
        // Library authors can fix all incompatible imports in one edit. Keep
        // ordinary manifests' first-error behavior and wording unchanged.
        List<(string? Dependency, string Text)>? failures = null;
        foreach (var d in m.Dependencies)
        {
            string problem;
            if (d.Id == Manifest.KilnId)
            {
                if (KilnProblem(d, env) is not { } kiln) continue;
                problem = kiln;
            }
            else if ((active.GetValueOrDefault(d.Id)?.Manifest ?? env.Loaded.GetValueOrDefault(d.Id)) is { } provider)
            {
                if (d.Range.Satisfies(provider.ParsedVersion)) continue;
                problem = $"needs {d.Id} {d.RangeText}, found {provider.Id} {provider.Version}" +
                    (d.Optional ? " (an optional dependency must match when present)" : "");
            }
            else
            {
                if (d.Optional) continue;
                // Retain each direct edge. Copying every dependency's entire
                // explanation here would multiply the text across diamonds.
                if (rejected.TryGetValue(d.Id, out var r))
                {
                    var state = r.State == ModState.Skipped ? "skipped" : "failed";
                    problem = m.Libraries is null
                        ? $"dependency {d.Id} {d.RangeText} did not load ({state}: {r.Reason})"
                        : $"needs {d.Id} {d.RangeText}. Check the load report for {d.Id} ({state}).";
                }
                else problem = $"missing dependency {d.Id} {d.RangeText}";
            }
            var dependency = d.Id == Manifest.KilnId ? null : d.Id;
            if (m.Libraries is null)
            {
                blockedBy = dependency;
                return problem;
            }
            (failures ??= []).Add((dependency, $"{m.Id} {m.Version} {problem}"));
        }
        foreach (var x in m.Incompatible)
        {
            var other = active.TryGetValue(x.Id, out var c) ? c.Manifest : env.Loaded.GetValueOrDefault(x.Id);
            if (other is null || !x.Range.Satisfies(other.ParsedVersion)) continue;
            if (m.Libraries is null) return $"incompatible with {other.Id} {other.Version} (declared in its incompatible list)";
            (failures ??= []).Add((null, $"{m.Id} {m.Version} is incompatible with {other.Id} {x.RangeText}, found {other.Version}"));
        }
        if (m.Libraries is { } libraries)
        {
            if (AmbiguousExport(m, active, env) is { } conflict) (failures ??= []).Add((null, conflict));
            foreach (var use in libraries.Uses.Values)
            {
                if (use.Optional) continue;
                var provider = active.GetValueOrDefault(use.Owner)?.Manifest ?? env.Loaded.GetValueOrDefault(use.Owner);
                if (provider is not null && use.Mismatch(m, provider) is { } reason)
                    (failures ??= []).Add((use.Owner, reason));
            }
        }
        if (failures is null) return null;
        // The state report follows one actual edge. Choose it independently
        // of manifest order, including when the failed edge is a contract.
        var ordered = failures.OrderBy(f => f.Dependency, StringComparer.Ordinal)
            .ThenBy(f => f.Text, StringComparer.Ordinal).ToArray();
        blockedBy = ordered.FirstOrDefault(f => f.Dependency is not null).Dependency;
        return string.Join(" | ", ordered.Select(f => f.Text));
    }

    /// <summary>before → after edges among the active mods: dependencies (required and optional), loadAfter, loadBefore.</summary>
    private static Dictionary<string, SortedSet<string>> Edges(Dictionary<string, ModCandidate> active)
    {
        var edges = active.Keys.ToDictionary(k => k, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (id, c) in active)
        {
            var m = c.Manifest!;
            foreach (var d in m.Dependencies)
                if (active.ContainsKey(d.Id))
                    edges[d.Id].Add(id);
            foreach (var x in m.LoadAfter)
                if (active.ContainsKey(x))
                    edges[x].Add(id);
            foreach (var x in m.LoadBefore)
                if (active.ContainsKey(x))
                    edges[id].Add(x);
        }
        return edges;
    }

    private static List<string> TopologicalOrder(Dictionary<string, ModCandidate> active,
        Dictionary<string, SortedSet<string>> edges, out HashSet<string> leftover)
    {
        var indegree = active.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        foreach (var targets in edges.Values)
            foreach (var t in targets)
                indegree[t]++;
        var ready = new SortedSet<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key), StringComparer.Ordinal);
        var order = new List<string>();
        while (ready.Count > 0)
        {
            var next = ready.Min!;
            ready.Remove(next);
            order.Add(next);
            foreach (var t in edges[next])
                if (--indegree[t] == 0)
                    ready.Add(t);
        }
        leftover = new HashSet<string>(indegree.Where(kv => kv.Value > 0).Select(kv => kv.Key), StringComparer.Ordinal);
        return order;
    }

    /// <summary>Strongly connected components with a cycle, each as a cycle path in "must load after" direction.</summary>
    private static List<List<string>> Cycles(HashSet<string> nodes, Dictionary<string, SortedSet<string>> edges)
    {
        // dependsOn[a] = {b | b must load before a}, restricted to the leftover nodes
        var dependsOn = nodes.ToDictionary(n => n, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (from, targets) in edges)
        {
            if (!nodes.Contains(from)) continue;
            foreach (var to in targets)
                if (nodes.Contains(to))
                    dependsOn[to].Add(from);
        }
        var cycles = new List<List<string>>();
        foreach (var scc in StronglyConnected(dependsOn))
        {
            var start = scc.Min(StringComparer.Ordinal)!;
            if (scc.Count == 1 && !dependsOn[start].Contains(start)) continue;
            cycles.Add(ShortestCycle(start, dependsOn, scc));
        }
        return cycles;
    }

    private static List<string> ShortestCycle(string start, Dictionary<string, SortedSet<string>> next, HashSet<string> within)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var n in next[start].Where(within.Contains))
        {
            if (n == start) return [start];
            if (parent.TryAdd(n, start)) queue.Enqueue(n);
        }
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var n in next[cur].Where(within.Contains))
            {
                if (n == start)
                {
                    var path = new List<string> { cur };
                    for (var p = cur; parent[p] != start; p = parent[p]) path.Add(parent[p]);
                    path.Add(start);
                    path.Reverse();
                    return path;
                }
                if (parent.TryAdd(n, cur)) queue.Enqueue(n);
            }
        }
        return within.Order(StringComparer.Ordinal).ToList();
    }

    private static List<HashSet<string>> StronglyConnected(Dictionary<string, SortedSet<string>> graph)
    {
        // Tarjan, iterative enough for mod counts (recursion depth = longest chain)
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var result = new List<HashSet<string>>();
        var counter = 0;
        void Visit(string v)
        {
            index[v] = low[v] = counter++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in graph[v])
            {
                if (!index.ContainsKey(w))
                {
                    Visit(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w)) low[v] = Math.Min(low[v], index[w]);
            }
            if (low[v] != index[v]) return;
            var scc = new HashSet<string>(StringComparer.Ordinal);
            string x;
            do
            {
                x = stack.Pop();
                onStack.Remove(x);
                scc.Add(x);
            } while (x != v);
            result.Add(scc);
        }
        foreach (var v in graph.Keys.Order(StringComparer.Ordinal))
            if (!index.ContainsKey(v))
                Visit(v);
        return result;
    }
}
