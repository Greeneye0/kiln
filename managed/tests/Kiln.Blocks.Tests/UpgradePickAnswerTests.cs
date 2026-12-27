// SPDX-License-Identifier: MIT
// A pick from the upgrade window is always answered: the client shows "Upgrading..." (its buttons off) until the server
// answers, and only a new window ended that. A pick that failed with an exception was answered with nothing, and every
// refusal (window closed, too far, item gone, upgrades off) with a notice only: the window stayed on "Upgrading...".
using System.Collections;
using System.Reflection;
using Kiln;
using Xunit;

namespace Kiln.BlockTests;

[Collection("upgrade stations")]
public sealed class UpgradePickAnswerTests : IDisposable
{
    private static readonly EntityId Player = new(7), Anvil = new(70);
    private static readonly UpgradeStations.Station S = new("anvil-mod", "anvil", "anvil-mod:rule", UpgradeTarget.Choose, 4, "Anvil");
    private readonly Func<EntityId, WorldPosition?> _position = UpgradeStations.PositionOf;
    private readonly List<UpgradeNotice> _told = [];
    private readonly List<UpgradeMenu> _menus = [];
    private readonly (Action<EntityId, UpgradeNotice>, Action<EntityId, UpgradeMenu>, Func<EntityId, IReadOnlyList<InventorySlot>>) _was =
        (UpgradeStations.SendNotice, UpgradeStations.SendMenu, UpgradeStations.SlotsOf);

    public UpgradePickAnswerTests()
    {
        UpgradeStations.SendNotice = (_, n) => _told.Add(n);
        UpgradeStations.SendMenu = (_, m) => _menus.Add(m);
        UpgradeStations.SlotsOf = _ => [];
    }

    public void Dispose()
    {
        (UpgradeStations.SendNotice, UpgradeStations.SendMenu, UpgradeStations.SlotsOf) = _was;
        UpgradeStations.PositionOf = _position;
        UpgradeStations.Reset();
    }

    [Fact]
    public void A_pick_that_fails_is_logged_and_told_not_left_unanswered()
    {
        UpgradeStations.OpenMenu(Player, Anvil, S).GetAwaiter().GetResult();
        var token = Assert.Single(_menus).Token;
        // the window offered item 500#9; reading where the station is now fails
        var sessions = (IDictionary)typeof(UpgradeStations).GetField("Sessions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var offered = (HashSet<(uint, ulong)>)sessions[Player.Value]!.GetType().GetProperty("Offered")!.GetValue(sessions[Player.Value])!;
        offered.Add((500, 9));
        UpgradeStations.PositionOf = _ => throw new InvalidOperationException("no world");
        var pick = UpgradeStations.Pick(Player, new UpgradePick(token, 500, 9, 0x77));
        Assert.Null(pick.GetAwaiter().GetResult());
        Assert.False(Assert.Single(_told).Ok);
    }

    [Fact]
    public void A_pick_that_never_leaves_the_client_ends_the_wait()
    {
        var waiting = typeof(UpgradeWindow).GetField("_waiting", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            UpgradeWindow.Submit(new UpgradePick(1, 500, 9, 0x77), _ => false);
            Assert.False((bool)waiting.GetValue(null)!);
            UpgradeWindow.Submit(new UpgradePick(1, 500, 9, 0x77), _ => throw new InvalidOperationException());
            Assert.False((bool)waiting.GetValue(null)!);
        }
        finally { waiting.SetValue(null, false); }
    }

    [Fact]
    public void A_missing_reply_cannot_leave_a_window_waiting_past_its_lifetime()
    {
        var before = Environment.TickCount64;
        try
        {
            UpgradeWindow.Submit(new UpgradePick(1, 500, 9, 0x77), _ => true);
            Assert.False(UpgradeWindow.ExpireWait(before));
            Assert.True(UpgradeWindow.ExpireWait(Environment.TickCount64 + (long)UpgradeStations.MenuLife.TotalMilliseconds + 1));
            Assert.False(UpgradeWindow.ExpireWait(long.MaxValue));
        }
        finally { UpgradeWindow.Toast(new UpgradeNotice("", false)); }
    }

    [Fact]
    public void A_pick_from_an_earlier_world_is_closed_even_when_the_station_and_slot_match()
    {
        using var phase = new ServerPhaseScope();
        UpgradeStations.OpenMenu(Player, Anvil, S).GetAwaiter().GetResult();
        var token = Assert.Single(_menus).Token;
        Lifecycle.Phase = ServerPhase.Booting;
        Assert.Null(UpgradeStations.Pick(Player, new UpgradePick(token, 500, 9, 0x77)).GetAwaiter().GetResult());
        Assert.Contains("closed", Assert.Single(_told).Text);
    }

    [Fact]
    public void Any_answer_of_the_server_ends_the_windows_wait()
    {
        var waiting = typeof(UpgradeWindow).GetField("_waiting", BindingFlags.Static | BindingFlags.NonPublic)!;
        waiting.SetValue(null, true);
        try
        {
            UpgradeWindow.Toast(new UpgradeNotice("That item is no longer in your inventory.", false));
            Assert.False((bool)waiting.GetValue(null)!);
        }
        finally { waiting.SetValue(null, false); }
    }
}
