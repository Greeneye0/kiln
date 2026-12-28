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
        SavesRuntime.ClearStop();
        SaveFailures.Reset();
        MemoryWarning.Reset();
        PackageFileNotices.Pending.Clear();
    }

    public void Dispose()
    {
        SavesRuntime.ClearStop();
        Backend.Current = _backend;
        SaveFailures.Reset();
        MemoryWarning.Reset();
        PackageFileNotices.Pending.Clear();
    }

    [Fact]
    public void A_permanent_stop_reaches_the_event_bus_and_the_current_world_read()
    {
        var since = new DateTimeOffset(2026, 12, 27, 22, 15, 16, TimeSpan.Zero);
        var ev = new SavesNative.Event { Kind = 7, UnixMs = since.ToUnixTimeMilliseconds(), Result = 1 };
        var seen = new List<WorldSavingStoppedEvent>();
        using var sub = Events.On<WorldSavingStoppedEvent>(seen.Add);
        var dispatch = typeof(SavesRuntime).GetMethod("Dispatch", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        dispatch.Invoke(null, [ev]);
        dispatch.Invoke(null, [ev]);
        var stop = Assert.Single(seen);
        Assert.Same(stop, SavesRuntime.SavingStopped);
        Assert.Equal(since, stop.Since);
        Assert.Contains("inventory", stop.Reason);
        Assert.False(string.IsNullOrWhiteSpace(stop.DisplayName));
        SavesRuntime.ClearStop();
        ev.Result = SavesNative.StopHook;
        dispatch.Invoke(null, [ev]);
        Assert.Contains("hook", SavesRuntime.SavingStopped!.Reason);
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void Everybody_hears_a_stop_on_arrival_and_every_five_minutes_and_the_log_every_ten()
    {
        var stop = new WorldSavingStoppedEvent(new DateTimeOffset(2026, 12, 27, 22, 15, 16, TimeSpan.Zero), "unsafe snapshot");
        var warning = new WorldSaveWarning(stop, 0);
        var a = new Player { State = PlayerState.InGame, Entity = new(1), Handle = 1 };
        var b = a with { Entity = new(2), Handle = 2 };
        var heard = new List<uint>();
        bool Send(EntityId id, string text)
        {
            if (id == a.Entity && heard.Count == 0) throw new InvalidOperationException("first player was busy");
            Assert.Contains("22:15:16 UTC", text);
            Assert.Contains("lost", text);
            Assert.Contains("restarted", text);
            heard.Add(id.Value);
            return true;
        }
        warning.Tell(0, [a, b], Send);
        Assert.Equal([2u], heard);
        warning.Tell(5_000, [a, b], Send);
        Assert.Equal([2u, 1u], heard);
        warning.Tell(299_999, [a, b], Send);
        Assert.Equal(2, heard.Count);
        warning.Tell(300_000, [a, b], Send);
        warning.Tell(305_000, [a, b], Send);
        var c = a with { Handle = 65, IsInGameplayKnown = true };
        warning.Tell(305_001, [c, b], Send);
        Assert.Equal([2u, 1u, 2u, 1u], heard);
        warning.Tell(305_002, [c with { IsInGameplay = true }, b], Send);
        Assert.Equal([2u, 1u, 2u, 1u, 1u], heard);
        warning.LogIfDue(599_999);
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Error);
        warning.LogIfDue(600_000);
        warning.LogIfDue(600_001);
        Assert.Contains("22:15:16 UTC", Assert.Single(_log.All, l => l.Level == LogLevel.Error).Text);
        warning.LogIfDue(1_200_000);
        Assert.Equal(2, _log.All.Count(l => l.Level == LogLevel.Error));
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
