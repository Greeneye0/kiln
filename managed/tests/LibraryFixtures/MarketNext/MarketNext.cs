// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

// A new implementation and assembly compiled using only the new package manifest.
public sealed class MarketNext : Mod
{
    private sealed class FixtureException() : Exception("private-quotes-only");
    private LibraryModifierSource<string, long> _discount;
    private LibraryNoticeSource<long> _quoted;

    public override void OnLoad()
    {
        _discount = Context.Libraries.Define(Market.Api.Discount);
        _quoted = Context.Libraries.Define(Market.Api.Quoted);
        Context.Libraries.Provide(Market.Api.Quote, Quote);
        Context.Libraries.Provide(Market.Api.Accepts, Accepts);
    }

    private static LibraryAnswer<bool> Accepts(string currency) => LibraryAnswer<bool>.Accept(currency == "market:gold");

    private LibraryAnswer<long> Quote((string currency, long amount) input)
    {
        // Exercise the broker's failure boundary with an exception type owned
        // by the collectible package, never by the host or the test process.
        if (input.currency == "market:throw") throw new FixtureException();
        if (input.currency != "market:gold" || input.amount > 1_000_000) return LibraryAnswer<long>.Reject();
        var world = Context.Libraries.World;
        var result = _discount.Apply(world, input.currency, input.amount);
        if (!result.Succeeded || result.Value > input.amount) return LibraryAnswer<long>.Reject();
        _quoted.Publish(world, result.Value);
        return LibraryAnswer<long>.Accept(result.Value);
    }
}
