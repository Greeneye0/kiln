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
    public void A_standing_player_reviver_in_the_world_is_copied_from_and_named()
    {
        var c = Abilities.ReviveConfigs(Ada, 0.5f, Bo, reviverInWorld: true, reviverStanding: true);
        Assert.Equal(Ada, c[Abilities.ReviveTargetVar]);
        Assert.Equal(Bo, c[Abilities.ReviveReviverVar]);
        Assert.Equal(0.5f, c[Abilities.ReviveShareVar]);
        Assert.Equal(true, c[Abilities.ReviveCopyVar]);
    }

    // review 12-20: the copies are a player's shroud time, body heat and oxygen. A creature (an NPC casting a revives
    // effect) may have none of them, and a downed reviver may have none left (one who drowned or died in the shroud):
    // copying those would revive the player with no shroud time or no air. Such a reviver is named, nothing is copied.
    [Fact]
    public void A_reviver_that_is_not_a_standing_player_is_named_but_nothing_is_copied_from_it()
    {
        var c = Abilities.ReviveConfigs(Ada, 0.5f, Bo, reviverInWorld: true, reviverStanding: false);
        Assert.Equal(Bo, c[Abilities.ReviveReviverVar]);
        Assert.Equal(false, c[Abilities.ReviveCopyVar]);
    }

    [Theory]
    [InlineData(0u, true)]     // no reviver
    [InlineData(101u, true)]   // the player themselves
    [InlineData(102u, false)]  // a reviver that is not in the world
    public void Without_a_reviver_in_the_world_nothing_is_copied_and_nobody_is_named(uint reviver, bool inWorld)
    {
        var c = Abilities.ReviveConfigs(Ada, 1f, new EntityId(reviver), inWorld, reviverStanding: true);
        Assert.Equal(EntityId.None, c[Abilities.ReviveReviverVar]);
        Assert.Equal(false, c[Abilities.ReviveCopyVar]);
        Assert.Equal(1f, c[Abilities.ReviveShareVar]);
    }

    [Theory]
    [InlineData(true, true, null, false, 0.0, (int)Abilities.ReviveState.Waiting)]
    [InlineData(true, true, false, false, 0.2, (int)Abilities.ReviveState.Waiting)]
    [InlineData(true, true, true, true, 0.1, (int)Abilities.ReviveState.Revived)]
    [InlineData(true, true, true, false, 0.1, (int)Abilities.ReviveState.NotDowned)]
    [InlineData(true, false, true, true, 0.1, (int)Abilities.ReviveState.Revived)]   // read before it went: still the answer
    [InlineData(true, false, null, false, 0.1, (int)Abilities.ReviveState.Gone)]
    [InlineData(true, true, false, false, Abilities.ReviveTimeoutSeconds + 0.1, (int)Abilities.ReviveState.TimedOut)]
    [InlineData(true, true, false, false, Abilities.ReviveTimeoutSeconds, (int)Abilities.ReviveState.Waiting)]
    [InlineData(false, true, true, true, 0.1, (int)Abilities.ReviveState.WorldClosed)]
    public void A_revive_is_judged_from_its_programs_answer(bool running, bool exists, bool? done, bool revived, double age, int expected) =>
        Assert.Equal((Abilities.ReviveState)expected, Abilities.JudgeRevive(running, exists, done, revived, age));

    // Limits Kiln means in seconds: a step counts its own wall time, at most a dedicated server's 40 ms, so a slow server or
    // one that stood still keeps the steps it always had
    [Theory]
    [InlineData(1000.0 / 60, 1.0 / 60)]
    [InlineData(100, 0.04)]
    [InlineData(60_000, 0.04)]
    [InlineData(0, 0)]   // a world's first step
    public void A_step_counts_at_most_a_dedicated_servers_step_toward_a_limit(double wallMs, double seconds) =>
        Assert.Equal(seconds, new TickInfo(1, 0, 0, 0, wallMs).LimitSeconds, 9);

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
        Assert.Equal(BuffsOn, ReviveConnect.Decide(false, BuffsOn, true, true, true, null));
        var pending = (CapabilityState.Pending, CapabilityReason.None, "waiting for a world");
        Assert.Equal(pending, ReviveConnect.Decide(false, pending, true, true, true, null));
    }

    [Fact]
    public void The_row_is_off_on_a_joined_game_without_buffs_or_without_a_service_it_reads()
    {
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.WrongSide, ReviveConnect.JoinedText), ReviveConnect.Decide(true, BuffsOn, true, true, true, null));
        var off = (CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "no impact hooks");
        Assert.Equal(off, ReviveConnect.Decide(false, off, true, true, true, null));
        Assert.Equal(CapabilityReason.ServiceMissing, ReviveConnect.Decide(false, BuffsOn, false, true, true, null).Reason);
        Assert.Contains("kiln.playerstate", ReviveConnect.Decide(false, BuffsOn, true, false, true, null).Text);
        Assert.Contains("kiln.world", ReviveConnect.Decide(false, BuffsOn, true, true, false, null).Text);
    }

    // review 12-20: a revive program kiln.abilities refused (a native that does not resolve on this build) turns the row
    // off with the reason, as the harvest row does, instead of an Available row whose every call fails
    [Fact]
    public void The_row_is_off_once_kiln_abilities_refused_the_revive_program()
    {
        var r = ReviveConnect.Decide(false, BuffsOn, true, true, true, "native 0xbe0e869d is not registered");
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Faulted), (r.State, r.Reason));
        Assert.Contains("0xbe0e869d", r.Text);
        Assert.Contains("refused", r.Text);
        // a joined game says so first
        Assert.Equal(CapabilityReason.WrongSide, ReviveConnect.Decide(true, BuffsOn, true, true, true, "x").Reason);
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

    [Theory]
    [InlineData("HitEvent", "blocks")]
    [InlineData("ParryEvent", "parries")]
    public void The_blocks_and_parries_rows_follow_their_status_bytes(string gameEvent, string what)
    {
        Assert.Equal((CapabilityState.Available, CapabilityReason.None), Two(CombatCaps.DecideReader(true, true, gameEvent, what)));
        var off = CombatCaps.DecideReader(true, false, gameEvent, what);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.SymbolMissing), Two(off));
        Assert.Contains(gameEvent, off.Text);
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.ServiceMissing), Two(CombatCaps.DecideReader(false, false, gameEvent, what)));

        static (CapabilityState, CapabilityReason) Two((CapabilityState State, CapabilityReason Reason, string Text) r) => (r.State, r.Reason);
    }

    private static CombatNative.Event Ev(uint kind, uint player, ulong step, int after = 0) => new()
    {
        Kind = kind, Target = player, Step = step, HealthAfter = after, HealthMax = 150, IsPlayer = 1,
        Position = new CombatNative.Vec3 { X = 1, Y = 2, Z = 3 },
    };

    private static readonly Func<uint, bool> NotRespawning = static _ => false;

    [Fact]
    public void A_downed_player_back_with_a_revive_in_the_same_or_a_nearby_step_was_revived_not_healed()
    {
        var w = new PlayerReviveWatch();
        // the revive reported first
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 102, 2));
        w.OnBack(Ev(CombatNative.Respawned, 101, 12, 75), 3, NotRespawning);
        Assert.Equal(0, w.Count);
        // the state cleared first, the revive a few calls later
        w.OnDowned(Ev(CombatNative.Died, 101, 20), 10);
        w.OnBack(Ev(CombatNative.Respawned, 101, 22, 75), 12, NotRespawning);
        Assert.Null(w.Due(12 + PlayerGaveUpEvent.WindowSteps - 1));
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 102, 14));
        Assert.Null(w.Due(100));
        w.OnTeleport(101);  // a teleport after the revive: not a give-up
        Assert.Null(w.Due(200));
        Assert.Equal(0, w.Count);
    }

    // review 12-20: Kiln's revive is told by the reviver Kiln named too. Before, any revive of that player within 24 calls
    // was "Kiln's": a friend's revive that landed first (Kiln's then stands down) was reported as KilnRevive.
    [Fact]
    public void A_revive_Kiln_started_is_Kilns_only_with_the_reviver_Kiln_named_and_only_for_a_while()
    {
        var w = new PlayerReviveWatch();
        w.OnKilnRevive(101, 0, 5);
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 102, 6));  // a friend (102) came first: the game's
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 0, 7));    // and Kiln's note went with that revive
        w.OnKilnRevive(101, 102, 10);
        Assert.Equal(PlayerReviveKind.KilnRevive, w.OnRevived(101, 102, 11));
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 102, 12));  // used up
        w.OnKilnRevive(101, 0, 20);
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(102, 0, 21));  // another player's
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 0, 21 + PlayerReviveWatch.KilnReviveFor));  // too late: the game's
        // two of Kiln's revives of one player in one step: the one that ran names its reviver
        w.OnKilnRevive(101, 102, 50);
        w.OnKilnRevive(101, 103, 50);
        Assert.Equal(PlayerReviveKind.KilnRevive, w.OnRevived(101, 103, 52));
        Assert.Equal(0, w.Count);
        w.OnKilnRevive(101, 0, 100);
        Assert.Equal(1, w.Count);
        Assert.Null(w.Due(101 + PlayerReviveWatch.KilnReviveFor));  // one that sent nothing is forgotten
        Assert.Equal(0, w.Count);
    }

    [Fact]
    public void A_downed_player_back_with_no_revive_and_no_respawn_within_the_window_was_healed_where_they_lay()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30, NotRespawning);
        Assert.Null(w.Due(30 + PlayerGaveUpEvent.WindowSteps - 1, NotRespawning));
        var r = Assert.IsType<PlayerRevivedEvent>(Assert.Single(w.Due(30 + PlayerGaveUpEvent.WindowSteps, NotRespawning)!));
        Assert.Equal((Ada, PlayerReviveKind.Heal, EntityId.None, 150, 150, 40ul), (r.Player, r.Kind, r.Reviver, r.Health, r.HealthMax, r.Step));
        Assert.Equal(new WorldPosition(1, 2, 3), r.Position);
        Assert.Equal(0, w.Count);
        Assert.Null(w.Due(1000));
    }

    [Fact]
    public void A_downed_player_teleported_before_or_after_they_are_back_gave_up_when_the_window_ends()
    {
        var w = new PlayerReviveWatch();
        // the respawn's teleport first, then the state clears
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnTeleport(101);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30, NotRespawning);
        Assert.Null(w.Due(30 + PlayerGaveUpEvent.WindowSteps - 1));
        var g = Assert.IsType<PlayerGaveUpEvent>(Assert.Single(w.Due(30 + PlayerGaveUpEvent.WindowSteps)!));
        Assert.Equal((Ada, 150, 150, 40ul, 10ul), (g.Player, g.Health, g.HealthMax, g.Step, g.DownedStep));
        Assert.Equal(0, w.Count);
        // the state clears first, the teleport inside the window
        w.OnDowned(Ev(CombatNative.Died, 101, 50), 40);
        w.OnBack(Ev(CombatNative.Respawned, 101, 60, 150), 50, NotRespawning);
        w.OnTeleport(101);
        var late = Assert.IsType<PlayerGaveUpEvent>(Assert.Single(w.Due(50 + PlayerGaveUpEvent.WindowSteps)!));
        Assert.Equal((Ada, 60ul, 50ul), (late.Player, late.Step, late.DownedStep));
        Assert.Null(w.Due(1000));
        Assert.Equal(0, w.Count);
        // a teleport of someone not downed
        w.OnTeleport(102);
        Assert.Equal(0, w.Count);
    }

    // review 12-20: a revive wins over a teleport. A mod that moves a downed player (out of the shroud) and then revives
    // them got a PlayerGaveUpEvent at once and then the PlayerRevivedEvent too, as the revive is reported a step after
    // the dead state clears.
    [Fact]
    public void A_downed_player_teleported_and_then_revived_was_revived_and_did_not_give_up()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnTeleport(101);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 75), 30, NotRespawning);
        Assert.Null(w.Due(31));
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(101, 102, 31));
        Assert.Null(w.Due(30 + PlayerGaveUpEvent.WindowSteps));
        Assert.Equal(0, w.Count);
    }

    // review 12-20: the game's respawn is its action sequence Player_Respawn (1.75 s, entered from the death idle, with a
    // TeleportToTargetEvent: docs/re/combat.md "Revive"). Its teleport can come later than the window after the dead
    // state clears; the sequence itself, read at the clear or during the window, is the give-up with no teleport needed.
    [Fact]
    public void A_downed_player_back_while_the_games_respawn_sequence_runs_gave_up_even_with_no_teleport()
    {
        var w = new PlayerReviveWatch();
        // the sequence runs when the state clears
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30, static p => p == 101);
        var g = Assert.IsType<PlayerGaveUpEvent>(Assert.Single(w.Due(30 + PlayerGaveUpEvent.WindowSteps, NotRespawning)!));
        Assert.Equal((Ada, 10ul), (g.Player, g.DownedStep));
        // it starts a few calls after the clear, inside the window
        w.OnDowned(Ev(CombatNative.Died, 101, 50), 40);
        w.OnBack(Ev(CombatNative.Respawned, 101, 60, 150), 50, NotRespawning);
        Assert.Null(w.Due(52, NotRespawning));
        Assert.Null(w.Due(53, static p => p == 101));
        Assert.IsType<PlayerGaveUpEvent>(Assert.Single(w.Due(50 + PlayerGaveUpEvent.WindowSteps, NotRespawning)!));
        // down again inside the window while it was seen: decided at once as a give-up
        w.OnDowned(Ev(CombatNative.Died, 101, 70), 60);
        w.OnBack(Ev(CombatNative.Respawned, 101, 80, 150), 70, static _ => true);
        Assert.IsType<PlayerGaveUpEvent>(w.OnDowned(Ev(CombatNative.Died, 101, 82), 72));
        // the read is not made for a player Kiln does not watch
        var asked = 0;
        w.OnBack(Ev(CombatNative.Respawned, 102, 90, 150), 80, p => { asked++; return true; });
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_player_down_again_inside_the_window_is_decided_at_once_and_a_stranger_is_nobodys_business()
    {
        var w = new PlayerReviveWatch();
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        w.OnBack(Ev(CombatNative.Respawned, 101, 40, 150), 30, NotRespawning);
        var healed = Assert.IsType<PlayerRevivedEvent>(w.OnDowned(Ev(CombatNative.Died, 101, 42), 32));
        Assert.Equal((Ada, PlayerReviveKind.Heal, 40ul), (healed.Player, healed.Kind, healed.Step));
        Assert.Equal(1, w.Count);  // down again: watched again
        // a revive, a back or a teleport never seen going down: nothing to tell
        Assert.Equal(PlayerReviveKind.Revive, w.OnRevived(102, 0, 33));
        w.OnBack(Ev(CombatNative.Respawned, 102, 50, 1), 40, NotRespawning);
        Assert.Equal(1, w.Count);
        // teleported while down and down again before they were back: never back, nothing to tell
        w.OnTeleport(101);
        Assert.Null(w.OnDowned(Ev(CombatNative.Died, 101, 60), 50));
        Assert.Equal(1, w.Count);
    }

    // review 12-20: a downed player who leaves the game is forgotten once they are not in it, not after an hour of steps;
    // one down for longer (away from the keyboard) still gets their event when they come back.
    [Fact]
    public void A_downed_player_is_kept_while_in_the_game_however_long_and_forgotten_once_they_left()
    {
        var w = new PlayerReviveWatch();
        var here = true;
        Func<uint, bool> present = _ => here;
        w.OnDowned(Ev(CombatNative.Died, 101, 10), 1);
        for (ulong now = 2; now < 2 + 100_000; now += 7) Assert.Null(w.Due(now, NotRespawning, present));
        Assert.Equal(1, w.Count);
        w.OnBack(Ev(CombatNative.Respawned, 101, 200_000, 150), 100_010, NotRespawning);
        Assert.IsType<PlayerRevivedEvent>(Assert.Single(w.Due(100_010 + PlayerGaveUpEvent.WindowSteps, NotRespawning, present)!));
        // down, then gone: forgotten at the next look
        w.OnDowned(Ev(CombatNative.Died, 101, 300_000), 200_000);
        here = false;
        Assert.Null(w.Due(200_000 + PlayerReviveWatch.PresenceEvery - 1, NotRespawning, present));
        Assert.Equal(1, w.Count);
        Assert.Null(w.Due(200_000 + PlayerReviveWatch.PresenceEvery, NotRespawning, present));
        Assert.Equal(0, w.Count);
    }

    [Theory]
    [InlineData(PlayerReviveKind.Revive, "Revived by a friend")]
    [InlineData(PlayerReviveKind.KilnRevive, "Revived by a mod")]
    [InlineData(PlayerReviveKind.Heal, "Healed back up")]
    [InlineData((PlayerReviveKind)7, "Revive kind 7")]
    public void Each_kind_has_a_name_for_players(PlayerReviveKind kind, string name) => Assert.Equal(name, kind.DisplayName());
}
