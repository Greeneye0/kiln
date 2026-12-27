// SPDX-License-Identifier: MIT
// An ability's id is the same in any letter case (Register, Cast and the keys find it so): CooldownLeft and ResetCooldown
// too. They looked the cooldown up as written, so ResetCooldown(player, "Fireball") of a "fireball" did nothing.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class AbilityCooldownIdTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cast_limits_follow_the_account_across_slots(bool castLock)
    {
        using var kiln = new KilnHarness();
        ulong steam = castLock ? 76561190000000971UL : 76561190000000973UL;
        var ada = kiln.Players.Join("Ada", steam, position: new WorldPosition());
        kiln.Step(2);
        var id = castLock ? "cd-test:lock" : "cd-test:delay";
        using var spell = kiln.Run(() => Abilities.Register(new AbilityDefinition
        {
            Id = id, OnCast = static _ => Task.CompletedTask,
            CastTime = castLock ? TimeSpan.FromMinutes(1) : default,
            Cooldown = castLock ? default : TimeSpan.FromMinutes(1),
        }));
        Assert.True(kiln.Run(() => Abilities.Cast(ada.Entity, id)).Ok);
        Assert.True(ada.Leave());
        kiln.Step();
        var bob = kiln.Players.Join("Bob", steam + 1, position: new WorldPosition());
        var back = kiln.Players.Join("Ada", steam, position: new WorldPosition());
        kiln.Step(2);
        Assert.Equal(ada.Entity, bob.Entity);
        Assert.NotEqual(ada.Entity, back.Entity);
        Assert.Equal(TimeSpan.Zero, kiln.Run(() => Abilities.CooldownLeft(bob.Entity, id)));
        kiln.Run(() => Abilities.ResetCooldown(bob.Entity, id));
        Assert.True(kiln.Run(() => Abilities.Cast(bob.Entity, id)).Ok);
        var blocked = kiln.Run(() => Abilities.Cast(back.Entity, id));
        Assert.False(blocked.Ok);
        if (castLock) Assert.Equal("busy casting", blocked.Reason);
        else Assert.True(blocked.CooldownLeft > TimeSpan.Zero);
    }

    [Fact]
    public void A_cooldown_is_read_and_ended_by_the_id_in_any_letter_case()
    {
        using var kiln = new KilnHarness();
        var ada = kiln.Players.Join("Ada", 76561190000000001, position: new WorldPosition(0, 0, 0));
        kiln.Step(2);
        using var nova = kiln.Run(() => Abilities.Register(new AbilityDefinition
        {
            Id = "cd-test:nova", Cooldown = TimeSpan.FromMinutes(1), OnCast = static _ => Task.CompletedTask,
        }));
        var first = kiln.Run(() => Abilities.Cast(ada.Entity, "CD-Test:Nova"));
        Assert.True(first.Ok, first.Reason);
        Assert.True(kiln.Run(() => Abilities.CooldownLeft(ada.Entity, "CD-TEST:NOVA")) > TimeSpan.FromSeconds(50));
        Assert.False(kiln.Run(() => Abilities.Cast(ada.Entity, "cd-test:nova")).Ok);

        kiln.Run(() => Abilities.ResetCooldown(ada.Entity, "Cd-Test:Nova"));
        Assert.Equal(TimeSpan.Zero, kiln.Run(() => Abilities.CooldownLeft(ada.Entity, "cd-test:nova")));
        var again = kiln.Run(() => Abilities.Cast(ada.Entity, "cd-test:nova"));
        Assert.True(again.Ok, again.Reason);
        kiln.Run(nova.Dispose);
        using var reloaded = kiln.Run(() => Abilities.Register(new AbilityDefinition
        {
            Id = "CD-TEST:NOVA", Cooldown = TimeSpan.FromMinutes(1), OnCast = static _ => Task.CompletedTask,
        }));
        Assert.False(kiln.Run(() => Abilities.Cast(ada.Entity, "cd-test:nova")).Ok);
        kiln.Run(() => Abilities.ResetCooldown(ada.Entity, "Cd-Test:Nova"));
        Assert.Equal(TimeSpan.Zero, kiln.Run(() => Abilities.CooldownLeft(ada.Entity, "cd-test:nova")));
    }
}
