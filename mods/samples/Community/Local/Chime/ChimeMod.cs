// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class ChimeMod : Mod
{
    private LibraryBinding<uint, uint> _seconds;
    private uint? _lastMinute;

    public override void OnLoad()
    {
        _seconds = Context.Libraries.Bind(Clockbook.Api.Seconds);
        Context.Tick.Pre += ShowClock;
    }

    private void ShowClock(in TickInfo tick)
    {
        var world = Context.Libraries.World;
        if (world.Role != LibraryRole.Client) { _lastMinute = null; return; }
        var result = _seconds.TryCall(world, tick.Clock);
        if (!result.Succeeded || result.Value / 60 == _lastMinute) return;
        _lastMinute = result.Value / 60;
        Log.Info($"Joined client clock reads {result.Value} seconds");
    }
}
