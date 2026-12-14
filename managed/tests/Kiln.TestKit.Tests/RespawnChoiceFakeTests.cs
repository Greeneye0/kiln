// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class RespawnChoiceFakeTests
{
    [Fact]
    public async Task The_shared_preference_checks_the_caller_and_is_scoped_to_one_world()
    {
        var altar = new EntityId(700);
        var denied = new EntityId(701);
        var id = Guid.NewGuid();
        using (var kiln = new KilnHarness())
        {
            kiln.Boot();
            var visitor = kiln.Players.Join("Visitor");
            var builder = kiln.Players.Join("Builder", rights: PlayerPermissions.ExtendBase);
            kiln.AddRespawnAltar(altar, id, new WorldPosition(2, 3, 4));
            kiln.AddRespawnAltar(denied, Guid.NewGuid(), new WorldPosition(5, 3, 4), denyChanges: true);
            kiln.Step(2);
            Assert.Null(kiln.Run(Players.PreferredRespawnAltar));
            Assert.False((await kiln.Run(() => Players.SetRespawnAltar(visitor.Entity, altar))).Ok);
            var result = await kiln.Run(() => Players.SetRespawnAltar(builder.Entity, altar));
            Assert.True(result.Ok, result.Reason);
            Assert.Equal(id, result.Current!.BaseId);
            Assert.False((await kiln.Run(() => Players.SetRespawnAltar(builder.Entity, denied))).Ok);
            Assert.Equal(altar, kiln.Run(Players.PreferredRespawnAltar)!.Altar);
        }

        using var next = new KilnHarness();
        next.Boot();
        Assert.Null(next.Run(Players.PreferredRespawnAltar));
    }

    [Fact]
    public async Task A_joined_client_cannot_make_a_world_choice()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { Side = HarnessSide.JoinedClient });
        kiln.Boot();
        var player = kiln.Players.Join("Builder", rights: PlayerPermissions.ExtendBase);
        var altar = new EntityId(700);
        kiln.AddRespawnAltar(altar, Guid.NewGuid(), new WorldPosition(1, 2, 3));
        kiln.Step(2);
        Assert.False((await kiln.Run(() => Players.SetRespawnAltar(player.Entity, altar))).Ok);
        Assert.Null(kiln.Run(Players.PreferredRespawnAltar));
    }

    [Fact]
    public async Task An_unusable_protection_position_cannot_set_the_world_choice()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var player = kiln.Players.Join("Builder", rights: PlayerPermissions.ExtendBase);
        var altar = new EntityId(700);
        kiln.AddRespawnAltar(altar, Guid.NewGuid(), new WorldPosition(1, double.NaN, 3));
        kiln.Step(2);
        var result = await kiln.Run(() => Players.SetRespawnAltar(player.Entity, altar));
        Assert.False(result.Ok);
        Assert.Contains("position", result.Reason);
        Assert.Null(kiln.Run(Players.PreferredRespawnAltar));
    }
}
