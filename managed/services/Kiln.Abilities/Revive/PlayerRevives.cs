// SPDX-License-Identifier: MIT
// The runner of Players.Revive (since 0.2.0-dev.33.23): Kiln's revive program (Revive/programs/revive_player.kimp, the
// outcome of the game's own revive with no hold) run at the downed player with Abilities.RunProgram, its answer read from
// the live instance as RemoveBuff's is. Kiln.Players cannot reference this assembly, so it connects itself there when it
// loads; the "revives" block effect (Kiln.Blocks) calls Players.Revive.
//
// Where it runs: the program is an impact instance of the server world, so it runs in the game's impact_simulation
// program on the server's simulation step, as the game's revive does. The game's death program clears the Dead state
// once Health is 1 or more. A respawn that comes first (the player gave up in the same step): the program finds the
// player no longer Dead, or Dead with Health already 1 or more, and stands down (not revived, "not downed"); a second
// revive in the same step stands down the same way, so one RevivedPlayerEvent is sent.
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Abilities
{
    /// <summary>Kiln's revive program (Revive/programs/revive_player.kimp).</summary>
    internal static readonly Guid ReviveProgram = new("6b696c6e-7265-7669-8000-000000000001");

    /// <summary>The revive program's config variables (set by RunProgram) and the two Kiln reads.</summary>
    internal const string ReviveTargetVar = "Target::value", ReviveReviverVar = "Reviver::value", ReviveShareVar = "Share::value",
        ReviveCopyVar = "CopyReviver::value", ReviveRevivedVar = "Revived::value", ReviveDoneVar = "Done::value";

    /// <summary>The answer's variables by index, as revive_player.kimp declares them (checked against the registry at
    /// registration).</summary>
    internal const uint VarReviveRevived = 4, VarReviveDone = 5;

    /// <summary>Seconds a revive waits for its program before it gives up.</summary>
    internal const double ReviveTimeoutSeconds = 5;

    internal const string ReviveClosingText = "the server world is closing: the revive was not started";

    private static byte[]? _reviveBlob;
    private static string? _reviveRefused;

    /// <summary>Kiln's revive program, from Revive/programs/revive_player.kimp (assembled with tools/impact).</summary>
    internal static byte[] ReviveBlob
    {
        get
        {
            if (_reviveBlob is { } b) return b;
            using var s = typeof(Abilities).Assembly.GetManifestResourceStream("Kiln.Revive.revive_player.bin")
                          ?? throw new InvalidOperationException("Kiln.Abilities has no revive_player.bin");
            using var m = new MemoryStream();
            s.CopyTo(m);
            return _reviveBlob = m.ToArray();
        }
    }

    private sealed class PendingRevive
    {
        public required EntityId Impact;
        public required EntityId Player;
        public required double Since;
        public required TaskCompletionSource<PlayerReviveResult> Done;
    }

    // impact entity -> revive waiting for its program; polled with the removals' step (PollRemovals), ended when the world closes
    private static readonly Dictionary<uint, PendingRevive> Revives = new();

    /// <summary>True while a revive waits for its program.</summary>
    internal static bool RevivesPending
    {
        get { lock (Revives) return Revives.Count > 0; }
    }

    /// <summary>The revive program is in this world's ImpactRegistry with the variables Kiln sets and reads: null, else why
    /// not. A refusal (a program kiln.abilities will not take) is kept for the process and named by the row.</summary>
    internal static string? EnsureReviveProgram()
    {
        if (_reviveRefused is { } r) return $"Kiln's revive program was refused: {r}";
        var id = Programs.IdOf(ReviveProgram);
        try
        {
            EnsureProgram(() => Programs.Info(id) is not null, static () =>
            {
                Programs.RegisterCore(ReviveBlob, out var waiting);
                return waiting;
            }, "Players.Revive");
        }
        catch (ArgumentException e)
        {
            _reviveRefused = e.Message;
            ReviveConnect.Refresh();  // the row says so from now on (a native this build does not resolve, say)
            return $"Kiln's revive program was refused: {e.Message}";
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return e.Message;  // the registry is still loading, or kiln.abilities went away
        }
        return ReviveVariablesMatch(Programs.Variables(id))
            ? null
            : "Kiln's revive program in this world's registry is not the one Kiln ships (its variables differ)";
    }

    /// <summary>The registered program has the variables Kiln sets and reads, where Kiln reads them. Pure.</summary>
    internal static bool ReviveVariablesMatch(IReadOnlyList<ImpactVariable> vars) =>
        FindVar(vars, ReviveTargetVar) is { Size: 4 } && FindVar(vars, ReviveReviverVar) is { Size: 4 } &&
        FindVar(vars, ReviveShareVar) is { Size: 4 } && FindVar(vars, ReviveCopyVar) is { Size: 1 } &&
        FindVar(vars, ReviveRevivedVar) is { Size: 1, Index: (int)VarReviveRevived } &&
        FindVar(vars, ReviveDoneVar) is { Size: 1, Index: (int)VarReviveDone };

    /// <summary>The refusal kept for the process (null: none), for the row.</summary>
    internal static string? ReviveRefused => _reviveRefused;

    /// <summary>The configs Kiln's revive program runs with: the target, the reviver the game's event names (a reviver in
    /// the world that is not the target; 0: none), the share, and whether to copy the reviver's shroud time, body heat and
    /// oxygen: only from a standing player (<paramref name="reviverStanding"/>: a player in the game who is not downed),
    /// as the game's own revive copies them from the player holding the button. A creature may have none of them and a
    /// downed reviver may have none left. Pure.</summary>
    internal static ImpactConfigs ReviveConfigs(EntityId player, float share, EntityId reviver, bool reviverInWorld, bool reviverStanding)
    {
        var named = !reviver.IsNone && reviver != player && reviverInWorld;
        var copy = named && reviverStanding;
        return new ImpactConfigs
        {
            [ReviveTargetVar] = player,
            [ReviveReviverVar] = named ? reviver : EntityId.None,
            [ReviveShareVar] = share,
            [ReviveCopyVar] = copy,
        };
    }

    // a standing player: in the game and not downed (Players.IsDowned is false when the state cannot be read: such a
    // player counts as standing)
    private static bool StandingPlayer(EntityId e)
    {
        try
        {
            return Players.IsPlayer(e) && !Players.IsDowned(e);
        }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return false;
        }
    }

    /// <summary>Players.Revive's runner (connected in <see cref="ReviveConnect"/>): the program at the player, then its answer.</summary>
    internal static Task<PlayerReviveResult> RunRevive(EntityId player, float share, EntityId reviver)
    {
        Game.AssertTickThread();
        HookWorld();
        if (!Admits(RemovalsClosed, Lifecycle.Phase)) return Task.FromResult(new PlayerReviveResult(player, false, ReviveClosingText));
        if (World.Position(player) is not { } at)
            return Task.FromResult(new PlayerReviveResult(player, false, $"player {player} is not in the world (no position)"));
        if (EnsureReviveProgram() is { } why) return Task.FromResult(new PlayerReviveResult(player, false, why));
        var inWorld = !reviver.IsNone && World.Position(reviver) is not null;
        var configs = ReviveConfigs(player, share, reviver, inWorld, inWorld && StandingPlayer(reviver));
        var copy = configs[ReviveCopyVar] is true;
        var named = configs[ReviveReviverVar] is EntityId n ? n : EntityId.None;
        EntityId e;
        try
        {
            e = RunProgram(ReviveProgram, at, new ImpactOptions
            {
                Root = copy ? reviver : player,
                Configs = configs,
                Tag = "players-revive",
            }).GetAwaiter().GetResult();
        }
        // a refused spawn, refused config values (the impact is gone again then) or a service gone: not revived, said why
        catch (Exception x) when (x is SpawnException or InvalidOperationException or KilnUnavailableException)
        {
            return Task.FromResult(new PlayerReviveResult(player, false, $"the game refused the revive's impact: {x.Message}"));
        }
        Combat.NoteKilnRevive(player, named);  // its RevivedPlayerEvent (this pair) is Kiln's: PlayerRevivedEvent.Kind KilnRevive
        var p = new PendingRevive
        {
            Impact = e, Player = player, Since = _removalSeconds,
            Done = new TaskCompletionSource<PlayerReviveResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        lock (Revives)
        {
            if (!_closed)
            {
                Revives[e.Value] = p;
                return p.Done.Task;
            }
        }
        try { Spawn.Destroy(e); }
        catch (Exception x) when (x is InvalidOperationException or NotSupportedException or SpawnException) { }
        return Task.FromResult(new PlayerReviveResult(player, false, ReviveClosingText));
    }

    /// <summary>What a revive's program says now. Pure, for the tests.</summary>
    internal enum ReviveState { Waiting, Revived, NotDowned, Gone, WorldClosed, TimedOut }

    /// <summary>The revive's state from what was read this step: a server world running, the impact entity there, its done
    /// flag and its answer (null: not readable yet), and its age in seconds.</summary>
    internal static ReviveState JudgeRevive(bool worldRunning, bool impactExists, bool? done, bool revived, double age) =>
        !worldRunning ? ReviveState.WorldClosed
        : done == true ? (revived ? ReviveState.Revived : ReviveState.NotDowned)
        : !impactExists ? ReviveState.Gone
        : age > ReviveTimeoutSeconds ? ReviveState.TimedOut
        : ReviveState.Waiting;

    internal static string? ReviveReasonOf(ReviveState s) => s switch
    {
        ReviveState.NotDowned => "the player was not downed when the revive ran (a respawn or another revive came first)",
        ReviveState.Gone => "the revive's impact went away before its answer was read (canceled or destroyed)",
        ReviveState.WorldClosed => "the server world closed before the revive ran",
        ReviveState.TimedOut => $"the revive program did not answer within {ReviveTimeoutSeconds:0} s",
        _ => null,
    };

    // every step while revives wait (from PollRemovals): each program's done flag and answer from its live instance
    private static unsafe void PollRevives()
    {
        List<PendingRevive> open;
        lock (Revives)
        {
            if (Revives.Count == 0) return;
            open = Revives.Values.ToList();
        }
        var running = Spawn.WorldRunning;
        foreach (var r in open)
        {
            bool exists = false, revived = false;
            bool? done = null;
            if (running && World.Available && World.TryRead<ImpactComponentRaw>(r.Impact, "Impact", out var c))
            {
                exists = true;
                var t = AbilitiesNative.T;
                byte d = 0, w = 0;
                uint len;
                if (t != null && c.ImpactId != 0 && t->InstanceRead(c.ImpactId, VarReviveDone, &d, 1, &len) == AbilitiesNative.Ok)
                {
                    if (d == 0) done = false;
                    else if (t->InstanceRead(c.ImpactId, VarReviveRevived, &w, 1, &len) == AbilitiesNative.Ok)
                    {
                        done = true;
                        revived = w != 0;
                    }
                }
            }
            var state = JudgeRevive(running, exists, done, revived, _removalSeconds - r.Since);
            if (state == ReviveState.Waiting) continue;
            lock (Revives)
                if (!Revives.Remove(r.Impact.Value)) continue;
            if (exists)
            {
                try { Spawn.Destroy(r.Impact); }
                catch (Exception x) when (x is InvalidOperationException or NotSupportedException or SpawnException) { }
            }
            var (hp, max) = HealthOf(r.Player);
            r.Done.TrySetResult(new PlayerReviveResult(r.Player, state == ReviveState.Revived, ReviveReasonOf(state), hp, max));
        }
    }

    private static (int Current, int Max) HealthOf(EntityId player)
    {
        try
        {
            return Combat.TryGetHealth(player, out var h) ? (h.Current, h.Max) : (-1, -1);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            return (-1, -1);
        }
    }

    // the server world closes: every waiting revive ends, not revived (from CloseRemovals)
    private static void CloseRevives()
    {
        List<PendingRevive> open;
        lock (Revives)
        {
            open = Revives.Values.ToList();
            Revives.Clear();
        }
        foreach (var r in open)
            r.Done.TrySetResult(new PlayerReviveResult(r.Player, false, ReviveReasonOf(ReviveState.WorldClosed)));
    }
}

/// <summary>Connects Players.Revive to Kiln's revive program when Kiln.Abilities loads, and decides its capability row.</summary>
internal static class ReviveConnect
{
#pragma warning disable CA2255 // the seam has to be in place before any mod calls Players.Revive
    [ModuleInitializer]
    internal static void Connect() => Players.ReviveRunner = Abilities.RunRevive;
#pragma warning restore CA2255

    internal const string JoinedText = "a revive belongs to the server: a game joined to a server revives nobody";

    /// <summary>Decides the <c>players.revive</c> row again and reports it (ServiceCaps writes it only when it changed).
    /// Never throws.</summary>
    internal static void Refresh()
    {
        try
        {
            var (state, reason, text) = Decide(HarvestCaps.IsJoinedClient(), AbilitiesCaps.BuffsNow(), Players.Available,
                PlayerStates.Available, World.Available, Abilities.ReviveRefused);
            ServiceCaps.Report(Players.ReviveCapability, state, reason, text);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException
                                      or TypeInitializationException or FileNotFoundException or FileLoadException)
        {
            ModLog.Warn($"kiln.abilities: {Players.ReviveCapability} was not reported: {e.Message}");
        }
    }

    /// <summary>The <c>players.revive</c> row. The revive is an Impact program run at the player (what
    /// <c>abilities.buffs</c> needs: kiln.abilities' natives, programs and instance hooks, kiln.spawn with components), on
    /// an in-game player (kiln.players) who is downed (kiln.playerstate's Dead), at its position (kiln.world). Off once
    /// kiln.abilities refused the program (<paramref name="refused"/>: why; null: not refused), as the harvest row is.
    /// Pure.</summary>
    internal static (CapabilityState State, CapabilityReason Reason, string Text) Decide(bool joined,
        (CapabilityState State, CapabilityReason Reason, string Text) buffs, bool players, bool states, bool world, string? refused)
    {
        if (joined) return (CapabilityState.Unavailable, CapabilityReason.WrongSide, JoinedText);
        if (refused is not null)
            return (CapabilityState.Unavailable, CapabilityReason.Faulted, $"Kiln's revive program was refused: {refused}");
        if (buffs.State == CapabilityState.Unavailable)
            return (CapabilityState.Unavailable, buffs.Reason, buffs.Text.Length > 0 ? buffs.Text : "needs abilities.buffs");
        if (!players) return (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.players is not loaded");
        if (!states)
            return (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.playerstate is not loaded (the downed state is not read)");
        if (!world) return (CapabilityState.Unavailable, CapabilityReason.ServiceMissing, "kiln.world is not loaded");
        return buffs;  // available, or pending until a server world has set up the game's registries
    }
}
