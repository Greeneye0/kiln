// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class WeatherlogMod : Mod
{
    private LibrarySubscription _source = null!;
    private LibraryWorld _observedIn;
    private long _last;
    private LibrarySubscriptionState? _reported;

    public override void OnLoad()
    {
        var api = Context.Libraries;
        _source = api.Observe(Skytime.Api.Sample, Record, priority: 10);
        api.Provide(Weatherlog.Api.Last, Last, _source);
        Context.Tick.Pre += Report;
    }

    // Receive only the catalog's copied timestamp. Keep the callback short.
    private void Record(long timestamp)
    {
        _observedIn = Context.Libraries.World;
        _last = timestamp;
    }

    private LibraryAnswer<long> Last(bool allowEmpty) =>
        _observedIn.Equals(Context.Libraries.World) ? LibraryAnswer<long>.Accept(_last) :
        allowEmpty ? LibraryAnswer<long>.Accept(0) : LibraryAnswer<long>.Reject();

    private void Report(in TickInfo tick)
    {
        var state = _source.Readiness.State;
        if (state == _reported) return;
        _reported = state;
        Log.Info($"Weatherlog observation {state}");
    }
}
