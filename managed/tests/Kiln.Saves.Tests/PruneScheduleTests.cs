// SPDX-License-Identifier: MIT
// 0.2.0-dev.32.37 (HTR, 2026-12-10): the first pruning of a session read every manifest (about 200 files, 10-11 s on a
// hard drive) at the first autosave after load, while the game streamed the world in from the same disk. It now runs at
// the 3rd confirmation. The suite's pruning tests were written for the 1st, 11th, 21st...: they keep that schedule.
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln;

internal static class PruneScheduleForTests
{
    [ModuleInitializer]
    internal static void OldSchedule() => WorldStore.PruneFirst = 1;
}

[Collection("instance data")]
public sealed class PruneScheduleTests
{
    [Fact]
    public void The_first_pruning_waits_for_the_third_confirmation_then_every_tenth()
    {
        Assert.Equal(3, WorldStore.DefaultPruneFirst);
        var before = WorldStore.PruneFirst;
        try
        {
            WorldStore.PruneFirst = WorldStore.DefaultPruneFirst;
            var prunes = Enumerable.Range(1, 33).Where(WorldStore.PrunesAt).ToArray();
            Assert.Equal([3, 13, 23, 33], prunes);
        }
        finally
        {
            WorldStore.PruneFirst = before;
        }
    }

    [Fact]
    public void The_first_confirmations_after_load_do_not_prune()
    {
        var backend = Backend.Current;
        var before = WorldStore.PruneFirst;
        var log = new Lines();
        using var h = new InstanceHarness();
        try
        {
            Backend.Current = log;
            WorldStore.PruneFirst = WorldStore.DefaultPruneFirst;
            InstanceHarness.Store.GetBundleRaw("world/mod-0", "mod-0").Keys["state"] = new WorldStore.Slot { Json = "{\"v\":1}" };
            for (uint gen = 1; gen <= 3; gen++)
            {
                InstanceHarness.Store.Stage(gen, SaveReason.Autosave, late: false);
                InstanceHarness.Store.Commit(gen, 1000 + gen, SaveReason.Autosave);
                InstanceHarness.Written();
            }
            Assert.DoesNotContain("; pruning ", log.Confirmed(1));
            Assert.DoesNotContain("; pruning ", log.Confirmed(2));
            Assert.Contains("; pruning ", log.Confirmed(3));
        }
        finally
        {
            Backend.Current = backend;
            WorldStore.PruneFirst = before;
        }
    }

    // Review 32.37: sessions that end before their 3rd confirmation never prune; the 1st confirmation still prunes when the
    // folder holds more manifests than twice the generations a pruning keeps, so the folder cannot grow without bound.
    [Fact]
    public void The_first_confirmation_prunes_a_crowded_folder()
    {
        var backend = Backend.Current;
        var before = WorldStore.PruneFirst;
        var log = new Lines();
        using var h = new InstanceHarness();
        using var native = new FakeSavesTable(barrier: false);
        h.WriteCurrentWorld(1);
        try
        {
            Backend.Current = log;
            WorldStore.PruneFirst = WorldStore.DefaultPruneFirst;
            var root = InstanceHarness.Store.Root!;
            var old = DateTime.UtcNow - TimeSpan.FromHours(1);
            for (uint gen = 100; gen < 100 + WorldStore.CrowdedManifests + 5; gen++)  // left by many short sessions
            {
                var f = WorldStore.CommittedPath(root, gen, 5000 + gen);
                File.WriteAllText(f, "{\"format\":1,\"state\":\"committed\",\"bundles\":{}}");
                File.SetLastWriteTimeUtc(f, old);
            }
            InstanceHarness.Store.GetBundleRaw("world/mod-0", "mod-0").Keys["state"] = new WorldStore.Slot { Json = "{\"v\":1}" };
            InstanceHarness.Store.Stage(1, SaveReason.Autosave, late: false);
            InstanceHarness.Store.Commit(1, 1001, SaveReason.Autosave);
            InstanceHarness.Written();
            var line = log.Confirmed(1);
            Assert.Contains("; pruning ", line);
            Assert.Contains("at the 1st confirmation", line);
            var left = Directory.GetFiles(Path.Combine(root, "manifests"), "*.json").Length;
            Assert.True(left <= WorldStore.KeepGenerations + 1, $"{left} manifests left");
        }
        finally
        {
            Backend.Current = backend;
            WorldStore.PruneFirst = before;
        }
    }

    [Fact]
    public void Low_io_priority_changes_nothing_where_it_is_not_available()
    {
        var available = SaveWriter.LowIoAvailable;
        try
        {
            SaveWriter.LowIoAvailable = () => false;
            Assert.Equal(-1, SaveWriter.BeginLowIo());
            SaveWriter.EndLowIo(-1);  // nothing to restore
        }
        finally
        {
            SaveWriter.LowIoAvailable = available;
        }
    }

    private sealed class Lines : IKilnBackend
    {
        private readonly List<string> _lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (_lines) _lines.Add(text);
        }

        public string Confirmed(uint gen)
        {
            lock (_lines) return Assert.Single(_lines, l => l.StartsWith($"Kiln.Saves: confirmed mod data generation {gen} ", StringComparison.Ordinal));
        }
    }
}
