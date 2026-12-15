// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class MintShopMod : Mod
{
    private LibraryBinding<(string currency, long amount), long> _quote;
    private string? _last;

    public override void OnLoad()
    {
        _quote = Context.Libraries.Bind(Mint.Api.Quote);
        Context.Tick.Pre += Quote;
    }

    private void Quote(in TickInfo tick)
    {
        var result = _quote.TryCall(Context.Libraries.World, ("amber:coin", 30L));
        var message = result.Succeeded ? $"Mint Shop estimated {result.Value} gold for 30 amber coins" :
            $"Mint Shop {result.Status}. {result.Remedy}";
        if (_last == message) return;
        _last = message;
        Log.Info(message);
    }
}
