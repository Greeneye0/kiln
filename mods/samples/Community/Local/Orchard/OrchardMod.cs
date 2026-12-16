// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class OrchardMod : Mod
{
    private LibraryGameSource<uint, uint> _harvest;
    private (LibraryStatus Status, LibraryOutcome Outcome, uint Fruit)? _lastDispatch;
    private readonly Dictionary<string, (uint Trees, uint Fruit)> _lastOriginal = new(StringComparer.Ordinal);

    public override void OnLoad()
    {
        _harvest = Context.Libraries.Define(Orchard.Api.Harvest, HarvestOriginal);
        Context.Tick.Pre += OnTick;
    }

    private LibraryAnswer<uint> HarvestOriginal(uint trees)
    {
        if (trees > 1000u) return LibraryAnswer<uint>.Reject();
        var yielded = trees * 2u;
        var origin = Context.Libraries.Origin ?? "unknown";
        var current = (trees, yielded);
        if (!_lastOriginal.TryGetValue(origin, out var previous) || previous != current)
        {
            _lastOriginal[origin] = current;
            Log.Info($"Orchard original {origin}: {trees} trees -> {yielded} fruit");
        }
        return LibraryAnswer<uint>.Accept(yielded);
    }

    private void OnTick(in TickInfo tick)
    {
        // Route the provider's own scheduled grove harvest through the shared hook chain.
        var result = _harvest.Dispatch(Context.Libraries.World, 3u);
        var current = (result.Status, result.Outcome, result.Succeeded ? result.Value : 0u);
        if (_lastDispatch == current) return;
        _lastDispatch = current;
        Log.Info(result.Succeeded
            ? $"Orchard dispatch = {result.Value} fruit"
            : $"Orchard cannot dispatch. {result.Reason} {result.Remedy}");
    }
}
