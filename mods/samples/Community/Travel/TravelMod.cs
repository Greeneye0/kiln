// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class TravelMod : Mod
{
    private LibraryDecisionSource<string> _board;
    private LibraryNoticeSource<string> _arrived;

    public override void OnLoad()
    {
        _board = Context.Libraries.Define(Travel.Api.Board);
        _arrived = Context.Libraries.Define(Travel.Api.Arrived);
        Context.Libraries.Provide(Travel.Api.CanBoard, CanBoard);
    }

    private LibraryAnswer<bool> CanBoard(string player)
    {
        var decision = _board.Decide(Context.Libraries.World, player);
        // A vote cannot waive the operator's own final check.
        return LibraryAnswer<bool>.Accept(decision.Succeeded && decision.Value && player != "guest");
    }

    // A provider would publish this only after independently confirming a completed journey.
    internal LibraryStatus ConfirmArrival(string destination) =>
        _arrived.Publish(Context.Libraries.World, destination);
}
