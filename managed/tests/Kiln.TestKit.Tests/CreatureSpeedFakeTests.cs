// SPDX-License-Identifier: MIT
// The kit's kiln.combat.speed (KilnHarness.CreatureAttackSpeed, since 0.2.0-dev.33): Kiln.CreatureAttackSpeed's own code on
// it, driven by a test mod loaded twice (TkCreatureSpeed: two owners, unload), bodies the test places, refused values, a
// row switched off, a busy ledger, and harnesses one after another in one process (each its own server world session).
using TkCreatureSpeed;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class CreatureSpeedFakeTests
{
    private static IReadOnlyList<string> Run(KilnHarness kiln, string line)
    {
        var r = kiln.RunCommand(line);
        Assert.True(r.Ok, $"{line}: {r.Error}");
        return r.Output;
    }

    private static double Get(KilnHarness kiln, uint creature) =>
        double.Parse(Assert.Single(Run(kiln, $"tk-cs-a-get {creature}")), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Two_mods_values_multiply_and_an_unloaded_mods_value_goes()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var wolf = kiln.CreatureAttackSpeed.Place(new EntityId(5000));
        var a = kiln.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
        var b = kiln.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-b"));
        kiln.Step();
        Assert.Equal("Creature attack speed (test kit)", kiln.CreatureAttackSpeed.DisplayName);
        Assert.True(kiln.Run(() => CreatureAttackSpeed.Available));

        Assert.Equal(["set"], Run(kiln, "tk-cs-a-set 5000 2"));
        Assert.Equal(["set"], Run(kiln, "tk-cs-b-set 5000 1.5"));
        Assert.Equal(3.0, kiln.CreatureAttackSpeed.Rate(wolf.Id), 6);
        Assert.Equal(3.0, Get(kiln, 5000), 6);
        Assert.Equal(1, kiln.CreatureAttackSpeed.Rows);

        Assert.Equal(["set"], Run(kiln, "tk-cs-a-set 5000 4"));  // replaces a's own
        Assert.Equal(6.0, kiln.CreatureAttackSpeed.Rate(wolf.Id), 6);

        kiln.Unload(b);
        Assert.Equal(4.0, kiln.CreatureAttackSpeed.Rate(wolf.Id), 6);
        kiln.Unload(a);  // its OnUnload clears the creature it set; Kiln drops its values either way
        Assert.Equal(1.0, kiln.CreatureAttackSpeed.Rate(wolf.Id));
        Assert.Equal(0, kiln.CreatureAttackSpeed.Rows);
    }

    [Fact]
    public void Bad_values_players_and_unknown_ids_change_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.CreatureAttackSpeed.Place(new EntityId(5000));
        kiln.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
        kiln.Step();
        Assert.Equal(["refused ArgumentOutOfRangeException"], Run(kiln, "tk-cs-a-set 5000 0"));
        Assert.Equal(["refused ArgumentOutOfRangeException"], Run(kiln, "tk-cs-a-set 5000 -2"));
        Assert.Equal(["refused ArgumentOutOfRangeException"], Run(kiln, "tk-cs-a-set 5000 NaN"));
        Assert.Equal(["refused ArgumentOutOfRangeException"], Run(kiln, "tk-cs-a-set 5000 Infinity"));
        Assert.Equal(["refused ArgumentException"], Run(kiln, "tk-cs-a-set 5 2"));  // a player: ActionSpeed's
        Assert.Equal(["set"], Run(kiln, "tk-cs-a-set 777777 2"));                  // no body Kiln can follow: ignored
        Assert.Equal(0, kiln.CreatureAttackSpeed.Pushes);
        Assert.Equal(1.0, Get(kiln, 777777));
    }

    [Fact]
    public void A_body_that_goes_takes_its_value_and_the_next_body_starts_at_one()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var wolf = kiln.CreatureAttackSpeed.Place(new EntityId(0x80000005)).Id;  // ids above 1023, high bit too
        kiln.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
        kiln.Step();
        Run(kiln, $"tk-cs-a-set {wolf.Value} 0.5");
        kiln.CreatureAttackSpeed.Attack(wolf, 0x9E3779B9);
        Assert.Equal(0.5, kiln.CreatureAttackSpeed.Rate(wolf));

        kiln.CreatureAttackSpeed.Respawn(wolf);  // died; the id is another creature's now
        Assert.Equal(1.0, kiln.CreatureAttackSpeed.Rate(wolf));
        Assert.Equal(1.0, Get(kiln, wolf.Value));
        kiln.Step(30);                            // Kiln's body check
        Assert.Equal(0, kiln.CreatureAttackSpeed.Rows);

        Run(kiln, $"tk-cs-a-set {wolf.Value} 2");
        Assert.Equal(2.0, kiln.CreatureAttackSpeed.Rate(wolf));
        kiln.CreatureAttackSpeed.Remove(wolf);
        kiln.Step(30);
        Assert.Equal(0, kiln.CreatureAttackSpeed.Rows);
    }

    [Fact]
    public void The_row_switched_off_or_a_busy_ledger_refuses_a_set()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.CreatureAttackSpeed.Place(new EntityId(5000));
        var mod = kiln.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
        kiln.Step();
        kiln.CreatureAttackSpeed.Busy = true;
        Assert.Equal(["refused KilnUnavailableException"], Run(kiln, "tk-cs-a-set 5000 2"));
        kiln.CreatureAttackSpeed.Busy = false;
        Assert.Equal(["set"], Run(kiln, "tk-cs-a-set 5000 2"));

        kiln.Capabilities.Override("combat.creature_speed", false);
        Assert.False(kiln.Run(() => CreatureAttackSpeed.Available));
        Assert.Equal(["refused KilnUnavailableException"], Run(kiln, "tk-cs-a-set 5000 3"));
        Assert.False(kiln.Run(() => Capabilities.Is("combat.creature_speed")));
        kiln.Unload(mod);
        Assert.Equal(0, kiln.CreatureAttackSpeed.Rows);
    }

    [Fact]
    public void Worlds_one_after_another_in_one_process_start_clean()
    {
        // host A, then a joined client (no server world: refused), then host B, then A again: nothing carries over
        using (var a = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient }))
        {
            a.Step();
            a.CreatureAttackSpeed.Place(new EntityId(5000));
            a.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
            a.Step();
            Assert.True(a.Run(() => CreatureAttackSpeed.PresentationAvailable));
            Assert.Equal(["set"], Run(a, "tk-cs-a-set 5000 0.5"));
            Assert.Equal(0.5, a.CreatureAttackSpeed.Rate(new EntityId(5000)));
        }
        using (var joined = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.JoinedClient }))
        {
            joined.Step();
            joined.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
            joined.Step();
            Assert.False(joined.Run(() => CreatureAttackSpeed.Available));
            Assert.False(joined.Run(() => CreatureAttackSpeed.PresentationAvailable));
            Assert.Contains("replica", joined.Run(() => CreatureAttackSpeed.Reason));
            Assert.StartsWith("refused", Assert.Single(Run(joined, "tk-cs-a-set 5000 2")));
            Assert.Equal(1.0, Get(joined, 5000));
            Assert.Equal(0, joined.CreatureAttackSpeed.Pushes);
        }
        using (var b = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient }))
        {
            b.Step();
            b.CreatureAttackSpeed.Place(new EntityId(5000));
            b.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
            b.Step();
            Assert.Equal(1.0, Get(b, 5000));  // A's value is A's world's
            Assert.Equal(["set"], Run(b, "tk-cs-a-set 5000 3"));
            Assert.Equal(3.0, b.CreatureAttackSpeed.Rate(new EntityId(5000)));
        }
        using (var again = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.HostingClient }))
        {
            again.Step();
            again.CreatureAttackSpeed.Place(new EntityId(5000));
            again.Load<TkCreatureSpeedMod>(new ModManifest("tk-cs-a"));
            again.Step();
            Assert.True(again.Run(() => CreatureAttackSpeed.PresentationAvailable));
            Assert.Equal(1.0, Get(again, 5000));
            Assert.Equal(1.0, again.CreatureAttackSpeed.Rate(new EntityId(5000)));
            Assert.Equal(0, again.CreatureAttackSpeed.Pushes);
            Assert.Equal(["set"], Run(again, "tk-cs-a-set 5000 0.5"));
            Assert.Equal(0.5, again.CreatureAttackSpeed.Rate(new EntityId(5000)));
            Assert.Equal(1, again.CreatureAttackSpeed.Pushes);
        }
    }
}
