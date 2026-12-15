// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class WatcherMod : Mod
{
    private LibraryWorld _observedIn;
    private uint _last;
    private LibrarySubscription _primary = null!;
    private LibrarySubscription _secondary = null!;

    public override void OnLoad()
    {
        var api = Context.Libraries;
        _primary = api.Observe(Voyager.Api.Depart, Record, priority: 30);
        _secondary = api.Observe(Pioneer.Api.Leave, Audit, priority: 10);
        Log.Info($"Watcher setup {_primary.Readiness.State} {_secondary.Readiness.State}");
        api.Provide(Watcher.Api.Last, Last, _primary);
        Context.Tick.Pre += Inspect;
    }

    private void Inspect(in TickInfo tick)
    {
        var readiness = _primary.Readiness;
        Log.Info($"Watcher primary {readiness.State} r{readiness.Revision}, secondary {_secondary.Readiness.State}");
    }

    private void Record(uint destination)
    {
        Log.Info($"Watcher departure {destination}");
        _observedIn = Context.Libraries.World;
        _last = destination;
        Context.Libraries.Post(_observedIn, _ => Log.Info($"Watcher next tick {destination}"));
#if KILN_FAULT_FIXTURE
        if (destination == uint.MaxValue) throw new InvalidOperationException("fixture failure");
#endif
    }

    private void Audit(uint destination) => Log.Info($"Watcher audit {destination}");

    private LibraryAnswer<uint> Last(bool allowEmpty) =>
        _observedIn.Equals(Context.Libraries.World) ? LibraryAnswer<uint>.Accept(_last) :
        allowEmpty ? LibraryAnswer<uint>.Accept(0) : LibraryAnswer<uint>.Reject();
}
