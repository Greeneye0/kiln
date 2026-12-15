// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class GuideMod : Mod
{
    private LibraryBinding<bool, uint> _last;

    public override void OnLoad()
    {
        _last = Context.Libraries.Bind(Watcher.Api.Last);
        Context.Tick.Pre += Show;
        Log.Info("Guide ready to finish setup");
#if KILN_LATE_FAILURE
        throw new InvalidOperationException("fixture failed after binding");
#endif
    }

    private void Show(in TickInfo tick)
    {
        var result = _last.TryCall(Context.Libraries.World, true);
        Log.Info(result.Succeeded ? $"Guide destination {result.Value}" : $"Guide {result.Status}");
    }
}
