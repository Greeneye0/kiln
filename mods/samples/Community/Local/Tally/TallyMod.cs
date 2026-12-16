// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class TallyMod : Mod
{
    private bool _started;
    private readonly Dictionary<string, (uint Trees, uint Fruit)> _lastAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (uint Trees, uint Fruit)> _lastObserved = new(StringComparer.Ordinal);

    public override void OnLoad()
    {
        Context.Libraries.After(Orchard.Api.Harvest, RecordAfter, priority: 0);
        var observed = Context.Libraries.Observe(Orchard.Api.Harvest, RecordObserved, priority: 0);
        if (observed.Status == LibraryStatus.Unavailable)
            Log.Info($"Tally works without orchard. {observed.Reason}");
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        if (_started) return;
        _started = true;
        Log.Info("Tally tick active");
    }

    private void RecordAfter(uint trees, uint fruit)
    {
        var origin = Context.Libraries.Origin ?? "unknown";
        var current = (trees, fruit);
        if (_lastAfter.TryGetValue(origin, out var previous) && previous == current) return;
        _lastAfter[origin] = current;
        Log.Info($"Tally after {origin}: {trees} trees -> {fruit} fruit");
    }

    private void RecordObserved(uint trees, uint fruit)
    {
        var origin = Context.Libraries.Origin ?? "unknown";
        var current = (trees, fruit);
        if (_lastObserved.TryGetValue(origin, out var previous) && previous == current) return;
        _lastObserved[origin] = current;
        Log.Info($"Tally observed {origin}: {trees} trees -> {fruit} fruit");
    }
}
