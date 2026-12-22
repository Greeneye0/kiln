// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: code of a mod that already unloaded registers no gem, and the next load of its id can register it.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("GemRegistry")]
public sealed class LateCallGemTests : IDisposable
{
    private readonly IGemBackend _savedBackend = GemRegistry.Backend;
    private readonly FakeGemBackend _fake = new();

    public LateCallGemTests()
    {
        GemRegistry.ResetForTests();
        GemRegistry.Backend = _fake;
    }

    public void Dispose()
    {
        GemRegistry.ResetForTests();
        GemRegistry.Backend = _savedBackend;
    }

    private sealed class FakeGemBackend : IGemBackend
    {
        public int Served, Defined, Configured;
        public string? ContentMissing => null;
        public string? AssetsMissing => null;
        public long NowMs => Environment.TickCount64;
        public void ServeProgram(ModContext mod, Guid guid, byte[] blob) => Served++;
        public void DefineItem(ItemDefinition item) => Defined++;
        public void ApplyConfigs(ModContext mod, string documentJson, Func<bool> stillWanted) => Configured++;
        public IReadOnlyList<EquippedGem> Equipped(EntityId player) => [];
        public IDisposable SubscribeSignals(Action<ImpactSignalEvent> handler) => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    private static GemDefinition Def(string mod) => new()
    {
        Id = mod + ":spark", BaseOn = "T1_Gem_GemOfFire", DisplayName = "Spark", Trigger = GemTrigger.OnHit(), OnTrigger = static _ => { },
    };

    private string State() => $"{GemRegistry.Definitions.Count} {_fake.Served} {_fake.Defined} {_fake.Configured}";

    [Fact]
    public void A_late_Register_registers_nothing_and_the_next_load_takes_the_id()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-gem");
        GemHandle? late = null;
        LateCalls.LateCall(old, () => late = Gems.Register(Def("late-gem")), State);
        backend.AssertRetiredSaid(old, "Gems.Register");
        Assert.False(late!.Ok);
        Assert.Contains("has unloaded", late.Reason);
        var next = LateMods.New("late-gem");
        var mine = LateMods.As(next, () => Gems.Register(Def("late-gem")));
        Assert.True(mine.Ok);
        late.Dispose();
        Assert.Single(GemRegistry.Definitions);
        next.Retire();
        Assert.Empty(GemRegistry.Definitions);
    }

    [Fact]
    public void The_retired_instances_Register_answers_a_taken_id_as_before()
    {
        var next = LateMods.New("late-gem-dup");
        LateMods.As(next, () => Gems.Register(Def("late-gem-dup")));
        var old = LateMods.New("late-gem-dup");
        old.Retire();
        var again = LateMods.As(old, () => Gems.Register(Def("late-gem-dup")));
        Assert.False(again.Ok);
        Assert.Contains("is registered already", again.Reason);
        next.Retire();
    }

    [Fact]
    public void A_late_Register_keeps_nothing_of_the_unloaded_mod()
    {
        var left = LateCalls.FromModCode(() => LateMods.New("late-gem-gc"), typeof(LateGem), nameof(LateGem.Run));
        Assert.True(LateCalls.Collected(left));
    }
}

public static class LateGem
{
    public static void Run() => Gems.Register(new GemDefinition
    {
        Id = "late-gem-gc:spark", BaseOn = "T1_Gem_GemOfFire", Trigger = GemTrigger.OnHit(), OnTrigger = static _ => { },
    });
}
