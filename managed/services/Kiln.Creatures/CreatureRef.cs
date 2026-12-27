// SPDX-License-Identifier: MIT
// A handle on one creature: values with owner layers, private AI copies, readiness, commands.
using System.Globalization;

namespace Kiln;

/// <summary>
/// One creature or NPC. Setters are layers of the calling mod (reverted when it unloads or calls <see cref="Reset"/>);
/// getters read what the entity has now. Tick thread. A handle on an entity that despawned reads as missing
/// (<see cref="Exists"/> false) and its setters throw <see cref="KeyNotFoundException"/>.
/// </summary>
public readonly unsafe partial struct CreatureRef
{
    private readonly Creatures.OwnerKey _owner;

    internal CreatureRef(EntityId entity, Creatures.OwnerKey owner)
    {
        Entity = entity;
        _owner = owner;
    }

    /// <summary>The creature's entity.</summary>
    public EntityId Entity { get; }

    /// <summary>The entity exists now.</summary>
    public bool Exists => Spawn.Inspect(Entity) is not null;

    /// <summary>A full snapshot, or null when the entity does not exist.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public CreatureInfo? Inspect()
    {
        var t = Creatures.Tick("CreatureRef.Inspect");
        var i = new CreaturesNative.Info { Size = (uint)sizeof(CreaturesNative.Info) };
        var rc = t->Inspect(Entity.Value, &i);
        if (rc == CreaturesNative.NotFound) return null;
        Creatures.Check(rc, "inspect");
        var g = i.Template.ToGuid();
        var name = Creatures.Template(g)?.Name ?? Spawn.Template(g)?.Name ?? "";
        return new CreatureInfo(Entity, g, name, (CreatureKind)i.Kind, (i.Flags & 1) != 0, (EnemyState)i.State,
            i.AwarenessState, i.Awareness, FactionNames.From(i.Faction), (int)i.Level, (int)i.LevelMax, i.Health, i.HealthMax,
            i.Scale, i.XpMod, i.SpeedFactor, i.DamageMultiplier, (EnemyFeatures)i.FeaturesTemplate,
            (EnemyFeatures)i.FeaturesEnabled, (EnemyFeatures)i.FeaturesDisabled, new EntityId(i.Target),
            new EntityId(i.Guard), new WorldPosition(i.Home.X, i.Home.Y, i.Home.Z), i.LootLabels.ToGuid(),
            i.LootSlotsMin, i.LootSlotsMax, i.LootDisabled != 0, (i.Flags & 2) != 0, (i.Flags & 4) != 0,
            (i.Flags & 8) != 0, (int)i.Layers, (int)i.PrivateCopies);
    }

    /// <summary>Its catalog template (null for non-creatures).</summary>
    public CreatureTemplate? Template => Spawn.Inspect(Entity)?.Template is { } g ? Creatures.Template(g) : null;

    /// <summary>The live horizontal replication visibility range of this creature on the server, in metres: 100 for a
    /// normal template, 200 with <c>farCulling</c>, a custom range set via <c>creatures.visibilityRange</c> or
    /// <c>CreatureBlock.VisibilityRange</c>, or <see cref="float.PositiveInfinity"/> for <c>alwaysRelevant</c>. Server
    /// tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <exception cref="KeyNotFoundException">The creature does not exist in the active server world.</exception>
    /// <exception cref="KilnUnavailableException"><c>world.relevance_range</c> is off on this build.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("world.relevance_range")]
    public float VisibilityRange => World.GetEntityVisibilityRange(Entity)?.EffectiveMeters
        ?? throw new KeyNotFoundException($"entity {Entity}: visibility range: no such creature");

    /// <summary>Full live visibility-range details for this creature (effective metres, custom setting, source, template
    /// GUID, and whether the relevance hooks are active), or <c>null</c> when the creature does not exist, no server
    /// world runs here, or the calling mod already unloaded. Server tick thread. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <exception cref="KilnUnavailableException"><c>world.relevance_range</c> is off on this build.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("world.relevance_range")]
    public CreatureVisibilityRange? VisibilityRangeInfo
    {
        get
        {
            if (!ModContext.TryCaller("CreatureRef.VisibilityRangeInfo", out _)) return null;
            return World.GetEntityVisibilityRange(Entity);
        }
    }

    /// <summary>The model the creature is drawn with, as the server tells everyone: a mod's choice, or else its template's
    /// own (<see cref="GameModelRef.None"/> when the template has none). Setting it changes what every player with Kiln
    /// sees, on a living creature, and keeps its animations and everything else: it is a layer of the calling mod, the
    /// newest mod's wins, and <see cref="GameModelRef.None"/> drops the mod's layer, as <see cref="Reset"/> and unloading
    /// do. The model must use the same skeleton as the creature's own. Takes a <see cref="GameModelRef.Model(Guid)"/>,
    /// prop or item reference. Players without Kiln see the own model. Each player's game draws the change once the model
    /// is loaded (<see cref="CreatureModelChangedEvent"/>, <see cref="CreatureModels.TryGet"/>). Server tick thread.
    /// Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="KeyNotFoundException">The creature is gone.</exception>
    /// <exception cref="ArgumentException">A live visual, a reference that names no model, an unknown model or one with
    /// another skeleton (a dedicated server has no model data: there each player's game keeps the own model and says why
    /// in <see cref="CreatureModelInfo.Reason"/>).</exception>
    /// <exception cref="KilnUnavailableException">Creature models are off on this build
    /// (<see cref="CreatureModels.Capability"/>).</exception>
    [TickThreadOnly]
    [RequiresCapability("visuals.creature_model")]
    public GameModelRef Model
    {
        get => CreatureModelLayers.Get(Entity);
        set
        {
            if (Creatures.IsLate(_owner, "CreatureRef.Model", () => Services.RequireTickThread("CreatureRef.Model"))) return;  // a late call of an unloaded mod: nothing
            var o = Creatures.RequireOwner(_owner, "CreatureRef.Model");
            if (CreatureModelLayers.Set(o.Native, Entity, value)) Creatures.Changed(Entity, "Model");
        }
    }

    /// <summary>Overrides the creature's attack choice, on every path the game starts an attack by. See <see cref="AttackControl"/>.</summary>
    public AttackControl Attacks => new(Entity, _owner);

    /// <summary>The game's AI switch for this creature, as a layer of the calling mod: off while any mod wants it off, back
    /// on when the last lets go or unloads. With it off, the body, sequences and damage keep running; decisions stop, and
    /// the game also stops upkeep of the combat target (<c>SelectedTargets</c> clears). Your code drives through
    /// <c>ActorInput</c> and sequences on the tick thread. Tick thread.</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public bool AiEnabled
    {
        get
        {
            var t = Creatures.Tick("CreatureRef.AiEnabled");
            uint on = 0;
            Creatures.Check(t->AiSwitchGet(Entity.Value, &on), $"entity {Entity}: AI switch");
            return on != 0;
        }
        set
        {
            if (Creatures.IsLate(_owner, "CreatureRef.AiEnabled", () => Creatures.Tick("CreatureRef.AiEnabled"))) return;  // a late call of an unloaded mod: nothing
            var t = Creatures.Tick("CreatureRef.AiEnabled");
            var o = Creatures.RequireOwner(_owner, "CreatureRef.AiEnabled");
            Creatures.Check(t->AiSwitch(o.Native, Entity.Value, value ? 1u : 0u), $"entity {Entity}: AI switch");
            Creatures.Held(o, Entity, Creatures.Hold.AiOff, !value);
            Creatures.Changed(Entity, "AiEnabled");
        }
    }

    /// <summary>The creature's phase as a rule's <see cref="Is.InPhase(string)"/> sees it: FNV-1a of the phase's GUID, 0 for
    /// none. Works on any body; the game's own phases exist only on templates with <c>EnemyPhases</c>. Tick thread.</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public uint Phase
    {
        get
        {
            var t = Creatures.Tick("CreatureRef.Phase");
            uint v = 0;
            Creatures.Check(t->RulesPhaseGet(Entity.Value, &v), $"entity {Entity}: phase");
            return v;
        }
    }

    /// <summary>Sets the phase by name (see <see cref="Is.InPhase(string)"/>). Tick thread.</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public void SetPhase(string name) => SetPhase(RuleIds.Phase(name));

    /// <summary>Sets the phase by GUID. Tick thread. A late call (code of the mod after it unloaded: from a thread, a timer or
    /// an await) does nothing (since 1.0).</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public void SetPhase(Guid phase)
    {
        if (Creatures.IsLate(_owner, "CreatureRef.SetPhase", () => Creatures.Tick("CreatureRef.SetPhase"))) return;  // a late call of an unloaded mod: nothing
        var t = Creatures.Tick("CreatureRef.SetPhase");
        Creatures.Check(t->RulesPhaseSet(Entity.Value, RuleIds.Fnv(phase)), $"entity {Entity}: phase");
        Creatures.Changed(Entity, "Phase");
    }

    /// <summary>Holds <paramref name="target"/> as the creature's combat target for <paramref name="seconds"/>, then the game
    /// chooses again: it sends the game's <c>AddThreatTargetEvent</c>, so the creature stays in Combat, and keeps the game's
    /// target pass from switching away. Needs no hook. Tick thread.</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public void PreferTarget(EntityId target, double seconds = 5, float threat = 5000f)
    {
        if (Creatures.IsLate(_owner, "CreatureRef.PreferTarget", () => Creatures.Tick("CreatureRef.PreferTarget"))) return;  // a late call of an unloaded mod: nothing
        var t = Creatures.Tick("CreatureRef.PreferTarget");
        var o = Creatures.RequireOwner(_owner, "CreatureRef.PreferTarget");
        Command.Attack(target, threat);
        Creatures.Check(t->TargetPrefer(o.Native, Entity.Value, target.Value, (float)seconds), $"entity {Entity}: target");
        Creatures.Held(o, Entity, Creatures.Hold.Target, true, seconds);
        Creatures.Changed(Entity, "Target");
    }

    /// <summary>Lets go of a target held with <see cref="PreferTarget"/>: the game chooses again. Tick thread.</summary>
    [RequiresCapability("kiln.creatures")]
    [TickThreadOnly]
    public void ReleaseTarget()
    {
        if (Creatures.IsLate(_owner, "CreatureRef.ReleaseTarget", () => Creatures.Tick("CreatureRef.ReleaseTarget"))) return;
        var t = Creatures.Tick("CreatureRef.ReleaseTarget");
        var o = Creatures.RequireOwner(_owner, "CreatureRef.ReleaseTarget");
        Creatures.Check(t->TargetPrefer(o.Native, Entity.Value, 0, 0), $"entity {Entity}: target");
        Creatures.Held(o, Entity, Creatures.Hold.Target, false);
        Creatures.Changed(Entity, "Target");
    }

    /// <summary>He forgets <paramref name="target"/>: the game's own reset of what a creature holds against an entity, done in
    /// the coming step. Every threat slot (the game's <c>DynamicAggro</c> memory) that names <paramref name="target"/> is reset, and
    /// his current pick is dropped when it is <paramref name="target"/> (the game chooses again, from what else he senses).
    /// A target held with <see cref="PreferTarget"/> stays his pick (its hold wins; the slots still go). One call forgets once:
    /// it does <b>not</b> keep him from choosing <paramref name="target"/> again when he sees it again. To keep him off it, set
    /// the pair as well (<c>Factions.RelatePair(who, target, Relation.Neutral, seconds)</c>), before or after. The target may be gone
    /// already (its slots are cleared the same). Server or host only. Since 0.2.0-dev.33.2.</summary>
    /// <param name="target">What he forgets (not <see cref="EntityId.None"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="target"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="KeyNotFoundException">The creature is not in the world.</exception>
    /// <exception cref="NotSupportedException">No server world here (a joined client), kiln.creatures or the game's target layout is not
    /// available on this build, or the game's write is not ready yet (the reason is in kiln.log). A kiln.creatures older than
    /// 0.2.0-dev.33.2 answers <see cref="KilnUnavailableException"/> naming kiln.creatures.</exception>
    /// <exception cref="InvalidOperationException">Off the tick thread, or not from mod code (a forget belongs to a mod).</exception>
    [RequiresCapability("kiln.creatures")]
    [ServerOnly]
    [TickThreadOnly]
    public void ForgetTarget(EntityId target)
    {
        if (Creatures.IsLate(_owner, "CreatureRef.ForgetTarget", () =>
            {
                Creatures.Tick("CreatureRef.ForgetTarget");
                RequireForgettable(target);
            }))
            return;
        var t = Creatures.Tick("CreatureRef.ForgetTarget");
        var o = Creatures.RequireOwner(_owner, "CreatureRef.ForgetTarget");
        var f = RequireForgettable(target);
        Creatures.Check(f->TargetForget(o.Native, Entity.Value, target.Value), $"entity {Entity}: forget {target}");
        Creatures.Changed(Entity, "Target");
    }

    // ForgetTarget's checks before it acts (its target; a kiln.creatures that has the call), also for the retired instance.
    private static TargetForgetNative.Table* RequireForgettable(EntityId target)
    {
        if (target.IsNone) throw new ArgumentException("CreatureRef.ForgetTarget: a target, not EntityId.None", nameof(target));
        var f = TargetForgetNative.T;
        if (f == null) throw CreaturesCaps.Older("CreatureRef.ForgetTarget: this kiln.creatures is older than the call (since 0.2.0-dev.33.2)");
        return f;
    }

    /// <summary>What carries this creature right now: <see cref="Creatures.FootingOf"/> of it. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    [TickThreadOnly]
    public BodyFooting Footing => Creatures.FootingOf(Entity);

    /// <summary>The enemy AI state (Invalid without enemy AI).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public EnemyState State => Inspect()?.State ?? EnemyState.Invalid;

    /// <summary>The AI's current target (SelectedTargets[0]); None when it has none.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public EntityId Target => Inspect()?.Target ?? EntityId.None;

    /// <summary>
    /// The target this creature holds through <see cref="CreatureCommands.ControlTarget"/>, or null when it holds none. It is
    /// the game's own field (<c>ControlCombatTarget</c>), read at each call: the game keeps it only while the action the
    /// creature was running when the command arrived keeps running (an idle creature: until it starts one), so in a fight it
    /// lasts about one attack. A ControlTarget sent this tick reads back at once, <see cref="ControlledTargetInfo.Pending"/>
    /// until the game's field holds it (two steps after the call). Host only; tick thread. Since 1.0.
    /// </summary>
    /// <remarks>
    /// <para>Null when: no ControlTarget was sent; the game let go (the creature's action changed); ControlTarget with
    /// <see cref="EntityId.None"/> released it; the target despawned (the game keeps its id until the creature's action
    /// changes, but it names nothing); the creature cannot hold one (no <c>ControlCombatTarget</c>, or no <c>Actor</c> beside
    /// it: animals, wildlife, villagers and a few enemy templates, where the game ignores ControlTarget); the creature does
    /// not exist; no server world runs here (before a world loads, or on a joined client: the game does not send the field
    /// to clients); a late call of a mod that already unloaded (its own thread, a timer, or an <c>await</c> that resumes
    /// after the unload).</para>
    /// <para>A target that died but is still there is answered. While the hold lasts, a target with enemy AI is in
    /// <see cref="EnemyState.ControlledByAttack"/>: <c>Creatures.Of(target).State</c> tells it from the target's side. On a
    /// player, the field is what the player's own attack holds while that attack runs (the game writes it).
    /// Guard orders, <see cref="AiEnabled"/>, factions and companion status do not change it; only the creature's running
    /// action does. To make a companion fight a target, use <see cref="CreatureCommands.Attack"/> or
    /// <see cref="PreferTarget"/> (read back with <see cref="Target"/>).</para>
    /// <para>One world read per call; nothing is cached but the command the game's field does not show yet.</para>
    /// <para>Where kiln.creatures cannot read the hold at all (missing, older than 1.0, a game build without the field), the
    /// read throws, as <see cref="Inspect"/> and <see cref="ForgetTarget"/> do, rather than reading null: ControlTarget may
    /// still have sent a hold that such a read could not see.</para>
    /// </remarks>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than this read, or this game build's
    /// reflection has no <c>ControlCombatTarget.targetId</c> (kiln.log says why; asked again on the next read).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <seealso cref="CreatureCommands.ControlTarget"/>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability("kiln.creatures")]
    public ControlledTargetInfo? ControlledTarget
    {
        get
        {
            // a late call of a mod that already unloaded (its dead instance, or its own thread with no mod on it) reads
            // nothing and never throws (from any thread)
            if (!ModContext.TryCaller("CreatureRef.ControlledTarget", out _)) return null;
            _ = Creatures.Tick("CreatureRef.ControlledTarget");  // kiln.creatures here, tick thread
            var f = ControlTargetNative.T;
            if (f == null) throw CreaturesCaps.Older("CreatureRef.ControlledTarget: this kiln.creatures is older than the read (since 1.0)");
            var o = new ControlTargetNative.Out { Size = (uint)sizeof(ControlTargetNative.Out) };
            var rc = f->ControlTarget(Entity.Value, &o);
            if (rc == CreaturesNative.NotFound) return null;  // no such creature, or no server world here
            if (rc == CreaturesNative.Unavailable)
                throw CreaturesCaps.Off(CreaturesCaps.Service, "CreatureRef.ControlledTarget: this game build's reflection has no ControlCombatTarget.targetId (kiln.log says why)");
            Creatures.Check(rc, $"entity {Entity}: controlled target");
            if (o.Target == 0) return null;
            var target = new EntityId(o.Target);
            var (name, source) = ControlledTargetInfo.NameOf(target);
            return new ControlledTargetInfo
            {
                Creature = Entity, Target = target, Pending = (o.Flags & ControlTargetNative.Pending) != 0, DisplayName = name,
                DisplayNameSource = source,
            };
        }
    }

    /// <summary>The last noise this creature heard (<c>DynamicEnemy01BehaviorState</c>), or null when it has heard none,
    /// does not run enemy01 AI (wildlife, villagers, players), does not exist, or no server world runs here. Host only;
    /// tick thread. Since 1.0.</summary>
    /// <remarks>
    /// <para>Pairs with <see cref="Creatures.MakeNoise"/>: when an enemy hears a noise (from <see cref="Creatures.MakeNoise"/>
    /// or from the game), <c>enemy01</c> updates <see cref="CreatureNoiseInfo.Position"/> and raises awareness; when the
    /// enemy also turns to react, it records <see cref="CreatureNoiseInfo.Source"/> and transitions via
    /// <see cref="StateCondition.NoiseHeard"/> (observable through <see cref="CreatureStateEvent"/>). Wildlife does not
    /// keep a separate heard-noise record in the engine and reads null here.</para>
    /// </remarks>
    /// <exception cref="KilnUnavailableException">kiln.creatures is missing or older than 1.0, or this game build's
    /// reflection lacks the <c>DynamicEnemy01BehaviorState</c> noise fields.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <seealso cref="Creatures.MakeNoise"/>
    [TickThreadOnly]
    [ServerOnly]
    [RequiresCapability("kiln.creatures")]
    public CreatureNoiseInfo? LastNoise
    {
        get
        {
            if (!ModContext.TryCaller("CreatureRef.LastNoise", out _)) return null;
            _ = Creatures.Tick("CreatureRef.LastNoise");
            var f = NoiseNative.T;
            if (f == null) throw CreaturesCaps.Older("CreatureRef.LastNoise: this kiln.creatures is older than 1.0");
            var o = new NoiseNative.LastNoiseOut { Size = (uint)sizeof(NoiseNative.LastNoiseOut) };
            var rc = f->LastNoise(Entity.Value, &o);
            if (rc == CreaturesNative.NotFound) return null;
            if (rc == CreaturesNative.Unavailable)
                throw CreaturesCaps.Off(CreaturesCaps.Service, "CreatureRef.LastNoise: this game build's reflection has no DynamicEnemy01BehaviorState noise fields (kiln.log says why)");
            Creatures.Check(rc, $"entity {Entity}: last noise");
            if ((o.Flags & NoiseNative.OutHeard) == 0) return null;
            var pos = new WorldPosition(o.PosX, o.PosY, o.PosZ);
            var react = (o.Flags & NoiseNative.OutHasReactPos) != 0 ? new WorldPosition(o.ReactX, o.ReactY, o.ReactZ) : (WorldPosition?)null;
            var src = new EntityId(o.Source);
            return new CreatureNoiseInfo
            {
                Creature = Entity,
                Position = pos,
                ReactPosition = react,
                Source = src,
                IsLatestSuspicion = (o.Flags & NoiseNative.OutLatestSuspicion) != 0,
                DisplayName = CreatureNoiseInfo.FormatName(src, pos),
            };
        }
    }

    // ---------------------------------------------------------------------------------------------- values ----

    internal CreaturesNative.Value GetRaw(uint field, uint index = 0)
    {
        var t = Creatures.Tick("CreatureRef");
        var v = new CreaturesNative.Value();
        var rc = t->Get(Entity.Value, field, index, &v);
        Creatures.Check(rc, rc == CreaturesNative.Unavailable ? Unreadable(field, index) : $"entity {Entity}: read");
        return v;
    }

    // An entity that exists but has no such value: names the value and what the entity is (its template, its parent), so
    // a mod and its report can tell a creature from a part, a prop or a corpse. Lab 12-14: the villager's own target id
    // for a deer or a hare reads Faction (Wildlife).
    private string Unreadable(uint field, uint index)
    {
        string what;
        try
        {
            what = Spawn.Inspect(Entity) is not { } i ? "no template"
                : (i.TemplateName ?? i.Template?.ToString() ?? "no template") + (i.Parent.IsNone ? "" : $", a part of {i.Parent}");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            what = "its template unknown";
        }
        var name = field == CreaturesNative.Resist ? $"Resistance[{(DamageKind)index}]" : FieldName(field);
        return $"entity {Entity} ({what}): read {name}";
    }

    internal static string FieldName(uint field) => field switch
    {
        CreaturesNative.Level => "Level",
        CreaturesNative.Faction => "Faction",
        CreaturesNative.Scale => "Scale",
        CreaturesNative.Xp => "XpFactor",
        CreaturesNative.LootLabels => "Loot.Labels",
        CreaturesNative.LootSlots => "Loot.Slots",
        CreaturesNative.LootDisabled => "Loot.Disabled",
        CreaturesNative.Resist => "Resistance",
        CreaturesNative.Speed => "SpeedFactor",
        CreaturesNative.Damage => "DamageFactor",
        CreaturesNative.FeaturesOn => "Features.Enabled",
        CreaturesNative.FeaturesOff => "Features.Disabled",
        CreaturesNative.Home => "Home",
        CreaturesNative.Leash => "Leash",
        CreaturesNative.TopSpeed => "TopSpeed",
        _ => $"field {field}",
    };

    internal void SetRaw(uint field, uint index, CreaturesNative.Value v, string what)
    {
        // the public setters' write: a late call of an unloaded mod changes nothing (Kiln's own cleanups use ResetField)
        if (Creatures.IsLate(_owner, $"CreatureRef.{what}", static () => Creatures.Tick("CreatureRef"))) return;
        var t = Creatures.Tick("CreatureRef");
        var o = Creatures.RequireOwner(_owner, what);
        Creatures.Check(t->Set(o.Native, Entity.Value, field, index, &v), $"entity {Entity}: {what}");
        Creatures.Changed(Entity, what);
    }

    private void SetNumber(uint field, double value, string what, uint index = 0) =>
        SetRaw(field, index, new CreaturesNative.Value { Number = value }, what);

    /// <summary>Level (1..its level max). The game's enemy_scaling re-scales health and damage from it within a step
    /// (Vukah: level 1 = 119 HP, 10 = 417, 20 = about 900).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public int Level
    {
        get => (int)GetRaw(CreaturesNative.Level).Number;
        set => SetNumber(CreaturesNative.Level, value, "Level");
    }

    /// <summary>Faction: who it fights. <see cref="Kiln.Faction.PlayerAlly"/> makes it fight on the players' side.</summary>
    /// <exception cref="KeyNotFoundException">The entity is gone.</exception>
    /// <exception cref="NotSupportedException">The entity has no Faction (a part, a prop): the message names the entity's
    /// template and parent (since 0.2.0-dev.33.2). A <see cref="KilnUnavailableException"/>: kiln.types cannot name the
    /// game's faction value on this build, or is not up yet (asked again on the next read since 0.2.0-dev.33.2).</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public Faction Faction
    {
        get => FactionNames.From((byte)GetRaw(CreaturesNative.Faction).Number);
        set => SetNumber(CreaturesNative.Faction, FactionNames.Native(value), "Faction");
    }

    /// <summary>Uniform scale (ScaleComponent and the transform's scale).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public float Scale
    {
        get => (float)GetRaw(CreaturesNative.Scale).Number;
        set => SetNumber(CreaturesNative.Scale, value, "Scale");
    }

    /// <summary>XP factor of a kill (ExperienceSource.xpMod; 1 = the template's).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public float XpFactor
    {
        get => (float)GetRaw(CreaturesNative.Xp).Number;
        set => SetNumber(CreaturesNative.Xp, value, "XpFactor");
    }

    /// <summary>Factor on all movement speeds against the values before the first change (1 = unchanged).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public float SpeedFactor
    {
        get => (float)GetRaw(CreaturesNative.Speed).Number;
        set => SetNumber(CreaturesNative.Speed, value, "SpeedFactor");
    }

    /// <summary>The fastest this creature goes over the ground, in metres a second; null when no mod has set one. Set, its
    /// sprint is this speed and none of its other speeds is above it (<see cref="SpeedFactor"/> multiplies the result), and a
    /// jump keeps the speed it was started with instead of dropping to the game's own. It can be above the creature's own
    /// sprint, and 0 holds it in place.
    /// <para>It is the calling mod's: null takes it back, and it ends when the mod unloads, when the creature dies or goes, and
    /// on <see cref="Reset"/>. It is not saved: set it again after a restart. With two mods the newest counts, then the one
    /// before. The read is the one that counts, whoever set it. Since mod API 0.2.80 (0.2.0-dev.33.37).</para>
    /// <para>A speed beyond 30 m/s is used, with one warning. The server's flight is left as it is: a take-off without limits
    /// of its own flies at the creature's own run speed. Not yet seen in the game: how a jump looks at speed.</para></summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 0, or no number (also once a speed factor multiplied it).</exception>
    /// <exception cref="NotSupportedException">The entity has no speeds of its own (a prop, a part). A
    /// <see cref="KilnUnavailableException"/>: the native kiln.creatures is older than mod API 0.2.80. Nothing is changed then.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public float? TopSpeed
    {
        get
        {
            var t = Creatures.Tick("CreatureRef");
            var v = new CreaturesNative.Value();
            var rc = t->Get(Entity.Value, CreaturesNative.TopSpeed, 0, &v);
            if (rc == CreaturesNative.InvalidArgument) throw OlderTopSpeed();
            Creatures.Check(rc, rc == CreaturesNative.Unavailable ? Unreadable(CreaturesNative.TopSpeed, 0) : $"entity {Entity}: read TopSpeed");
            return v.Number < 0 ? null : (float)v.Number;
        }
        set
        {
            if (value is { } speed && !(speed >= 0 && speed <= float.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(value), value, "a top speed is 0 m/s or more");
            if (Creatures.IsLate(_owner, "CreatureRef.TopSpeed", static () => Creatures.Tick("CreatureRef"))) return;
            var t = Creatures.Tick("CreatureRef");
            var o = Creatures.RequireOwner(_owner, "TopSpeed");
            if (value is not { } top)
            {
                uint taken = 0;
                var reset = t->Reset(o.Native, Entity.Value, CreaturesNative.TopSpeed, 0, &taken);
                Creatures.Check(reset, $"entity {Entity}: TopSpeed");
                if (taken > 0) Creatures.Changed(Entity, "TopSpeed");
                return;
            }
            var v = new CreaturesNative.Value { Number = top };
            var rc = t->Set(o.Native, Entity.Value, CreaturesNative.TopSpeed, 0, &v);
            if (rc == CreaturesNative.InvalidArgument)
            {
                // The speed itself was checked above. A core that reads top speeds refuses only what a speed factor makes of it.
                var read = new CreaturesNative.Value();
                if (t->Get(Entity.Value, CreaturesNative.TopSpeed, 0, &read) == CreaturesNative.InvalidArgument) throw OlderTopSpeed();
                throw new ArgumentOutOfRangeException(nameof(value), value, $"entity {Entity}: with its speed factor this top speed is no number a body can have");
            }
            if (rc == CreaturesNative.Unavailable)
                throw new NotSupportedException($"entity {Entity}: no top speed: it has no speeds of its own (a prop or a part), or this game build keeps them in another shape");
            Creatures.Check(rc, $"entity {Entity}: TopSpeed");
            Creatures.Changed(Entity, "TopSpeed");
        }
    }

    private KilnUnavailableException OlderTopSpeed() =>
        CreaturesCaps.Older($"entity {Entity}: a top speed needs a newer kiln.creatures than this server's; update Kiln there. Nothing was changed");

    /// <summary>Damage multiplier (DamageMod_Multiplier; DamageMod = base * multiplier + adder).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public float DamageFactor
    {
        get => (float)GetRaw(CreaturesNative.Damage).Number;
        set => SetNumber(CreaturesNative.Damage, value, "DamageFactor");
    }

    /// <summary>Where it roams around and returns to (the AI's home zone centre). Setting it moves an idle creature
    /// there over time (roaming, return home); a vanilla behaviour, not a path command.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public WorldPosition Home
    {
        get
        {
            var v = GetRaw(CreaturesNative.Home);
            return new WorldPosition(v.Vec.X, v.Vec.Y, v.Vec.Z);
        }
        set => SetRaw(CreaturesNative.Home, 0, new CreaturesNative.Value { Vec = new() { X = value.X, Y = value.Y, Z = value.Z } }, "Home");
    }

    /// <summary>Sets how far from its home (metres) the enemy AI chases a target (0: no limit), in the creature's own EnemySettings.
    /// Not every creature has one: the game's spawners give it to theirs, and Kiln to a variant with a leash and to a fighting villager.</summary>
    /// <exception cref="NotSupportedException">It has none, or this game build keeps it in another shape. A <see cref="KilnUnavailableException"/>:
    /// the native kiln.creatures is older than the field. Nothing is written then.</exception>
    internal void SetLeash(double metres)
    {
        if (metres is not (>= 0 and <= float.MaxValue)) throw new ArgumentOutOfRangeException(nameof(metres), metres, "a leash is 0 metres or more");
        var t = Creatures.Tick("CreatureRef");
        var o = Creatures.RequireOwner(_owner, "Leash");
        var v = new CreaturesNative.Value { Number = metres };
        var rc = t->Set(o.Native, Entity.Value, CreaturesNative.Leash, 0, &v);
        // the value is one the field takes, so an older core is the one that does not know the field
        if (rc == CreaturesNative.InvalidArgument)
            throw CreaturesCaps.Older($"entity {Entity}: a chase leash needs a newer kiln.creatures than this server's; update Kiln there. Nothing was changed");
        if (rc == CreaturesNative.Unavailable)
            throw new NotSupportedException($"entity {Entity}: no chase leash: it has no EnemySettings of its own, where the game's AI reads one, or this game build keeps it in another shape (Kiln's log names that)");
        Creatures.Check(rc, $"entity {Entity}: Leash");
        Creatures.Changed(Entity, "Leash");
    }

    /// <summary>Damage susceptibility per kind (1 = normal, 0 = immune, 2 = double).</summary>
    public ResistanceAccess Resistance => new(this);

    /// <summary>Loot labels, slots, the random-loot switch, and the level, node and tier of its death loot.</summary>
    public LootAccess Loot => new(this);

    /// <summary>Enemy AI feature switches (per entity, on top of the template's).</summary>
    public FeatureAccess Features => new(this);

    /// <summary>Private template settings of this one creature (Enemy01BehaviorState by default).</summary>
    public AiAccess Ai => new(Entity, _owner);

    /// <summary>The arsenal (attacks and behaviour rules) its enemy AI uses. Setting it gives the entity a private
    /// EnemyArsenalReference copy: the AI looks the arsenal up by GUID every update. Only arsenals of the same skeleton
    /// family animate correctly (their attack sequences assume the skeleton).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public Guid Arsenal
    {
        get
        {
            var t = Creatures.Tick("CreatureRef.Arsenal");
            var g = new CreaturesNative.GuidBytes();
            uint known = 0;
            Creatures.Check(t->ArsenalOf(Entity.Value, &g, &known), $"entity {Entity}: arsenal");
            return g.ToGuid();
        }
        set => Ai.Set("EnemyArsenalReference.arsenal", value.ToString());
    }

    /// <summary>Drops everything the calling mod changed on this creature (values, AI overrides, its attack override, AI
    /// switch and held target, its circle order, its <see cref="LootAccess.Level"/>, <see cref="LootAccess.Node"/> and
    /// <see cref="LootAccess.Tier"/>).
    /// Returns how many values and AI overrides were dropped. Posts
    /// <see cref="CreatureChangedEvent"/> (<c>Reset</c>) when it dropped anything of the mod's (a value, an AI override,
    /// a held target, an attack override, a readiness hold, the mod's AI switch) or the AI came back on; nothing for a
    /// creature that is gone or that the mod had not changed.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public int Reset()
    {
        if (Creatures.IsLate(_owner, "CreatureRef.Reset", static () => Creatures.Tick("CreatureRef.Reset"))) return 0;  // a late call of an unloaded mod: nothing
        var t = Creatures.Tick("CreatureRef.Reset");
        var o = Creatures.RequireOwner(_owner, "Reset");
        uint a = 0, b = 0;
        t->Reset(o.Native, Entity.Value, 0, 0, &a);
        var empty = default(NativeStr);
        t->AiReset(o.Native, Entity.Value, empty, empty, &b);
        t->SetReady(o.Native, Entity.Value, 0);
        t->SetAttackOverride(o.Native, Entity.Value, null);
        // the switch is the one release whose effect shows on the creature now: read it around the release
        uint aiBefore = 1, aiAfter = 1;
        var switchRc = t->AiSwitchGet(Entity.Value, &aiBefore);
        var switchRead = switchRc == CreaturesNative.Ok;
        t->AiSwitch(o.Native, Entity.Value, 1);
        if (switchRead && t->AiSwitchGet(Entity.Value, &aiAfter) != CreaturesNative.Ok) aiAfter = aiBefore;
        t->TargetPrefer(o.Native, Entity.Value, 0, 0);
        var circle = CircleNative.T;
        var circled = circle != null && circle->Stop(o.Native, Entity.Value) == CreaturesNative.Ok;
        var loot = (uint)DeathLoot.Drop(o.Native, Entity);  // Loot.Level and Loot.Node (managed layers)
        loot += (uint)CreatureModelLayers.Drop(o.Native, Entity);  // Model (managed layer)
        // native drops the target, attack, readiness and switch holds without a count: the managed record has them
        var held = Creatures.DropHolds(o, Entity) != 0 && switchRc != CreaturesNative.NotFound;
        // an event only for a change: values or AI overrides dropped, a hold of the mod's dropped, or the AI back on
        // (nothing for a creature that is gone, or one the mod had not changed)
        if (a + b + loot > 0 || held || circled || (switchRead && aiBefore == 0 && aiAfter != 0)) Creatures.Changed(Entity, "Reset");
        return (int)(a + b + loot);
    }

    /// <summary>Lab only (needs <c>kiln/data/kiln.creatures/force-ready</c>): keeps the creature "ready for gameplay"
    /// so its AI leaves Spawning without a player near. It still cannot walk (no path grid without a player).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX001", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void ForceReady(bool on = true)
    {
        if (Creatures.IsLate(_owner, "CreatureRef.ForceReady", static () => Creatures.Tick("CreatureRef.ForceReady"))) return;
        var t = Creatures.Tick("CreatureRef.ForceReady");
        var o = Creatures.RequireOwner(_owner, "ForceReady");
        Creatures.Check(t->SetReady(o.Native, Entity.Value, on ? 1u : 0u), $"entity {Entity}: force ready");
        Creatures.Held(o, Entity, Creatures.Hold.Ready, on);
    }

    /// <summary>Commands sent as the game's own events (applied in the next sim step).</summary>
    public CreatureCommands Command => new(Entity, _owner);

    /// <summary>The same creature, with changes owned by a named owner instead of the calling mod (data packs).</summary>
    internal CreatureRef As(Creatures.OwnerKey owner) => new(Entity, owner);

    /// <summary>The creature and its entity, for a log line.</summary>
    public override string ToString() => $"creature {Entity}";

    // ---------------------------------------------------------------------------------------------- accessors ----

    /// <summary>Damage susceptibility of one creature, per <see cref="DamageKind"/> (<see cref="Resistance"/>).</summary>
    public sealed class ResistanceAccess
    {
        private readonly CreatureRef _c;
        internal ResistanceAccess(CreatureRef c) => _c = c;

        /// <summary>The creature's susceptibility to this kind of damage: 1 = normal damage taken, 0 = immune, 2 = double.
        /// The setter is a layer of the calling mod, dropped with <see cref="Reset(DamageKind)"/>. Tick thread.</summary>
        /// <param name="kind">The kind of damage.</param>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public float this[DamageKind kind]
        {
            get => (float)_c.GetRaw(CreaturesNative.Resist, (uint)kind).Number;
            set => _c.SetRaw(CreaturesNative.Resist, (uint)kind, new CreaturesNative.Value { Number = value }, $"Resistance[{kind}]");
        }

        /// <summary>Drops the calling mod's change of one kind. A late call (code of the mod after it unloaded: from a thread,
        /// a timer or an await) does nothing (since 1.0).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public void Reset(DamageKind kind)
        {
            if (Creatures.IsLate(_c._owner, "CreatureRef.Resistance.Reset", static () => Creatures.Tick("CreatureRef.Reset"))) return;  // a late call of an unloaded mod: nothing
            _c.ResetField(CreaturesNative.Resist, (uint)kind);
        }
    }

    /// <summary>The loot of one creature (<see cref="Loot"/>): its random loot, and what its death loot fills with.</summary>
    public sealed class LootAccess
    {
        private readonly CreatureRef _c;
        internal LootAccess(CreatureRef c) => _c = c;

        /// <summary>RandomLoot.defaultLabels: the loot label collection its drops are rolled from.</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public Guid Labels
        {
            get => _c.GetRaw(CreaturesNative.LootLabels).Guid.ToGuid();
            set => _c.SetRaw(CreaturesNative.LootLabels, 0, new CreaturesNative.Value { Guid = CreaturesNative.GuidBytes.From(value) }, "Loot.Labels");
        }

        /// <summary>How many loot slots are rolled (min, max).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public (int Min, int Max) Slots
        {
            get
            {
                var v = _c.GetRaw(CreaturesNative.LootSlots).Vec;
                return ((int)v.X, (int)v.Y);
            }
            set => _c.SetRaw(CreaturesNative.LootSlots, 0, new CreaturesNative.Value { Vec = new() { X = value.Min, Y = value.Max } }, "Loot.Slots");
        }

        /// <summary>No random loot (the game's own switch, <c>RandomLoot.disableRandomLoot</c>). It stops the random part only:
        /// what the creature's own drop table gives still comes. For an empty body cancel its <see cref="EntityDropsEvent"/>.</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public bool Disabled
        {
            get => _c.GetRaw(CreaturesNative.LootDisabled).Number != 0;
            set => _c.SetRaw(CreaturesNative.LootDisabled, 0, new CreaturesNative.Value { Number = value ? 1 : 0 }, "Loot.Disabled");
        }

        /// <summary>The level its death loot fills at, or null for the game's (the container takes the creature's level as
        /// it appears): to drop loot of another level than the creature's own. Set, it is
        /// put on each container the creature drops (and on its corpse when the corpse becomes the loot) at the latest as a
        /// player first opens it, before it fills: the item level of its drop-table items and where its random items start.
        /// Each item's own level range still bounds it, and the container's level maximum. A layer of the calling mod
        /// (the newest mod's value wins; null drops yours, as do <see cref="CreatureRef.Reset()"/> and unloading). It may be
        /// set until the creature's loot appears, from an <see cref="EntityDeathEvent"/> handler too. The 25 enemy
        /// containers that fill as they appear (materials, mostly) have filled before Kiln can set it:
        /// <see cref="EntityDropsEvent.Filled"/>. Applied through <see cref="EntityDropsEvent.LootLevel"/> by Kiln's handler
        /// at <see cref="EventPriority.Highest"/>, so mods' handlers at the other priorities see it. Tick thread. Since
        /// 0.2.0-dev.32.37.</summary>
        /// <exception cref="ArgumentOutOfRangeException">The level is below 1.</exception>
        [TickThreadOnly]
        public int? Level
        {
            get => DeathLoot.Level(_c.Entity);
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), value, "a loot level is 1 or more (null: the game's)");
                Set(value, static (o, e, v) => DeathLoot.SetLevel(o, e, v), "Loot.Level");
            }
        }

        /// <summary>The scene loot node its death loot rolls with, or null for the game's: the place whose random-loot table
        /// (<c>randomLoot</c> <c>game:world_*</c>) the container it drops fills with. That table's loot tags pick the
        /// tagged groups of the container's drop table (an enemy's tier groups follow the area this way), and its level and
        /// rarity modes apply to the random items. A node is the last 8 hex digits of a <c>game:world_&lt;guid&gt;_&lt;node&gt;</c>
        /// id, or <see cref="EntityDropsEvent.LootNode"/> read on a container at that place; to pick a tier by number, use
        /// <see cref="Tier"/>. Put on each container the creature drops as <see cref="Level"/> is. A layer of the calling mod;
        /// with a <see cref="Tier"/> too, the newer of the two is used. Tick thread. Since 0.2.0-dev.32.37.</summary>
        /// <exception cref="ArgumentOutOfRangeException">The node is 0.</exception>
        [TickThreadOnly]
        public uint? Node
        {
            get => DeathLoot.Node(_c.Entity);
            set
            {
                if (value == 0) throw new ArgumentOutOfRangeException(nameof(value), value, "a loot node is not 0 (null: the game's)");
                Set(value, static (o, e, v) => DeathLoot.SetNode(o, e, v), "Loot.Node");
            }
        }

        /// <summary>The tier its death loot drops, or null for the game's (the area's): tier N is the N-th group of the
        /// container's drop table that drops only at some places (<see cref="EntityDropsEvent.LootTiers"/>; an enemy table
        /// such as <c>game:lootcontainer_enemy_fogger_ranger</c> has seven, scrap to celestium arrows). Kiln gives the
        /// container a loot node of the world that picks that tier (<see cref="EntityDropsEvent.LootTier"/>): above the
        /// table's tiers is its highest. Put on each container the creature drops as <see cref="Level"/> is; the item level
        /// stays <see cref="Level"/>'s. A layer of the calling mod; with a <see cref="Node"/> too, the newer of the two is
        /// used. Tick thread. Since 0.2.0-dev.32.37.</summary>
        /// <exception cref="ArgumentOutOfRangeException">The tier is below 1.</exception>
        [TickThreadOnly]
        public int? Tier
        {
            get => DeathLoot.Tier(_c.Entity);
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), value, "a loot tier is 1 or more (null: the game's)");
                Set(value, static (o, e, v) => DeathLoot.SetTier(o, e, v), "Loot.Tier");
            }
        }

        private void Set<T>(T? value, Func<ulong, EntityId, T?, bool> store, string what) where T : struct
        {
            if (Creatures.IsLate(_c._owner, $"CreatureRef.{what}", () =>
                {
                    Services.RequireTickThread($"CreatureRef.{what}");
                    if (value is not null && !_c.Exists) throw new KeyNotFoundException($"entity {_c.Entity}: {what}: no such creature");
                }))
                return;  // a late call of an unloaded mod: nothing
            Services.RequireTickThread($"CreatureRef.{what}");
            var o = Creatures.RequireOwner(_c._owner, $"CreatureRef.{what}");
            if (value is not null && !_c.Exists) throw new KeyNotFoundException($"entity {_c.Entity}: {what}: no such creature");
            if (store(o.Native, _c.Entity, value)) Creatures.Changed(_c.Entity, what);
        }
    }

    /// <summary>The enemy AI feature switches of one creature (<see cref="Features"/>).</summary>
    public sealed class FeatureAccess
    {
        private readonly CreatureRef _c;
        internal FeatureAccess(CreatureRef c) => _c = c;

        /// <summary>The features this entity has on top of / against its template (per-entity masks).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public EnemyFeatures Enabled => (EnemyFeatures)(uint)_c.GetRaw(CreaturesNative.FeaturesOn).Number;

        /// <summary>The features switched off for this entity, against its template (see <see cref="Enabled"/>).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public EnemyFeatures Disabled => (EnemyFeatures)(uint)_c.GetRaw(CreaturesNative.FeaturesOff).Number;

        /// <summary>Switches features on for this entity (the calling mod's layer; layers of several mods combine).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public void Enable(EnemyFeatures f) => _c.SetRaw(CreaturesNative.FeaturesOn, 0, new CreaturesNative.Value { Number = (uint)f }, "Features.Enable");

        /// <summary>Switches features off for this entity (e.g. FleeHome | ReturnHome: never runs home).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public void Disable(EnemyFeatures f) => _c.SetRaw(CreaturesNative.FeaturesOff, 0, new CreaturesNative.Value { Number = (uint)f }, "Features.Disable");

        /// <summary>Drops the calling mod's feature changes. A late call (code of the mod after it unloaded: from a thread, a
        /// timer or an await) does nothing (since 1.0).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.creatures")]
        public void Reset()
        {
            if (Creatures.IsLate(_c._owner, "CreatureRef.Features.Reset", static () => Creatures.Tick("CreatureRef.Reset"))) return;  // a late call of an unloaded mod: nothing
            _c.ResetField(CreaturesNative.FeaturesOn, 0);
            _c.ResetField(CreaturesNative.FeaturesOff, 0);
        }
    }

    internal void ResetField(uint field, uint index)
    {
        var t = Creatures.Tick("CreatureRef.Reset");
        var o = Creatures.RequireOwner(_owner, "Reset");
        uint n = 0;
        t->Reset(o.Native, Entity.Value, field, index, &n);
        if (n > 0) Creatures.Changed(Entity, "Reset");
    }
}

/// <summary>Private template settings of one creature: field paths of a template component, by the game's reflection
/// ("aggroSetup.viewRange", "combatSetup.cooldownGroups[0].cooldown", "guardSetup.canGuardPlayer",
/// "fleeSetup.maxFleeDuration"). The first <see cref="Set(string, string)"/> gives the entity its own copy of that component; other
/// creatures of the template keep the shared data. Paths may name the component first
/// ("Aggro.applyEnemyValue", "EnemyScaling.enemyLevelScaling.health"); without one it is Enemy01BehaviorState.
/// <para>Only components whose values a template gives have such settings: Enemy01BehaviorState, EnemyArsenalReference,
/// Aggro, EnemyScaling, EnemyAiming, FleeSensor, EnemyPhases, HitReactionBehavior, Locomotion, PathWalker, SubEntities and
/// the like. One that exists only per creature (Health, Movement, FriendSensor) has none: <see cref="Get(string)"/> and
/// <see cref="Set(string, string)"/> throw <see cref="NotSupportedException"/>, as for a component this creature lacks.</para></summary>
public readonly unsafe struct AiAccess
{
    private readonly EntityId _e;
    private readonly Creatures.OwnerKey _owner;
    internal AiAccess(EntityId e, Creatures.OwnerKey owner)
    {
        _e = e;
        _owner = owner;
    }

    private static readonly string[] KnownComponents =
        ["Enemy01BehaviorState", "EnemyArsenalReference", "Aggro", "EnemyScaling", "EnemyAiming", "FleeSensor",
         "EnemyPhases", "HitReactionBehavior", "Locomotion", "PathWalker", "SubEntities"];

    internal static (string component, string path) Split(string path)
    {
        var dot = path.IndexOf('.');
        if (dot > 0)
        {
            var head = path[..dot];
            if (KnownComponents.Contains(head, StringComparer.OrdinalIgnoreCase) || (char.IsUpper(head[0]) && !head.Contains('[')))
                return (head, path[(dot + 1)..]);
        }
        return ("Enemy01BehaviorState", path);
    }

    /// <summary>Sets a field (text: numbers, true/false, enum names, flags "A|B" or "+A -B", GUIDs, seconds for
    /// keen::Time). Throws <see cref="ArgumentException"/> for unknown paths or values (kiln.log has the reason).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Set(string path, string value)
    {
        if (Creatures.IsLate(_owner, "Ai.Set", () =>
            {
                Creatures.Tick("Ai.Set");
                _ = Split(path);
            }))
            return;  // a late call of an unloaded mod: nothing
        var t = Creatures.Tick("Ai.Set");
        var o = Creatures.RequireOwner(_owner, "Ai.Set");
        var (c, p) = Split(path);
        var cs = new CreaturesNative.Utf8(c);
        var ps = new CreaturesNative.Utf8(p);
        var vs = new CreaturesNative.Utf8(value);
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
        fixed (byte* d = vs.Bytes)
            Creatures.Check(t->AiSet(o.Native, _e.Value, cs.Str(a), ps.Str(b), vs.Str(d)), $"entity {_e}: Ai.Set {c}.{p} = {value}");
        Creatures.Changed(_e, $"Ai.{c}.{p}");
    }

    /// <summary>Sets a numeric field (as <see cref="Set(string, string)"/> does, with the number written as text).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Set(string path, double value) => Set(path, value.ToString("R", CultureInfo.InvariantCulture));
    /// <summary>Sets a boolean field (as <see cref="Set(string, string)"/> does, with "true" or "false").</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Set(string path, bool value) => Set(path, value ? "true" : "false");

    /// <summary>The field as this entity reads it now (its copy, else the shared template).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public string Get(string path) => Get(path, out _);

    /// <summary>The field as this entity reads it now, and whether it comes from this entity's private copy.</summary>
    /// <param name="path">The field path (see <see cref="AiAccess"/>).</param>
    /// <param name="isPrivate">True when the entity reads its own copy of the component, false for the shared template data.</param>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public string Get(string path, out bool isPrivate)
    {
        var t = Creatures.Tick("Ai.Get");
        var (c, p) = Split(path);
        var cs = new CreaturesNative.Utf8(c);
        var ps = new CreaturesNative.Utf8(p);
        var buf = stackalloc byte[256];
        nuint len = 0;
        uint priv = 0;
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
            Creatures.Check(t->AiGet(_e.Value, cs.Str(a), ps.Str(b), buf, 256, &len, &priv), $"entity {_e}: Ai.Get {c}.{p}");
        isPrivate = priv != 0;
        return System.Text.Encoding.UTF8.GetString(buf, (int)len);
    }

    /// <summary>The field as a number: <see cref="Get(string)"/> parsed with the invariant culture. Throws
    /// <see cref="FormatException"/> when the field is not a number.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public double GetNumber(string path) => double.Parse(Get(path), CultureInfo.InvariantCulture);

    /// <summary>Several fields at once.</summary>
    public void Override(Action<AiAccess> edit) => edit(this);

    /// <summary>Drops the calling mod's AI overrides (one path, one component, or all). The entity reads the shared
    /// template again once no override is left.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public int Reset(string? pathOrComponent = null)
    {
        if (Creatures.IsLate(_owner, "Ai.Reset", static () => Creatures.Tick("Ai.Reset"))) return 0;
        var t = Creatures.Tick("Ai.Reset");
        var o = Creatures.RequireOwner(_owner, "Ai.Reset");
        string c = "", p = "";
        if (!string.IsNullOrEmpty(pathOrComponent))
        {
            if (pathOrComponent.Contains('.')) (c, p) = Split(pathOrComponent);
            else if (KnownComponents.Contains(pathOrComponent, StringComparer.OrdinalIgnoreCase)) c = pathOrComponent;
            else (c, p) = ("Enemy01BehaviorState", pathOrComponent);
        }
        var cs = new CreaturesNative.Utf8(c);
        var ps = new CreaturesNative.Utf8(p);
        uint n = 0;
        fixed (byte* a = cs.Bytes)
        fixed (byte* b = ps.Bytes)
            t->AiReset(o.Native, _e.Value, cs.Str(a), ps.Str(b), &n);
        if (n > 0) Creatures.Changed(_e, "Ai.Reset");
        return (int)n;
    }
}

/// <summary>Commands for one creature, sent as the game's own events in the next sim step. Effects need the AI to run
/// (a player near on a dedicated server): see docs/kiln/services/creatures.md.</summary>
public readonly unsafe struct CreatureCommands
{
    private readonly EntityId _e;
    private readonly Creatures.OwnerKey _owner;
    internal CreatureCommands(EntityId e, Creatures.OwnerKey owner)
    {
        _e = e;
        _owner = owner;
    }

    // False for a late call (code of an unloaded mod, through a handle it kept or one made late): nothing is sent, from
    // any thread, and the member does nothing else either.
    private bool Send(uint kind, EntityId target, float value = 0, uint pool = 0,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "")
    {
        if (Creatures.IsLate(_owner, "CreatureCommands." + member, static () => Creatures.Tick("Creature command"))) return false;
        var t = Creatures.Tick("Creature command");
        var c = new CreaturesNative.Command
        {
            Size = (uint)sizeof(CreaturesNative.Command), Kind = kind, Entity = _e.Value, Target = target.Value,
            Value = value, Pool = pool,
        };
        Creatures.Check(t->SendCommand(&c), $"entity {_e}: command {kind}");
        return true;
    }

    /// <summary>"Attack that": adds threat on the target (AddThreatTargetEvent; the threat system picks it).</summary>
    /// <seealso cref="CreatureRef.Target"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Attack(EntityId target, float threat = 1000) => Send(CreaturesNative.CmdAttack, target, threat);

    /// <summary>Guard (follow and protect) an entity, a player for companions: the game's StartGuardingEvent (its
    /// Guard state walks to the target) kept by Kiln with <see cref="GuardOptions.Default"/> (order kept, home follows,
    /// catch-up teleport, defend and assist). The order belongs to the calling mod and ends with
    /// <see cref="StopGuarding"/>, <see cref="Stay"/>, the guard's or the target's despawn, or the mod's unload.</summary>
    /// <seealso cref="Creatures.GuardOrders"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Guard(EntityId target) => Guard(target, GuardOptions.Default);

    /// <summary>Guard with explicit options (<see cref="GuardOptions.EventOnly"/> = only the game's event).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Guard(EntityId target, GuardOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (target.IsNone || target.Equals(_e)) throw new ArgumentException($"entity {_e}: cannot guard {target}");
        if (!Send(CreaturesNative.CmdGuard, target)) return;
        Guarding.Start(_e, target, options, _owner.IsNone ? Creatures.OwnerKey.Named("kiln.creatures") : _owner);
    }

    /// <summary>Stop guarding (StopGuardingEvent, sent again until the game cleared it); ends Kiln's guard order (its
    /// home goes back).</summary>
    /// <seealso cref="Creatures.GuardOrders"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void StopGuarding(EntityId target)
    {
        if (!Send(CreaturesNative.CmdStopGuard, target)) return;
        Guarding.Stop(_e, target);
        Guarding.StopSent(_e, target);
    }

    /// <summary>Stay here: stops guarding whom it guards and sets its home to where it stands.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Stay()
    {
        var e = _e;
        var owner = _owner;
        // a late call of an unloaded mod: nothing (the retired instance's own call: 33.23's read of the creature first)
        if (Creatures.IsLate(_owner, "CreatureCommands.Stay", () => RequireInspect(e, owner))) return;
        var c = new CreatureRef(_e, _owner);
        var info = RequireInspect(_e, _owner);
        if (!info.Guard.IsNone) StopGuarding(info.Guard);
        Guarding.Stop(_e, EntityId.None);  // Kiln's order too (the game may have dropped its guard target already)
        if (World.TryGetPosition(_e, out var p)) c.Home = p;
    }

    // Stay's read before it acts (as in 33.23): the creature as it is now; one not in the world throws.
    private static CreatureInfo RequireInspect(EntityId e, Creatures.OwnerKey owner) =>
        new CreatureRef(e, owner).Inspect() ?? throw new KeyNotFoundException($"entity {e}: no such entity");

    /// <summary>Move toward a position: its home zone moves there (roaming / return home walk it over). Not a
    /// direct path command: the enemy AI has none.</summary>
    /// <seealso cref="CreatureRef.Home"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void MoveTo(WorldPosition position) => new CreatureRef(_e, _owner).Home = position;

    /// <summary>Restore health over <paramref name="seconds"/> (RestoreEnemyHealthEvent).</summary>
    /// <seealso cref="Combat.GetHealth"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void Heal(float seconds = 3) => Send(CreaturesNative.CmdHeal, EntityId.None, seconds);

    /// <summary>Makes this creature the controller of <paramref name="target"/> for a short hold: the game's
    /// <c>RegisterControlledCombatTargetEvent</c>, which the game itself sends only from a player's own attacks.
    /// The creature's <c>ControlCombatTarget</c> keeps <paramref name="target"/> only while the action the creature is running
    /// when the command arrives keeps running (an idle creature: until it starts one); meanwhile a target with enemy AI is
    /// held in <see cref="EnemyState.ControlledByAttack"/>. <see cref="EntityId.None"/> releases. Sent in the next sim step,
    /// applied by the game in the step after; <see cref="CreatureRef.ControlledTarget"/> reads it back at once.</summary>
    /// <remarks>
    /// <para>It is not a companion's combat target: to make a creature fight <paramref name="target"/>, use
    /// <see cref="Attack"/> or <see cref="CreatureRef.PreferTarget"/> (read back with <see cref="CreatureRef.Target"/>).</para>
    /// <para>A creature without <c>ControlCombatTarget</c> or <c>Actor</c> (animals, wildlife, villagers and a few enemy
    /// templates) ignores it, as the game does: the call still succeeds, and <see cref="CreatureRef.ControlledTarget"/> reads
    /// null there.</para>
    /// <para>Host only (a dedicated server or a hosting client): the game does not send the hold to joined clients, where
    /// <see cref="CreatureRef.ControlledTarget"/> reads null.</para>
    /// </remarks>
    /// <seealso cref="CreatureRef.ControlledTarget"/>
    [TickThreadOnly]
    [RequiresCapability("kiln.creatures")]
    public void ControlTarget(EntityId target) => Send(CreaturesNative.CmdControl, target);
}
