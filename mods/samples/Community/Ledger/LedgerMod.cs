// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class LedgerMod : Mod
{
    private bool _started;
    private long? _last;

    public override void OnLoad()
    {
        var subscription = Context.Libraries.Subscribe(Market.Api.Quoted, Observe);
        if (subscription.Status == LibraryStatus.Unavailable)
            Log.Info($"Ledger works without prices. {subscription.Reason}");
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        if (_started) return;
        _started = true;
        Log.Info("Ledger tick active");
    }

    private void Observe(long price)
    {
        if (_last == price) return;
        _last = price;
        Log.Info($"Ledger saw {price} gold");
    }
}
