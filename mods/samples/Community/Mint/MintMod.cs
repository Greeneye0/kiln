// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class MintMod : Mod
{
    private LibraryBinding<(string currency, long amount), long> _market;

    public override void OnLoad()
    {
        _market = Context.Libraries.Bind(Market.Api.Quote);
        Context.Libraries.ProvideFromNumber(Mint.Api.Quote, Quote);
    }

    // Conversion happens before discounts. The pack supplies data, never code.
    private LibraryAnswer<long> Quote((string currency, long amount) request, int rate)
    {
        if (request.currency != "amber:coin" || request.amount > 1_000_000 / rate)
            return LibraryAnswer<long>.Reject();
        var world = Context.Libraries.World;
        var result = _market.TryCall(world, ("market:gold", checked(request.amount * rate)));
        if (!result.Succeeded) return LibraryAnswer<long>.Reject();
        Context.Libraries.Post(world, _ => Log.Info($"Mint quoted {result.Value} gold at {rate} per coin before discounts"));
        return LibraryAnswer<long>.Accept(result.Value);
    }
}
