// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

/// <summary>
/// Per-player rules: what the game lets a player do (fly, build where, at what cost, how fast they mine) and what they
/// never run out of (health, stamina, mana, water). Mods apply rule sets to a scope (a player, everyone, an area) for a
/// while or until they say stop; Kiln combines every rule set that applies to a player (see <see cref="PlayerRules"/>)
/// and applies the result where the game decides each thing.
/// </summary>
/// <remarks>
/// Server side (a dedicated server, or a game client hosting a world); tick thread. A rule set belongs to the mod that
/// applied it and ends when that mod unloads; one for a single player also ends when the player leaves. Flight and
/// placement need Kiln in the player's game: <see cref="ClientOf"/> says whether it has it. Rules are session state:
/// nothing is saved, so a restart starts from the game's rules.
/// </remarks>
[ServerOnly]
public static unsafe class Rules
{
    /// <summary>The network channel a player's game applies its rules from (flight and the build cursor).</summary>
    public const string ChannelName = "kiln:rules";

    /// <summary>True when the native kiln.rules service is loaded (its hooks may still be off: see <see cref="Status"/>).</summary>
    public static bool Available => RulesNative.T != null;

    /// <summary>The capability of the tool radius rules (<see cref="PlayerRules.DigRadius"/>, <see cref="PlayerRules.RakeRadius"/>,
    /// <see cref="PlayerRules.OvergrowthRadius"/>, <see cref="PlayerRules.DecayRadius"/>): kiln.rules' link on the game's
    /// terraforming. Since 0.2.0-dev.32.16.</summary>
    public const string ToolRadiusCapability = "rules.tool_radius";

    /// <summary>The capability of <see cref="PlayerRules.MineAnyMaterial"/>: inside kiln.rules' terrain damage hook (with
    /// <see cref="PlayerRules.DigDamage"/>'s). Since 0.2.0-dev.32.16.</summary>
    public const string MineAnyMaterialCapability = "rules.mine_any";

    /// <summary>True when this build scales the radius of a player's terraforming (the capability
    /// <see cref="ToolRadiusCapability"/>). Without it, a rule set's tool radii are denied (<c>toolRadiusUnavailable</c> in
    /// <see cref="EffectiveRules.Denied"/>) and the game's radii stand. Since 0.2.0-dev.32.16.</summary>
    public static bool ToolRadiusAvailable => Capabilities.Is(ToolRadiusCapability);

    /// <summary>True when this build can let a player's tools break any material (the capability
    /// <see cref="MineAnyMaterialCapability"/>). Without it, <see cref="PlayerRules.MineAnyMaterial"/> is denied
    /// (<c>mineAnyMaterialUnavailable</c>). Since 0.2.0-dev.32.16.</summary>
    public static bool MineAnyMaterialAvailable => Capabilities.Is(MineAnyMaterialCapability);

    /// <summary>Applies <paramref name="rules"/> to <paramref name="scope"/> until the returned handle is disposed, the
    /// calling mod unloads, <paramref name="duration"/> runs out, or (for a single player) the player leaves. A late call
    /// (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it; a boot-time author's
    /// code after its OnBoot) applies nothing and answers a set that has already ended (<see cref="RuleSet.Active"/> false;
    /// its <see cref="RuleSet.Owner"/> the gone mod's id, or empty when its thread names no mod). Code Kiln runs for the mod
    /// as it unloads gets the checks (the tick thread, the values) and their throws, then applies nothing the same way
    /// (since 1.0).</summary>
    /// <exception cref="ArgumentException">A value is out of range (named in the message).</exception>
    [TickThreadOnly]
    public static RuleSet Apply(RuleScope scope, PlayerRules rules, TimeSpan? duration = null, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(rules);
        // before the tick check: a late call never throws from its thread, timer or await. The retired instance's own call
        // (Kiln running its code as it unloads) goes on to 0.2.0-dev.33.23's checks below, each throwing as there, and then
        // applies nothing, logged once (R6, For R6 B17, rule (b): 33.23 applied a set that nothing removed)
        if (!ModContext.TryCallerOrRetired("Rules.Apply", out var mod)) return RuleSet.Late(scope, rules, mod, label);
        return Apply(scope, rules, duration, label, null, mod);
    }

    // Kiln's own callers name the set's owner: Creative, NoClip and Unlimited Flight null (Kiln's set, whoever asked: it
    // outlives the mod or tool that turned it on), a protected teleport the mod that asked for it. `made` gets the rule set
    // before it is registered and resolved: resolving runs other code, and a caller that must take back exactly its own set
    // when that throws has no return value to take it from.
    internal static RuleSet Apply(RuleScope scope, PlayerRules rules, TimeSpan? duration, string? label, Action<RuleSet>? made,
        ModContext? mod)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(rules);
        Game.AssertTickThread();
        var problems = rules.Problems();
        if (problems.Count > 0) throw new ArgumentException(string.Join("; ", problems), nameof(rules));
        // the retired instance (its own Apply, or a protected teleport it asked for), after the checks (R6, rule (b))
        if (mod is { Alive: false } && ModContext.LateCall("Rules.Apply", mod)) return RuleSet.Late(scope, rules, mod, label);
        RulesRuntime.Start();
        foreach (var warning in rules.Warnings()) RulesRuntime.Log(LogLevel.Warn, warning);
        var set = new RuleSet(scope, rules, mod?.Info.Id ?? "kiln", label, duration is { } d ? DateTime.UtcNow + d : null);
        made?.Invoke(set);
        RulesRuntime.Add(set, mod);
        return set;
    }

    /// <summary>Applies <paramref name="rules"/> to one player (<see cref="RuleScope.ForPlayer"/>). A late call (code of a mod
    /// that already unloaded: its own thread, a timer or an await that resumed after it) applies nothing and answers a set that
    /// has already ended.</summary>
    [TickThreadOnly]
    public static RuleSet Apply(EntityId player, PlayerRules rules, TimeSpan? duration = null, string? label = null) =>
        Apply(RuleScope.ForPlayer(player), rules, duration, label);

    /// <summary>A player's rules as they stand now (every rule set that applies, combined, the server's limits held).</summary>
    [TickThreadOnly]
    public static EffectiveRules Of(EntityId player)
    {
        Game.AssertTickThread();
        return RulesRuntime.Effective(player);
    }

    /// <summary>Every active rule set, in the order they were applied.</summary>
    public static IReadOnlyList<RuleSet> Active => RulesRuntime.Sets();

    /// <summary>
    /// A named set of rules: <c>&lt;configDir&gt;/rules/&lt;name&gt;.json</c> on this server first, then one a mod
    /// defined (<see cref="DefinePreset"/>), then Kiln's own (<c>creative</c>). Null when there is none.
    /// </summary>
    /// <exception cref="JsonException">The file is not valid rules (the message names the member).</exception>
    public static PlayerRules? Preset(string name) => RulesPresets.Get(name);

    /// <summary>Names of every preset: the server's files, the mods', Kiln's.</summary>
    public static IReadOnlyList<string> Presets => RulesPresets.Names();

    /// <summary>Defines a preset for as long as the calling mod is loaded (a server file of the same name wins). A late call
    /// (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) defines nothing and returns a handle that
    /// holds nothing (since 1.0).</summary>
    public static IDisposable DefinePreset(string name, PlayerRules rules) =>
        ModContext.TryCallerOrRetired("Rules.DefinePreset", out var mod) ? RulesPresets.Define(name, rules, mod) : RulesPresets.NothingDefined;

    /// <summary>The server's limits on everyone's rules (<c>&lt;configDir&gt;/rules.json</c>; edits apply within a second), from the first
    /// read, before any rule set (since 0.2.0-dev.33.24; before, the defaults until a rule set, NoClip or Unlimited Flight ran). Any
    /// thread: on the tick thread the first read registers the file; elsewhere, until then, it is read as it is now.</summary>
    public static RulesPolicy Policy => RulesRuntime.Policy;

    /// <summary>Treats a player character that is not a joined player (a <c>1_Player</c> a lab test spawned) as a player:
    /// rule sets for it apply as they would to a player (vitals, water, flight, the native hooks). For tests without a
    /// client; never needed for real players. Up to 16 at once for the native hooks.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [TickThreadOnly]
    public static void Simulate(EntityId character, bool on = true)
    {
        Game.AssertTickThread();
        RulesRuntime.TrackCharacter(character, on);
    }

    /// <summary>Whether a player's game applies the client-side half of the rules (flight, the build cursor).</summary>
    public static RulesClient ClientOf(EntityId player) => RulesRuntime.ClientOf(player);

    /// <summary>The native hooks' state and counters (null when kiln.rules is not loaded).</summary>
    public static RulesStatus? Status()
    {
        var t = RulesNative.T;
        if (t == null) return null;
        RulesNative.Status s = default;
        s.Size = (uint)sizeof(RulesNative.Status);
        if (t->GetStatus(&s) != 0) return null;
        var turn = (s.Hooks2 & RulesNative.Hook2GlideTurn) != 0;
        var dive = (s.Hooks2 & RulesNative.Hook2GlideDive) != 0;
        static string State(bool available) => available ? "available" : "unavailable";
        return new RulesStatus((s.Hooks & RulesNative.HookFly) != 0, (s.Hooks & RulesNative.HookCursor) != 0,
            (s.Hooks & RulesNative.HookCosts) != 0, (s.Hooks & RulesNative.HookDig) != 0, (int)s.Players, s.FlyAllowed,
            s.CursorCleared, s.CostsScaled, s.RefundsScaled, s.DigsScaled, s.Faults,
            RulesNative.Text(s.Detail, 160) + "; " + RulesCaps.ViewRangesDetail(s.Hooks) +
            $", glider turn {State(turn)}, held dive {State(dive)}")
        {
            BuildingZone = (s.Hooks & RulesNative.HookZone) != 0, ShroudTimer = (s.Hooks & RulesNative.HookShroud) != 0,
            Gliding = (s.Hooks & RulesNative.HookGlide) != 0, ZoneForced = s.ZoneForced, ShroudHeld = s.ShroudHeld,
            GlideChanged = s.GlideChanged, FreeCrafting = (s.Hooks & RulesNative.HookCraft) != 0,
            KeptConsumables = (s.Hooks & RulesNative.HookConsume) != 0, KeptFoodAndPotions = (s.Hooks & RulesNative.HookConsumeBuff) != 0,
            CharacterFlight = (s.Hooks & RulesNative.HookFlight) != 0,
            FlightPose = (s.Hooks & RulesNative.HookFlightPose) != 0, FlightRangedWeapons = (s.Hooks & RulesNative.HookFlightRanged) != 0,
            GlideSteer = (s.Hooks & RulesNative.HookGlideSteer) != 0, GlideSteered = s.GlideSteered,
            NoClip = (s.Hooks & RulesNative.HookNoClip) != 0,
            ActiveAltarPlacement = (s.Hooks & RulesNative.HookActiveAltarPlacement) != 0,
            ActiveAltarRemoval = (s.Hooks & RulesNative.HookActiveAltarRemoval) != 0,
            NoGlider = (s.Hooks & RulesNative.HookNoGlider) != 0, FallSpeed = (s.Hooks & RulesNative.HookFallSpeed) != 0,
            AirJumps = (s.Hooks2 & RulesNative.Hook2AirJumps) != 0, Updrafts = (s.Hooks2 & RulesNative.Hook2Updrafts) != 0,
            NoLandingRoll = (s.Hooks2 & RulesNative.Hook2LandingRoll) != 0,
            GlideTurn = turn, GlideDive = dive,
            ToolRadius = (s.Hooks & RulesNative.HookToolRadius) != 0, MineAnyMaterial = (s.Hooks & RulesNative.HookMineAny) != 0,
            ToolsScaled = s.ToolsScaled, ToolsSkipped = s.ToolsSkipped, MineAnyHits = s.MineAny,
            MapReveal = (s.Hooks & RulesNative.HookMap) != 0,
            CraftButtons = (s.Hooks & RulesNative.HookCraftUi) != 0,
            CraftsFree = RulesCrafting.Counters.Crafts, ConsumablesKept = RulesCrafting.Counters.Kept,
        };
    }
}

/// <summary>One mod's rules for a scope. Dispose it to take them away.</summary>
public sealed class RuleSet : IDisposable
{
    private static long _next;

    internal RuleSet(RuleScope scope, PlayerRules rules, string owner, string? label, DateTime? expires)
    {
        Id = Interlocked.Increment(ref _next);
        Scope = scope;
        Rules = rules;
        Owner = owner;
        Label = label ?? "";
        Expires = expires;
    }

    /// <summary>A number that identifies this rule set, unique in the process.</summary>
    public long Id { get; }
    /// <summary>Who the rules apply to.</summary>
    public RuleScope Scope { get; }
    /// <summary>The rules this set asks for. <see cref="Update"/> replaces them.</summary>
    public PlayerRules Rules { get; private set; }

    /// <summary>Id of the mod that applied it ("kiln" outside mod code). "" for the ended set of a late Apply with no mod on
    /// its thread.</summary>
    public string Owner { get; }

    /// <summary>A name for the set, for logs and listings; empty when none was given.</summary>
    public string Label { get; }

    /// <summary>When it ends by itself (UTC), or null.</summary>
    public DateTime? Expires { get; }

    /// <summary>True until the set ends: it was disposed, it expired, or it was removed with its mod or its player. False
    /// from the start for the set a late <see cref="Kiln.Rules.Apply(RuleScope, PlayerRules, TimeSpan?, string?)"/> answers
    /// (code of a mod that already unloaded): it applied nothing.</summary>
    public bool Active { get; private set; } = true;

    // The answer of a late Rules.Apply: a set that never applied, already ended.
    internal static RuleSet Late(RuleScope scope, PlayerRules rules, ModContext? gone, string? label) =>
        new(scope, rules, gone?.Info.Id ?? "", label, null) { Active = false };

    /// <summary>Counts <see cref="Update"/> calls: a request a death or a teleport used up (NoClip) is asked anew by
    /// the next one.</summary>
    internal int Version { get; private set; }

    internal Action? Detach;

    /// <summary>Changes the rules (same scope, owner and end). They count at once: <see cref="Kiln.Rules.Of"/> can be
    /// read right after, as after <see cref="Kiln.Rules.Apply(RuleScope, PlayerRules, TimeSpan?, string?)"/>. Updating
    /// a set with the rules it already has asks again for what a death or a teleport used up
    /// (<see cref="PlayerRules.NoClip"/>).</summary>
    [TickThreadOnly]
    public void Update(PlayerRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Game.AssertTickThread();
        var problems = rules.Problems();
        if (problems.Count > 0) throw new ArgumentException(string.Join("; ", problems), nameof(rules));
        // a value this set already had a line about stays quiet: a mod may update its set every tick
        static string Member(string warning) => warning[..warning.IndexOf(':')];
        var told = Rules.Warnings().Select(Member).ToHashSet();
        foreach (var warning in rules.Warnings().Where(w => !told.Contains(Member(w)))) RulesRuntime.Log(LogLevel.Warn, warning);
        Rules = rules;
        Version++;
        RulesRuntime.Changed(this);
    }

    /// <summary>Takes the rules away. Disposing a set that has already ended does nothing.</summary>
    public void Dispose()
    {
        if (!Active) return;
        Active = false;
        Detach?.Invoke();
        Detach = null;
        RulesRuntime.Remove(this);
    }

    /// <summary>A short description for logs: the id, the owner, the label and the scope.</summary>
    public override string ToString() => $"#{Id} {Owner}{(Label.Length > 0 ? " '" + Label + "'" : "")} for {Scope}";
}

/// <summary>Whether a player's game applies the client-side half of the rules.</summary>
public enum RulesClient
{
    /// <summary>No network peer is known for the player (yet).</summary>
    Unknown,

    /// <summary>The player is the host of this world: their game is this process.</summary>
    Host,

    /// <summary>A Kiln game with the rules channel: flight and placement work for them.</summary>
    Kiln,

    /// <summary>A Kiln game without the rules channel (an older Kiln): server-side rules only.</summary>
    KilnWithoutRules,

    /// <summary>A game without Kiln: server-side rules only.</summary>
    Vanilla,

    /// <summary>The Kiln handshake has not finished yet.</summary>
    Pending,

    /// <summary>A character <see cref="Rules.Simulate"/> tracks (a lab test): it has no game, so its rules apply on the
    /// server only, and creative mode is allowed for it.</summary>
    Simulated,
}

/// <summary>The state of kiln.rules' hooks and counters (diagnostics).</summary>
/// <param name="Flight">The fly-gate hook works (FlyAnywhere).</param>
/// <param name="Placement">The build cursor's hook works (the placement rules).</param>
/// <param name="Costs">The material cost hooks work (BuildCost, BuildRefund).</param>
/// <param name="Mining">The dig damage hook works (DigDamage).</param>
/// <param name="Players">Server entities that have rules set.</param>
/// <param name="FlyAllowed">Fly-gate decisions turned to allowed.</param>
/// <param name="CursorCleared">Cursor evaluations where a refusal flag was cleared.</param>
/// <param name="CostsScaled">Material lists scaled when placing.</param>
/// <param name="RefundsScaled">Material lists scaled when dismantling and undoing.</param>
/// <param name="DigsScaled">Damage values scaled.</param>
/// <param name="Faults">Hook bodies that faulted; the game's own path ran instead.</param>
/// <param name="Detail">Native hook notes and the availability of player view distances, glider turning and held dive.</param>
public sealed record RulesStatus(bool Flight, bool Placement, bool Costs, bool Mining, int Players, ulong FlyAllowed,
    ulong CursorCleared, ulong CostsScaled, ulong RefundsScaled, ulong DigsScaled, ulong Faults, string Detail)
{
    /// <summary>The server cursor's building-zone hook (BuildOutsideBases: the hammer's "Needs a Flame Altar nearby").</summary>
    public bool BuildingZone { get; init; }

    /// <summary>The Shroud timer's hook (FreezeShroudTimer, MinShroudTime).</summary>
    public bool ShroudTimer { get; init; }

    /// <summary>The glider's hooks (UnlimitedGliding, GlideSink, GlideBoost).</summary>
    public bool Gliding { get; init; }

    /// <summary>Building-zone tests turned to "near a base".</summary>
    public ulong ZoneForced { get; init; }
    /// <summary>Shroud timer steps held or recovered instead of draining.</summary>
    public ulong ShroudHeld { get; init; }
    /// <summary>Glider steps changed (sink, stamina, boost).</summary>
    public ulong GlideChanged { get; init; }

    /// <summary>The recipe-payment hooks (FreeCrafting): crafts pay nothing inside the game's own transaction.</summary>
    public bool FreeCrafting { get; init; }

    /// <summary>The two consume removals (KeepConsumables: fired arrows, thrown items, staff ammunition).</summary>
    public bool KeptConsumables { get; init; }

    /// <summary>The buff item's consume removal (KeepConsumables: food, drinks, potions, bandages).</summary>
    public bool KeptFoodAndPotions { get; init; }

    /// <summary>Character flight's hooks (CharacterFlight): the locomotion state, gravity and the flying mover.</summary>
    public bool CharacterFlight { get; init; }

    /// <summary>Character flight's look (<see cref="PlayerRules.FlightPose"/>; locomotion_animation) is in on this build:
    /// a flying character is animated with its pose. Without it the character keeps the last action's pose in the air.
    /// Since 0.2.0-dev.32.37.</summary>
    public bool FlightPose { get; init; }

    /// <summary>Ranged weapons work in character flight on this build (the ranged weapon's readiness test counts a flying
    /// character as on the ground): staffs cast, bows draw and wands fire in the air. Since 0.2.0-dev.32.37.</summary>
    public bool FlightRangedWeapons { get; init; }

    /// <summary>The glider's pitch step (GlideSteer; actor_rotation).</summary>
    public bool GlideSteer { get; init; }

    /// <summary>Glider pitch steps steered so far.</summary>
    public ulong GlideSteered { get; init; }

    /// <summary>NoClip's hook on the character's collision step (NoClip; only ever on with <see cref="CharacterFlight"/>).</summary>
    public bool NoClip { get; init; }

    /// <summary>The glider's eligibility check (<see cref="PlayerRules.NoGlider"/>; player_can_trigger_glider) is
    /// available on this build. Its hook goes in the tick after the first world on which a rule set asks for it (a
    /// failure then turns this false). Since 0.2.0-dev.32.12.</summary>
    public bool NoGlider { get; init; }

    /// <summary>The fall's gravity and top speed (<see cref="PlayerRules.FallSpeed"/>; gravity_apply_velocity_actor, with
    /// <see cref="Gliding"/>'s gravity hook) are available on this build; placed as <see cref="NoGlider"/>'s. Since
    /// 0.2.0-dev.32.12.</summary>
    public bool FallSpeed { get; init; }

    /// <summary>The hooks behind jumps in the air (<see cref="PlayerRules.AirJumps"/>, <see cref="PlayerRules.AirJumpSpeed"/>)
    /// are available on this build. They go in while a rule set has one of them (a failure then turns this false). Since
    /// 1.0.</summary>
    public bool AirJumps { get; init; }

    /// <summary>The hooks behind updrafts per flight (<see cref="PlayerRules.UpdraftsPerFlight"/>) are available on this
    /// build. They go in while a rule set has it (a failure then turns this false). Since 1.0.</summary>
    public bool Updrafts { get; init; }

    /// <summary>The hook behind a glider's turn factors (<see cref="GlideTurnRule.Factor"/>,
    /// <see cref="GlideTurnRule.FactorWhileBack"/>) is available on this build. It goes in while a rule set asks for
    /// one (a failure then turns this false). Since 1.0.</summary>
    public bool GlideTurn { get; init; }

    /// <summary>The hook behind a dive on a held forward (<see cref="GlideTurnRule.DiveOnHeldForward"/>) is available on
    /// this build. It goes in while a rule set has it (a failure then turns this false). Since 1.0.</summary>
    public bool GlideDive { get; init; }

    /// <summary>The hooks behind <see cref="PlayerRules.NoLandingRoll"/> are available on this build. They go in while a
    /// rule set has it (a failure then turns this false). Since 1.0.</summary>
    public bool NoLandingRoll { get; init; }

    /// <summary>The terraforming link of the tool radius rules (<see cref="PlayerRules.DigRadius"/> and the others;
    /// TerraformImpact) is installed. Since 0.2.0-dev.32.16.</summary>
    public bool ToolRadius { get; init; }

    /// <summary><see cref="PlayerRules.MineAnyMaterial"/> works on this build (inside <see cref="Mining"/>'s terrain damage
    /// hook). Since 0.2.0-dev.32.16.</summary>
    public bool MineAnyMaterial { get; init; }

    /// <summary>Terraforming hits whose radius (and a dig's damage) a tool radius rule scaled so far. Since 0.2.0-dev.32.16.</summary>
    public ulong ToolsScaled { get; init; }

    /// <summary>Terraforming hits of a player with a tool radius rule left as the game's: their arguments did not read as
    /// the game's terraforming does (a mod's own impact program, for one), or the larger hit would reach a base its point
    /// is outside of or a Kiln zone that denies the player terraforming, or that could not be checked. Since 0.2.0-dev.32.16.</summary>
    public ulong ToolsSkipped { get; init; }

    /// <summary>Materials <see cref="PlayerRules.MineAnyMaterial"/> made a hit damage so far. Since 0.2.0-dev.32.16.</summary>
    public ulong MineAnyHits { get; init; }

    /// <summary>The native bounds check for <see cref="PlayerRules.ActiveAltarPlacement"/> is installed.</summary>
    public bool ActiveAltarPlacement { get; init; }

    /// <summary>The native check for <see cref="PlayerRules.IgnoreActiveAltarRemovalInhibitors"/> is installed.</summary>
    public bool ActiveAltarRemoval { get; init; }

    /// <summary>Game client: the fog of war's discover call (the creative menu's map reveal).</summary>
    public bool MapReveal { get; init; }

    /// <summary>Game client: the crafting menus' dry run through kiln.items (Craft enabled without the materials with FreeCrafting).</summary>
    public bool CraftButtons { get; init; }

    /// <summary>Recipe payments answered "paid" so far.</summary>
    public ulong CraftsFree { get; init; }

    /// <summary>Consume removals skipped so far.</summary>
    public ulong ConsumablesKept { get; init; }
}

/// <summary>A player's rules changed (a rule set applied, updated, ended, or an area entered or left). Posted on the tick
/// thread; not cancelable.</summary>
public sealed class PlayerRulesChangedEvent : KilnEvent
{
    internal PlayerRulesChangedEvent(EffectiveRules before, EffectiveRules after)
    {
        Before = before;
        After = after;
    }

    /// <summary>The player entity whose rules changed.</summary>
    public EntityId Player => After.Player;
    /// <summary>The player's rules before the change.</summary>
    public EffectiveRules Before { get; }
    /// <summary>The player's rules after the change.</summary>
    public EffectiveRules After { get; }
    /// <summary>A short description for logs: the player and the new rules.</summary>
    public override string ToString() => $"rules of {Player}: {After}";
}

/// <summary>The server's limits on everyone's rules: <c>&lt;configDir&gt;/rules.json</c>.</summary>
public sealed class RulesPolicy
{
    /// <summary>Players may get the building fly mode outside bases (<see cref="PlayerRules.FlyAnywhere"/>). Default true.</summary>
    [Comment("Players may get the building fly mode outside bases (FlyAnywhere).")]
    public bool AllowFlyAnywhere { get; set; } = true;

    /// <summary>Players may build outside bases (<see cref="PlayerRules.BuildOutsideBases"/>). Default true.</summary>
    [Comment("Players may build outside bases (BuildOutsideBases).")]
    public bool AllowBuildOutsideBases { get; set; } = true;

    /// <summary>Players may build in the game's no-build zones around points of interest, dungeons and altars (<see cref="PlayerRules.IgnoreNoBuildZones"/>). Default true.</summary>
    [Comment("Players may build in the game's no-build zones around points of interest, dungeons and altars (IgnoreNoBuildZones).")]
    public bool AllowIgnoreNoBuildZones { get; set; } = true;

    /// <summary>Players may build with enemies nearby (<see cref="PlayerRules.IgnoreEnemiesNearby"/>). Default true.</summary>
    [Comment("Players may build with enemies nearby (IgnoreEnemiesNearby).")]
    public bool AllowIgnoreEnemiesNearby { get; set; } = true;

    /// <summary>Players may build inside the Shroud (<see cref="PlayerRules.BuildInShroud"/>). Default true.</summary>
    [Comment("Players may build inside the Shroud (BuildInShroud).")]
    public bool AllowBuildInShroud { get; set; } = true;

    /// <summary>Players may build in other players' bases without their permission (<see cref="PlayerRules.IgnoreBasePermissions"/>). Default false: other players' bases stay theirs.</summary>
    [Comment("Players may build in other players' bases without their permission (IgnoreBasePermissions). Off by default: other players' bases stay theirs.")]
    public bool AllowIgnoreBasePermissions { get; set; }

    /// <summary>Players may build farther away than the game's reach (<see cref="PlayerRules.IgnoreTooFarAway"/>). Default true.
    /// Since 0.2.0-dev.32.2.</summary>
    [Comment("Players may build farther away than the game's reach (IgnoreTooFarAway).")]
    public bool AllowIgnoreTooFarAway { get; set; } = true;

    /// <summary>Players may place where something already is (<see cref="PlayerRules.IgnoreAreaOccupied"/>). Default true.
    /// Since 0.2.0-dev.32.2.</summary>
    [Comment("Players may place where something already is, into terrain, blocks and props (IgnoreAreaOccupied).")]
    public bool AllowIgnoreAreaOccupied { get; set; } = true;

    /// <summary>Players may place on surfaces of any angle (<see cref="PlayerRules.IgnoreSurfaceAngle"/>). Default true.
    /// Since 0.2.0-dev.32.2.</summary>
    [Comment("Players may place on surfaces of any angle (IgnoreSurfaceAngle).")]
    public bool AllowIgnoreSurfaceAngle { get; set; } = true;

    /// <summary>Players may place on any terrain material (<see cref="PlayerRules.IgnoreTerrainMaterial"/>). Default true.
    /// Since 0.2.0-dev.32.2.</summary>
    [Comment("Players may place on any terrain material (IgnoreTerrainMaterial).")]
    public bool AllowIgnoreTerrainMaterial { get; set; } = true;

    /// <summary>Players may build in water (<see cref="PlayerRules.BuildInWater"/>). Default true. Since 0.2.0-dev.32.2.</summary>
    [Comment("Players may build in water (BuildInWater).")]
    public bool AllowBuildInWater { get; set; } = true;

    /// <summary>Whether rule sets can use <see cref="PlayerRules.ActiveAltarPlacement"/>. Default true.</summary>
    [Comment("Allow rules for placement within an active Flame Altar's bounds (ActiveAltarPlacement).")]
    public bool AllowActiveAltarPlacement { get; set; } = true;

    /// <summary>Whether rule sets can use <see cref="PlayerRules.IgnoreActiveAltarRemovalInhibitors"/>. Default true.</summary>
    [Comment("Allow rules to waive the removal inhibitor check inside an active Flame Altar's bounds.")]
    public bool AllowIgnoreActiveAltarRemovalInhibitors { get; set; } = true;

    /// <summary>Players may be made invulnerable (<see cref="PlayerRules.Invulnerable"/>). Default true.</summary>
    [Comment("Players may be made invulnerable (Invulnerable).")]
    public bool AllowInvulnerable { get; set; } = true;

    /// <summary>Water containers may get water back (<see cref="PlayerRules.Water"/>). Default true.</summary>
    [Comment("Water containers may get water back (Water).")]
    public bool AllowWater { get; set; } = true;

    /// <summary>The lowest building cost multiplier any rule may give, 0 to 1000 (0 allows free building). Default 0.</summary>
    [Comment("The lowest building cost multiplier any rule may give (0 = free building allowed)."), Range(0, 1000)]
    public double MinBuildCost { get; set; }

    /// <summary>The highest dig damage multiplier any rule may give, 1 to 1000000 (1000 breaks anything breakable in one hit). Default 1000.</summary>
    [Comment("The highest dig damage multiplier any rule may give (1000 = one hit breaks anything breakable)."), Range(1, 1000000)]
    public double MaxDigDamage { get; set; } = 1000;

    /// <summary>The largest tool radius factor any rule may give (<see cref="PlayerRules.DigRadius"/>,
    /// <see cref="PlayerRules.RakeRadius"/>, <see cref="PlayerRules.OvergrowthRadius"/>, <see cref="PlayerRules.DecayRadius"/>),
    /// 1 to 4 (1 turns larger radii off; smaller ones stay). Default 4. Since 0.2.0-dev.32.16.</summary>
    [Comment("The largest tool radius factor rules may give, 1..4 (x the game's dig, rake, overgrowth and decay radius; 1 = no larger radii)."), Range(1, 4)]
    public double MaxToolRadius { get; set; } = PlayerRules.ToolRadiusLimit;

    /// <summary>A player's tools may break any material (<see cref="PlayerRules.MineAnyMaterial"/>). Default true. Since 0.2.0-dev.32.16.</summary>
    [Comment("A player's tools may break any material, unbreakable ones included (MineAnyMaterial).")]
    public bool AllowMineAnyMaterial { get; set; } = true;

    /// <summary>The highest health floor any rule may keep, 0 to 1 (1 is full). Default 1.</summary>
    [Comment("The highest health floor any rule may keep (1 = full)."), Range(0, 1)]
    public double MaxHealthFloor { get; set; } = 1;

    /// <summary>The highest stamina floor any rule may keep, 0 to 1 (1 is full). Default 1.</summary>
    [Comment("The highest stamina floor any rule may keep (1 = full)."), Range(0, 1)]
    public double MaxStaminaFloor { get; set; } = 1;

    /// <summary>The highest mana floor any rule may keep, 0 to 1 (1 is full). Default 1.</summary>
    [Comment("The highest mana floor any rule may keep (1 = full)."), Range(0, 1)]
    public double MaxManaFloor { get; set; } = 1;

    /// <summary>The Shroud timer may be frozen for a player (<see cref="PlayerRules.FreezeShroudTimer"/>). Default true.</summary>
    [Comment("The Shroud timer may be frozen for a player (FreezeShroudTimer).")]
    public bool AllowFreezeShroudTimer { get; set; } = true;

    /// <summary>The highest Shroud timer floor any rule may keep, 0 to 1 (1 is full). Default 1.</summary>
    [Comment("The highest Shroud timer floor any rule may keep (1 = full)."), Range(0, 1)]
    public double MaxShroudFloor { get; set; } = 1;

    /// <summary>Gliding may cost no stamina for a player (<see cref="PlayerRules.UnlimitedGliding"/>). Default true.</summary>
    [Comment("Gliding may cost no stamina for a player (UnlimitedGliding).")]
    public bool AllowUnlimitedGliding { get; set; } = true;

    /// <summary>Holding sprint may push a glider along the view (<see cref="PlayerRules.GlideBoost"/>). Default true.</summary>
    [Comment("Holding sprint may push a glider along the view (GlideBoost).")]
    public bool AllowGlideBoost { get; set; } = true;

    /// <summary>The fastest a boosted glider may go, m/s, 0 to 120. Default 60. The default holds every rule set's
    /// boost and a Creative player's boost strength may multiply it (up to the creative preset's
    /// <c>glideBoost.maxStrength</c>); any other value also holds the final speed and climb, strength included (since
    /// 0.2.0-dev.32.17).</summary>
    [EarlierComment("The fastest a boosted glider may go, m/s.")]
    [Comment("The fastest a boosted glider may go, m/s. At the default 60, a Creative player's boost strength may still multiply it (cap that with glideBoost.maxStrength in rules/creative.json); any other value holds every glider to it, strength included."), Range(0, 120)]
    public double MaxGlideSpeed { get; set; } = RulesLimits.DefaultMaxGlideSpeed;

    /// <summary>The glider's own nose may be steered for a player (<see cref="PlayerRules.GlideSteer"/>). It applies only for a player whose game confirms it steers too; others glide as before. Default true.</summary>
    [Comment("The glider's own nose may be steered for a player (GlideSteer): S raises it, letting go holds it, W dives. Applied only for a player whose game confirms it steers too; others glide as before.")]
    public bool AllowGlideSteer { get; set; } = true;

    /// <summary>How far above level a steered glider's nose may rise, degrees, 0 to 85 (85 is almost straight up, 0 is level at most). Default 85.</summary>
    [Comment("How far above level a steered glider's nose may rise, degrees (85 = almost straight up, 0 = level at most)."), Range(0, 85)]
    public double MaxGlideSteerAngle { get; set; } = 85;

    /// <summary>Falls may do no damage for a player (<see cref="PlayerRules.NoFallDamage"/>). Default true.</summary>
    [Comment("Falls may do no damage for a player (NoFallDamage).")]
    public bool AllowNoFallDamage { get; set; } = true;

    /// <summary>Allows requesting <see cref="PlayerRules.FreeCrafting"/>: a craft from a crafting menu (the inventory, a crafting
    /// station, an NPC crafter) takes no materials. The server pays it inside the game's own transaction and does not check that the
    /// player has them; a recipe's water and a production station's cycle still cost. The Craft buttons light up without the
    /// materials only in a game with Kiln. Where this build has no recipe-payment hook it stays denied
    /// (<c>freeCraftingUnavailable</c>) either way (<see cref="Rules.Status"/>). Default true.</summary>
    [EarlierComment("Allows requesting FreeCrafting; currently unavailable without an authoritative transaction hook.")]
    [EarlierComment("Allows requesting FreeCrafting: a craft from a crafting menu (inventory, crafting station, NPC crafter) takes no materials, paid on the server. A recipe's water and a production station's cycle (smelter, loom, ...) still cost. Craft lights up without the materials only in a game with Kiln.")]
    [Comment("Allows requesting FreeCrafting: a player's crafts from their own inventory then take no materials, and the server does not check that they have them (the game's other crafting checks still decide). Stays off where this server's build has no recipe-payment hook (freeCraftingUnavailable).")]
    public bool AllowFreeCrafting { get; set; } = true;

    /// <summary>Allows requesting <see cref="PlayerRules.KeepConsumables"/>: arrows, ammunition, food and potions are not used up. Default true.</summary>
    [Comment("Allows requesting KeepConsumables (arrows, ammunition, food, potions are not used up).")]
    public bool AllowKeepConsumables { get; set; } = true;

    /// <summary>The character itself may fly for a player (<see cref="PlayerRules.CharacterFlight"/>). Default true
    /// (since 0.2.0-dev.33.27; false before): nobody flies until Creative mode or a mod's rules let them.</summary>
    [EarlierDefault(false, "The character itself may fly for a player (CharacterFlight). Off until the server turns it on: new, and tested on fewer setups than the rest.")]
    [Comment("The character itself may fly for a player (CharacterFlight), once Creative mode or a mod turns it on for them. false = nobody's character flies.")]
    public bool AllowCharacterFlight { get; set; } = true;

    /// <summary>A player may move through terrain, blocks and props (<see cref="PlayerRules.NoClip"/>, also <c>/noclip</c>). Default false: off until the server turns it on; a tool for admins and for debugging, not for normal play.</summary>
    [Comment("A player may move through terrain, blocks and props (NoClip, also /noclip). Off until the server turns it on: a tool for admins and for debugging, not for normal play.")]
    public bool AllowNoClip { get; set; }

    /// <summary>The lowest <see cref="PlayerRules.SkillCost"/> any rule set may bring a player to, 0 to 1 (default 0:
    /// skills may be made free; 1 turns skill-cost rules off). Since mod API 0.2.30.</summary>
    [Comment("The lowest skill unlock cost factor rules may set, 0..1 (0 free, 0.5 half, 1 = skill-cost rules off).")]
    public double MinSkillCost { get; set; }

    /// <summary>Players may fast travel out of the Shroud where a rule asks (<see cref="PlayerRules.TravelFromShroud"/>). Default true. Since 1.0.</summary>
    [Comment("Players may fast travel out of the Shroud where a mod's rule asks (TravelFromShroud).")]
    public bool AllowTravelFromShroud { get; set; } = true;

    /// <summary>Players may fast travel while falling where a rule asks (<see cref="PlayerRules.TravelWhileFalling"/>). Default true. Since 1.0.</summary>
    [Comment("Players may fast travel while falling where a mod's rule asks (TravelWhileFalling).")]
    public bool AllowTravelWhileFalling { get; set; } = true;

    /// <summary>Players may fast travel while gliding where a rule asks (<see cref="PlayerRules.TravelWhileGliding"/>). Default true. Since 1.0.</summary>
    [Comment("Players may fast travel while gliding where a mod's rule asks (TravelWhileGliding).")]
    public bool AllowTravelWhileGliding { get; set; } = true;

    /// <summary>Players may fast travel under water where a rule asks (<see cref="PlayerRules.TravelUnderWater"/>). Default true. Since 1.0.</summary>
    [Comment("Players may fast travel under water where a mod's rule asks (TravelUnderWater).")]
    public bool AllowTravelUnderWater { get; set; } = true;

    internal RulesLimits Limits => new(AllowFlyAnywhere, AllowBuildOutsideBases, AllowIgnoreNoBuildZones, AllowIgnoreEnemiesNearby,
        AllowBuildInShroud, AllowIgnoreBasePermissions, AllowInvulnerable, MinBuildCost, MaxDigDamage, MaxStaminaFloor, MaxHealthFloor,
        MaxManaFloor, AllowWater, AllowFreezeShroudTimer, MaxShroudFloor, AllowUnlimitedGliding, AllowGlideBoost, MaxGlideSpeed,
        AllowNoFallDamage, AllowFreeCrafting, AllowKeepConsumables, AllowCharacterFlight, AllowGlideSteer, MaxGlideSteerAngle,
        AllowNoClip, MinSkillCost, AllowIgnoreTooFarAway, AllowIgnoreAreaOccupied, AllowIgnoreSurfaceAngle, AllowIgnoreTerrainMaterial,
        AllowBuildInWater, AllowActiveAltarPlacement, AllowIgnoreActiveAltarRemovalInhibitors, MaxToolRadius, AllowMineAnyMaterial,
        AllowTravelFromShroud, AllowTravelWhileFalling, AllowTravelWhileGliding, AllowTravelUnderWater);
}
