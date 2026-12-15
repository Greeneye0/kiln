// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class ShopMod : Mod
{
    private LibraryBinding<(string currency, long amount), long> _quote;
    private (LibraryStatus Status, LibraryOutcome Outcome, long Price)? _last;

    public override void OnLoad()
    {
        _quote = Context.Libraries.Bind(Market.Api.Quote);
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        var result = _quote.TryCall(Context.Libraries.World, ("market:gold", 100L));
        var current = (result.Status, result.Outcome, result.Succeeded ? result.Value : 0L);
        if (_last == current) return;
        _last = current;
        Log.Info(result.Succeeded ? $"Shop quote = {result.Value} gold" : $"Shop cannot quote. {result.Reason} {result.Remedy}");
    }
}
