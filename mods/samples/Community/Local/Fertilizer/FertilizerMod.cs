// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class FertilizerMod : Mod
{
    private readonly Dictionary<string, (uint Trees, uint Fruit)> _lastAfter = new(StringComparer.Ordinal);

    public override void OnLoad()
    {
        // Higher Before priority runs first; After runs in reverse order (LIFO), after Tally's priority 0 After.
        Context.Libraries.Before(Orchard.Api.Harvest, BoostTrees, priority: 10);
        Context.Libraries.After(Orchard.Api.Harvest, RecordAfter, priority: 10);
    }

    private static LibraryGameChange<uint, uint> BoostTrees(uint trees) =>
        trees > 0u && trees <= 998u
            ? LibraryGameChange<uint, uint>.Edit(trees + 2u)
            : LibraryGameChange<uint, uint>.Pass();

    private void RecordAfter(uint trees, uint fruit)
    {
        var origin = Context.Libraries.Origin ?? "unknown";
        var current = (trees, fruit);
        if (_lastAfter.TryGetValue(origin, out var previous) && previous == current) return;
        _lastAfter[origin] = current;
        Log.Info($"Fertilizer after {origin}: {trees} trees -> {fruit} fruit");
    }
}
