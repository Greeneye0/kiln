// SPDX-License-Identifier: MIT
// ProtectedTeleport's trips (since 0.2.0-dev.32.17; ProtectedTeleport.cs has the public half). ProtectedTripTrack decides,
// from what the server and the player's game read each step, what happens next; it touches nothing itself, so its every
// path is a unit test (Kiln.Rules.Tests ProtectedTeleportTests). ProtectedTrips does what it says on the server's tick.
namespace Kiln;

/// <summary>What a landing read says (KilnRulesLanding, the server's or the player's game's).</summary>
internal readonly record struct LandingRead(uint Flags, uint Teleports, uint Hooks, uint RulesFlags, float FallSpeed)
{
    private const uint ProtectHooks = RulesNative.HookNoGlider | RulesNative.HookFallSpeed;

    public bool ReadyKnown => (Flags & RulesNative.LandingReadyKnown) != 0;
    /// <summary>The ground round the character is loaded (the game's collision step runs for it).</summary>
    public bool Ready => ReadyKnown && (Flags & RulesNative.LandingReady) != 0;
    public bool TeleportsKnown => (Flags & RulesNative.LandingTeleportsKnown) != 0;
    /// <summary>The hooks apply the full protection now: NoGlider and no falling, both hooks placed.</summary>
    public bool Protected => (RulesFlags & RulesNative.NoGlider) != 0 && FallSpeed == 0f && (Hooks & ProtectHooks) == ProtectHooks;

    public static LandingRead Of(in RulesNative.Landing l) => new(l.Flags, l.Teleports, l.Hooks, l.RulesFlags, l.FallSpeed);

    /// <summary>Why <see cref="Protected"/> is false, in words.</summary>
    public string Missing()
    {
        var parts = new List<string>();
        if ((RulesFlags & RulesNative.NoGlider) == 0) parts.Add("NoGlider not applied");
        if (FallSpeed != 0f) parts.Add($"fall speed x{FallSpeed:0.##}, not 0");
        if ((Hooks & RulesNative.HookNoGlider) == 0) parts.Add("the NoGlider hook not placed");
        if ((Hooks & RulesNative.HookFallSpeed) == 0) parts.Add("the fall-speed hook not placed");
        return parts.Count == 0 ? "protected" : string.Join(", ", parts);
    }
}

/// <summary>One step's view of a trip: what the runtime read for the track.</summary>
/// <param name="Seconds">Since the trip started.</param>
/// <param name="Present">The player is still here (the same connection).</param>
/// <param name="Dead">The player is dead.</param>
/// <param name="Protection">The trip's rule set is still active.</param>
/// <param name="Server">The server's landing read of the player (null: unreadable).</param>
/// <param name="Client">The last report of the player's game (null: none).</param>
/// <param name="Grounded">The player stands on the ground (Kiln.Players' Grounded).</param>
/// <param name="Moved">The result of the trip's last teleport once it finished, else null.</param>
internal readonly record struct TripView(double Seconds, bool Present, bool Dead, bool Protection, LandingRead? Server,
    RulesNet.LandingReport? Client, bool Grounded, TeleportResult? Moved);

internal enum TripAction
{
    None,
    Move,       // the game's teleport to the target
    MoveBack,   // the game's teleport back to the start (recovery)
    Restore,    // the rule set to the landing rules: NoFallDamage and NoGlider, the game's fall again
    Reprotect,  // the rule set to the full protection again (recovery)
    End,
}

internal readonly record struct TripStep(TripAction Action, ProtectedTeleportOutcome Outcome = default, string Reason = "")
{
    public static readonly TripStep Wait = new(TripAction.None);
}

/// <summary>The decisions of one protected teleport, one call per server step. Pure: the runtime reads and acts.</summary>
internal sealed class ProtectedTripTrack(uint id, ProtectedTeleportOptions options, bool clientReports)
{
    /// <summary>Server steps in a row with the ground ready (about half a second).</summary>
    public const int ServerReadySteps = 12;
    /// <summary>Server steps in a row on the ground before the trip settles (as Kiln.Rules' landing grace).</summary>
    public const int GroundedSteps = 12;
    /// <summary>The longest the game's teleport may take before the trip gives up on it (its own watchdog is 10 s).</summary>
    public const double MoveSeconds = 20;

    private double _confirmBy = ProtectedTeleport.ConfirmTimeout.TotalSeconds, _deadline, _moveBy, _settleUntil;
    private uint? _teleports;         // the server's teleport count: the first read, then after each of the trip's moves
    private uint _clientTeleports;    // the player's game's teleport count when it confirmed the protection
    private int _serverReady, _grounded;
    private string _timedOut = "";

    public uint Id => id;
    public bool ClientReports => clientReports;
    public ProtectedTripPhase Phase { get; private set; } = ProtectedTripPhase.Protecting;
    public bool Recovering { get; private set; }
    /// <summary>The player's game confirmed the protection and the ground of the leg that landed.</summary>
    public bool ClientConfirmed { get; private set; }

    public TripStep Step(in TripView v)
    {
        if (Phase == ProtectedTripPhase.Ended) return TripStep.Wait;
        if (!v.Present) return End(ProtectedTeleportOutcome.PlayerLeft, "the player left");
        if (v.Dead) return End(ProtectedTeleportOutcome.Died, "the player died");
        if (!v.Protection) return End(ProtectedTeleportOutcome.Interrupted, "the protection's rule set ended (disposed, expired or cleared)");
        if (v.Server is { TeleportsKnown: true } s && _teleports is { } own && s.Teleports != own && Phase != ProtectedTripPhase.Moving)
            return End(ProtectedTeleportOutcome.Interrupted, "another teleport moved the player");
        return Phase switch
        {
            ProtectedTripPhase.Protecting => Protecting(v),
            ProtectedTripPhase.Moving => Moving(v),
            ProtectedTripPhase.Streaming => Streaming(v),
            ProtectedTripPhase.Landing => Landing(v),
            _ => v.Seconds >= _settleUntil ? Settled() : TripStep.Wait,
        };
    }

    private TripStep Protecting(in TripView v)
    {
        if (v.Server is { TeleportsKnown: true } s) _teleports ??= s.Teleports;
        var server = v.Server is { } sv && sv.TeleportsKnown && sv.Protected;
        var client = !clientReports || v.Client is { } c && c.Trip == id && c.Read.TeleportsKnown && c.Read.Protected;
        if (server && client)
        {
            if (clientReports) _clientTeleports = v.Client!.Value.Teleports;
            Phase = ProtectedTripPhase.Moving;
            _moveBy = v.Seconds + MoveSeconds;
            return new TripStep(Recovering ? TripAction.MoveBack : TripAction.Move);
        }
        if (v.Seconds < _confirmBy) return TripStep.Wait;
        var why = !server ? ServerMissing(v.Server) : ClientMissing(v.Client);
        return Recovering
            ? End(ProtectedTeleportOutcome.TimedOut, $"{_timedOut}; the way back could not be protected: {why}")
            : End(ProtectedTeleportOutcome.Refused, $"the protection was not confirmed within {ProtectedTeleport.ConfirmTimeout.TotalSeconds:0} s: {why}");
    }

    private TripStep Moving(in TripView v)
    {
        if (v.Moved is not { } m)
            return v.Seconds < _moveBy ? TripStep.Wait
                : Failed($"the game's teleport did not answer within {MoveSeconds:0} s");
        if (!m.Moved) return Failed($"the game's teleport failed: {m.Reason}");
        // moved: the protection stays until the ground is ready. A count unreadable at this step is taken at the next
        // readable one (Streaming); ending here would drop the player unprotected where the ground may not be loaded.
        _teleports = v.Server is { TeleportsKnown: true } s ? s.Teleports : null;
        _serverReady = 0;
        _deadline = v.Seconds + options.Timeout.TotalSeconds;
        Phase = ProtectedTripPhase.Streaming;
        return TripStep.Wait;
    }

    private TripStep Failed(string why) => Recovering
        ? End(ProtectedTeleportOutcome.TimedOut, $"{_timedOut}; the move back failed: {why}")
        : End(ProtectedTeleportOutcome.NotMoved, why);

    private TripStep Streaming(in TripView v)
    {
        // a read that says the protection is gone ends the trip; an unreadable step is a step without ready ground (the
        // protection's rule set is still active: v.Protection), so it waits on, bounded by Timeout and the recovery
        if (v.Server is { } s && !s.Protected)
            return End(ProtectedTeleportOutcome.Interrupted, "the protection was taken away: " + s.Missing());
        if (v.Server is { TeleportsKnown: true } c) _teleports ??= c.Teleports;
        _serverReady = v.Server is { Ready: true } ? _serverReady + 1 : 0;
        var client = ClientGround(v.Client);
        if (_serverReady >= ServerReadySteps && client)
        {
            ClientConfirmed = clientReports;
            Phase = ProtectedTripPhase.Landing;
            _grounded = 0;
            return new TripStep(TripAction.Restore);
        }
        if (v.Seconds < _deadline) return TripStep.Wait;
        return TimedOut(v.Seconds, $"the ground at the {(Recovering ? "start" : "destination")} did not load within {options.Timeout.TotalSeconds:0} s " +
                        $"(server {(_serverReady >= ServerReadySteps ? "ready" : v.Server is null ? "cannot read the player's landing" : "not ready")}" +
                        (clientReports ? $", the player's game {(client ? "ready" : ClientNotReady(v.Client))})" : ")"));
    }

    private TripStep Landing(in TripView v)
    {
        _grounded = v.Grounded ? _grounded + 1 : 0;
        if (_grounded >= GroundedSteps)
        {
            Phase = ProtectedTripPhase.Settling;
            _settleUntil = v.Seconds + options.Settle.TotalSeconds;
            return v.Seconds >= _settleUntil ? Settled() : TripStep.Wait;
        }
        return v.Seconds < _deadline ? TripStep.Wait
            : TimedOut(v.Seconds, $"the player did not land within {options.Timeout.TotalSeconds:0} s of the move");
    }

    private TripStep TimedOut(double now, string why)
    {
        if (Recovering) return End(ProtectedTeleportOutcome.TimedOut, $"{_timedOut}; at the start: {why}");
        if (options.Recovery != ProtectedTeleportRecovery.ReturnToStart) return End(ProtectedTeleportOutcome.TimedOut, why);
        _timedOut = why;
        Recovering = true;
        ClientConfirmed = false;
        Phase = ProtectedTripPhase.Protecting;
        _confirmBy = now + ProtectedTeleport.ConfirmTimeout.TotalSeconds;
        return new TripStep(TripAction.Reprotect);
    }

    private TripStep Settled() => Recovering
        ? End(ProtectedTeleportOutcome.Recovered, $"{_timedOut}; brought back to the start")
        : End(ProtectedTeleportOutcome.Landed, "");

    private TripStep End(ProtectedTeleportOutcome outcome, string reason)
    {
        Phase = ProtectedTripPhase.Ended;
        return new TripStep(TripAction.End, outcome, reason);
    }

    // the player's game saw the trip's teleport (its count moved on from when it confirmed) and its ground is ready,
    // steps in a row since
    private bool ClientGround(RulesNet.LandingReport? r) => !clientReports ||
        r is { } c && c.Trip == id && c.Read.TeleportsKnown && c.Teleports != _clientTeleports && c.Read.Ready &&
        c.ReadySteps >= RulesNet.ReportedReadySteps;

    private string ClientNotReady(RulesNet.LandingReport? r) => r is not { } c || c.Trip != id ? "no report"
        : !c.Read.TeleportsKnown || c.Teleports == _clientTeleports ? "has not seen the teleport"
        : !c.Read.Ready ? "not ready" : $"ready {c.ReadySteps} of {RulesNet.ReportedReadySteps} steps";

    private static string ServerMissing(LandingRead? s) => s is not { } x ? "the server cannot read the player's landing"
        : !x.TeleportsKnown ? "the server cannot read the player's teleport count" : "server: " + x.Missing();

    private string ClientMissing(RulesNet.LandingReport? r) => r is not { } c || c.Trip != id
        ? "the player's game did not report it"
        : !c.Read.TeleportsKnown ? "the player's game cannot read its teleport count" : "the player's game: " + c.Read.Missing();
}

/// <summary>The server's protected teleports: one per player at most, stepped on the server's tick.</summary>
internal static class ProtectedTrips
{
    private sealed class Trip
    {
        public required ProtectedTrip Handle;
        public required ProtectedTripTrack Track;
        public required ProtectedTeleportOptions Options;
        public required DateTime Began;
        public ModContext? Mod;
        public RuleSet? Set;
        public Task<TeleportResult>? Move;
        public uint Connection;
        public bool Host, Simulated;
        public Action? Unhook;
    }

    // The full protection, and what stays from the ground's being ready until the trip ends.
    internal static readonly PlayerRules Full = new() { FallSpeed = 0, NoGlider = true, NoFallDamage = true };
    internal static readonly PlayerRules LandingRules = new() { NoGlider = true, NoFallDamage = true };

    private static readonly object Gate = new();
    private static readonly Dictionary<EntityId, Trip> ByPlayer = new();
    private static int _next;
    private static bool _started;

    internal static string? Problem(WorldPosition target, ProtectedTeleportOptions o)
    {
        if (!RulesRuntime.InWorld(target)) return $"target {target} is not finite or is outside the world";
        if (o.Timeout < ProtectedTeleport.MinTimeout || o.Timeout > ProtectedTeleport.MaxTimeout)
            return $"Timeout {o.Timeout} is not {ProtectedTeleport.MinTimeout} to {ProtectedTeleport.MaxTimeout}";
        if (o.Settle < TimeSpan.Zero || o.Settle > ProtectedTeleport.MaxSettle)
            return $"Settle {o.Settle} is not 0 to {ProtectedTeleport.MaxSettle}";
        if (o.YawDegrees is { } y && !double.IsFinite(y)) return $"YawDegrees {y} is not finite";
        if (!Enum.IsDefined(o.Recovery)) return $"Recovery {o.Recovery} is not a ProtectedTeleportRecovery";
        return null;
    }

    internal static ProtectedTrip? Of(EntityId player)
    {
        lock (Gate) return ByPlayer.TryGetValue(player, out var t) ? t.Handle : null;
    }

    /// <summary>The id of the player's trip, 0 without one (the rules message carries it to the player's game).</summary>
    internal static uint IdOf(EntityId player)
    {
        lock (Gate) return ByPlayer.TryGetValue(player, out var t) ? t.Handle.Id : 0;
    }

    private static uint NextId()
    {
        var id = unchecked((uint)Interlocked.Increment(ref _next));
        return id != 0 ? id : unchecked((uint)Interlocked.Increment(ref _next));
    }

    // A late ProtectedTeleport.To's trip (code of a mod that already unloaded; a boot-time author's code after its OnBoot):
    // it has ended, Refused, before anything was read, applied or moved, and only the late call's one line is logged.
    // Refused, not abandoned: a canceled Completion would throw into the late code's await.
    internal static ProtectedTrip Late(EntityId player, WorldPosition target, ModContext? mod)
    {
        var handle = new ProtectedTrip(NextId(), player, default, target, mod?.Info.Id ?? "");
        handle.Finish(new ProtectedTeleportResult(ProtectedTeleportOutcome.Refused, player, default, target, "the mod has unloaded",
            TimeSpan.Zero, false));
        return handle;
    }

    internal static ProtectedTrip Start(EntityId player, WorldPosition target, ProtectedTeleportOptions o, ModContext? mod)
    {
        EnsureStarted();
        var id = NextId();
        var began = DateTime.UtcNow;
        var start = World.TryGetPosition(player, out var at) ? at : default;
        var handle = new ProtectedTrip(id, player, start, target, mod?.Info.Id ?? "kiln");
        var refused = Refusal(player, out var host, out var simulated);
        if (refused is null)
            lock (Gate)
                if (ByPlayer.TryGetValue(player, out var other)) refused = $"the player has a protected teleport already ({other.Handle.Id})";
        if (refused is not null) return Refuse(handle, refused, began);
        var trip = new Trip
        {
            Handle = handle, Track = new ProtectedTripTrack(id, o, !simulated), Options = o, Began = began, Mod = mod, Host = host,
            Simulated = simulated, Connection = Players.Available ? Players.Find(player)?.Handle ?? 0 : 0,
        };
        // The set is captured before it resolves (resolving runs other code): a throw there never leaves the protection
        // registered without its trip.
        RuleSet? set = null;
        EffectiveRules eff;
        try
        {
            As(mod, () => Rules.Apply(RuleScope.ForPlayer(player), Full, ProtectedTeleport.MaxDuration,
                $"landing protection (protected teleport {id})", made: s => set = s, mod));
            eff = Rules.Of(player);
        }
        catch (Exception e)
        {
            set?.Dispose();
            if (e is ArgumentException or InvalidOperationException)
                return Refuse(handle, $"the protection could not be applied: {e.Message}", began);
            throw;
        }
        trip.Set = set;
        if (!eff.NoGlider || eff.FallSpeed != 0 || !eff.NoFallDamage)
        {
            set!.Dispose();
            var denied = eff.Denied.Count > 0 ? $" (denied: {string.Join(", ", eff.Denied)})" : "";
            var which = string.Join(", ", new[] { eff.NoGlider ? null : "NoGlider", eff.FallSpeed == 0 ? null : "FallSpeed 0",
                eff.NoFallDamage ? null : "NoFallDamage" }.Where(s => s != null));
            return Refuse(handle, $"the player's rules do not take {which}: another rule set or the server's rules.json says no{denied}", began);
        }
        lock (Gate) ByPlayer[player] = trip;
        if (mod is not null)
        {
            Action retire = () => Abandon(trip);
            trip.Unhook = () => mod.Retiring -= retire;
            // a mod that went gone while its set was applied: its Retiring never runs, so the trip ends here (after the
            // add, so a retirement that runs meanwhile finds it)
            if (!mod.TryOnRetiring(retire))
            {
                Abandon(trip);
                return handle;
            }
        }
        RulesRuntime.Dirty();  // the player's game hears the trip's id with its rules
        RulesRuntime.Log(LogLevel.Info, $"{handle.DisplayName}: started by {handle.Owner} from {start}" +
                                        (simulated ? " (a character with no game: the server's reads only)" : host ? " (the host's own player)" : ""));
        return handle;
    }

    private static ProtectedTrip Refuse(ProtectedTrip handle, string why, DateTime began)
    {
        handle.Finish(new ProtectedTeleportResult(ProtectedTeleportOutcome.Refused, handle.Player, handle.Start, handle.Target, why,
            DateTime.UtcNow - began, false));
        RulesRuntime.Log(LogLevel.Info, $"protected teleport {handle.Id} of {handle.Player} refused: {why}");
        return handle;
    }

    // Who can be protected and confirm it: a game that reports its landing (a Kiln game with the read, or the host's own
    // player), or a character with no game at all (a lab's: the server's reads only). Null when the trip may start.
    private static string? Refusal(EntityId player, out bool host, out bool simulated)
    {
        host = simulated = false;
        if (player.IsNone) return "no player";
        if (PlayerStates.Is(player, PlayerStateId.Dead)) return "the player is dead";
        switch (RulesRuntime.ClientOf(player))
        {
            case RulesClient.Simulated:
                simulated = true;
                return null;
            case RulesClient.Host:
                host = true;
                return (RulesNative.Hooks & RulesNative.HookLanding) == 0 ? "this game cannot read its own landing (rules.landing is off)" : null;
            case RulesClient.Kiln:
                var peer = Network.PeerOf(player);
                if (!RulesNet.LandingReady(peer))
                    return "the player's game does not report its landing (Kiln older than 0.2.0-dev.32.17, or its game build has no rules.landing)";
                if (!RulesRuntime.CanPredictFall(player)) return "the player's game has not confirmed its fall-speed hook";
                return null;
            case RulesClient.KilnWithoutRules:
                return "the player's game has Kiln without the rules channel: it cannot confirm the protection or its ground";
            case RulesClient.Vanilla:
                return "the player's game has no Kiln: it cannot confirm the protection or its ground";
            case RulesClient.Pending:
                return "the player's game has not finished joining";
            default:
                return "the player is not known here (not a joined player)";
        }
    }

    private static void EnsureStarted()
    {
        if (_started) return;
        _started = true;
        As(null, () =>
        {
            ServiceTick.Add("kiln protected teleport", Tick);
            Events.On<ServerStoppingEvent>(_ => EndAll(ProtectedTeleportOutcome.WorldStopped, "the server world stopped"), EventPriority.High);
        });
    }

    private static void As(ModContext? mod, Action a)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(mod);
        try
        {
            a();
        }
        finally
        {
            outer.Restore();
        }
    }

    private static void Tick(in TickInfo _)
    {
        List<Trip> live;
        lock (Gate)
        {
            if (ByPlayer.Count == 0) return;
            live = ByPlayer.Values.ToList();
        }
        foreach (var t in live)
        {
            try
            {
                Step(t);
            }
            catch (Exception e)
            {
                End(t, ProtectedTeleportOutcome.Interrupted, $"the trip failed: {e.Message}");
            }
        }
    }

    private static void Step(Trip t)
    {
        var p = t.Handle.Player;
        LandingRead? server = RulesNative.LandingOf(p.Value, out var l) ? LandingRead.Of(l) : null;
        RulesNet.LandingReport? client = t.Simulated ? null
            : t.Host ? RulesNet.HostReport
            : Network.Available ? RulesNet.ReportOf(Network.PeerOf(p)) : null;
        TeleportResult? moved = t.Move is not { IsCompleted: true } m ? null
            : m.IsCompletedSuccessfully ? m.Result
            : new TeleportResult(TeleportStatus.Failed, p, default, default, 0, TeleportFlags.None, 0, "the teleport was canceled");
        var seconds = (DateTime.UtcNow - t.Began).TotalSeconds;
        var view = new TripView(seconds, Present(t), PlayerStates.Is(p, PlayerStateId.Dead), t.Set is { Active: true }, server, client,
            PlayerStates.Is(p, PlayerStateId.Grounded), moved);
        var step = t.Track.Step(view);
        switch (step.Action)
        {
            case TripAction.Move:
                As(t.Mod, () => t.Move = Teleport.To(p, t.Handle.Target, new TeleportOptions
                {
                    FindGround = t.Options.FindGround, YawDegrees = t.Options.YawDegrees, Checkpoint = t.Options.Checkpoint,
                }));
                break;
            case TripAction.MoveBack:
                As(t.Mod, () => t.Move = Teleport.To(p, t.Handle.Start, new TeleportOptions { FindGround = true, Checkpoint = t.Options.Checkpoint }));
                break;
            case TripAction.Restore:
                As(t.Mod, () => t.Set!.Update(LandingRules));
                break;
            case TripAction.Reprotect:
                As(t.Mod, () => t.Set!.Update(Full));
                RulesRuntime.Log(LogLevel.Info, $"{t.Handle.DisplayName}: back to the start");
                break;
            case TripAction.End:
                End(t, step.Outcome, step.Reason);
                return;
        }
        t.Handle.Move(t.Track.Phase, t.Track.Recovering);
    }

    private static bool Present(Trip t)
    {
        var p = t.Handle.Player;
        if (t.Simulated) return RulesRuntime.ClientOf(p) == RulesClient.Simulated && World.TryGetPosition(p, out _);
        if (!Players.Available || Players.Find(p) is not { } player) return false;
        return !RulesRuntime.Replaced(t.Connection, player.Handle);
    }

    /// <summary>Ends the trip of <paramref name="handle"/> (its protection goes at once); false when it had ended.</summary>
    internal static bool End(ProtectedTrip handle, ProtectedTeleportOutcome outcome, string reason)
    {
        Trip? t;
        lock (Gate) t = ByPlayer.TryGetValue(handle.Player, out var x) && x.Handle == handle ? x : null;
        return t is not null && End(t, outcome, reason);
    }

    private static bool Take(Trip t)
    {
        lock (Gate)
        {
            if (!ByPlayer.TryGetValue(t.Handle.Player, out var cur) || cur != t) return false;
            ByPlayer.Remove(t.Handle.Player);
        }
        t.Unhook?.Invoke();
        t.Unhook = null;
        t.Set?.Dispose();
        RulesRuntime.Dirty();  // the player's game hears that the trip is over
        return true;
    }

    private static bool End(Trip t, ProtectedTeleportOutcome outcome, string reason)
    {
        if (!Take(t)) return false;
        var p = t.Handle.Player;
        var at = World.TryGetPosition(p, out var pos) ? pos : default;
        var r = new ProtectedTeleportResult(outcome, p, at, t.Handle.Target, reason, DateTime.UtcNow - t.Began, t.Track.ClientConfirmed);
        t.Handle.Finish(r);
        RulesRuntime.Log(outcome == ProtectedTeleportOutcome.Landed ? LogLevel.Info : LogLevel.Warn, r.DisplayName);
        return true;
    }

    // The mod that started it unloads: the protection goes, and the task is canceled (its continuations are the mod's).
    private static void Abandon(Trip t)
    {
        if (!Take(t)) return;
        t.Handle.Abandon();
        RulesRuntime.Log(LogLevel.Info, $"protected teleport {t.Handle.Id} of {t.Handle.Player}: its mod unloaded, the protection ended");
    }

    private static void EndAll(ProtectedTeleportOutcome outcome, string reason)
    {
        List<Trip> all;
        lock (Gate) all = ByPlayer.Values.ToList();
        foreach (var t in all) End(t, outcome, reason);
    }
}
