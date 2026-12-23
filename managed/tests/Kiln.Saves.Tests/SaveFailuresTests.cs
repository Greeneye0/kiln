// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Saves.Tests;

[CollectionDefinition("save failures", DisableParallelization = true)]
public sealed class SaveFailuresCollection;

[Collection("save failures")]
public sealed class SaveFailuresTests : IDisposable
{
    private const string Sentence = "Kiln could not save some mod data; kiln.log says which.";
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly Lines _log = new();

    public SaveFailuresTests()
    {
        Backend.Current = _log;
        SaveFailures.Reset();
        MemoryWarning.Reset();
        PackageFileNotices.Pending.Clear();
    }

    public void Dispose()
    {
        Backend.Current = _backend;
        SaveFailures.Reset();
        MemoryWarning.Reset();
        PackageFileNotices.Pending.Clear();
    }

    [Fact]
    public void A_failed_save_is_said_once_until_saves_work_again()
    {
        SaveFailures.Failed();
        SaveFailures.Failed();
        Assert.Equal(Sentence, Assert.Single(PackageFileNotices.Pending));
        SaveFailures.Saved();  // the save that failed
        SaveFailures.Failed();
        SaveFailures.Saved();
        SaveFailures.Failed();
        Assert.Single(PackageFileNotices.Pending);
        SaveFailures.Saved();
        SaveFailures.Saved();  // one with nothing failed
        SaveFailures.Failed();
        Assert.Equal(2, PackageFileNotices.Pending.Count);
    }

    [Fact]
    public void A_value_that_runs_out_of_memory_while_serialized_is_said_and_warned()
    {
        var store = new WorldStore();
        var slot = new WorldStore.Slot { Value = new TooBig(), Type = typeof(TooBig), Json = "\"last\"" };
        Assert.Equal("\"last\"", store.JsonOf(new WorldStore.Bundle("world/big", "big"), slot, "k"));
        Assert.Equal(Sentence, Assert.Single(PackageFileNotices.Pending));
        Assert.Contains(_log.All, l => l.Level == LogLevel.Warn && l.Text.StartsWith("memory: an out-of-memory error reached Kiln", StringComparison.Ordinal));
    }

    [Fact]
    public void Whatever_the_log_throws_stays_inside_and_the_next_failure_is_said()
    {
        _log.Throws = true;
        SaveFailures.Failed(new OutOfMemoryException());  // from an unmanaged callback this would end the game
        Assert.Empty(PackageFileNotices.Pending);
        _log.Throws = false;
        SaveFailures.Failed();
        Assert.Equal(Sentence, Assert.Single(PackageFileNotices.Pending));
    }

    private sealed class TooBig
    {
        public string Value => throw new OutOfMemoryException();
    }

    private sealed class Lines : IKilnBackend
    {
        public readonly List<(LogLevel Level, string Text)> All = [];
        public bool Throws;
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text)
        {
            if (Throws) throw new NullReferenceException();
            lock (All) All.Add((level, text));
        }
    }
}
