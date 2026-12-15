// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class WickMod : Mod
{
    public override void OnLoad() => Context.Libraries.Provide(Wick.Api.Duration, Duration);

    private LibraryAnswer<int> Duration(int portions)
    {
        if (portions is < 1 or > 90) return LibraryAnswer<int>.Reject();
        var seconds = portions * 5;
        Log.Info($"Wick received {portions} from {Context.Libraries.Caller}");
        Context.Libraries.Post(Context.Libraries.World, _ => Log.Info($"Wick confirmed {seconds} seconds"));
        return LibraryAnswer<int>.Accept(seconds);
    }
}
