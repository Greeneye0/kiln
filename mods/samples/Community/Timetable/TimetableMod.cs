// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class TimetableMod : Mod
{
    private LibraryBinding<string, bool> _eligible;
    private LibraryBinding<string, (bool root, bool ground)> _support;
    private LibraryWorld _displayed;

    public override void OnLoad()
    {
        _eligible = Context.Libraries.Bind(Travel.Api.CanBoard);
        _support = Context.Libraries.Bind(Travel.Api.MountPrerequisites);
        Context.Libraries.Subscribe(Travel.Api.Arrived, ShowArrival);
        Context.Tick.Pre += ShowBoard;
    }

    private void ShowBoard(in TickInfo tick)
    {
        var world = Context.Libraries.World;
        if (world.Status != LibraryStatus.Success || _displayed.Equals(world)) return;
        _displayed = world;
        var ferry = _eligible.TryCall(world, "delver");
        var coach = _support.TryCall(world, "travel:coach");
        Log.Info(ferry.Succeeded ? $"Ferry board. Delver {(ferry.Value ? "eligible" : "denied")}" :
            $"Ferry board unavailable. {ferry.Reason}");
        Log.Info(coach.Succeeded ? $"Mount prerequisites. Root {coach.Value.root}, ground {coach.Value.ground}" :
            $"Mount prerequisites unavailable. {coach.Reason}");
    }

    private void ShowArrival(string destination)
    {
        Log.Info($"Ferry arrived at {destination}");
        // Optional local display. An ordinary client mod owns the overlay.
        // This has no network transport or game effect.
        Mods.Send("ferryboard", "timetable.arrived", destination);
    }
}
