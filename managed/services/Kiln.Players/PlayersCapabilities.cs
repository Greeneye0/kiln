// SPDX-License-Identifier: MIT
// Kiln.Players in the capability registry (Kiln.Capabilities; docs/kiln/services/caps.md). Reported at the service's
// start (PlayersStartup, the first service tick) and every 25 steps while kiln.players is here: players.positions
// follows the server world. kiln.players, kiln.progression, kiln.playerstate, kiln.labbot and kiln.characters have only
// the core's rows; the sigdb features each serves are lowered when its table is missing.
namespace Kiln;

internal static unsafe class PlayersCaps
{
    /// <summary>kiln.players' table is here (the core's row): who is on the server.</summary>
    public const string Service = "kiln.players";

    /// <summary>kiln.progression's table is here (the core's row): levels, experience, skills.</summary>
    public const string Progression = "kiln.progression";

    /// <summary>kiln.playerstate's table is here (the core's row): player states, buffs, equipment.</summary>
    public const string States = "kiln.playerstate";

    /// <summary>Kiln.Players' session row: <see cref="Players.PositionOf"/> works now (kiln.players reads positions in a
    /// running server world).</summary>
    public const string Positions = "players.positions";

    /// <summary>kiln.players' row: each in-game player's ready flag is read (<see cref="Player.IsInGameplay"/>; since
    /// 0.2.0-dev.32.17).</summary>
    public const string Gameplay = "players.gameplay";

    /// <summary>The synchronous jump-choice hook is installed in kiln.jump (server and prediction).</summary>
    public const string JumpSelection = "players.jump_selection";

    /// <summary>The sigdb features each table serves.</summary>
    public static readonly string[] Features = ["players.records", "players.admin", "players.singleton_map"];

    public static readonly string[] ProgressionFeatures =
        ["players.progression", "players.skills", "players.skill_knowledge", "players.progression_events", "players.xp_gained"];

    public static readonly string[] StateFeatures =
        ["players.reflection", "players.action_cancel", "players.sequence_names", "players.client_action_hold"];

    /// <summary>kiln.labbot's table (lab servers' bot players, Kiln.LabBots) and the sigdb feature it serves
    /// (LabBots.Capability); release bundles leave it out, so its row says why there.</summary>
    public const string LabBot = "kiln.labbot";

    public static readonly string[] LabBotFeatures = ["labbot.join"];

    internal static readonly ServiceCapRows Rows = new(Service, Report, everySteps: 25, refreshOnlyWithService: true);

    // the wrappers remember a miss: forgotten when the refresh finds a table (docs/kiln/services/caps.md)
    static PlayersCaps()
    {
        ServiceCaps.WhenFound(Service, global::Kiln.Players.LookAgain);
        ServiceCaps.WhenFound(Progression, global::Kiln.Progression.LookAgain);
        ServiceCaps.WhenFound(States, PlayerStates.LookAgain);
        ServiceCaps.WhenFound(States, PlayerGearVisibilityRuntime.LookAgain);
        ServiceCaps.WhenFound("kiln.characters", PlayerCharacters.LookAgain);
        ServiceCaps.WhenFound(LabBot, LabBotNative.LookAgain);
    }

    private static void Report()
    {
        PlayerAim.ReportCapability();  // players.aim (kiln.playerstate's aim functions)
        JumpNative.ReportCapability();  // players.jump_selection: installed, not just a resolved signature
        Players.ReportCharacterNameCapability();
        Players.ReportInvisibleCapability();  // players.invisible (0.2.0-dev.32.37): kiln.world and the game's reflection
        Players.ReportRespawnChoiceCapability();  // players.preferred_altar, players.respawn_choice (dev.33): field, records, tracked write
        PlayerGearVisibilityRuntime.ReportCapability();  // players.gear_visibility (dev.33): tracked PlayerState.playerStateMask write
        var players = Players.TableHere;
        if (!players) ServiceCaps.LowerFeatures(Service, Features);
        if (!global::Kiln.Progression.TableHere) ServiceCaps.LowerFeatures(Progression, ProgressionFeatures);
        // only once a world runs: the reader program is registered at the service's ready and settles with the world
        else if (global::Kiln.Progression.Status is { ExperienceGains: false, World: true } ps)
            ServiceCaps.LowerOff("players.xp_gained", CapabilityReason.Faulted,
                "kiln.progression does not read the game's XP gains here (an older kiln-players, or its reader program was refused; see kiln.log)" +
                (ps.Reason.Length > 0 ? ": " + ps.Reason : ""));
        if (!PlayerStates.TableHere) ServiceCaps.LowerFeatures(States, StateFeatures);
        if (LabBotNative.T == null) ServiceCaps.LowerFeatures(LabBot, LabBotFeatures);
        if (!players)
        {
            ServiceCaps.Static(Positions, false, CapabilityReason.ServiceMissing, "kiln.players is not loaded", Service);
            return;
        }
        var (positions, world) = Players.PositionsNow();
        if (positions || world == 0)
            ServiceCaps.Session(Positions, positions, "positions are read in a running server world", Service);
        else
            ServiceCaps.Report(Positions, CapabilityState.Unavailable, CapabilityReason.Faulted,
                "the server world runs, but kiln.players cannot read positions on this build (see kiln.log)");
    }

    /// <summary>The exception a member throws when <paramref name="capability"/> is off; the rows are reported first.</summary>
    public static KilnUnavailableException Off(string capability, string detail)
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }
}
