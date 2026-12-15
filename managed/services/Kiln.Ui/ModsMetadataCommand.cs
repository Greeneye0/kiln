// SPDX-License-Identifier: MIT
namespace Kiln;

internal sealed partial class PageMods
{
    internal static async Task<MetadataRefreshResult> RefreshMetadata(string? id)
    {
        var snapshot = await ModCatalog.ForMetadataRefresh().ConfigureAwait(false);
        return await About.RefreshForCommand(snapshot.Mods, id).ConfigureAwait(false);
    }
}

internal sealed partial class ModAboutCache
{
    // The host admits one command at a time. A page refresh can share this read, including a reload that
    // invalidates one of the manifests while the command is in flight. Only RunWorker ever opens a manifest.
    private IReadOnlyList<Wanted> _commandReads = [];

    internal async Task<MetadataRefreshResult> RefreshForCommand(IReadOnlyList<CatalogMod> mods, string? id)
    {
        var result = new MetadataRefreshResult();
        var selected = mods.Where(m => id is null ? HasManifest(m.Engine) :
            string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (id is not null && selected.Length == 0) result.Missing.Add(id);
        // Different engines can use the same id. Never let the row order decide which one the caller meant.
        var duplicates = selected.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (id is not null && duplicates.Count > 0)
        {
            result.Failed.Add(new(id, "AmbiguousId"));
            return result;
        }
        // A folder and a package may even have the same engine and id. Give each outcome
        // its own label in catalog order, without exposing paths in the control reply.
        var repeated = selected.Where(m => duplicates.Contains(m.Id))
            .GroupBy(m => $"{m.Engine}:{m.Id}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).ToDictionary(g => g.Key, _ => 0, StringComparer.OrdinalIgnoreCase);
        string Label(CatalogMod m)
        {
            if (!duplicates.Contains(m.Id)) return m.Id;
            var key = $"{m.Engine}:{m.Id}";
            return repeated.ContainsKey(key) ? $"{key}#{++repeated[key]}" : key;
        }

        var requests = new List<Wanted>();
        var before = new List<(Wanted Mod, string Name, Entry? Old)>();
        Task worker;
        long generation;
        lock (_gate)
        {
            // Membership belongs to the full catalog, even for a request to refresh just one id.
            SetWanted(mods, readNew: false);
            foreach (var m in selected)
            {
                if (m.Missing || string.IsNullOrEmpty(m.Folder))
                {
                    result.Missing.Add(Label(m));
                    continue;
                }
                if (!HasManifest(m.Engine))
                {
                    result.Failed.Add(new(m.Id, "NoManifestFormat"));
                    continue;
                }
                var request = new Wanted(m.Engine, m.Folder, m.Id);
                before.Add((request, Label(m), _entries.GetValueOrDefault(request.Key)));
                requests.Add(request);
            }
            if (requests.Count == 0) return result;
            generation = ++_gen;
            if (id is null || _modGen.Count > 4096)
            {
                _modGen.Clear();
                _allGen = generation;
            }
            else _modGen[id] = generation;
            _commandReads = requests;
            worker = _worker ??= Task.Run(RunWorker);
        }

        await worker.ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var (mod, name, old) in before)
            {
                if (!_active.Contains(mod.Key)) result.Missing.Add(name);
                else if (!_entries.TryGetValue(mod.Key, out var next) || next.CheckedGen < generation || StaleLocked(mod))
                    result.Failed.Add(new(name, "Superseded"));
                else if (next.Failure?.Kind == ModAboutFailureKind.Missing || next.CheckedDigest == AbsentDigest)
                    result.Missing.Add(name);
                else if (next.Failure is { } failure) result.Failed.Add(new(name, failure.Kind.ToString()));
                // A name, version or icon declaration can change without changing the byline or description.
                else if (old is null || old.Failure is not null || old.CheckedDigest != next.CheckedDigest || old.About != next.About)
                    result.Changed.Add(name);
                else result.Unchanged.Add(name);
            }
        }
        return result;
    }
}
