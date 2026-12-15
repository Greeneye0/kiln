// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class MarketMod : Mod
{
    private LibraryModifierSource<string, long> _discount;
    private LibraryNoticeSource<long> _quoted;

    public override void OnLoad()
    {
        _discount = Context.Libraries.Define(Market.Api.Discount);
        _quoted = Context.Libraries.Define(Market.Api.Quoted);
        Context.Libraries.Provide(Market.Api.Quote, Quote);
    }

    private LibraryAnswer<long> Quote((string currency, long amount) request)
    {
        if (request.currency != "market:gold" || request.amount > 1_000_000)
            return LibraryAnswer<long>.Reject();
        var world = Context.Libraries.World;
        var adjusted = _discount.Apply(world, request.currency, request.amount);
        if (!adjusted.Succeeded || adjusted.Value > request.amount)
            return LibraryAnswer<long>.Reject();

        // Observers see one final fact. They cannot change the answer.
        _quoted.Publish(world, adjusted.Value);
        return LibraryAnswer<long>.Accept(adjusted.Value);
    }
}
