// SPDX-License-Identifier: MIT
// Progression and knowledge changes wait up to 3 s for the player's game to latch its Steam guard. Done to the player's
// entity after that wait, they went to whoever had the slot by then: an admin's XP, skill points or knowledge for a player
// who left landed on the next one. The change happens only for the same session (handle and join step).
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class GuardWaitSessionTests
{
    [Fact]
    public void Chat_checks_the_player_after_returning_to_the_tick_thread() =>
        GodReleaseTests.RunIsolated(nameof(GuardWaitScenario.Chat), typeof(GuardWaitScenario));

    private static Player In(uint handle, ulong joined) =>
        new() { Entity = new EntityId(3), Name = "p", Handle = handle, JoinedStep = joined, State = PlayerState.InGame };

    [Fact]
    public void Only_the_same_session_of_the_slot_counts_after_the_wait()
    {
        var alice = In(7, 1000);
        Assert.True(Ops.SameSession(alice, In(7, 1000)));
        Assert.False(Ops.SameSession(alice, In(8, 5000)));    // Bob has slot 3 now
        Assert.False(Ops.SameSession(alice, In(7, 5000)));    // Alice again, but rejoined: another session
        Assert.False(Ops.SameSession(alice, null));            // gone
        Assert.False(Ops.SameSession(alice, alice with { State = PlayerState.Joining }));
        Assert.False(Ops.SameSession(alice, alice with { Entity = new EntityId(4) }));
        Assert.False(Ops.SameSession(alice with { SteamId = 101 }, alice with { SteamId = 102 }));
    }
}

public static class GuardWaitScenario
{
    public sealed class ChatAdmin : Mod
    {
        public override void OnLoad()
        {
            Ops.TickScheduler = Context.Scheduler;
            Commands.RegisterAll(new ProgressionCommands());
        }
    }

    public static void Chat()
    {
        using var kit = new KilnHarness();
        kit.Load<ChatAdmin>(new ModManifest("chat-admin"));
        var admin = kit.Players.Join("Ada", 76561198000000001UL, PlayerPermissions.KickBan);
        var target = kit.Players.Join("Sam");
        kit.Step(2);
        var requested = kit.Run(() => Players.Find(target.Entity)!);
        foreach (var command in new[] { "xp Sam 1", "level Sam 2", "skillpoints Sam 1", "skill Sam respec" })
            Assert.Null(kit.RunCommand(admin, command).Error);
        Assert.True(target.Leave());
        kit.Step(6);
        Assert.Equal(4, admin.Chat.Count(l => l.Text.Contains("Sam left", StringComparison.Ordinal)));
        var next = kit.Players.Join("Jo");
        kit.Step(2);
        Assert.Equal(target.Entity, next.Entity);
        kit.Run(() =>
        {
            Assert.Throws<AdminError>(() => Ops.StillThere(requested));
            Assert.Throws<AdminError>(() => Ops.StillThere(requested, started: true));
            Ops.StillThere(Players.Find(next.Entity)!);
        });
    }
}
