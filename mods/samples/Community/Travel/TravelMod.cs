// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class TravelMod : Mod
{
    private LibraryDecisionSource<string> _board;
    private LibraryNoticeSource<string> _arrived;
    private LibraryWorld _started;

    public override void OnLoad()
    {
        _board = Context.Libraries.Define(Travel.Api.Board);
        _arrived = Context.Libraries.Define(Travel.Api.Arrived);
        Context.Libraries.Provide(Travel.Api.CanBoard, CanBoard);
        Context.Libraries.Provide(Travel.Api.MountPrerequisites, MountPrerequisites);
        Context.Tick.Pre += StartFixtureTrips;
    }

    // These are two individual capabilities. Even two positive answers do not grant a ride.
    private static LibraryAnswer<(bool root, bool ground)> MountPrerequisites(string route) =>
        route == "travel:coach"
            ? LibraryAnswer<(bool, bool)>.Accept((Capabilities.Is("attachments.root"), Capabilities.Is("creature_control.ground")))
            : LibraryAnswer<(bool, bool)>.Reject();

    private LibraryAnswer<bool> CanBoard(string player) =>
        Eligible(player) is { } allowed ? LibraryAnswer<bool>.Accept(allowed) : LibraryAnswer<bool>.Reject();

    private bool? Eligible(string player)
    {
        var decision = _board.Decide(Context.Libraries.World, player);
        if (!decision.Succeeded) return null;
        // Even a decisive allow cannot waive the operator's own check.
        return player != "guest" && decision.Value;
    }

    // The fixture's ferry takes one turn. Checking a price or eligibility never starts it.
    private void StartFixtureTrips(in TickInfo tick)
    {
        var world = Context.Libraries.World;
        if (world.Status != LibraryStatus.Success || _started.Equals(world)) return;
        _started = world;
        Depart("sailor", "travel:harbor");
        Depart("delver", "travel:cavern");
        Depart("guest", "travel:guest");

        void Depart(string passenger, string destination)
        {
            if (Eligible(passenger) != true) return;
            var posted = Context.Libraries.Post(world, then =>
            {
                // Only the simulated completion in this world publishes a final observation.
                var sent = _arrived.Publish(then, destination);
                if (sent != LibraryStatus.Success) Log.Info($"Ferry notice unavailable. {sent}");
            });
            if (posted != LibraryStatus.Success) Log.Info($"Ferry unavailable. {posted}");
        }
    }
}
