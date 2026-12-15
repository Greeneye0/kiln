// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class DungeonMod : Mod
{
    public override void OnLoad() => Context.Libraries.Subscribe(Travel.Api.Board, Vote);

    private static LibraryVote Vote(string passenger) => passenger switch
    {
        "delver" => LibraryVote.Deny,   // This passenger is still in the dungeon.
        "guest" => LibraryVote.Allow,  // The ferry operator can still say no.
        _ => LibraryVote.Pass,
    };
}
