// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class Pilot : Mod
{
    private LibraryBinding<string, bool> _available;
    private LibraryBinding<uint, uint> _gate;

    public override void OnLoad()
    {
        _available = Context.Libraries.Bind(Voyager.Api.Available);
        _gate = Context.Libraries.Bind(Voyager.Api.Gate);
        Context.Libraries.Observe(Voyager.Api.Depart, Arrived);
        Context.Tick.Pre += Inspect;
    }

    private void Arrived(uint destination) => Log.Info($"Pilot saw departure {destination}");

    private void Inspect(in TickInfo tick)
    {
        var world = Context.Libraries.World;
        if (world.Status != LibraryStatus.Success) return;
        var on = _available.TryCall(world, "fixture.ferry");
        var off = _available.TryCall(world, "no.such.feature");
        var gate = _gate.TryCall(world, 12);
        if (on.Succeeded && off.Succeeded && gate.Succeeded)
            Log.Info($"Pilot capabilities {on.Value}/{off.Value}, gate {gate.Value}");
    }
}
