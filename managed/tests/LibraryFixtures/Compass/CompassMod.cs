// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class CompassMod : Mod
{
    private int _turn;

    public override void OnLoad()
    {
        Context.Libraries.Provide(Compass.Api.Heading, angle => LibraryAnswer<uint>.Accept(angle % 360));
        Context.Tick.Pre += Record;
    }

    private void Record(in TickInfo tick)
    {
        var turn = ++_turn;
        var world = Context.Libraries.World;
        Log.Info($"Compass {turn} {world.Status} {world.Role}");
        if (world.Status == LibraryStatus.Success)
            Context.Libraries.Post(world, next => Log.Info($"Compass continuation from {turn} {next.Role}"));
    }
}
