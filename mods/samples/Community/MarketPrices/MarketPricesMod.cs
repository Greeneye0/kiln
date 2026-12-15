// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

// An alternative provider for the same public contract. Install only one Market package.
public sealed class MarketPricesMod : Mod
{
    private LibraryModifierSource<string, long> _discount;
    private LibraryNoticeSource<long> _quoted;

    public override void OnLoad()
    {
        _discount = Context.Libraries.Define(Market.Api.Discount);
        _quoted = Context.Libraries.Define(Market.Api.Quoted);
        Context.Libraries.ProvideFromNumber(Market.Api.Quote, Quote);
    }

    // The host supplies one applied, checked percentage. No registry handles cross the API.
    private LibraryAnswer<long> Quote((string currency, long amount) request, int percent)
    {
        if (request.currency != "market:gold" || request.amount > 1_000_000)
            return LibraryAnswer<long>.Reject();
        long price = checked(request.amount * percent) / 100;
        var world = Context.Libraries.World;
        var adjusted = _discount.Apply(world, request.currency, price);
        if (!adjusted.Succeeded || adjusted.Value > price || _quoted.Publish(world, adjusted.Value) != LibraryStatus.Success)
            return LibraryAnswer<long>.Reject();
        return LibraryAnswer<long>.Accept(adjusted.Value);
    }
}
