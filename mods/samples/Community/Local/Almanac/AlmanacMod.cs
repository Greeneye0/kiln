// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class AlmanacMod : Mod
{
    private LibraryBinding<bool, long> _last;
    private LibraryWorld _reported;

    public override void OnLoad()
    {
        _last = Context.Libraries.Bind(Weatherlog.Api.Last);
        Context.Tick.Pre += Read;
    }

    private void Read(in TickInfo tick)
    {
        var world = Context.Libraries.World;
        if (world.Role != LibraryRole.Authority || world.Equals(_reported)) return;
        var result = _last.TryCall(world, false);
        if (!result.Succeeded) return;
        _reported = world;
        Log.Info($"Almanac weather timestamp {result.Value}");
    }
}
