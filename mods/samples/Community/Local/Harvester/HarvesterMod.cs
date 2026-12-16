// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class HarvesterMod : Mod
{
    private LibraryBinding<uint, uint> _harvest;
    private (LibraryStatus Status, LibraryOutcome Outcome, uint Fruit)? _last;

    public override void OnLoad()
    {
        _harvest = Context.Libraries.Bind(Orchard.Api.Harvest);
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        var result = _harvest.TryCall(Context.Libraries.World, 10u);
        var current = (result.Status, result.Outcome, result.Succeeded ? result.Value : 0u);
        if (_last == current) return;
        _last = current;
        Log.Info(result.Succeeded
            ? $"Harvester yield = {result.Value} fruit"
            : $"Harvester cannot harvest. {result.Reason} {result.Remedy}");
    }
}
