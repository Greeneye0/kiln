// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class FirstQuoteMod : Mod
{
    private LibrarySubscription? _firstQuote;

    public override void OnLoad()
    {
        _firstQuote = Context.Libraries.Subscribe(Market.Api.Quoted, OnQuoted);
    }

    private void OnQuoted(long price)
    {
        Log.Info($"First quote = {price} gold");
        _firstQuote?.Dispose();
    }
}
