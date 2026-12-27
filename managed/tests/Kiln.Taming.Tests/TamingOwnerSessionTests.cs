// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]
public sealed class TamingOwnerSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reused_slot_does_not_pay_for_the_departed_players_tame(bool stamped)
    {
        using var kiln = new KilnHarness();
        var first = kiln.Players.Join("first", 76561190000000001);
        kiln.Step(2);
        var world = new GameTamingWorld();
        var saved = kiln.Run(() => PlayerRef.Of(first.Entity));
        Assert.True(saved.Entity.HasSerial);
        if (!stamped) saved = saved with { Entity = new EntityRef(first.Entity, 0) };
        Assert.Equal(first.SteamId, kiln.Run(() => world.Owner(saved, out _)?.Player.SteamId));
        first.Leave();
        kiln.Step();
        var second = kiln.Players.Join("second", 76561190000000002);
        kiln.Step(2);
        Assert.Equal(first.Entity, second.Entity);
        Assert.Equal(second.SteamId, kiln.Run(() => Players.Find(first.Entity)?.SteamId));
        Assert.Null(kiln.Run(() => world.Owner(saved, out _)));
        var back = kiln.Players.Join("back", first.SteamId);
        kiln.Step(2);
        Assert.NotEqual(first.Entity, back.Entity);
        Assert.Equal(back.Entity, kiln.Run(() => world.Owner(saved, out _)?.Entity.Id));
    }
}
