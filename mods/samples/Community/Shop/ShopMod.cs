// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class ShopMod : Mod
{
    private LibraryBinding<(string currency, long amount), long> _quote;
    private string? _last;

    public override void OnLoad()
    {
        _quote = Context.Libraries.Bind(Market.Api.Quote);
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        var result = _quote.TryCall(Context.Libraries.World, ("market:gold", 100L));
        var message = result.Succeeded ? $"Shop quote = {result.Value} gold" : $"Shop cannot quote. {result.Reason} {result.Remedy}";
        if (message == _last) return;
        _last = message;
        Log.Info(message);
    }
}
