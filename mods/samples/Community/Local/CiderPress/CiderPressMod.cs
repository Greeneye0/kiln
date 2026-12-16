// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class CiderPressMod : Mod
{
    private readonly Dictionary<string, (uint Input, uint Boosted)> _lastPress = new(StringComparer.Ordinal);

    public override void OnLoad()
    {
        Context.Libraries.Override(Orchard.Api.Harvest, PressHarvest);
    }

    private LibraryAnswer<uint> PressHarvest(uint trees, LibraryOriginal<uint, uint> original)
    {
        if (trees > 500u) return LibraryAnswer<uint>.Reject();
        var boosted = trees * 2u;
        var origin = Context.Libraries.Origin ?? "unknown";
        var current = (trees, boosted);
        if (!_lastPress.TryGetValue(origin, out var previous) || previous != current)
        {
            _lastPress[origin] = current;
            Log.Info($"CiderPress override {origin}: {trees} -> {boosted} trees");
        }
        return original.Invoke(boosted);
    }
}
