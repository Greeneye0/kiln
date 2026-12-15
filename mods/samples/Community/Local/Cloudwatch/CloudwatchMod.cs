// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class CloudwatchMod : Mod
{
    private LibraryWorld _reported;

    public override void OnLoad() =>
        Context.Libraries.Observe(Barometer.Api.Reading, Sample, priority: 20);

    private void Sample(long timestamp)
    {
        var world = Context.Libraries.World;
        if (world == _reported) return;
        if (Schedule(world, timestamp) == LibraryStatus.Success) _reported = world;
    }

    // Capture the message only on the first callback of this world.
    private LibraryStatus Schedule(LibraryWorld world, long timestamp) =>
        Context.Libraries.Post(world, _ => Log.Info($"Cloudwatch weather timestamp {timestamp}"));
}
