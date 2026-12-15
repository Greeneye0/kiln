// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class StallMod : Mod
{
    private LibraryBinding<uint, string> _signs;

    public override void OnLoad()
    {
        _signs = Context.Libraries.Bind(Signs.Api.Amount);
        Context.Libraries.Provide(Stall.Api.Display, Display);
    }

    private LibraryAnswer<string> Display(uint price)
    {
        var label = _signs.TryCall(Context.Libraries.World, price);
        return label.Succeeded ? LibraryAnswer<string>.Accept($"{label.Value} gold") : LibraryAnswer<string>.Reject();
    }
}
