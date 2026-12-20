// SPDX-License-Identifier: MIT
// Players.Revive's runner in Kiln.Abilities (since 0.2.0-dev.33.23): the configs of Kiln's revive program, how its answer
// is judged, that the shipped program has the variables Kiln reads where it reads them, the players.revive row, and the
// connection to Kiln.Players. Also Kiln.Combat's side: telling a revive, a heal and a give-up apart (PlayerReviveWatch)
// and the combat.revives row. The game's own revive, heal and respawn are the lab's.
using System.Runtime.CompilerServices;
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class PlayerReviveRunnerTests
{
    private static readonly EntityId Ada = new(101), Bo = new(102);

    // ---- the program's configs and answer ----------------------------------------------------------------------------

    [Fact]
    public void A_reviver_in_the_world_is_copied_from_and_named()
    {
        var c = Abilities.ReviveConfigs(Ada, 0.5f, Bo, reviverInWorld: true);
        Assert.Equal(Ada, c[Abilities.ReviveTargetVar]);
        Assert.Equal(Bo, c[Abilities.ReviveReviverVar]);
        Assert.Equal(0.5f, c[Abilities.ReviveShareVar]);
        Assert.Equal(true, c[Abilities.ReviveCopyVar]);
    }

    [Theory]
    [InlineData(0u, true)]     // no reviver
    [InlineData(101u, true)]   // the player themselves
    [InlineData(102u, false)]  // a reviver that is not in the world
    public void Without_a_reviver_in_the_world_nothing_is_copied_and_nobody_is_named(uint reviver, bool inWorld)
    {
        var c = Abilities.ReviveConfigs(Ada, 1f, new EntityId(reviver), inWorld);
        Assert.Equal(EntityId.None, c[Abilities.ReviveReviverVar]);
        Assert.Equal(false, c[Abilities.ReviveCopyVar]);
        Assert.Equal(1f, c[Abilities.ReviveShareVar]);
    }

    [Theory]
    [InlineData(true, true, null, false, 0ul, (int)Abilities.ReviveState.Waiting)]
    [InlineData(true, true, false, false, 5ul, (int)Abilities.ReviveState.Waiting)]
    [InlineData(true, true, true, true, 2ul, (int)Abilities.ReviveState.Revived)]
    [InlineData(true, true, true, false, 2ul, (int)Abilities.ReviveState.NotDowned)]
    [InlineData(true, false, true, true, 2ul, (int)Abilities.ReviveState.Revived)]   // read before it went: still the answer
    [InlineData(true, false, null, false, 2ul, (int)Abilities.ReviveState.Gone)]
    [InlineData(true, true, false, false, Abilities.ReviveTimeoutSteps + 1, (int)Abilities.ReviveState.TimedOut)]
    [InlineData(true, true, false, false, Abilities.ReviveTimeoutSteps, (int)Abilities.ReviveState.Waiting)]
    [InlineData(false, true, true, true, 2ul, (int)Abilities.ReviveState.WorldClosed)]
    public void A_revive_is_judged_from_its_programs_answer(bool running, bool exists, bool? done, bool revived, ulong age, int expected) =>
        Assert.Equal((Abilities.ReviveState)expected, Abilities.JudgeRevive(running, exists, done, revived, age));

    [Fact]
    public void Every_end_but_a_revive_says_why()
    {
        Assert.Null(Abilities.ReviveReasonOf(Abilities.ReviveState.Revived));
        Assert.Null(Abilities.ReviveReasonOf(Abilities.ReviveState.Waiting));
        foreach (var s in new[] { Abilities.ReviveState.NotDowned, Abilities.ReviveState.Gone, Abilities.ReviveState.WorldClosed, Abilities.ReviveState.TimedOut })
            Assert.False(string.IsNullOrEmpty(Abilities.ReviveReasonOf(s)));
        Assert.Contains("not downed", Abilities.ReviveReasonOf(Abilities.ReviveState.NotDowned));
    }

    private static readonly string[] Names =
        [Abilities.ReviveTargetVar, Abilities.ReviveReviverVar, Abilities.ReviveShareVar, Abilities.ReviveCopyVar, Abilities.ReviveRevivedVar, Abilities.ReviveDoneVar];

    private static ImpactVariable[] ShippedVariables()
    {
        var model = ImpactProgramModel.Decode(Abilities.ReviveBlob);
        var named = Names.ToDictionary(AbilitiesNative.Fnv);
        return model.Vars.Select((v, i) => new ImpactVariable(i, v.Name, v.Config, v.Type, v.Size, v.Offset, named.GetValueOrDefault(v.Name, ""))).ToArray();
    }

    [Fact]
    public void The_shipped_program_has_the_variables_Kiln_sets_and_reads_where_it_reads_them()
    {
        var vars = ShippedVariables();
        Assert.True(Abilities.ReviveVariablesMatch(vars));
        Assert.Equal(Abilities.ReviveProgram, ImpactProgramModel.Decode(Abilities.ReviveBlob).Guid);
        // another program's layout (an answer moved) is not Kiln's
        var done = Abilities.FindVar(vars, Abilities.ReviveDoneVar)!;
        var moved = vars.ToArray();
        moved[done.Index] = done with { Index = done.Index + 1 };
        Assert.False(Abilities.ReviveVariablesMatch(moved));
        Assert.False(Abilities.ReviveVariablesMatch(vars.Where(v => v.Name != Abilities.ReviveShareVar).ToArray()));
    }

    [Fact]
    public void Kiln_Abilities_connects_Players_Revive_when_it_loads()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(Abilities).Module.ModuleHandle);
        Assert.NotNull(Players.ReviveRunner);
    }

    // ---- players.revive ----------------------------------------------------------------------------------------------

    private static readonly (CapabilityState, CapabilityReason, string) BuffsOn = (CapabilityState.Available, CapabilityReason.None, "");

    [Fact]
    public void The_row_is_the_buffs_row_on_a_server_with_players_states_and_a_world()
    {
        Assert.Equal(BuffsOn, ReviveConnect.Decide(false, BuffsOn, true, true, true));
        var pending = (CapabilityState.Pending, CapabilityReason.None, "waiting for a world");
        Assert.Equal(pending, ReviveConnect.Decide(false, pending, true, true, true));
    }

    [Fact]
    public void The_row_is_off_on_a_joined_game_without_buffs_or_without_a_service_it_reads()
    {
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide, ReviveConnect.JoinedText), ReviveConnect.Decide(true, BuffsOn, true, true, true));
        var off = (CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "no impact hooks");
        Assert.Equal(off, ReviveConnect.Decide(false, off, true, true, true));
        Assert.Equal(CapabilityReason.ServiceMissing, ReviveConnect.Decide(false, BuffsOn, false, true, true).Reason);
        Assert.Contains("kiln.playerstate", ReviveConnect.Decide(false, BuffsOn, true, false, true).Text);
        Assert.Contains("kiln.world", ReviveConnect.Decide(false, BuffsOn, true, true, false).Text);
    }

    // ---- combat.revives and the give-up (Kiln.Combat) ---------------------------------------------------------------

    [Fact]
    public void The_combat_revives_row_follows_the_status_byte()
    {
        Assert.Equal(CapabilityState.Available, CombatCaps.DecideRevives(true, true).State);
        var old = CombatCaps.DecideRevives(true, false);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.SymbolMissing), (old.State, old.Reason));
        Assert.Contains("RevivedPlayerEvent", old.Text);
        var none = CombatCaps.DecideRevives(false, false);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceMissing), (none.State, none.Reason));
    }

    private static CombatNative.Event Ev(uint kind, uint player, ulong step, int after = 0) => new()
    {
        Kind = kind, Target = player, Step = step, HealthAfter = after, HealthMax = 150, IsPlayer = 1,
        Position = new CombatNative.Vec3 { X = 1, Y = 2, Z = 3 },
    };

    [Fact]
    public void A_downed_player_back_with_a_revive_in_the_same_or_a_nearby_step_was_revived_not_healed()
    {
        var w = new PlayerReviveWatch();
        // the revive reported first
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 2));
        Assert.Null(w.OnBack(Ev(CombatNative.Respawned, 101, 12, 75), 3));
        Assert.Equal(0, w.Count);
        // the state cleared first, the revive a few calls later
        w.OnDowned(Ev(CombatNative.Died, 101, 20), 10);
        Assert.Null(w.OnBack(Ev(CombatNative.Respawned, 101, 22, 75), 12));
        Assert.Null(w.Due(12 + PlayerGaveUpEvent.WindowSteps - 1));
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 14));
        Assert.Null(w.Due(100));
        Assert.Null(w.OnTeleport(101));  // a teleport after the revive: not a give-up
        Assert.Equal(0, w.Count);
    }

    [Fact]
    public void A_revive_Kiln_started_is_Kilns_for_a_while_and_then_the_games()
    {
        var w = new PlayerReviveWatch();
        w.OnKilnRevive(101, 5);
        Assert.Equal(PlayerReviveKind.KilnRevive, w.OnRevived(101, 6));
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 7));  // used up
        w.OnKilnRevive(101, 10);
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(102, 11));  // another player's
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 11 + PlayerReviveWatch.KilnReviveFor));  // too late: the game's
        w.OnKilnRevive(101, 100);
        Assert.Equal(1, w.Count);
        Assert.Null(w.Due(101 + PlayerReviveWatch.KilnReviveFor));  // one that sent nothing is forgotten
        Assert.Equal(0, w.Count);
    }

    [Fact]
    public void A_downed_player_back_with_no_revive_and_no_teleport_within_the_window_was_healed_where_they_lay()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        Assert.Null(w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30));
        Assert.Null(w.Due(30 + PlayerGaveUpEvent.WindowSteps - 1));
        var r = Assert.Single(w.Due(30 + PlayerGaveUpEvent.WindowSteps)!);
        Assert.Equal((Ada, PlayerReviveKind.Heal, EntityId.None, 150, 150, 40ul), (r.Player, r.Kind, r.Reviver, r.Health, r.HealthMax, r.Step));
        Assert.Equal(new WorldPosition(1, 2, 3), r.Position);
        Assert.Equal(0, w.Count);
        Assert.Null(w.Due(1000));
    }

    [Fact]
    public void A_downed_player_teleported_before_or_after_they_are_back_gave_up()
    {
        var w = new PlayerReviveWatch();
        // the respawn's teleport first, then the state clears: a give-up at once
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        Assert.Null(w.OnTeleport(101));
        var g = w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30);
        Assert.Equal((Ada, 150, 150, 40ul, 10ul), (g!.Player, g.Health, g.HealthMax, g.Step, g.DownedStep));
        Assert.Equal(0, w.Count);
        // the state clears first, the teleport inside the window
        w.OnDowned(Ev(CombatNative.Died, 101, 50), 40);
        Assert.Null(w.OnBack(Ev(CombatNative.Respawned, 101, 60, 150), 50));
        var late = w.OnTeleport(101);
        Assert.Equal((Ada, 60ul, 50ul), (late!.Player, late.Step, late.DownedStep));
        Assert.Null(w.Due(1000));
        Assert.Equal(0, w.Count);
        // a teleport of someone not downed
        Assert.Null(w.OnTeleport(102));
    }

    [Fact]
    public void A_player_down_again_inside_the_window_is_decided_at_once_and_a_stranger_is_nobodys_business()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30);
        var healed = Assert.IsType<PlayerRevivedEvent>(w.OnDowned(Ev(CombatNative.Died, 101, 42), 32));
        Assert.Equal((Ada, PlayerReviveKind.Heal, 40ul), (healed.Player, healed.Kind, healed.Step));
        Assert.Equal(1, w.Count);  // down again: watched again
        // a revive, a back or a teleport never seen going down: nothing to tell
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(102, 33));
        Assert.Null(w.OnBack(Ev(CombatNative.Respawned, 102, 50, 1), 40));
        Assert.Equal(1, w.Count);
        // teleported while down and down again before they were back: never back, nothing to tell
        Assert.Null(w.OnTeleport(101));
        Assert.Null(w.OnDowned(Ev(CombatNative.Died, 101, 60), 50));
        Assert.Equal(1, w.Count);
    }

    [Fact]
    public void A_player_down_and_never_back_is_forgotten_after_a_day_of_steps()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        Assert.Null(w.Due(1 + PlayerReviveWatch.ForgetAfter));
        Assert.Equal(1, w.Count);
        Assert.Null(w.Due(2 + PlayerReviveWatch.ForgetAfter));
        Assert.Equal(0, w.Count);
    }

    [Theory]
    [InlineData(PlayerReviveKind.Revive, "Revived by a friend")]
    [InlineData(PlayerReviveKind.KilnRevive, "Revived by a mod")]
    [InlineData(PlayerReviveKind.Heal, "Healed back up")]
    [InlineData((PlayerReviveKind)7, "Revive kind 7")]
    public void Each_kind_has_a_name_for_players(PlayerReviveKind kind, string name) => Assert.Equal(name, kind.DisplayName());
}
