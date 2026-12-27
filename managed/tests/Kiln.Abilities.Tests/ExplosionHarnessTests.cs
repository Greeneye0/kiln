// SPDX-License-Identifier: MIT
// ExplosionSpec.Blockable through the public test kit (KilnHarness.Explosions), as a mod's own tests use it: the public
// Explosions.Explode on the kit's recording world, each path's default, an explicit choice, a switched-off guard input
// (refused before anything, an unset blast still runs), and a fresh harness after another.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class ExplosionHarnessTests
{
    private static readonly WorldPosition At = new(5, 60, 5);

    private static ExplosionResult Explode(KilnHarness kiln, ExplosionSpec spec)
    {
        var task = kiln.Run(() => Explosions.Explode(At, spec));
        Assert.True(task.IsCompleted, "the kit's world answers at once");
        return task.Result;
    }

    [Fact]
    public void GuardCapabilitiesFollowEachScriptedInputAcrossSteps()
    {
        using var kiln = new KilnHarness();
        Assert.True(kiln.Run(() => Capabilities.Is(Explosions.GuardExactCapability)));
        Assert.True(kiln.Run(() => Capabilities.Is(Explosions.GuardCarrierCapability)));
        kiln.Explosions.GuardCarrier = false;
        kiln.Step(26);
        Assert.True(kiln.Run(() => Capabilities.Is(Explosions.GuardExactCapability)));
        Assert.False(kiln.Run(() => Capabilities.Is(Explosions.GuardCarrierCapability)));
        kiln.Explosions.GuardExact = false;
        Assert.False(kiln.Run(() => Capabilities.Is(Explosions.GuardExactCapability)));
    }

    [Fact]
    public void ADefaultRecordingHasADisplayName() =>
        Assert.False(string.IsNullOrWhiteSpace(default(FakeExplosion).DisplayName));

    [Fact]
    public void UnsetKeepsEachPathsOwnBehaviour()
    {
        using var kiln = new KilnHarness();
        Assert.True(Explode(kiln, new ExplosionSpec { Radius = 3f }).Exploded);
        Assert.True(Explode(kiln, new ExplosionSpec { Radius = 3f, ExactRadius = true }).Exploded);
        var blasts = kiln.Explosions.Blasts;
        Assert.Equal(2, blasts.Count);
        Assert.Equal((ExplosionPath.Carrier, "Explosion_Player_Tool_TNT_T3", (bool?)null), (blasts[0].Path, blasts[0].Template, blasts[0].Blockable));
        Assert.False(blasts[0].BlockedBy(guarding: true));  // the game's bombs: unblockable
        Assert.Equal((ExplosionPath.Exact, (bool?)null), (blasts[1].Path, blasts[1].Blockable));
        Assert.True(blasts[1].BlockedBy(guarding: true));   // the exact program's original call: blockable
        Assert.All(blasts, b => Assert.False(b.BlockedBy(guarding: false)));
        Assert.All(blasts, b => Assert.False(string.IsNullOrWhiteSpace(b.DisplayName)));
        Assert.False(string.IsNullOrWhiteSpace(kiln.Explosions.DisplayName));
    }

    [Fact]
    public void AnExplicitChoiceReachesEachPath()
    {
        using var kiln = new KilnHarness();
        Explode(kiln, new ExplosionSpec { Radius = 3f, Blockable = true });
        Explode(kiln, new ExplosionSpec { Radius = 3f, ExactRadius = true, Blockable = false });
        var blasts = kiln.Explosions.Blasts;
        Assert.Equal((ExplosionPath.Carrier, (bool?)true), (blasts[0].Path, blasts[0].Blockable));
        Assert.True(blasts[0].BlockedBy(guarding: true));
        Assert.Equal((ExplosionPath.Exact, (bool?)false), (blasts[1].Path, blasts[1].Blockable));
        Assert.False(blasts[1].BlockedBy(guarding: true));
    }

    [Fact]
    public void AMissingGuardInputRefusesOnlyAnExplicitChoice()
    {
        using var kiln = new KilnHarness();
        kiln.Explosions.GuardCarrier = false;
        var r = Explode(kiln, new ExplosionSpec { Radius = 3f, Blockable = false, Terrain = new TerrainBlast(2f, TerrainStrength.Tnt) });
        Assert.False(r.Exploded);
        Assert.Equal(TerrainRefusal.Unsupported, r.Refusal);
        Assert.Null(r.Terrain);
        Assert.Empty(kiln.Explosions.Blasts);
        // the other path decides on its own, and an unset blast on this one still runs
        Assert.True(Explode(kiln, new ExplosionSpec { Radius = 3f, ExactRadius = true, Blockable = false }).Exploded);
        Assert.True(Explode(kiln, new ExplosionSpec { Radius = 3f }).Exploded);
        Assert.Equal([ExplosionPath.Exact, ExplosionPath.Carrier], kiln.Explosions.Blasts.Select(b => b.Path));
    }

    [Fact]
    public async Task HarnessStepsReleaseQueuedBlastsAndEachHarnessHasItsOwnBudget()
    {
        var spec = new ExplosionSpec { Radius = 3f, Blockable = true };
        for (int pass = 0; pass < 2; pass++)
        {
            using var kiln = new KilnHarness();
            for (int i = 0; i < Explosions.ExplosionsPerTick; i++) Assert.True(Explode(kiln, spec).Exploded);
            var queued = kiln.Run(() => Explosions.Explode(At, spec));
            Assert.False(queued.IsCompleted);
            Assert.Equal(Explosions.ExplosionsPerTick, kiln.Explosions.Blasts.Count);
            kiln.Step();
            Assert.True(queued.IsCompletedSuccessfully);
            Assert.True((await queued).Exploded);
            Assert.Equal(1ul, kiln.Explosions.Blasts[^1].Step);
            Assert.Equal(Explosions.ExplosionsPerTick + 1, kiln.Explosions.Blasts.Count);
        }
    }

    [Fact]
    public async Task AQueuedBlastWithoutIdentityDataReturnsTheGamesRefusal()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var spec = new ExplosionSpec { Radius = 3f, Owner = new EntityId(0x9000) };
        for (var i = 0; i < Explosions.ExplosionsPerTick; i++) Assert.True(Explode(kiln, spec).Exploded);
        var old = IdentitySources.Entities;
        try
        {
            IdentitySources.Entities = new MissingIdentity();
            var queued = kiln.Run(() => Explosions.Explode(At, spec));
            kiln.Step();
            Assert.True(queued.IsCompleted);
            var r = await queued;
            Assert.False(r.Exploded);
            Assert.Contains("original owner", r.Reason);
        }
        finally { IdentitySources.Entities = old; }
    }

    private sealed class MissingIdentity : IEntitySerialSource
    {
        public bool TryGetSerial(EntityId entity, out ulong serial) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AQueuedBlastOfAPlayerWhoLeftIsRefusedAsInTheGame()
    {
        // Explosions.OwnerSerial: a player's id is their slot, so a waiting blast must not go off for whoever has it next
        using var kiln = new KilnHarness();
        var ada = kiln.Players.Join("Ada", 76561198000000701);
        kiln.Step();
        var spec = new ExplosionSpec { Radius = 3f, Owner = ada.Entity };
        for (int i = 0; i < Explosions.ExplosionsPerTick; i++) Assert.True(Explode(kiln, spec).Exploded);
        var queued = kiln.Run(() => Explosions.Explode(At, spec));
        Assert.False(queued.IsCompleted);
        ada.Leave();
        kiln.Step();
        var bo = kiln.Players.Join("Bo", 76561198000000702);  // Ada's slot, so Ada's id
        kiln.Step();
        Assert.Equal(ada.Entity, bo.Entity);
        Assert.True(queued.IsCompletedSuccessfully);
        var r = await queued;
        Assert.False(r.Exploded);
        Assert.Contains("original owner", r.Reason);
        Assert.Equal(Explosions.ExplosionsPerTick, kiln.Explosions.Blasts.Count);
    }

    [Fact]
    public void ANewHarnessStartsClean()
    {
        using (var first = new KilnHarness())
        {
            first.Explosions.GuardExact = false;
            Explode(first, new ExplosionSpec { Radius = 3f });
            Assert.Single(first.Explosions.Blasts);
        }
        using var second = new KilnHarness();
        Assert.True(second.Explosions.GuardExact);
        Assert.Empty(second.Explosions.Blasts);
        Assert.True(Explode(second, new ExplosionSpec { Radius = 3f, ExactRadius = true, Blockable = true }).Exploded);
        Assert.Single(second.Explosions.Blasts);
    }
}
