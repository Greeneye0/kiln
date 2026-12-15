// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class GuildMod : Mod
{
    private long? _last;

    public override void OnLoad()
    {
        // The explicit constraint takes precedence over our lower numeric priority.
        Context.Libraries.Subscribe(Market.Api.Discount, Discount, new PointOrder { Priority = 0, After = ["loyalty"] });
        Context.Libraries.Subscribe(Market.Api.Quoted, Observe);
    }

    private static LibraryChange<long> Discount(string currency, long original, long current) =>
        currency == "market:gold" && current >= 5
            ? LibraryChange<long>.Replace(current - 5)
            : LibraryChange<long>.Pass();

    private void Observe(long price)
    {
        if (_last == price) return;
        _last = price;
        Log.Info($"Guild saw {price} gold");
    }
}
