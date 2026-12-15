// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class LoyaltyMod : Mod
{
    public override void OnLoad() =>
        Context.Libraries.Subscribe(Market.Api.Discount, Discount, new PointOrder { Priority = 10 });

    private static LibraryChange<long> Discount(string currency, long original, long current) =>
        currency == "market:gold" && original >= 100
            ? LibraryChange<long>.Replace(current - current / 10)
            : LibraryChange<long>.Pass();
}
