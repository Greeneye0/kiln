// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class ClockbookMod : Mod
{
    // TickInfo.Clock uses 60 units per second. Converting the supplied
    // reading does not require a game write or a server installation.
    public override void OnLoad() => Context.Libraries.Provide(Clockbook.Api.Seconds,
        static clock => LibraryAnswer<uint>.Accept(clock / 60));
}
