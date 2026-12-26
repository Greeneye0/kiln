// SPDX-License-Identifier: MIT
// GameTree.Define and Edit run on any thread and note the calling mod in a set that its unload changes too: unlocked, a
// define on a worker task while another mod unloads corrupted it (an exception, or a mod whose definitions an unload
// never took back).
using Kiln;
using Xunit;

namespace Kiln.PlayerTests;

public sealed class GameTreeWatchTests
{
    [Fact]
    public void Mods_noted_from_many_threads_at_once_are_all_noted_and_all_let_go()
    {
        const int Threads = 8, Each = 4000;
        var mods = Enumerable.Range(0, Threads * Each)
            .Select(i => new ModContext(new ModInfo($"watch.{i}", $"watch.{i}", "1.0.0", Path.GetTempPath()), new Logger(1), Path.GetTempPath()))
            .ToArray();
        var before = GameTree.WatchedCount;
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, t =>
        {
            for (var i = 0; i < Each; i++) Assert.True(GameTree.Watch(mods[t * Each + i]));
        });
        Assert.Equal(before + Threads * Each, GameTree.WatchedCount);
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, t =>
        {
            for (var i = 0; i < Each; i++) GameTree.Unwatch(mods[t * Each + i]);
        });
        Assert.Equal(before, GameTree.WatchedCount);
    }
}
