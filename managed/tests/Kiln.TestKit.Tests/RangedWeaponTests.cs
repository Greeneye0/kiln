// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class RangedWeaponTests
{
    private static readonly EntityId Me = new(1), Friend = new(2);
    private static readonly RangedWeapon Away = new(RangedWeaponStep.Holster, RangedWeaponKind.None, default);
    private static readonly RangedWeapon Bow = new(RangedWeaponStep.Aim, RangedWeaponKind.Bow, new(42));
    private static readonly RangedWeapon Staff = new(RangedWeaponStep.Aim, RangedWeaponKind.Staff, new(43));
    private static readonly RangedWeapon Wand = new(RangedWeaponStep.Holster, RangedWeaponKind.Wand, new(44));

    [Fact]
    public void Late_listener_reads_the_hand_and_only_hears_changes()
    {
        using var kit = new KilnHarness();
        var hands = kit.RangedWeapons;
        hands.Set(Me, Away);
        hands.Set(Friend, Wand);
        kit.Step(2);
        Assert.Equal(0, hands.Reads);
        Assert.True(Capabilities.Is(Client.RangedWeaponCapability));
        Assert.False(Client.GetRangedWeapon(new(5)).Known);
        Assert.True(Client.GetRangedWeapon(Friend).InHand);
        Assert.Equal(Away, Client.GetRangedWeapon(Me));
        Assert.True(Away.Known);
        Assert.False(Away.InHand);
        var reads = hands.Reads;
        kit.Step();
        Assert.Equal(reads, hands.Reads);
        var seen = new List<(EntityId, RangedWeapon)>();
        void Changed(EntityId player, RangedWeapon now) => seen.Add((player, now));
        Client.RangedWeaponChanged += Changed;
        try
        {
            kit.Step();
            Assert.Empty(seen);
            hands.Set(Me, Bow);
            kit.Step();
            hands.Set(Me, Bow); // replication catches up
            kit.Step();
            hands.Set(Me, Staff);
            hands.Set(Friend, Away);
            kit.Step();
            Assert.Equal([(Me, Bow), (Me, Staff), (Friend, Away)], seen);
            var late = 0;
            void Later(EntityId _, RangedWeapon __) => late++;
            Client.RangedWeaponChanged += Later;
            try
            {
                kit.Step();
                Assert.Equal(0, late);
                Assert.Equal(Staff, Client.GetRangedWeapon(Me));
                hands.Remove(Friend);
                kit.Step(2);
                Assert.Equal(1, late);
                Assert.Equal((Friend, default(RangedWeapon)), seen[^1]);
            }
            finally { Client.RangedWeaponChanged -= Later; }
        }
        finally { Client.RangedWeaponChanged -= Changed; }
        reads = hands.Reads;
        kit.Step(2);
        Assert.Equal(reads, hands.Reads);
    }

    [Fact]
    public void Reuse_teleport_and_world_boundaries_end_the_old_observation_once()
    {
        using var kit = new KilnHarness();
        var hands = kit.RangedWeapons;
        hands.Set(Friend, Bow, occupant: 77);
        var seen = new List<RangedWeapon>();
        void Changed(EntityId player, RangedWeapon now) => seen.Add(now);
        Client.RangedWeaponChanged += Changed;
        try
        {
            kit.Step();
            hands.Set(Friend, Bow, occupant: 78);
            kit.Step(2);
            Assert.Equal([default, Bow], seen);
            hands.Set(Friend, Staff, occupant: 78, travel: 1);
            kit.Step(2);
            Assert.Equal([default, Bow, default, Staff], seen);
            hands.ChangeWorld();
            kit.Step(2);
            Assert.Equal([default, Bow, default, Staff, default], seen);
            Assert.False(Client.GetRangedWeapon(Friend).Known);
            hands.Set(Friend, Away);
            kit.Step(2);
            Assert.Equal(Away, seen[^1]);
            kit.Capabilities.Override(Client.RangedWeaponCapability, false);
            Assert.False(Client.GetRangedWeapon(Friend).Known);
        }
        finally { Client.RangedWeaponChanged -= Changed; }
    }

    [Fact]
    public void A_reloaded_mod_keeps_no_handlers_or_old_hands()
    {
        using var kit = new KilnHarness();
        var mod = kit.Load<TkEvents.TkEventsMod>(new ModManifest("tk-events"));
        kit.Step();
        for (var i = 0; i < 2; i++)
        {
            kit.RangedWeapons.Set(Friend, Away);
            kit.Run(() => Mods.Send("tk-events", "ranged", ""));
            kit.Step();
            kit.RangedWeapons.Set(Friend, Bow);
            kit.Step();
            Assert.Equal(i + 1, kit.Lines("tk-events", "ranged:").Count(s => s == "ranged: 2 Bow True"));
            kit.Unload(mod);
            var reads = kit.RangedWeapons.Reads;
            kit.Step();
            Assert.Equal(reads, kit.RangedWeapons.Reads);
            if (i == 0) { kit.Reload(mod); kit.Step(); }
        }
    }

    [Fact]
    public void Five_faults_remove_only_the_bad_handler()
    {
        using var kit = new KilnHarness();
        var bad = 0;
        var good = 0;
        void Fails(EntityId _, RangedWeapon __) { bad++; throw new Exception("failure"); }
        void Works(EntityId _, RangedWeapon __) => good++;
        Client.RangedWeaponChanged += Fails;
        Client.RangedWeaponChanged += Works;
        try
        {
            kit.Step();
            for (var n = 0; n < 6; n++)
            {
                kit.RangedWeapons.Set(Friend, n % 2 == 0 ? Staff : Bow);
                kit.Step();
            }
            Assert.Equal(5, bad);
            Assert.Equal(6, good);
        }
        finally
        {
            Client.RangedWeaponChanged -= Works;
            Client.RangedWeaponChanged -= Fails;
        }
    }
}
