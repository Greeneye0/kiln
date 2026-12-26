// SPDX-License-Identifier: MIT
// Queries.RayUsage (since mod API 0.2.80) on the test kit's kiln.queries: what the shared ray budget gave each user in the last finished
// step, by the mod's name and id, Kiln for Kiln's own, and a number for an owner Kiln does not know as a mod.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed class RayUsageTests
{
    public sealed class RayMod : Mod { }

    private static readonly WorldPosition A = new(10, 50, 10);

    private static KilnHarness Started(int maxRays)
    {
        var kiln = new KilnHarness();
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Clear;
        kiln.Queries.MaxRaysPerStep = maxRays;
        return kiln;
    }

    [Fact]
    public void The_last_finished_step_gives_each_user_its_rays_and_refusals_in_the_order_they_first_asked()
    {
        using var kiln = Started(maxRays: 3);
        var mod = kiln.Load<RayMod>(new ModManifest("ray-usage-test") { Name = "Ray usage test" });
        kiln.Step(2);
        Assert.True(kiln.As(mod, () => Queries.GroundBelow(A)).Ok);
        Assert.True(kiln.Run(() => Queries.GroundBelow(A)).Ok);  // no mod: Kiln's own
        Assert.True(kiln.As(mod, () => Queries.RaycastVoxels(A, new WorldPosition(10, 20, 10))).Ok);
        Assert.Equal("BudgetExceeded", kiln.As(mod, () => Queries.GroundBelow(A)).Reason);
        Assert.Equal("BudgetExceeded", kiln.Run(() => Queries.GroundBelow(A)).Reason);
        var asked = kiln.CurrentStep;

        var during = kiln.Run(Queries.RayUsage)!;  // the step still runs: the one before it is the last finished
        Assert.Equal(asked - 1, during.Step);
        Assert.Equal(0, during.Rays);

        kiln.Step();
        var u = kiln.Run(Queries.RayUsage)!;
        Assert.Equal(asked, u.Step);
        Assert.Equal((3, 3, 2), (u.Rays, u.MaxRays, u.Refused));
        Assert.True(u.MaxTime > TimeSpan.Zero);
        Assert.Collection(u.Users,
            m => Assert.Equal(("Ray usage test", "ray-usage-test", 2, 1), (m.DisplayName, m.Mod, m.Rays, m.Refused)),
            k => Assert.Equal(("Kiln", (string?)null, 1, 1), (k.DisplayName, k.Mod, k.Rays, k.Refused)));
        Assert.Equal(u.Time, u.Users[0].Time + u.Users[1].Time);

        kiln.Step();
        var quiet = kiln.Run(Queries.RayUsage)!;  // a step without a ray: its number, nothing used
        Assert.Equal(asked + 1, quiet.Step);
        Assert.Equal((0, 0, TimeSpan.Zero), (quiet.Rays, quiet.Refused, quiet.Time));
        Assert.Empty(quiet.Users);
    }

    [Fact]
    public void A_mod_unloaded_since_keeps_its_name_in_the_step_it_used()
    {
        using var kiln = Started(maxRays: 64);
        var mod = kiln.Load<RayMod>(new ModManifest("ray-usage-gone"));
        kiln.Step(2);
        Assert.True(kiln.As(mod, () => Queries.GroundBelow(A)).Ok);
        kiln.Unload(mod, checkCollected: false);
        kiln.Step();
        var gone = Assert.Single(kiln.Run(Queries.RayUsage)!.Users);
        Assert.Equal(("ray-usage-gone", "ray-usage-gone"), (gone.DisplayName, gone.Mod));  // no Name in the manifest: the id
    }

    [Fact]
    public void An_owner_that_is_no_mod_shows_its_number()
    {
        Assert.Equal("Kiln", RayBudgetUser.DisplayNameOf(0));
        Assert.Equal("Owner 987654321", RayBudgetUser.DisplayNameOf(987654321));
    }

    [Fact]
    public void No_reading_before_the_world_runs_its_first_step_and_none_off_the_tick_thread()
    {
        using var kiln = Started(maxRays: 64);
        Assert.Null(kiln.Run(Queries.RayUsage));
        kiln.Step();
        var first = kiln.Run(Queries.RayUsage)!;
        Assert.Equal(0ul, first.Step);  // the world's first step runs: none finished yet
        Assert.Empty(first.Users);
        Assert.Throws<InvalidOperationException>(() => Queries.RayUsage());
    }
}
