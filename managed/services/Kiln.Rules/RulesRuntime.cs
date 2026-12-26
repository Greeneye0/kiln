// SPDX-License-Identifier: MIT
// The server side of Kiln.Rules: active rule sets, each player's combined rules, and what applies them each step.
namespace Kiln;

internal static unsafe class RulesRuntime
{
    private const int ResolveEverySteps = 6;  // ~0.25 s: areas and expiry
    private const int VitalsEverySteps = 2;
    private const double LandingGraceSeconds = 60;   // a fall from high up takes a while: invulnerable until grounded

    private sealed class PlayerState(EntityId entity)
    {
        public readonly EntityId Entity = entity;
        public EffectiveRules Effective = EffectiveRules.None(entity);
        public RulesNativePart Native = RulesNativePart.Default;
        public RulesNativePart ManagedNative = RulesNativePart.Default;
        public RulesNativePart ManagedPushed = RulesNativePart.Default;
        public uint ClientMaskPushed;
        public bool ManagedSynced;
        public RulesNativePart Client = RulesNativePart.Default;
        public bool ClientSent;
        public bool? SteerSaid;  // what the log last said about this player's glider steering (on, or held back)
        public bool KilnInvulnerable;
        public List<FuelKeep> Water = new();
        // flight
        public uint Spark;
        public WorldPosition? SparkAt;
        public bool Carried;   // flying with FlightCarriesBody: the character goes to where the flight ends
        public Task? Teleporting;
        public DateTime? GraceUntil;
        public int GroundedChecks;
        // NoClip
        public NoClipTrack? Clip;     // made when the player's rules first carry NoClip
        public bool ClipGrace;        // the landing grace running now was started by a NoClip move back
        public uint Handle;           // the player's connection (Player.Handle): another one with this entity id is another player
        public string? ReturnKey;     // NoClipReturns' key of this player (their character), once known
        public bool ReturnChecked;    // this session was looked up in the book of players who left in NoClip
        public uint TravelSet, TravelTold;  // the travel grants kiln.world.travel holds, and their game was told
    }

    private static readonly object Gate = new();
    private static readonly List<RuleSet> SetsList = new();
    private static readonly Dictionary<EntityId, PlayerState> PlayersByEntity = new();
    private static readonly HashSet<EntityId> Characters = new();  // player characters with no client (lab tests)
    // NoClip requests a death or a teleport used up, per player: the rule sets (id, version) that asked then. A set asks
    // anew when it is updated or applied again.
    private static readonly Dictionary<EntityId, HashSet<(long Id, int Version)>> Spent = new();
    private static bool _dirty, _started, _policyStarted, _externalWatchStarted, _policyMirrored;
    private static int _retiring;  // inside Leave: its rule sets end without resolving (the caller resolves, or the next tick)
    private static ulong _step, _seenExternalRevision;
    private static ModConfig<RulesPolicy>? _config;
    private static RulesLimits _limits = RulesLimits.Default;

    /// <summary>Tests: replaces <c>kiln.internal.rules</c> so the unified path runs without native DLLs.</summary>
    internal static IRulesExternalBridge? ExternalBridgeOverride;

    private static IRulesExternalBridge? ExternalBridge =>
        ExternalBridgeOverride ?? (RulesInternalNative.T != null ? NativeRulesExternalBridge.Instance : null);

    /// <summary>The server's limits from rules.json now.</summary>
    internal static RulesLimits Limits => _limits;
    private static IReadOnlyList<PlayerBase> _bases = Array.Empty<PlayerBase>();
    private static ulong _basesStep;

    /// <summary>The server's rules.json from the first read (since 0.2.0-dev.33.24: before, the defaults until a rule set, NoClip or
    /// Unlimited Flight had registered the file). On the tick thread the first read registers it (<see cref="StartPolicy"/>), followed
    /// from then on; elsewhere, until then, the file is read as it is now (at most once a second), nothing registered or written.</summary>
    public static RulesPolicy Policy
    {
        get
        {
            if (Volatile.Read(ref _config) is { } config) return config.Value;
            // Config.Register: the tick thread, not inside a mod's OnBoot or a registry frame (each would register it as theirs)
#pragma warning disable KILNX031  // Kiln's own look at the frame (the registry's types are experimental for mods)
            if (Game.IsTickThread && !Game.InBoot && RegistryContext.Current is null)
#pragma warning restore KILNX031
            {
                StartPolicy();
                return Volatile.Read(ref _config)?.Value ?? new RulesPolicy();  // unavailable: logged, the defaults apply
            }
            // a draw callback or a task may ask every frame before anything on the tick did: the file is read at most once a second
            // (Policy's "edits apply within a second"), not at every call
            var now = PolicyClock();
            if (Volatile.Read(ref _policyNow) is { } last && now - last.At < PolicyReadEvery) return last.Value;
            RulesPolicy read;
            try
            {
                read = Config.ReadNow<RulesPolicy>("rules");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                read = new RulesPolicy();
            }
            Volatile.Write(ref _policyNow, new PolicyRead(now, read));
            return read;
        }
    }

    /// <summary>How long (ms) an off-tick read of rules.json before it is registered answers again without reading the file.</summary>
    internal const long PolicyReadEvery = 1000;

    /// <summary>Tests: the clock of the off-tick reads (Environment.TickCount64).</summary>
    internal static Func<long> PolicyClock = static () => Environment.TickCount64;

    private sealed record PolicyRead(long At, RulesPolicy Value);
    private static PolicyRead? _policyNow;  // the last off-tick read of rules.json before it was registered

    // ---------------------------------------------------------------------------------------- start --------

    public static void Start()
    {
        if (_started) return;
        _started = true;
        AsKiln(StartAsKiln);
    }

    /// <summary>Only the server's limits: registers <c>rules.json</c> (followed when it changes) without the rest of
    /// <see cref="Start"/>. NoClip reads them before any rule set exists (issue #37), and so does <see cref="Policy"/>'s first read on
    /// the tick (since 0.2.0-dev.33.24); reading them must not subscribe to building events or the gameplay listener. Once; tick
    /// thread.</summary>
    internal static void StartPolicy()
    {
        if (_policyStarted) return;
        _policyStarted = true;
        AsKiln(RegisterPolicy);
    }

    // Kiln's own, whichever mod's call starts it: the config is <configDir>/rules.json and outlives every mod
    private static void AsKiln(Action start)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(null);
        try
        {
            start();
        }
        finally
        {
            outer.Restore();
        }
    }

    private static void RegisterPolicy()
    {
        try
        {
            _config = Config.Register<RulesPolicy>(name: "rules");
            _limits = _config.Value.Limits;
            MirrorPolicy();
            _config.Changed += _ =>
            {
                _limits = _config.Value.Limits;
                MirrorPolicy();
                Dirty();
            };
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"rules.json unavailable ({e.Message}); the defaults apply");
        }
    }

    /// <summary>Called once from <see cref="RulesStartup"/>: watches <c>kiln.internal.rules</c> for Gate or native-mod
    /// rule writes so <see cref="Rules.Of"/>, <c>rules.json</c>, side effects and <c>kiln:rules</c> client sync react
    /// even when no mod ever called <see cref="Rules.Apply(RuleScope, PlayerRules, TimeSpan?, string?)"/>. Does nothing
    /// on joined clients or when <c>kiln.internal.rules</c> is absent (keeps unit-test policy startup lazy).</summary>
    internal static void StartExternalWatch()
    {
        if (_externalWatchStarted) return;
        _externalWatchStarted = true;
        AsKiln(() => ServiceTick.Add("kiln rules watch", WatchExternalTick));
    }

    private static bool _clientChecked;
    private static bool _hasClientService;

    private static bool IsRemoteClient()
    {
        try
        {
            if (!_clientChecked)
            {
                _hasClientService = Client.Available;
                _clientChecked = true;
            }
            return _hasClientService && Client.IsRemote;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WatchExternalTick(in TickInfo _)
    {
        var bridge = ExternalBridge;
        if (bridge is null || IsRemoteClient()) return;
        if (!_policyMirrored)
        {
            StartPolicy();
            MirrorPolicy();
        }
        var rev = bridge.ExternalRevision;
        if (rev == _seenExternalRevision) return;
        _seenExternalRevision = rev;
        Start();
        Dirty();
        Resolve();
    }

    internal static void MirrorPolicy()
    {
        var bridge = ExternalBridge;
        if (bridge is null) return;
        bridge.SetPolicy(PolicyNativeOf(_limits));
        _policyMirrored = true;
    }

    internal static RulesInternalNative.Policy PolicyNativeOf(RulesLimits l)
    {
        uint allow = RulesNative.NoGlider;  // NoGlider has no rules.json toggle: always allowed
        if (l.AllowFlyAnywhere) allow |= RulesNative.FlyAnywhere;
        if (l.AllowBuildOutsideBases) allow |= RulesNative.BuildOutsideBases;
        if (l.AllowIgnoreNoBuildZones) allow |= RulesNative.IgnoreNoBuildZones;
        if (l.AllowIgnoreEnemiesNearby) allow |= RulesNative.IgnoreEnemies;
        if (l.AllowBuildInShroud) allow |= RulesNative.IgnoreShroud;
        if (l.AllowIgnoreBasePermissions) allow |= RulesNative.IgnoreBasePermissions;
        if (l.AllowIgnoreTooFarAway) allow |= RulesNative.IgnoreTooFar;
        if (l.AllowIgnoreAreaOccupied) allow |= RulesNative.IgnoreOccupied;
        if (l.AllowIgnoreSurfaceAngle) allow |= RulesNative.IgnoreSurfaceAngle;
        if (l.AllowIgnoreTerrainMaterial) allow |= RulesNative.IgnoreTerrainMaterial;
        if (l.AllowBuildInWater) allow |= RulesNative.IgnoreWater;
        if (l.AllowFreezeShroudTimer) allow |= RulesNative.ShroudFreeze;
        if (l.AllowUnlimitedGliding) allow |= RulesNative.GlideUnlimited;
        if (l.AllowGlideBoost) allow |= RulesNative.GlideBoost;
        if (l.AllowGlideSteer) allow |= RulesNative.GlideSteer;
        if (l.AllowFreeCrafting) allow |= RulesNative.FreeCrafting;
        if (l.AllowKeepConsumables) allow |= RulesNative.KeepConsumables;
        if (l.AllowCharacterFlight) allow |= RulesNative.CharacterFlight;
        if (l.AllowNoClip) allow |= RulesNative.NoClip;
        uint extra = 0;
        if (l.AllowActiveAltarPlacement) extra |= RulesInternalNative.PolicyAltarPlacement;
        if (l.AllowIgnoreActiveAltarRemovalInhibitors) extra |= RulesInternalNative.PolicyAltarRemoval;
        if (l.AllowMineAnyMaterial) extra |= RulesInternalNative.PolicyMineAny;
        if (l.GlideSpeedExplicit) extra |= RulesInternalNative.PolicyGlideSpeedExplicit;
        return new RulesInternalNative.Policy
        {
            Size = (uint)sizeof(RulesInternalNative.Policy),
            AllowFlags = allow,
            MinBuildCost = EffectiveRules.Single(double.IsFinite(l.MinBuildCost) ? Math.Max(l.MinBuildCost, 0) : 0),
            MaxDigDamage = EffectiveRules.Single(double.IsFinite(l.MaxDigDamage) ? Math.Max(l.MaxDigDamage, 0) : 1000),
            MaxGlideSpeed = (float)(double.IsFinite(l.MaxGlideSpeed) ? Math.Clamp(l.MaxGlideSpeed, 0, GlideBoostRule.SpeedLimit) : RulesLimits.DefaultMaxGlideSpeed),
            MaxGlideSteer = (float)(double.IsFinite(l.MaxGlideSteerAngle) ? Math.Clamp(l.MaxGlideSteerAngle, 0, GlideSteerRule.AngleLimit) : 0),
            MaxToolRadius = (float)(double.IsNaN(l.MaxToolRadius) ? 1 : Math.Clamp(l.MaxToolRadius, 1, PlayerRules.ToolRadiusLimit)),
            MaxShroudFloor = (float)(double.IsFinite(l.MaxShroudFloor) ? Math.Clamp(l.MaxShroudFloor, 0, 1) : 1),
            AllowExtra = extra,
        };
    }

    internal static bool ExternalGrants(EntityId player, string propertyName)
    {
        if (ExternalBridge is not { } bridge || !bridge.TryGetExternal(player.Value, out var ext)) return false;
        var on = ext.PresentFlags & ext.FlagValues;
        return propertyName switch
        {
            nameof(PlayerRules.FlyAnywhere) or nameof(PlayerRules.FlightCarriesBody) => (on & RulesNative.FlyAnywhere) != 0,
            nameof(PlayerRules.BuildOutsideBases) or nameof(PlayerRules.KeepBuildsOutsideBases) => (on & RulesNative.BuildOutsideBases) != 0,
            nameof(PlayerRules.IgnoreNoBuildZones) => (on & RulesNative.IgnoreNoBuildZones) != 0,
            nameof(PlayerRules.IgnoreEnemiesNearby) => (on & RulesNative.IgnoreEnemies) != 0,
            nameof(PlayerRules.BuildInShroud) => (on & RulesNative.IgnoreShroud) != 0,
            nameof(PlayerRules.IgnoreBasePermissions) => (on & RulesNative.IgnoreBasePermissions) != 0,
            nameof(PlayerRules.IgnoreTooFarAway) => (on & RulesNative.IgnoreTooFar) != 0,
            nameof(PlayerRules.IgnoreAreaOccupied) => (on & RulesNative.IgnoreOccupied) != 0,
            nameof(PlayerRules.IgnoreSurfaceAngle) => (on & RulesNative.IgnoreSurfaceAngle) != 0,
            nameof(PlayerRules.IgnoreTerrainMaterial) => (on & RulesNative.IgnoreTerrainMaterial) != 0,
            nameof(PlayerRules.BuildInWater) => (on & RulesNative.IgnoreWater) != 0,
            nameof(PlayerRules.FreezeShroudTimer) => (on & RulesNative.ShroudFreeze) != 0,
            nameof(PlayerRules.MinShroudTime) => (ext.NativeExtraMask & RulesInternalNative.ExtShroudFloor) != 0 && ext.Values.ShroudFloor > 0f,
            nameof(PlayerRules.UnlimitedGliding) => (on & RulesNative.GlideUnlimited) != 0,
            nameof(PlayerRules.GlideSink) => (ext.NativeExtraMask & RulesInternalNative.ExtGlideSink) != 0 && ext.Values.GlideSink != 1f,
            nameof(PlayerRules.GlideBoost) => (on & RulesNative.GlideBoost) != 0,
            nameof(PlayerRules.GlideSteer) => (on & RulesNative.GlideSteer) != 0,
            nameof(PlayerRules.GlideTurn) => (ext.NativeExtraMask & RulesInternalNative.ExtGlideTurn) != 0,
            nameof(PlayerRules.NoGlider) => (on & RulesNative.NoGlider) != 0,
            nameof(PlayerRules.NoLandingRoll) => (ext.NativeExtraMask & RulesInternalNative.ExtNoLandingRoll) != 0,
            nameof(PlayerRules.FreeCrafting) => (on & RulesNative.FreeCrafting) != 0,
            nameof(PlayerRules.KeepConsumables) => (on & RulesNative.KeepConsumables) != 0,
            nameof(PlayerRules.CharacterFlight) => (on & RulesNative.CharacterFlight) != 0,
            nameof(PlayerRules.NoClip) => (on & RulesNative.NoClip) != 0,
            nameof(PlayerRules.BuildCost) => (ext.FloatMask & 1u) != 0 && ext.Values.BuildCost != 1f,
            nameof(PlayerRules.BuildRefund) => (ext.FloatMask & 2u) != 0 && ext.Values.BuildRefund != 1f,
            nameof(PlayerRules.DigDamage) => (ext.FloatMask & 4u) != 0 && ext.Values.DigDamage != 1f,
            _ => false,
        };
    }

    private static void StartAsKiln()
    {
        StartPolicy();
        MirrorPolicy();
        RulesPresets.WriteDefaults();
        RulesNet.Start();
        ServiceTick.Add("kiln rules", Tick);
        Events.On<ServerStoppingEvent>(_ => WorldClosing(), EventPriority.Lowest);
        Events.On<NetPeerReadyEvent>(e =>
        {
            lock (Gate)
                if (PlayersByEntity.TryGetValue(e.Peer.Player, out var s)) s.ClientSent = false;
        });
        // A player who leaves loses their rules at the next step, not at the next periodic look (up to a second later):
        // the next player who joins gets the same entity id, and must never start with the last one's god mode.
        if (Players.Available) Events.On<PlayerLeftEvent>(_ => Dirty());
        Log(LogLevel.Info, $"Kiln.Rules up: {Describe(Rules.Status())}");
    }

    // BuildEvent makes kiln.gameplay install the game's five build hooks (on first use since 0.2.0-dev.29), and only a
    // rule set that keeps builds outside bases needs it: asked once, when such rules first take effect, never at start.
    // Where building events are not produced here, those builds are not kept and every other rule still applies.
    private static bool _buildEventsAsked;

    private static void WantBuildEvents()
    {
        if (_buildEventsAsked) return;
        _buildEventsAsked = true;
        AsKiln(() =>
        {
            try
            {
                Gameplay.Enable();  // BuildEvent comes from kiln.gameplay's listener
                Events.On<BuildEvent>(OnBuild, EventPriority.Monitor);
            }
            catch (Exception e) when (e is KilnUnavailableException or FileNotFoundException or TypeLoadException)
            {
                Log(LogLevel.Warn, $"builds outside bases are not kept: {e.Message}");
            }
        });
    }

    private static string Describe(RulesStatus? s) => s is null
        ? "no kiln.rules (the game's rules only; vitals and water still apply)"
        : $"hooks flight {On(s.Flight)}, building zone {On(s.BuildingZone)}, placement {On(s.Placement)}, costs {On(s.Costs)}, " +
          $"mining {On(s.Mining)}, Shroud timer {On(s.ShroudTimer)}, gliding {On(s.Gliding)}, glider steering {On(s.GlideSteer)}" +
          (s.Detail.Length > 0 ? $" ({s.Detail})" : "");

    private static string On(bool on) => on ? "on" : "OFF";

    internal static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "kiln.rules: " + text);

    // ---------------------------------------------------------------------------------------- sets ---------

    public static void Add(RuleSet set, ModContext? mod)
    {
        lock (Gate) SetsList.Add(set);
        if (mod != null)
        {
            Action retire = set.Dispose;
            if (!mod.TryOnRetiring(retire))
            {
                // its mod is gone (it went after its call's late check, or a protected teleport of a gone mod): a set its
                // unload would never end ends at once
                set.Dispose();
                return;
            }
            set.Detach = () => mod.Retiring -= retire;
        }
        Log(LogLevel.Info, $"applied {set}: {set.Rules.ToJson().ReplaceLineEndings(" ")}");
        Dirty();
        Resolve();  // at once: the caller can read Rules.Of right after
    }

    public static void Remove(RuleSet set)
    {
        lock (Gate)
        {
            SetsList.Remove(set);
            foreach (var spent in Spent.Values) spent.RemoveWhere(k => k.Id == set.Id);
        }
        Log(LogLevel.Info, $"ended {set}");
        Dirty();
        if (Game.IsTickThread && _retiring == 0) Resolve();
    }

    public static void Dirty() => _dirty = true;

    // A rule set's rules changed (RuleSet.Update): they count at once, as a new set's do.
    public static void Changed(RuleSet set)
    {
        Dirty();
        if (set.Active && _started && Game.IsTickThread) Resolve();
    }

    // A server world closes (shutdown, or a game's hosted session ends): its players and their own rule sets go with it.
    // A game client may host another world next, where entity ids start over.
    private static void WorldClosing()
    {
        List<RuleSet> theirs;
        lock (Gate)
        {
            theirs = SetsList.Where(r => r.Scope.Player is not null).ToList();
            PlayersByEntity.Clear();
            Characters.Clear();
            Spent.Clear();
        }
        foreach (var r in theirs) r.Dispose();
        Creative.Forget();
        LootCollector.Forget();
        UnlimitedFlight.Forget();
        Kiln.NoClip.Forget();
        ReturnStore.WorldClosing();  // the book of a memory-kept world goes with it (the world's data keeps its own)
        _seenExternalRevision = ExternalBridge?.ExternalRevision ?? 0;
        RulesNet.SetLocal(RulesNativePart.Default);
        RulesTravel.SetLocal(0);  // the server world's own grants end with it (kiln.world)
        Log(LogLevel.Info, $"world closing: {theirs.Count} player rule set(s) ended");
    }

    /// <summary>Treats a player character that is not a joined player (a lab's spawned <c>1_Player</c>) as a player.</summary>
    internal static void TrackCharacter(EntityId e, bool on)
    {
        lock (Gate)
        {
            if (on) Characters.Add(e);
            else Characters.Remove(e);
        }
        Start();
        Dirty();
        if (!on)
        {
            PlayerState? st;
            lock (Gate) PlayersByEntity.TryGetValue(e, out st);
            if (st == null) return;
            // as Kiln, as when Resolve sees a player go: what Kiln holds for the player in other services (a landing
            // grace's invulnerability) is Kiln's to release, whichever mod's call led here
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                Leave(st);
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    public static IReadOnlyList<RuleSet> Sets()
    {
        lock (Gate) return SetsList.ToArray();
    }

    public static EffectiveRules Effective(EntityId player)
    {
        var bridge = ExternalBridge;
        if (bridge is not null && bridge.ExternalRevision != _seenExternalRevision)
            return Combine(player, Players.Available ? Players.Find(player)?.Position : null);
        lock (Gate)
            if (PlayersByEntity.TryGetValue(player, out var s)) return s.Effective;
        return Combine(player, Players.Available ? Players.Find(player)?.Position : null);
    }

    /// <summary>The player's rules combined now, without waiting for the next tick (after a rule set changed).</summary>
    internal static EffectiveRules Fresh(EntityId player) => Combine(player, Players.Available ? Players.Find(player)?.Position : null);

    // Updating another Creative effect must not re-arm a NoClip request spent by death/teleport. Only an explicit
    // NoClip off/on changes that field and asks anew. Other rule sets retain RuleSet.Update's existing semantics.
    internal static void UpdateCreative(RuleSet set, PlayerRules next)
    {
        if (set.Rules.NoClip == next.NoClip)
            lock (Gate)
                foreach (var spent in Spent.Values)
                    if (spent.Remove((set.Id, set.Version))) spent.Add((set.Id, set.Version + 1));
        set.Update(next);
    }

    internal static EffectiveRules Preview(EntityId player, RuleSet? replace, PlayerRules rules) =>
        Combine(player, Players.Available ? Players.Find(player)?.Position : null, replace, rules);

    internal static bool LandingGrace(EntityId player)
    {
        lock (Gate) return PlayersByEntity.TryGetValue(player, out var state) && state.GraceUntil is not null;
    }

    private static EffectiveRules Combine(EntityId player, WorldPosition? at, RuleSet? replace = null, PlayerRules? replacement = null) =>
        Combine(player, at, out _, replace, replacement);

    private static EffectiveRules Combine(EntityId player, WorldPosition? at, out RulesNativePart managedNative,
        RuleSet? replace = null, PlayerRules? replacement = null)
    {
        List<(RuleSet?, PlayerRules)> matching;
        lock (Gate)
        {
            Spent.TryGetValue(player, out var spent);
            matching = SetsList.Where(s => s.Active && s.Scope.Covers(player, at))
                .Select(s => ((RuleSet?)s, ReferenceEquals(s, replace) ? replacement! : NoClipMath.WithoutSpent(s.Rules, s.Id, s.Version, spent))).ToList();
        }
        var key = CanPredictFlightKey(player);
        var input = key ? RulesNet.FlightInputOf(player) : default;
        var managedRaw = RulesMath.CombineRaw(player, matching, input.Takeoff);
        var managedHeld = FinalizeEffective(_limits.Hold(managedRaw), player, at, input, key);
        managedNative = managedHeld.Native;
        if (ExternalBridge is { } bridge && bridge.TryGetExternal(player.Value, out var ext) &&
            (ext.PresentFlags != 0 || ext.FloatMask != 0 || ext.NativeExtraMask != 0))
        {
            var combinedRaw = OverlayExternal(managedRaw, matching, in ext);
            return FinalizeEffective(_limits.Hold(combinedRaw), player, at, input, key);
        }
        return managedHeld;
    }

    private static EffectiveRules FinalizeEffective(EffectiveRules held, EntityId player, WorldPosition? at,
        RulesNet.FlightInput input, bool key)
    {
        var rules = WithFlightKey(RulesTravel.Supported(RulesCrafting.Supported(held)), input, key);
        rules = WithFlightSpeeds(rules, CanPredictFlightSpeeds(player));
        rules = WithFlightPose(rules, CanPredictLevitate(player));
        if (rules.CharacterFlight != CharacterFlightMode.BuildingArea) return rules;
        try
        {
            return InFlightArea(rules, at, Build.Available ? Build.Bases : Array.Empty<PlayerBase>());
        }
        catch (Exception)
        {
            return rules;  // no verified building zone: flight stays off
        }
    }

    internal static EffectiveRules OverlayExternal(EffectiveRules r, List<(RuleSet?, PlayerRules)> matching,
        in RulesInternalNative.External ext)
    {
        var present = ext.PresentFlags;
        var values = ext.FlagValues;
        bool FlagOn(uint bit, bool current) => (present & bit) != 0 ? (values & bit) != 0 : current;

        var fly = FlagOn(RulesNative.FlyAnywhere, r.FlyAnywhere);
        var carry = fly && (r.FlyAnywhere ? r.FlightCarriesBody : !matching.Any(m => m.Item2.FlightCarriesBody == false));
        var outside = FlagOn(RulesNative.BuildOutsideBases, r.BuildOutsideBases);
        var keepOutside = outside && (r.BuildOutsideBases ? r.KeepBuildsOutsideBases : !matching.Any(m => m.Item2.KeepBuildsOutsideBases == false));

        var flight = r.CharacterFlight;
        if ((present & RulesNative.CharacterFlight) != 0)
        {
            flight = (values & RulesNative.CharacterFlight) != 0
                ? ((ext.GateBoolMask & RulesNative.CharacterFlight) == 0 &&
                   (ext.NativeExtraMask & RulesInternalNative.ExtFlightBaseOnly) != 0
                    ? CharacterFlightMode.BuildingArea
                    : CharacterFlightMode.Unlimited)
                : CharacterFlightMode.Off;
        }

        var boost = r.GlideBoost;
        if ((present & RulesNative.GlideBoost) != 0)
        {
            if ((values & RulesNative.GlideBoost) != 0)
            {
                // no rule set boosts: the values are the native mod's own, as kiln.rules' store takes them for the server's
                // step (rules_store.h fill_glide_defaults); all five zero, or a Gate write, are the defaults
                var v = ext.Values;
                boost ??= (ext.NativeExtraMask & RulesInternalNative.ExtGlideBoostParams) != 0 &&
                          (v.GlideThrust > 0 || v.GlideMaxSpeed > 0 || v.GlideLift > 0 || v.GlideCoast > 0 || v.GlideClimb > 0)
                    ? new GlideBoostRule { Thrust = 0, MaxSpeed = 0, Lift = 0, Coast = 0, Climb = 0 }
                    : GlideBoostRule.Default;
                if ((ext.NativeExtraMask & RulesInternalNative.ExtGlideBoostParams) != 0)
                {
                    boost = boost with
                    {
                        Thrust = Math.Max(boost.Thrust, ext.Values.GlideThrust),
                        MaxSpeed = Math.Max(boost.MaxSpeed, ext.Values.GlideMaxSpeed),
                        Lift = Math.Max(boost.Lift, ext.Values.GlideLift),
                        Coast = Math.Max(boost.Coast, ext.Values.GlideCoast),
                        Climb = Math.Max(boost.Climb, ext.Values.GlideClimb),
                        MinSpeed = Math.Max(boost.MinSpeed, ext.Values.GlideMinSpeed),
                        DiveThrust = Math.Max(boost.DiveThrust, ext.Values.GlideDiveThrust),
                        DiveMaxSpeed = Math.Max(boost.DiveMaxSpeed, ext.Values.GlideDiveMax),
                    };
                }
            }
            else
            {
                boost = null;
            }
        }

        var steer = r.GlideSteer;
        if ((present & RulesNative.GlideSteer) != 0)
        {
            if ((values & RulesNative.GlideSteer) != 0)
            {
                // with no rule set that steers, the native mod's own numbers, as the server's step has them
                var options = ext.Values.GlideOptions;
                var angle = (ext.NativeExtraMask & RulesInternalNative.ExtGlideSteerLimit) != 0
                    ? Math.Max(steer?.MaxClimbAngle ?? 0, ext.Values.GlideSteerLimit)
                    : steer?.MaxClimbAngle ?? GlideSteerRule.AngleLimit;
                double? Theirs(float factor, uint set) => (options & set) != 0 ? factor : null;  // null: no native mod names one
                steer = new GlideSteerRule
                {
                    MaxClimbAngle = Math.Clamp(angle, 0, GlideSteerRule.AngleLimit),
                    PullUpFactor = RulesMath.Larger(steer?.PullUpFactor, Theirs(ext.Values.GlidePullUp, RulesNative.GlidePullUpSet)),
                };
            }
            else
            {
                steer = null;
            }
        }

        var turn = r.GlideTurn;
        if ((ext.NativeExtraMask & RulesInternalNative.ExtGlideTurn) != 0)
        {
            var options = ext.Values.GlideOptions;
            double? Theirs(float factor, uint set) => (options & set) != 0 ? factor : null;
            var factor = RulesMath.Larger(turn?.Factor, Theirs(ext.Values.GlideTurn, RulesNative.GlideTurnSet));
            var back = RulesMath.Larger(turn?.FactorWhileBack, Theirs(ext.Values.GlideTurnBack, RulesNative.GlideTurnBackSet));
            var dive = (turn?.DiveOnHeldForward ?? false) || (options & RulesNative.GlideDiveOnHeld) != 0;
            turn = factor is null && back is null && !dive ? null
                : new GlideTurnRule { Factor = factor, FactorWhileBack = back, DiveOnHeldForward = dive };
        }

        var pose = r.FlightPose;
        if ((ext.NativeExtraMask & RulesInternalNative.ExtFlightPose) != 0)
        {
            pose = (ext.Values.Flags & RulesNative.FlightPoseMask) switch
            {
                RulesNative.FlightPoseHover => FlightPose.Hover,
                RulesNative.FlightPoseNone => FlightPose.None,
                RulesNative.FlightPoseLevitate => FlightPose.Levitate,
                _ => FlightPose.Superman,
            };
        }

        var extra = ext.NativeExtraMask;
        return r with
        {
            FlyAnywhere = fly,
            FlightCarriesBody = carry,
            BuildOutsideBases = outside,
            KeepBuildsOutsideBases = keepOutside,
            IgnoreNoBuildZones = FlagOn(RulesNative.IgnoreNoBuildZones, r.IgnoreNoBuildZones),
            IgnoreEnemiesNearby = FlagOn(RulesNative.IgnoreEnemies, r.IgnoreEnemiesNearby),
            BuildInShroud = FlagOn(RulesNative.IgnoreShroud, r.BuildInShroud),
            IgnoreBasePermissions = FlagOn(RulesNative.IgnoreBasePermissions, r.IgnoreBasePermissions),
            IgnoreTooFarAway = FlagOn(RulesNative.IgnoreTooFar, r.IgnoreTooFarAway),
            IgnoreAreaOccupied = FlagOn(RulesNative.IgnoreOccupied, r.IgnoreAreaOccupied),
            IgnoreSurfaceAngle = FlagOn(RulesNative.IgnoreSurfaceAngle, r.IgnoreSurfaceAngle),
            IgnoreTerrainMaterial = FlagOn(RulesNative.IgnoreTerrainMaterial, r.IgnoreTerrainMaterial),
            BuildInWater = FlagOn(RulesNative.IgnoreWater, r.BuildInWater),
            FreezeShroudTimer = FlagOn(RulesNative.ShroudFreeze, r.FreezeShroudTimer),
            UnlimitedGliding = FlagOn(RulesNative.GlideUnlimited, r.UnlimitedGliding),
            GlideBoost = boost,
            GlideSteer = steer,
            GlideTurn = turn,
            NoGlider = FlagOn(RulesNative.NoGlider, r.NoGlider),
            FreeCrafting = FlagOn(RulesNative.FreeCrafting, r.FreeCrafting),
            KeepConsumables = FlagOn(RulesNative.KeepConsumables, r.KeepConsumables),
            CharacterFlight = flight,
            NoClip = FlagOn(RulesNative.NoClip, r.NoClip),
            BuildCost = (ext.FloatMask & 1u) != 0 ? ext.Values.BuildCost : r.BuildCost,
            BuildRefund = (ext.FloatMask & 2u) != 0 ? ext.Values.BuildRefund : r.BuildRefund,
            DigDamage = (ext.FloatMask & 4u) != 0 ? ext.Values.DigDamage : r.DigDamage,
            MinShroudTime = (extra & RulesInternalNative.ExtShroudFloor) != 0 ? Math.Max(r.MinShroudTime, ext.Values.ShroudFloor) : r.MinShroudTime,
            GlideSink = (extra & RulesInternalNative.ExtGlideSink) != 0 ? ext.Values.GlideSink : r.GlideSink,
            PlayerCompassDistance = (extra & RulesInternalNative.ExtCompass) != 0 ? PlayerRules.CleanViewDistance(ext.Values.PlayerCompassDistance) ?? r.PlayerCompassDistance : r.PlayerCompassDistance,
            PlayerNameplateDistance = (extra & RulesInternalNative.ExtNameplate) != 0 ? PlayerRules.CleanViewDistance(ext.Values.PlayerNameplateDistance) ?? r.PlayerNameplateDistance : r.PlayerNameplateDistance,
            PlayerNearDistance = (extra & RulesInternalNative.ExtNear) != 0 ? PlayerRules.CleanViewDistance(ext.Values.PlayerNearDistance) ?? r.PlayerNearDistance : r.PlayerNearDistance,
            FallSpeed = (extra & RulesInternalNative.ExtFallSpeed) != 0 ? PlayerRules.CleanFallSpeed(ext.Values.FallSpeed) : r.FallSpeed,
            AirJumps = (extra & RulesInternalNative.ExtAirJumps) != 0
                ? Math.Max(r.AirJumps ?? 0, (int)Math.Min(ext.Values.AirJumps, int.MaxValue)) : r.AirJumps,
            AirJumpSpeed = (extra & RulesInternalNative.ExtAirJumpSpeed) != 0 && ext.Values.AirJumpSpeed > 0
                ? Math.Max(r.AirJumpSpeed ?? 0, ext.Values.AirJumpSpeed) : r.AirJumpSpeed,
            UpdraftsPerFlight = (extra & RulesInternalNative.ExtUpdrafts) != 0
                ? Math.Max(r.UpdraftsPerFlight ?? 0, (int)Math.Min(ext.Values.Updrafts, int.MaxValue)) : r.UpdraftsPerFlight,
            NoLandingRoll = r.NoLandingRoll || (extra & RulesInternalNative.ExtNoLandingRoll) != 0,
            ActiveAltarPlacement = (extra & RulesInternalNative.ExtAltarPlacement) != 0
                ? r.ActiveAltarPlacement | ((ActiveAltarPlacementRules)ext.Values.ActiveAltarPlacement & PlayerRules.KnownActiveAltarPlacementRules)
                : r.ActiveAltarPlacement,
            IgnoreActiveAltarRemovalInhibitors = (extra & RulesInternalNative.ExtAltarRemoval) != 0 || r.IgnoreActiveAltarRemovalInhibitors,
            DigRadius = (extra & RulesInternalNative.ExtDigRadius) != 0 ? ext.Values.DigRadius : r.DigRadius,
            RakeRadius = (extra & RulesInternalNative.ExtRakeRadius) != 0 ? ext.Values.RakeRadius : r.RakeRadius,
            OvergrowthRadius = (extra & RulesInternalNative.ExtOvergrowthRadius) != 0 ? ext.Values.OvergrowthRadius : r.OvergrowthRadius,
            DecayRadius = (extra & RulesInternalNative.ExtDecayRadius) != 0 ? ext.Values.DecayRadius : r.DecayRadius,
            MineAnyMaterial = (extra & RulesInternalNative.ExtMineAny) != 0 || r.MineAnyMaterial,
            FlightPose = pose,
            FlightVerticalSpeed = (extra & RulesInternalNative.ExtFlightSpeeds) != 0 ? ext.Values.FlightVerticalSpeed : r.FlightVerticalSpeed,
            FlightVerticalSprintFactor = (extra & RulesInternalNative.ExtFlightSpeeds) != 0 ? ext.Values.FlightVerticalSprint : r.FlightVerticalSprintFactor,
        };
    }

    /// <summary>The flight key for <paramref name="rules"/> (combined with the player's own take-off pick): a player
    /// whose game has no Kiln with the flight key (<paramref name="keyReady"/> false) takes off by jumping, also where a
    /// rule set asks for the key (said in Denied as <c>characterFlightTakeoffUnavailable</c> while flight is on);
    /// otherwise flight is on while the player's game says the flight key turned it on.</summary>
    internal static EffectiveRules WithFlightKey(EffectiveRules rules, RulesNet.FlightInput input, bool keyReady)
    {
        if (rules.CharacterFlightTakeoff != CharacterFlightTakeoff.FlightKey) return rules;
        if (!keyReady)
            return rules with
            {
                CharacterFlightTakeoff = CharacterFlightTakeoff.Jump,
                Denied = rules.CharacterFlight == CharacterFlightMode.Off ? rules.Denied : [.. rules.Denied, "characterFlightTakeoffUnavailable"],
            };
        return rules with { FlightOn = input.On && rules.CharacterFlight != CharacterFlightMode.Off };
    }

    /// <summary>The flight's vertical speeds in effect for <paramref name="rules"/> (since 0.2.0-dev.33.23): a player whose
    /// game does not read them (<paramref name="ready"/> false: a Kiln before 0.2.0-dev.33.23, or one that has not said so
    /// yet) flies at 8 m/s and x2.5 on both sides (Held), so the read-back says that too, and while a flight is on, Denied
    /// names the value it could not have (<c>flightVerticalSpeedUnavailable</c>, <c>flightVerticalSprintFactorUnavailable</c>).</summary>
    internal static EffectiveRules WithFlightSpeeds(EffectiveRules rules, bool ready)
    {
        var speed = rules.FlightVerticalSpeed != RulesNativePart.DefaultFlightVerticalSpeed;
        var sprint = rules.FlightVerticalSprintFactor != RulesNativePart.DefaultFlightVerticalSprint;
        if (ready || !speed && !sprint) return rules;
        var denied = rules.Denied;
        if (rules.CharacterFlight != CharacterFlightMode.Off || rules.NoClip)
        {
            var list = denied.ToList();
            if (speed) list.Add("flightVerticalSpeedUnavailable");
            if (sprint) list.Add("flightVerticalSprintFactorUnavailable");
            denied = list;
        }
        return rules with
        {
            FlightVerticalSpeed = RulesNativePart.DefaultFlightVerticalSpeed,
            FlightVerticalSprintFactor = RulesNativePart.DefaultFlightVerticalSprint,
            Denied = denied,
        };
    }

    // The flight's vertical speeds reach the player's prediction: the host's own player and Kiln's characters always, a
    // joined game once its connection says it reads them (kiln:rules message 2's features word, since 0.2.0-dev.33.23).
    internal static bool CanPredictFlightSpeeds(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.FlightSpeedsReady(Network.PeerOf(player));

    /// <summary>The flight pose in effect for <paramref name="rules"/>: <see cref="FlightPose.Levitate"/> for a player whose
    /// game has not confirmed it (<paramref name="ready"/> false: a Kiln before 0.2.0-dev.32.38, a game without the upright
    /// idle, or one that has not said so yet) is <see cref="FlightPose.Superman"/> on both sides (Held), so the read-back
    /// says that too. A fallback, not a refusal: Denied names nothing, as for a server without Levitate
    /// (RulesCrafting.Supported). The other poses need no confirmation.</summary>
    internal static EffectiveRules WithFlightPose(EffectiveRules rules, bool ready) =>
        ready || rules.FlightPose != FlightPose.Levitate ? rules : rules with { FlightPose = FlightPose.Superman };

    // Levitate reaches the player's prediction: the host's own player and Kiln's characters always (this server's hooks and
    // rules.flight_levitate decide, RulesCrafting.Supported), a joined game once its connection confirms the pose hook
    // (kiln:rules message 2, since 0.2.0-dev.32.38).
    internal static bool CanPredictLevitate(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.LevitateReady(Network.PeerOf(player));

    internal static EffectiveRules InFlightArea(EffectiveRules rules, WorldPosition? at, IReadOnlyList<PlayerBase> bases) =>
        rules with { FlightAreaAllowed = at is { } p && bases.Any(b => b.Contains(p)) };

    public static RulesClient ClientOf(EntityId player)
    {
        lock (Gate)
            if (Characters.Contains(player)) return RulesClient.Simulated;
        try
        {
            if (Client.IsHosting && Client.LocalPlayer == player) return RulesClient.Host;
        }
        catch (Exception)
        {
            // no kiln.client: a dedicated server
        }
        if (!Network.Available) return RulesClient.Unknown;
        var peer = Network.PeerOf(player);
        if (peer is null) return RulesClient.Unknown;
        return peer.State switch
        {
            NetPeerState.Ready => peer.HasChannel(Rules.ChannelName) ? RulesClient.Kiln : RulesClient.KilnWithoutRules,
            NetPeerState.Vanilla => RulesClient.Vanilla,
            NetPeerState.Connecting => RulesClient.Pending,
            _ => RulesClient.Unknown,
        };
    }

    // ---------------------------------------------------------------------------------------- the step -----

    private static void Tick(in TickInfo t)
    {
        _step = t.Step;
        var now = DateTime.UtcNow;
        List<RuleSet>? expired = null;
        lock (Gate)
            foreach (var s in SetsList)
                if (s.Expires is { } e && e <= now) (expired ??= new()).Add(s);
        if (expired != null)
            foreach (var s in expired) s.Dispose();
        bool anyArea, anySets, areaFlight;
        lock (Gate)
        {
            anySets = SetsList.Count > 0 || PlayersByEntity.Count > 0;
            anyArea = SetsList.Any(s => s.Scope.IsArea);
            areaFlight = SetsList.Any(s => s.Active && s.Rules.CharacterFlight == CharacterFlightMode.BuildingArea);
        }
        var returning = ReturnsWaiting();
        var extBridge = ExternalBridge;
        var extChanged = extBridge is not null && extBridge.ExternalRevision != _seenExternalRevision;
        if (extChanged) _dirty = true;
        if (!anySets && !returning && !extChanged) return;
        if (_dirty || areaFlight || (anyArea && _step % ResolveEverySteps == 0) || _step % (ResolveEverySteps * 4) == 0) Resolve();
        if (returning) CheckReturns();
        List<PlayerState> live;
        lock (Gate) live = PlayersByEntity.Values.ToList();
        ModContext.CurrentMod = null;
        foreach (var s in live)
        {
            try
            {
                if (_step % VitalsEverySteps == 0) Vitals(s);
                NoClipStep(s);
                Flight(s);
                if (s.Effective.Native.HasPredicted) PushNative(s);  // a client that becomes ready gets its glide and flight rules
                SyncClient(s);
                RulesTravel.Step(s.Entity, s.Effective, ref s.TravelSet, ref s.TravelTold);
            }
            catch (Exception e)
            {
                Log(LogLevel.Warn, $"player {s.Entity}: {e.Message}");
            }
        }
    }

    // Works out every player's rules and applies what changed. Kiln.Rules holds what it sets up in other services
    // (invulnerability, refill policies) as Kiln, whichever mod's call led here.
    private static void Resolve()
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            ResolveAll();
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void ResolveAll()
    {
        _dirty = false;
        if (ExternalBridge is { } extBridge) _seenExternalRevision = extBridge.ExternalRevision;
        var list = new List<(EntityId Entity, string Name, WorldPosition? At, uint Handle)>();
        if (Players.Available)
            foreach (var p in Players.All) list.Add((p.Entity, p.Name, p.Position, p.Handle));
        lock (Gate)
            foreach (var c in Characters)
                if (World.Position(c) is { } at) list.Add((c, $"character {c}", at, 0));
        // An entity id goes to the next player who joins. When that happens between two looks here, the one who left
        // was never seen as absent: their rule sets and state would pass to the newcomer. The connection tells them apart.
        foreach (var p in list)
        {
            PlayerState? old;
            lock (Gate) PlayersByEntity.TryGetValue(p.Entity, out old);
            if (old is null) continue;
            if (Replaced(old.Handle, p.Handle)) LeaveCore(old, replaced: true, incomingHandle: p.Handle);
            else if (p.Handle != 0) old.Handle = p.Handle;  // 0 is "not known yet": the same player, now known
        }
        var present = new HashSet<EntityId>();
        var ended = new List<PlayerState>();
        foreach (var p in list)
        {
            present.Add(p.Entity);
            var eff = Combine(p.Entity, p.At, out var managedNative);
            PlayerState s;
            lock (Gate)
            {
                if (!PlayersByEntity.TryGetValue(p.Entity, out s!))
                {
                    // Creative still owns a session lifetime; a paid skill record is told to the player's game
                    if (eff.IsDefault && !Creative.IsOn(p.Entity) && !RulesSkillCost.HasRecord(p.Entity)) continue;
                    PlayersByEntity[p.Entity] = s = new PlayerState(p.Entity) { Handle = p.Handle };
                }
            }
            if (s.Effective.SameAs(eff))
            {
                s.Effective = eff;
                if (s.ManagedNative != managedNative || (ExternalBridge is not null && !s.ManagedSynced))
                {
                    s.ManagedNative = managedNative;
                    PushNative(s);
                }
                continue;
            }
            var before = s.Effective;
            s.Effective = eff;
            s.ManagedNative = managedNative;
            if (eff.KeepBuildsOutsideBases) WantBuildEvents();
            Apply(s, before);
            if (s.Clip is not null) ended.Add(s);
            if (Events.HasSubscribers<PlayerRulesChangedEvent>()) Events.Post(new PlayerRulesChangedEvent(before, eff));
            Log(LogLevel.Info, $"player {p.Name} ({p.Entity}): {eff}" + (eff.Denied.Count > 0 ? $" (rules.json denies {string.Join(", ", eff.Denied)})" : ""));
        }
        List<PlayerState> gone;
        lock (Gate) gone = PlayersByEntity.Values.Where(s => !present.Contains(s.Entity)).ToList();
        foreach (var s in gone) Leave(s);
        // "NoClip ended" goes out last, when every player's rules are applied: a handler may change rules again
        // (which resolves again, from a finished state).
        foreach (var s in ended) FlushNoClipEnded(s);
    }

    /// <summary>Whether a player seen with connection <paramref name="now"/> is another one than the one seen with
    /// <paramref name="was"/> under the same entity id. 0 means the connection is not known (yet): never a reason to
    /// take a player's rules away.</summary>
    internal static bool Replaced(uint was, uint now) => was != 0 && now != 0 && was != now;

    private static void Apply(PlayerState s, EffectiveRules before)
    {
        var eff = s.Effective;
        // NoClip starting and ending: the tracker hears first, then the native hooks. Starting, collision is still on
        // (where the character is now is free); ending inside something, collision stays off while it is moved (Held).
        if (!before.NoClip && eff.NoClip) NoClipEntering(s);
        else if (before.NoClip && !eff.NoClip) NoClipLeaving(s);
        // the native hooks
        PushNative(s);
        // when the player may fast travel (kiln.world.travel, and their game's map)
        RulesTravel.Step(s.Entity, s.Effective, ref s.TravelSet, ref s.TravelTold);
        // invulnerability (Kiln.Combat holds it for Kiln; a landing grace keeps it on)
        SetInvulnerable(s, eff.Invulnerable || s.GraceUntil is not null);
        // water
        if (!Equals(before.Water, eff.Water)) Water(s);
        // falls (Kiln.Combat's fall event)
        RulesFalls.Changed(eff);
        // skill unlock cost (kiln.skills' PointsSpent hook)
        if (before.SkillCost != eff.SkillCost) RulesSkillCost.Set(s.Entity, eff.SkillCost);
        // loot reach and instant pickup (kiln.items' loot pass, and LootCollector)
        if (!Equals(before.LootReach, eff.LootReach) || before.InstantPickup != eff.InstantPickup)
            SetLoot(s.Entity, eff.LootReach, eff.InstantPickup);
    }

    // Only for a player some rule set asked this of: nobody else costs anything in the game's loot pass or in Kiln.
    private static void SetLoot(EntityId player, LootReachRule? reach, bool instant)
    {
        var loose = (float)(reach?.Loose ?? 0);
        Loot.SetPlayer(player, loose, 0, 0, 0, instant);
        LootCollector.Set(player, reach);
    }

    // The server world's hooks get the player's rules, but the glider's only for a game that runs them too (the host's
    // own, or a Kiln client with the rules channel): the glide is predicted, and a server-only change would be corrected
    // on the player's screen every step.
    private static void PushNative(PlayerState s)
    {
        var part = Held(s);
        if (part.HasPredicted && !PredictsRules(ClientOf(s.Entity))) part = part.WithoutPredicted;
        if (!CanPredictFlight(s.Entity)) part = part.WithoutFlight;
        if ((part.Flags & RulesNative.NoClip) != 0 && !CanPredictNoClip(s.Entity)) part = part.WithoutNoClip;
        var steer = (part.Flags & RulesNative.GlideSteer) != 0;
        if (steer && !CanPredictSteer(s.Entity)) part = part.WithoutSteer;
        if (part.HasFallSpeed && !CanPredictFall(s.Entity)) part = part.WithoutFallSpeed;
        if (part.HasAirJumps && !CanPredictAirJumps(s.Entity)) part = part.WithoutAirJumps;
        if (part.HasUpdrafts && !CanPredictUpdrafts(s.Entity)) part = part.WithoutUpdrafts;
        if (part.HasGlideShape && !CanPredictGlideShape(s.Entity)) part = part.WithoutGlideShape;
        if (part.HasGlideTurn && !CanPredictGlideTurn(s.Entity)) part = part.WithoutGlideTurn;
        if (part.HasGlideDive && !CanPredictGlideDive(s.Entity)) part = part.WithoutGlideDive;
        if (part.HasNoLandingRoll && !CanPredictLandingRoll(s.Entity)) part = part.WithoutNoLandingRoll;
        if (steer && s.SteerSaid != ((part.Flags & RulesNative.GlideSteer) != 0))
        {
            s.SteerSaid = (part.Flags & RulesNative.GlideSteer) != 0;
            Log(LogLevel.Info, $"player {s.Entity}: glider steering " + (s.SteerSaid == true
                ? "on (their game steers too)"
                : "held back until their game confirms its steering hook (an older Kiln, or a game build without rules.glide_steer, never does): their glide, GlideBoost included, flies as before"));
        }
        if (ExternalBridge is { } bridge)
        {
            var mask = ClientMaskOf(s);
            if (!s.ManagedSynced || s.ManagedNative != s.ManagedPushed || mask != s.ClientMaskPushed)
            {
                RulesNative.Player? mp = s.ManagedNative.IsDefault ? null : RulesNative.Of(s.ManagedNative);
                bridge.SetManaged(s.Entity.Value, mp, mask);
                s.ManagedPushed = s.ManagedNative;
                s.ClientMaskPushed = mask;
                s.ManagedSynced = true;
            }
            if (part.HasPredicted != s.Native.HasPredicted && s.Effective.Native.HasPredicted)
                Log(LogLevel.Info, $"player {s.Entity}: gliding and flight rules {(part.HasPredicted ? "on (their game runs them too)" : "held back until their game has Kiln's rules channel")}");
            s.Native = part;
            return;
        }
        var t = RulesNative.T;
        if (part == s.Native || t == null) return;
        var p = RulesNative.Of(part);
        t->Set(s.Entity.Value, part.IsDefault ? null : &p);
        if (part.HasPredicted != s.Native.HasPredicted && s.Effective.Native.HasPredicted)
            Log(LogLevel.Info, $"player {s.Entity}: gliding and flight rules {(part.HasPredicted ? "on (their game runs them too)" : "held back until their game has Kiln's rules channel")}");
        s.Native = part;
    }

    private static uint ClientMaskOf(PlayerState s)
    {
        uint m = 0;
        if (PredictsRules(ClientOf(s.Entity))) m |= RulesInternalNative.ClientPredict;
        if (CanPredictFlight(s.Entity)) m |= RulesInternalNative.ClientFlight;
        if (CanPredictNoClip(s.Entity)) m |= RulesInternalNative.ClientNoClip;
        if (CanPredictSteer(s.Entity)) m |= RulesInternalNative.ClientSteer;
        if (CanPredictFall(s.Entity)) m |= RulesInternalNative.ClientFall;
        if (CanPredictAirJumps(s.Entity)) m |= RulesInternalNative.ClientAirJumps;
        if (CanPredictUpdrafts(s.Entity)) m |= RulesInternalNative.ClientUpdrafts;
        if (CanPredictGlideShape(s.Entity)) m |= RulesInternalNative.ClientGlideShape;
        if (CanPredictGlideTurn(s.Entity)) m |= RulesInternalNative.ClientGlideTurn;
        if (CanPredictGlideDive(s.Entity)) m |= RulesInternalNative.ClientGlideDive;
        if (CanPredictLandingRoll(s.Entity)) m |= RulesInternalNative.ClientLandingRoll;
        if (CanPredictLevitate(s.Entity)) m |= RulesInternalNative.ClientLevitate;
        if (CanPredictFlightSpeeds(s.Entity)) m |= RulesInternalNative.ClientFlightSpeeds;
        if (s.Clip is { Restoring: true }) m |= RulesInternalNative.ClientNoClipHold;
        return m;
    }

    // What the hooks get: the player's rules, with NoClip kept on while its character is being moved back into open space.
    private static RulesNativePart Held(PlayerState s)
    {
        var part = s.Effective.Native;
        // Downgrade both the server and the player's prediction together until this connection confirms Levitate. Combine
        // already says Superman for such a player (WithFlightPose); this holds it from the step its connection changes.
        if ((part.Flags & RulesNative.FlightPoseMask) == RulesNative.FlightPoseLevitate && !CanPredictLevitate(s.Entity))
            part = part with { Flags = part.Flags & ~RulesNative.FlightPoseMask };
        // The same for the flight's vertical speeds (since 0.2.0-dev.33.23): an older game would climb at 8 m/s in its
        // prediction while the server's character climbs at the rule's speed, and be corrected every step. Combine already
        // says 8 and 2.5 for such a player (WithFlightSpeeds); this holds them from the step its connection changes.
        if (part.HasFlightSpeeds && !CanPredictFlightSpeeds(s.Entity)) part = part.WithoutFlightSpeeds;
        return s.Clip is { Restoring: true } ? part with { Flags = part.Flags | RulesNative.NoClip } : part;
    }

    private static bool PredictsRules(RulesClient c) => c is RulesClient.Host or RulesClient.Kiln or RulesClient.Simulated;

    internal static bool CanPredictFlight(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.FlightReady(Network.PeerOf(player));

    // The flight key changes when the player's game predicts a take-off: only for a game that flies and confirmed the
    // hooks read the flight key (kiln:rules message 2, since 0.2.0-dev.32.37). Another game takes off by jumping.
    internal static bool CanPredictFlightKey(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated
        ? (RulesNative.Hooks & RulesNative.HookFlightKey) != 0
        : CanPredictFlight(player) && Network.Available && RulesNet.FlightKeyReady(Network.PeerOf(player));

    // Glider steering changes the glide the player's game predicts: on a dedicated server only for a game that confirmed
    // its steering hook (kiln:rules message 2). A hosting game is both worlds in one process with the same hooks.
    internal static bool CanPredictSteer(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.SteerReady(Network.PeerOf(player));

    // FallSpeed changes the fall the player's game predicts: on a dedicated server only for a game that confirmed its
    // fall-speed hook (kiln:rules message 2, since 0.2.0-dev.32.12). A game without it would fall at the game's speed in
    // its prediction while the server's character does not, and be corrected every step.
    internal static bool CanPredictFall(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.FallReady(Network.PeerOf(player));

    // AirJumps and AirJumpSpeed change the jump the player's game predicts, the same way as the fall speed: on a dedicated
    // server only for a game that confirmed the jump's hooks (kiln:rules message 2's features word, since 1.0).
    internal static bool CanPredictAirJumps(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.AirJumpsReady(Network.PeerOf(player));

    // the glide boost's shape, the same way as the jumps in the air
    internal static bool CanPredictGlideShape(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.GlideShapeReady(Network.PeerOf(player));

    // the glider's turn factors and held dive, each by its own hook, the same way
    internal static bool CanPredictGlideTurn(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.GlideTurnReady(Network.PeerOf(player));
    internal static bool CanPredictGlideDive(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.GlideDiveReady(Network.PeerOf(player));
    // UpdraftsPerFlight, the same way as the jumps in the air
    internal static bool CanPredictUpdrafts(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.UpdraftsReady(Network.PeerOf(player));

    // NoLandingRoll, the same way
    internal static bool CanPredictLandingRoll(EntityId player) => ClientOf(player) is RulesClient.Host or RulesClient.Simulated ||
        Network.Available && RulesNet.LandingRollReady(Network.PeerOf(player));

    // NoClip moves the character in the player's game too: on a dedicated server only for a game that flies (the flight
    // capability) and confirmed its collision hook (kiln:rules message 2). A game without it would collide in its
    // prediction while the server's character does not, and be corrected every step.
    internal static bool CanPredictNoClip(EntityId player) => CanPredictFlight(player) &&
        (ClientOf(player) is RulesClient.Host or RulesClient.Simulated || Network.Available && RulesNet.NoClipReady(Network.PeerOf(player)));

    private static void Leave(PlayerState s) => LeaveCore(s, replaced: false, incomingHandle: 0);

    private static void LeaveCore(PlayerState s, bool replaced, uint incomingHandle = 0)
    {
        lock (Gate) PlayersByEntity.Remove(s.Entity);
        List<RuleSet> theirs;
        lock (Gate) theirs = SetsList.Where(r => r.Scope.Player == s.Entity).ToList();
        // Ending a rule set resolves at once, and here that would make a state for whoever has this entity id now and
        // apply their rules, which the lines below would then clear again. The sets end quietly; the caller resolves.
        _retiring++;
        try
        {
            foreach (var r in theirs) r.Dispose();
        }
        finally
        {
            _retiring--;
        }
        Creative.Forget(s.Entity);
        UnlimitedFlight.Forget(s.Entity);
        s.Clip = null;
        if (ExternalBridge is { } bridge) bridge.ClearEntitySession(s.Entity.Value, keepGate: replaced, incomingHandle: incomingHandle);
        else if (RulesNative.T is var t && t != null) t->Set(s.Entity.Value, null);
        lock (Gate) Spent.Remove(s.Entity);
        RulesTravel.Forget(s.Entity, ref s.TravelSet, ref s.TravelTold);
        foreach (var k in s.Water) k.Dispose();
        s.Water.Clear();
        SetInvulnerable(s, false);
        RulesSkillCost.Set(s.Entity, 1);
        if (s.Effective.LootReach is not null || s.Effective.InstantPickup) SetLoot(s.Entity, null, false);
        Log(LogLevel.Info, $"player {s.Entity} left: their rules ended");
    }

    private static void SetInvulnerable(PlayerState s, bool on)
    {
        if (on == s.KilnInvulnerable || !Combat.Available) return;
        try
        {
            Combat.SetInvulnerable(s.Entity, on);
            s.KilnInvulnerable = on;
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"invulnerability of {s.Entity}: {e.Message}");
        }
    }

    // ---------------------------------------------------------------------------------------- client -------

    private static void SyncClient(PlayerState s)
    {
        // since 0.2.0-dev.32.17: the id of the player's protected teleport, which their game reports its landing for
        var part = Held(s) with { SkillDiscount = RulesSkillCost.Discount(s.Entity), Landing = ProtectedTrips.IdOf(s.Entity) };
        if (!CanPredictFlight(s.Entity)) part = part.WithoutFlight;
        if ((part.Flags & RulesNative.NoClip) != 0 && !CanPredictNoClip(s.Entity)) part = part.WithoutNoClip;
        if ((part.Flags & RulesNative.GlideSteer) != 0 && !CanPredictSteer(s.Entity)) part = part.WithoutSteer;
        if (part.HasFallSpeed && !CanPredictFall(s.Entity)) part = part.WithoutFallSpeed;
        if (part.HasAirJumps && !CanPredictAirJumps(s.Entity)) part = part.WithoutAirJumps;
        if (part.HasUpdrafts && !CanPredictUpdrafts(s.Entity)) part = part.WithoutUpdrafts;
        if (part.HasGlideShape && !CanPredictGlideShape(s.Entity)) part = part.WithoutGlideShape;
        if (part.HasGlideTurn && !CanPredictGlideTurn(s.Entity)) part = part.WithoutGlideTurn;
        if (part.HasGlideDive && !CanPredictGlideDive(s.Entity)) part = part.WithoutGlideDive;
        if (part.HasNoLandingRoll && !CanPredictLandingRoll(s.Entity)) part = part.WithoutNoLandingRoll;
        if (s.ClientSent && part == s.Client) return;
        bool host;
        try
        {
            host = Client.IsHosting && Client.LocalPlayer == s.Entity;
        }
        catch (Exception)
        {
            host = false;
        }
        if (host)
        {
            // the host's own skill screen needs no copy of the skill cost: its player is the server world's, whose
            // factor and record kiln.skills counts on the screen too (cost_client ignores that player)
            RulesNet.SetLocal(part);
        }
        else if (!RulesNet.Send(s.Entity, part))
        {
            return;  // no Kiln client with the channel (yet): try again next step
        }
        s.Client = part;
        s.ClientSent = true;
    }

    // ---------------------------------------------------------------------------------------- vitals -------

    private static void Vitals(PlayerState s)
    {
        var e = s.Effective;
        if (e.MinHealth <= 0 && e.MinStamina <= 0 && e.MinMana <= 0) return;
        if (!Abilities.Available) return;
        if (e.MinHealth > 0 && !(Combat.Available && Combat.GetHealth(s.Entity) is { Dead: true }))
            TopUp(s.Entity, AbilityResource.Health, e.MinHealth);
        if (e.MinStamina > 0) TopUp(s.Entity, AbilityResource.Stamina, e.MinStamina);
        if (e.MinMana > 0) TopUp(s.Entity, AbilityResource.Mana, e.MinMana);
    }

    private static void TopUp(EntityId entity, AbilityResource r, double floor)
    {
        if (Abilities.Attributes.Get(entity, r) is not { } cur || Abilities.Attributes.Max(entity, r) is not { } max || max <= 0) return;
        var want = (int)Math.Ceiling(max * Math.Clamp(floor, 0, 1));
        if (cur < want) Abilities.Attributes.Add(entity, r, want - cur);
    }

    // ---------------------------------------------------------------------------------------- water --------

    private static void Water(PlayerState s)
    {
        foreach (var k in s.Water) k.Dispose();
        s.Water.Clear();
        if (s.Effective.Water is not { } w || !Items.Fuel.Available) return;
        var policy = w.KeepsFull ? FuelRefill.Full : FuelRefill.ChargesPerSecond(w.ChargesPerSecond);
        var items = new List<ItemId>();
        foreach (var name in w.Items ?? Array.Empty<string>())
        {
            if (Items.Lookup(name) is { } info) items.Add(info.Id);
            else Log(LogLevel.Warn, $"water rule: no item '{name}'");
        }
        try
        {
            if (w.Items is not { Count: > 0 }) s.Water.Add(Items.Fuel.Refill(s.Entity, policy));
            else foreach (var id in items.Distinct()) s.Water.Add(Items.Fuel.Refill(s.Entity, policy, id));
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warn, $"water rule for {s.Entity}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------------------------------- NoClip -------

    // Each player's NoClip is a NoClipTrack (NoClipTrack.cs has the rules of it): it hears when the rules start and stop
    // carrying NoClip (Apply), steps once a tick here, and tells what to do: use up the requests after a death or a
    // teleport, tell the hooks once the character is back in open space, report that it ended.
    private sealed class TrackWorld(EntityId entity) : INoClipWorld
    {
        public WorldPosition? Position => World.Position(entity);
        public NoClipSpace Space(WorldPosition at) => NoClipMath.Space(at, ReadVoxel);
        public ulong Cells(WorldPosition at) => NoClipMath.Cells(at, ReadVoxel);
        public NoClipSpace Torso(WorldPosition at) => NoClipMath.Torso(at, ReadVoxel);
        public byte? Teleports => World.ReadBytes(entity, "TeleportCount") is { Length: > 0 } b ? b[0] : null;
        public bool Dead => Combat.Available && Combat.GetHealth(entity) is { Dead: true };
        public bool InWorld(WorldPosition at) => RulesRuntime.InWorld(at);
        public Task<TeleportResult> Teleport(WorldPosition to) => Kiln.Teleport.To(entity, to, new TeleportOptions { FindGround = false });
        public DateTime Now => DateTime.UtcNow;
    }

    private static void NoClipEntering(PlayerState s)
    {
        (s.Clip ??= new NoClipTrack(new TrackWorld(s.Entity))).Entering();
        if (!s.ClipGrace) return;
        // the landing grace of an earlier move back: NoClip never lands, so it would last its whole minute
        s.ClipGrace = false;
        s.GraceUntil = null;
        SetInvulnerable(s, s.Effective.Invulnerable);
    }

    private static void NoClipStep(PlayerState s)
    {
        if (s.Clip is not { } clip) return;
        var r = clip.Step();
        if (r.Problem is { } why) Log(LogLevel.Warn, $"player {s.Entity}: NoClip ended inside something; {why}");
        if (r.Trip is { } trip)
        {
            // the requests are used up, and resolving reaches the tracker's Leaving
            var spent = SpendNoClip(s.Entity, r.Before, trip, log: false);
            Resolve();
            if (spent || !clip.On) Log(LogLevel.Info, $"player {s.Entity}: NoClip ends ({trip})");
            if (clip.On) clip.ClearTrip();
        }
        if (r.Released || r.Held) PushNative(s);  // collision is back, or off again, from the next step
        if ((clip.On || clip.Restoring) && clip.LastFree is { } free) NoteReturn(s, free);
        FlushNoClipEnded(s);
    }

    // The rules stopped carrying NoClip. When a death or a teleport did it and the step had not seen it yet (an area the
    // teleport left is resolved first), the requests are used up here.
    private static void NoClipLeaving(PlayerState s)
    {
        if (s.Clip is not { } clip) return;
        if (clip.Leaving(out var before) is { } reason) SpendNoClip(s.Entity, before, reason, log: true);
    }

    // A death or a teleport uses up the request of every rule set that asks for NoClip where the character was before
    // (a teleport out of an area must use up that area's request too) or is now.
    private static bool SpendNoClip(EntityId player, WorldPosition? before, NoClipEnd reason, bool log = true)
    {
        var now = World.Position(player);
        var spentAny = false;
        lock (Gate)
        {
            if (!Spent.TryGetValue(player, out var spent)) Spent[player] = spent = new();
            foreach (var set in SetsList)
                if (set.Active && set.Rules.NoClip == true && (set.Scope.Covers(player, before) || set.Scope.Covers(player, now)))
                    spentAny |= spent.Add((set.Id, set.Version));
        }
        if (log) Log(LogLevel.Info, $"player {player}: NoClip ends ({reason})");
        Dirty();
        return spentAny;
    }

    // Reports what the tracker finished, after the player's rules and hooks are in their new state.
    private static void FlushNoClipEnded(PlayerState s)
    {
        if (s.Clip is not { } clip) return;
        while (clip.TakeEnded(out var reason, out var restoredTo))
        {
            if (restoredTo is not null && !s.Effective.NoClip)
            {
                // it may be in the air there: Flight() keeps it safe until it stands (as after a carried flight)
                s.GraceUntil = DateTime.UtcNow.AddSeconds(LandingGraceSeconds);
                s.GroundedChecks = 0;
                s.ClipGrace = true;
            }
            // seen ending in the world (in open space, or put back there): nothing to restore at a later join
            if (s.ReturnKey is { } key && Returns.Forget(key)) Log(LogLevel.Info, $"player {s.Entity}: NoClip's return entry dropped ({reason})");
            Kiln.NoClip.Ended(s.Entity, reason, restoredTo);
        }
    }

    // ---- NoClip across a leave (NoClipReturns.cs): the last free position of every player in NoClip is kept in the
    // world's data by their character; a player who left (or whose world closed) in NoClip and comes back inside
    // something is held without collision and moved there, as a switch-off inside something is.

    private const string ReturnBookKey = "noclip-returns";

    private static readonly NoClipReturnStore ReturnStore = new(
        () => Capabilities.Is("kiln.saves"),      // no world data here: memory for the server's lifetime
        () => Saves.WorldDataReady,               // a hosted world before its load: decide nothing
        () => Saves.WorldId,
        () => RunAsData(() => WorldData.Get<NoClipReturnBook>(ReturnBookKey)));
    private static readonly NoClipReturns Returns = new(ReturnStore);
    private static ModContext? _dataOwner;

    // The book is Kiln.Rules' own data in the world's sidecar, whichever mod's call led here.
    private static ModContext DataOwner => _dataOwner ??= HostAccess.CreateContext(
        new ModInfo("kiln-rules", "Kiln rules", "1.0.0", Path.Combine(KilnDir(), "host")), 0, Path.Combine(KilnDir(), "data", "kiln-rules"));

    private static string KilnDir()
    {
        var host = Path.GetDirectoryName(typeof(RulesRuntime).Assembly.Location) ?? ".";
        return Path.GetDirectoryName(host) ?? host;
    }

    private static T RunAsData<T>(Func<T> f)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(DataOwner);
        try
        {
            return f();
        }
        finally
        {
            outer.Restore();
        }
    }

    private static bool ReturnsWaiting()
    {
        try
        {
            return Returns.Any;
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"NoClip's return book: {e.Message}");
            return false;
        }
    }

    /// <summary>The player's stable key (their character, else their Steam id; NoClipReturns.KeyOf), or null while it is
    /// not known (the character comes with the join) or cannot be told apart. Creative's kept choices use it; a lab
    /// character's key lasts one session only, so it answers null for one.</summary>
    internal static string? PlayerKeyOf(EntityId e) =>
        KeyProbe is { } probe ? probe(e) : ReturnKeyOf(e, out _) is { } key && !key.StartsWith("lab-character/", StringComparison.Ordinal) ? key : null;

    /// <summary>Tests: replaces <see cref="PlayerKeyOf"/>.</summary>
    internal static Func<EntityId, string?>? KeyProbe;

    // A player's key, or null with `wait` when their character is not known yet (a player still joining).
    private static string? ReturnKeyOf(EntityId e, out bool wait)
    {
        wait = false;
        bool simulated;
        lock (Gate) simulated = Characters.Contains(e);
        if (simulated) return NoClipReturns.KeyOf(default, 0, e);
        CharacterKey character = default;
        ulong steam = 0;
        try
        {
            if (Capabilities.Is("kiln.saves")) character = CharacterData.KeyOf(e);
        }
        catch (Exception)
        {
            // no character store: the Steam id below
        }
        try
        {
            steam = Players.Available ? Players.Find(e)?.SteamId ?? 0 : 0;
        }
        catch (Exception)
        {
        }
        if (character.IsNone && Capabilities.Is("kiln.saves"))
        {
            wait = true;  // the character comes with the join: the key must be the one the book was written with
            return null;
        }
        return NoClipReturns.KeyOf(character, steam, EntityId.None);
    }

    private static void NoteReturn(PlayerState s, WorldPosition free)
    {
        try
        {
            s.ReturnKey ??= ReturnKeyOf(s.Entity, out _);
            if (s.ReturnKey is not { } key) return;
            var name = Players.Available ? Players.Find(s.Entity)?.Name ?? "" : "";
            Returns.Note(key, free, name, DateTime.UtcNow);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"player {s.Entity}: NoClip's return entry: {e.Message}");
        }
    }

    // Every player in the world now who has not been looked up this session: one who left in NoClip and is back.
    private static void CheckReturns()
    {
        var here = new List<(EntityId Entity, uint Handle)>();
        try
        {
            if (Players.Available)
                foreach (var p in Players.All)
                    if (p.InGame) here.Add((p.Entity, p.Handle));
        }
        catch (Exception)
        {
            // no kiln.players
        }
        lock (Gate)
            foreach (var c in Characters)
                here.Add((c, 0));
        foreach (var (e, handle) in here)
        {
            PlayerState? s;
            lock (Gate) PlayersByEntity.TryGetValue(e, out s);
            if (s is { ReturnChecked: true }) continue;
            if (s is { Clip: { On: true } or { Restoring: true } })
            {
                s.ReturnChecked = true;  // in NoClip in this session already: its entry is its live one
                continue;
            }
            try
            {
                var wait = false;
                var key = s?.ReturnKey ?? ReturnKeyOf(e, out wait);
                if (key is null)
                {
                    if (!wait && s is not null) s.ReturnChecked = true;
                    continue;
                }
                if (Returns.Of(key) is not { } entry)
                {
                    if (s is not null)
                    {
                        s.ReturnKey = key;
                        s.ReturnChecked = true;
                    }
                    continue;
                }
                if (s is null)
                    lock (Gate)
                        if (!PlayersByEntity.TryGetValue(e, out s))
                            PlayersByEntity[e] = s = new PlayerState(e) { Handle = handle };
                s.ReturnKey = key;
                s.Clip ??= new NoClipTrack(new TrackWorld(e));
                switch (s.Clip.Rejoined(entry.Position))
                {
                    case NoClipRejoin.Waiting:
                        break;  // the cells at the character are not loaded yet
                    case NoClipRejoin.Free:
                        s.ReturnChecked = true;
                        Returns.Forget(key);
                        Log(LogLevel.Info, $"player {e}: left in NoClip and came back in open space; nothing to restore");
                        Kiln.NoClip.Ended(e, NoClipEnd.Left, null);
                        break;
                    case NoClipRejoin.Held:
                        s.ReturnChecked = true;
                        Log(LogLevel.Info, $"player {e}: left in NoClip and came back inside something; collision waits while the character " +
                                           $"is moved to its last free position {entry.Position} (NoClip's return entry of {entry.At:u})");
                        PushNative(s);
                        break;
                }
            }
            catch (Exception ex)
            {
                if (s is not null) s.ReturnChecked = true;
                Log(LogLevel.Warn, $"player {e}: NoClip's return: {ex.Message}");
            }
        }
    }

    private static Voxel? ReadVoxel(WorldPosition p)
    {
        try
        {
            return Build.Available && Build.TryRead(Build.BoxAround(p, 0.01, 0.01, 0.01), out var cells) && cells.Length > 0 ? cells[0] : null;
        }
        catch (Exception)
        {
            return null;  // not loaded
        }
    }

    /// <summary>NoClip for <paramref name="player"/> as the runtime holds it: the last free position and whether the
    /// character is being moved back to it.</summary>
    internal static (WorldPosition? LastFree, bool Restoring) NoClipOf(EntityId player)
    {
        lock (Gate)
            return PlayersByEntity.TryGetValue(player, out var s) && s.Clip is { } clip ? (clip.LastFree, clip.Restoring) : (null, false);
    }

    // ---------------------------------------------------------------------------------------- flight -------

    // The game's building fly mode puts the player's input into a spark entity (PlayerState.buildingSparkEntityId) and
    // leaves the character sitting where it was (docs/re/rules.md 1). With FlightCarriesBody the character is brought to
    // where the flight ends: on the ground below the spark's last position, invulnerable until it stands there. It is not
    // moved during the flight: a Teleport component on the player makes the game end its fly mode (the program reads it).
    private const int PlayerStateSpark = 0x50;

    private static uint SparkOf(EntityId player) =>
        World.ReadBytes(player, "PlayerState") is { Length: >= PlayerStateSpark + 4 } b ? BitConverter.ToUInt32(b, PlayerStateSpark) : 0;

    private static void Flight(PlayerState s)
    {
        var carry = s.Effective.FlyAnywhere && s.Effective.FlightCarriesBody;
        if (!carry && !s.Carried && s.GraceUntil is null) return;
        var spark = SparkOf(s.Entity);
        if (spark != 0)
        {
            s.Spark = spark;
            if (World.Position(new EntityId(spark)) is { } at && InWorld(at)) s.SparkAt = at;
            if (carry) s.Carried = true;
        }
        else if (s.Spark != 0)
        {
            // the flight ended (the player left it, a hit, or the rules no longer allow it outside a base)
            s.Spark = 0;
            if (s.Carried && s.SparkAt is { } last && World.Position(s.Entity) is { } body && Dist(body, last) > 2.5)
            {
                // the game's ground search looks near the target only: start it on the ground the voxels show below
                var target = GroundBelow(last) is { } g ? g with { Y = g.Y + 1.0 } : last;
                if (!InWorld(target))
                {
                    // never a position the game cannot hold (a fixed-point overflow freezes its line-of-sight rays)
                    Log(LogLevel.Warn, $"player {s.Entity}: the flight ended at {last}, outside the world; the character stays at {body}");
                }
                else
                {
                    s.Teleporting = Teleport.To(s.Entity, target, new TeleportOptions { FindGround = true });
                    s.GraceUntil = DateTime.UtcNow.AddSeconds(LandingGraceSeconds);
                    s.GroundedChecks = 0;
                    Log(LogLevel.Info, $"player {s.Entity}: the flight ended at {last}; brought there from {body}");
                }
            }
            s.Carried = false;
            s.SparkAt = null;
        }
        if (s.GraceUntil is { })
        {
            var grounded = s.Teleporting is not { IsCompleted: false } && PlayerStates.Is(s.Entity, PlayerStateId.Grounded);
            s.GroundedChecks = grounded ? s.GroundedChecks + 1 : 0;
            if (s.GroundedChecks >= 12 || DateTime.UtcNow >= s.GraceUntil)
            {
                s.GraceUntil = null;
                s.ClipGrace = false;
                SetInvulnerable(s, s.Effective.Invulnerable);
            }
            else
            {
                SetInvulnerable(s, true);
            }
        }
    }

    // The world is 10240 x 2560 x 10240 m from (0, 0, 0) (docs/re/map.md); positions are 32.32 fixed point, so a value
    // far outside (or NaN) wraps or saturates in the game. A margin allows the edges and the voxels below 0.
    private const double WorldSize = 10240, WorldHeight = 2560, WorldMargin = 512;

    /// <summary>Whether <paramref name="p"/> is a position Kiln may move a character to: finite and in the world (with a
    /// margin).</summary>
    internal static bool InWorld(WorldPosition p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z) &&
        p.X >= -WorldMargin && p.X <= WorldSize + WorldMargin && p.Z >= -WorldMargin && p.Z <= WorldSize + WorldMargin &&
        p.Y >= -WorldMargin && p.Y <= WorldHeight + WorldMargin;

    /// <summary>The top of the highest solid cell below <paramref name="p"/>, within 256 m (the voxels the server has
    /// loaded there; the flight's spark keeps them loaded), or null.</summary>
    internal static WorldPosition? GroundBelow(WorldPosition p, double depth = 256)
    {
        if (!Build.Available) return null;
        try
        {
            var box = Build.BoxAround(p with { Y = p.Y - depth / 2 }, 0.1, depth / 2, 0.1);
            if (!Build.TryRead(box, out var cells) || cells.Length == 0) return null;
            var layer = Math.Max(1, box.SizeX * box.SizeZ);
            var top = Build.CellOf(p).Y;
            for (var i = cells.Length - 1; i >= 0; i--)
            {
                var y = box.Y + i / layer;
                if (y > top || cells[i].IsAir) continue;
                var ground = p with { Y = Build.CornerOf(new CellPos(box.X, y, box.Z)).Y + (Build.Grid?.CellSize ?? 0.5) };
                return InWorld(ground) ? ground : null;
            }
        }
        catch (Exception)
        {
            // not loaded: the game's ground search alone
        }
        return null;
    }

    private static double Dist(WorldPosition a, WorldPosition b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

    // ---------------------------------------------------------------------------------------- builds -------

    // The game saves terrain and blocks only inside bases: what a player with KeepBuildsOutsideBases places outside
    // them joins Kiln.Build's kept regions.
    private static void OnBuild(BuildEvent e)
    {
        if (!e.IsPlacement || e.Outcome != BuildOutcome.Done) return;
        PlayerState? s;
        lock (Gate) PlayersByEntity.TryGetValue(e.Player, out s);
        if (s is null || !s.Effective.KeepBuildsOutsideBases || !Build.Available) return;
        if (_step - _basesStep > 250 || _basesStep == 0)
        {
            try
            {
                _bases = Build.Bases;
                _basesStep = _step;
            }
            catch (Exception)
            {
                _bases = Array.Empty<PlayerBase>();
            }
        }
        var p = e.Position;
        foreach (var b in _bases)
            if (Math.Abs(p.X - b.Center.X) <= b.Half.X && Math.Abs(p.Y - b.Center.Y) <= b.Half.Y && Math.Abs(p.Z - b.Center.Z) <= b.Half.Z)
                return;
        try
        {
            Build.Keep(Build.BoxAround(p, 4, 4, 4));
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warn, $"keeping a build at {p}: {ex.Message}");
        }
    }
}
