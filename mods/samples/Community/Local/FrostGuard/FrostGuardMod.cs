// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class FrostGuardMod : Mod
{
    private readonly Dictionary<string, uint> _lastCancelled = new(StringComparer.Ordinal);

    public override void OnLoad()
    {
        // Priority 0 runs after Fertilizer's priority 10 edit, so FrostGuard inspects the edited tree count.
        Context.Libraries.Before(Orchard.Api.Harvest, GuardFrost, priority: 0);
    }

    private LibraryGameChange<uint, uint> GuardFrost(uint trees)
    {
        if (trees < 10u) return LibraryGameChange<uint, uint>.Pass();
        var origin = Context.Libraries.Origin ?? "unknown";
        if (!_lastCancelled.TryGetValue(origin, out var previous) || previous != trees)
        {
            _lastCancelled[origin] = trees;
            Log.Info($"FrostGuard cancelled {origin}: {trees} trees -> 0 fruit");
        }
        return LibraryGameChange<uint, uint>.Cancel(0u);
    }
}
