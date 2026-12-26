// SPDX-License-Identifier: MIT
// Point 3 offline tests: synchronous RequirementsNotMet refusal, appended sequence_play_ex / sequence_outcomes /
// sequence_last_play table layout, post-step SequenceDroppedEvent + Abilities.LastSequencePlay, and zero-overhead
// idle drain.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("abilities service tick")]
public sealed unsafe class SequenceDropTests : IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private static readonly Guid Chop1 = new("28897594-a5db-4198-920a-c361e6224a77");
    private static readonly Guid PickMine = new("4a4d7893-aa27-4be7-8972-dbf296cd59c3");

    private sealed class TickBackend : IKilnBackend
    {
        public string Version => "0.0.0";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    public SequenceDropTests()
    {
        Backend.Current = new TickBackend();
        Events.Reset();
    }

    public void Dispose()
    {
        Events.Reset();
        Backend.Current = _backend;
    }

    [Fact]
    public void ExtendedSequenceTableAndStructsMatchHeaderLayout()
    {
        Assert.Equal(400, (int)Marshal.OffsetOf<SequencePlayNative.Table>(nameof(SequencePlayNative.Table.SequencePlayEx)));
        Assert.Equal(408, (int)Marshal.OffsetOf<SequencePlayNative.Table>(nameof(SequencePlayNative.Table.SequenceOutcomes)));
        Assert.Equal(416, (int)Marshal.OffsetOf<SequencePlayNative.Table>(nameof(SequencePlayNative.Table.SequenceLastPlay)));
        Assert.Equal(424, sizeof(SequencePlayNative.Table));
        Assert.Equal(48, sizeof(SequencePlayNative.PlayRequest));
        Assert.Equal(56, sizeof(SequencePlayNative.Outcome));
    }

    [Fact]
    public void RequirementsNotMetMapsOnBothPlainAndUsedSequencePaths()
    {
        Assert.Equal(SequencePlayResult.RequirementsNotMet,
            Abilities.UsedOutcome(AbilitiesNative.Ok, SequencePlayNative.UseRequirementsNotMet));
        Assert.Equal(SequencePlayResult.RequirementsNotMet,
            Abilities.PlayExOutcome(AbilitiesNative.Ok, SequencePlayNative.UseRequirementsNotMet));
        Assert.Equal(SequencePlayResult.Dead,
            Abilities.PlayExOutcome(AbilitiesNative.Ok, AbilitiesNative.UseDead));
        Assert.Equal(SequencePlayResult.Busy,
            Abilities.PlayExOutcome(AbilitiesNative.Ok, AbilitiesNative.UseBusy));
        Assert.Equal(SequencePlayResult.Started,
            Abilities.PlayExOutcome(AbilitiesNative.Ok, AbilitiesNative.UseStarted));
    }

    private static int _outcomesCalls;
    private static SequencePlayNative.Outcome _fakeDrop;
    private static bool _hasDrop;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeOutcomes(SequencePlayNative.Outcome* buf, uint cap, uint* count, uint* pending)
    {
        *pending = 0;
        _outcomesCalls++;
        if (!_hasDrop || cap == 0)
        {
            *count = 0;
            return AbilitiesNative.Ok;
        }
        buf[0] = _fakeDrop;
        *count = 1;
        _hasDrop = false;
        return AbilitiesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLastPlay(uint entity, SequencePlayNative.Outcome* outVal)
    {
        if (entity != _fakeDrop.Entity) return AbilitiesNative.NotFound;
        *outVal = _fakeDrop;
        return AbilitiesNative.Ok;
    }

    [Fact]
    public void IdleDrainDoesZeroNativeCallsUntilASequenceIsPlayed()
    {
        SequenceDropWatch.Disarm();
        _outcomesCalls = 0;
        var t = (SequencePlayNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SequencePlayNative.Table));
        try
        {
            t->Use.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(SequencePlayNative.Table), Version = 1 };
            t->SequenceOutcomes = &FakeOutcomes;
            SequenceDropWatch.Drain(t);
            Assert.Equal(0, _outcomesCalls);
            SequenceDropWatch.Arm();
            _hasDrop = false;
            SequenceDropWatch.Drain(t);
            SequenceDropWatch.Drain(t);
            Assert.Equal(1, _outcomesCalls);
        }
        finally
        {
            NativeMemory.Free(t);
            SequenceDropWatch.Disarm();
        }
    }

    [Fact]
    public void PostStepDropEventAndLastSequencePlayReportExactGuidAndReason()
    {
        SequenceDropWatch.Disarm();
        _outcomesCalls = 0;
        var actor = new EntityId(77);
        SequenceDropWatch.Arm();
        // The next trigger can arrive before the first one's drop reaches the listener.
        SequenceDropWatch.Arm();
        _fakeDrop = new SequencePlayNative.Outcome
        {
            Size = (uint)sizeof(SequencePlayNative.Outcome),
            Entity = actor.Value,
            Guid = Chop1,
            Sequence = Abilities.IdOf(Chop1),
            OutcomeKind = SequencePlayNative.OutcomeDropped,
            DropReason = SequencePlayNative.DropCleared,
            Steps = 1,
            TriggerTime = 987654321L,
            Step = 55,
        };
        _hasDrop = true;

        SequenceDroppedEvent? seen = null;
        using var sub = Events.On<SequenceDroppedEvent>(e => seen = e);
        var t = (SequencePlayNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(SequencePlayNative.Table));
        try
        {
            t->Use.V3.V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(SequencePlayNative.Table), Version = 1 };
            t->SequenceOutcomes = &FakeOutcomes;
            t->SequenceLastPlay = &FakeLastPlay;

            SequenceDropWatch.Drain(t);
            Assert.Equal(1, _outcomesCalls);
            Assert.NotNull(seen);
            Assert.Equal(actor, seen!.Actor);
            Assert.Equal(Chop1, seen.Sequence);
            Assert.Equal(Abilities.IdOf(Chop1), seen.SequenceId);
            Assert.Equal(1, seen.StepsWaited);
            Assert.True(seen.Involves(actor));
            Assert.False(string.IsNullOrWhiteSpace(seen.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(seen.Reason));

            var rec = Abilities.ReadLastSequencePlay(t, actor);
            Assert.NotNull(rec);
            Assert.Equal(SequencePlayStatus.Dropped, rec!.Status);
            Assert.Equal(Chop1, rec.Sequence);
            Assert.Equal(seen.Reason, rec.Reason);
            Assert.False(string.IsNullOrWhiteSpace(rec.DisplayName));
            Assert.Null(Abilities.ReadLastSequencePlay(t, new EntityId(999)));
            SequenceDropWatch.Drain(t);
            Assert.Equal(1, _outcomesCalls);
        }
        finally
        {
            NativeMemory.Free(t);
            SequenceDropWatch.Disarm();
        }
    }

    [Fact]
    public void ReadingDisplayNameDoesNotChangeRecordEquality()
    {
        var play = new SequencePlayRecord(new EntityId(7), Chop1, Abilities.IdOf(Chop1), 1, SequencePlayStatus.Started, "", 1, 1);
        var clone = play with { };
        Assert.False(string.IsNullOrEmpty(play.DisplayName));
        Assert.Equal(clone, play);
    }
}
