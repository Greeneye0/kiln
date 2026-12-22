// SPDX-License-Identifier: MIT
// Late calls into Players.Joined, Left and JoinedOrPresent (since 1.0): a mod that already unloaded subscribes to nothing.
using System.Collections;
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class PlayersEventsLateCallTests
{
    private static int States() =>
        ((ICollection)typeof(Players).GetField("_mods", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Count;

    private static ModContext Mod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), 0x53, ".");

    internal static class ModCode
    {
        public static void Subscribe()
        {
            Players.Joined += OnPlayer;
            Players.Left += OnPlayer;
            Players.JoinedOrPresent += OnPlayer;
            Players.Joined -= OnPlayer;
        }

        private static void OnPlayer(Player player) { }
    }

    [Fact]
    public void A_late_subscription_adds_nothing_and_throws_nothing()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        LateCalls.LateCall(Mod("late-join"), ModCode.Subscribe, States);
    }

    [Fact]
    public void A_late_subscription_keeps_nothing_of_the_mod()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var left = LateCalls.FromModCode(() => Mod("kept-join"), typeof(ModCode), nameof(ModCode.Subscribe));
        Assert.True(LateCalls.Collected(left));
    }
}
