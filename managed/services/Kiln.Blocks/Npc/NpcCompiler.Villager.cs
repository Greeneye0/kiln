// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour (1.0): a villager's fighting mind. A villager has two brains (docs/kiln/services/villager-combat.md,
// "The two brains"): his villager worker, which runs his day (routine, work, sleep, talk, the way home) and which nothing here touches, and
// the enemy brain his combat body (NpcCombat) gives him, which runs only while a mod's order makes him fight. These fields tune that second
// brain as they tune a creature's: its AI values and feature switches as layers on his entity, his faction and a target picker while he
// fights, a brain of Kiln's that drives him while he fights, an attack picker over game sequences, and the behaviour's own attacks, rules
// and phases on the arsenal his fight order gives him (an arsenal of his own from his style's: VillagerArsenals; VillagerMinds runs them).
// What has no reader on a villager is refused by field, with the reason, never dropped; a motion his graph lacks is taken with a warning.
// The npc file the boot build reads stays as it was.
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class NpcCompiler
{
    // The enemy brain's motions whose state his graph lacks, and the field that names each one's sequence. His graph is the villager's with
    // the player's melee, block, hit, stun and combat idle merged in; docs/re/villager-combat.md 1.6 has every motion's state from the
    // game's data. The rest of them (sleep, idle turn, block) are there. Without a state he does it with no motion to see.
    private static readonly (EnemyFeatures Feature, string Field, string? Brain)[] VillagerLacks =
    [
        (EnemyFeatures.UseTaunt, "tauntSetup.tauntSequence", null),
        (EnemyFeatures.CallForHelp, "callForHelpSequence", null),
        (EnemyFeatures.ShowSpawnSequence, "spawnSequence", "companion"),   // the other brains' show plays Idle
    ];
    // What a flee plays: the brains' own is a state of their creature's graph. His has Walk, as a body of a mod's own does (TemplateFields).
    private const string FleeMotion = "fleeSetup.fleeAnimation";

    /// <summary>His fighting mind, or null when the block has neither <c>ai</c> nor <c>behaviour</c>.</summary>
    private static VillagerMind? VillagerMindOf(BlockContext ctx, Lowered low, string name, string key, NpcBlock n, string cloneName, Guid cloneGuid)
    {
        if (n.AI == null && n.Behaviour == null) return null;
        if (n.Combat is not { } combat)
            throw new BlockError(ctx.Block, n.AI != null ? "ai" : "behaviour",
                "a villager's ai and behaviour tune the enemy brain his combat body gives him, which runs while a mod's order makes him fight: " +
                "give him one (combat), or leave them out. His day, his walks and his place are his routine's (routine); a friendly fighter of " +
                "your own is a creature block with ai.faction = PlayerAlly");
        var mod = ctx.Mod.Id;
        static ModContext? Context(string id) => ModContext.CurrentMod is { } current && current.Info.Id == id
            ? current : Mods.Get(id)?.Info is { } info ? ModContext.FindLive(info) : null;
        var live = Context(mod);
        ModContext? targetContext = null, filterContext = null, attackContext = null, brainContext = null;
        // DefineNpc checked the brain is one of VillagerCombatBlock.Brains, each an AIs premade
        var brainAi = AIs.All.First(p => p.Key == combat.Brain.ToLowerInvariant());

        // ---- the AI: his enemy brain's values and switches ----
        AIBlock? ai = null;
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var on = EnemyFeatures.None;
        var off = EnemyFeatures.None;
        List<ArsenalRule> fleeRules = [];
        Func<NpcView, EntityId>? pickTarget = null;
        if (n.AI != null)
        {
            var part = PartOf<AIBlock>(ctx, n.AI, null, name, "ai");
            ai = part.Block;
            var source = Context(part.Mod);
            if (ai.PickTarget != null && ai.PickTargetName != null)
                throw new BlockError(ctx.Block, "ai.pickTarget", "a target picker from code or by name, not both");
            if (ai.SenseFilterName is { } filterName && ai.SenseFilter == null)
            {
                var filter = AiRuntime.FindFilter(part.Mod, filterName, out filterContext)
                    ?? throw new BlockError(ctx.Block, "ai.senseFilter", $"no sense filter {filterName} registered for {part.Mod}");
                ai = ai with { SenseFilterName = null, SenseFilter = filter };
            }
            if (ai.SenseFilter is { } filterFn) filterContext ??= ModContext.OwnerOf(filterFn) ?? source;
            CheckAi(ctx, ai, "ai");
            if (ai.Template is { } t && !string.Equals(t, brainAi.Template, StringComparison.OrdinalIgnoreCase))
                throw new BlockError(ctx.Block, "ai.template",
                    $"his enemy brain is {brainAi.Template}'s (combat.brain \"{combat.Brain}\"), built into his body before the game starts: " +
                    $"an AI of {t} has no body to run in. Leave template out, or choose his brain with combat.brain ({string.Join(", ", VillagerCombatBlock.Brains)})");
            // the game reads DynamicEnemy01BehaviorState.enabledFeatures, where the order's switch is, before disabledFeatures
            const string fights = "a villager with a combat body fights when a mod's order makes him (VillagerCombat.Fight), whose switch the game reads before this one, so it would change nothing: one who never fights needs no combat body; leave combat out";
            if (ai.Fights == false) throw new BlockError(ctx.Block, "ai.fights", fights);
            off = AiLowering.Disabled(ai);
            if ((off & EnemyFeatures.Combat) != 0) throw new BlockError(ctx.Block, "ai.disable", fights);
            on = AiLowering.Enabled(ai);
            // his villager worker and his enemy brain write the same movement and animation: only an order hands him from one to the other
            if ((on & EnemyFeatures.Combat) != 0)
                throw new BlockError(ctx.Block, "ai.enable", "Combat: both his brains would move him at once. A mod's order turns it on for him and rests the other (VillagerCombat.Fight)");
            fleeRules = AiLowering.Rules(ai, name);
            // AIs.Heavy supplies 40 as a preset. The boot body already has that arrival radius.
            // Writing it here would claim a chase limit and could override an actual return-home setting.
            if (ai.Leash is { } leash)
            {
                const string problem = "a villager has no EnemySettings chase leash. homeZoneSetup.radius sets only where his walk home ends";
                if (ai.Key != AIs.Heavy.Key || leash != brainAi.Leash)
                    throw new BlockError(ctx.Block, "ai.leash", problem);
                low.AfterCommit(() => BlocksBridge.Log(LogLevel.Warn,
                    $"blocks: {mod}: npc {name}: ai.leash: {problem}. The heavy preset's {leash} m is already the body's arrival radius"));
            }
            if (ai.Moves == false) off |= EnemyFeatures.Move | EnemyFeatures.Roaming | EnemyFeatures.Patrol | EnemyFeatures.Run;
            on &= ~off;
            foreach (var (k, v) in AiValues(ai with { Leash = null })) values[k] = v;
            pickTarget = NpcRuntime.Callback(NpcRuntime.Targets, ai.PickTarget, ai.PickTargetName, source, out targetContext);
            if (pickTarget == null && ai.PickTargetName != null)
                throw new BlockError(ctx.Block, "ai.pickTarget", "the target picker was unloaded");
        }

        // ---- the behaviour: a brain of Kiln's while he fights, and the attacks a picker or that brain names ----
        BehaviourBlock? bh = null;
        Func<NpcBrain>? brain = null;
        Func<NpcView, string?>? pickAttack = null;
        var attacks = new SortedDictionary<string, VillagerMindAttack>(StringComparer.Ordinal);
        var ownAttacks = new List<(string Name, AttackBlock Block, int Index)>();
        if (n.Behaviour != null)
        {
            var part = PartOf<BehaviourBlock>(ctx, n.Behaviour, null, name, "behaviour");
            bh = part.Block;
            var source = Context(part.Mod);
            // An unqualified attack inside a library's behaviour is local to the library. CheckBehaviour
            // and the sequence map must resolve exactly the same part, even on a name collision.
            if (part.Mod != mod && bh.Attacks is { Count: > 0 } nested)
                bh = bh with
                {
                    Attacks = nested.Select(a => a?.Name is { } n && !n.Contains(':') && !IsPremade<AttackBlock>(n)
                        ? (PartRef<AttackBlock>)$"{part.Mod}:{n}" : a!).ToArray(),
                };
            if (bh.PickAttack != null && bh.PickAttackName != null)
                throw new BlockError(ctx.Block, "behaviour.pickAttack", "an attack picker from code or by name, not both");
            CheckBehaviour(ctx, bh, "behaviour", used: true);
            if (bh.Template != null)
                throw new BlockError(ctx.Block, "behaviour.template",
                    $"an arsenal starts from one other, and a villager's starts from his fight style's moves (combat.styles). For an attack of {bh.Template}, give one of attacks its sequence");
            // his attacks come after his style's moves in one arsenal (the game keeps 32 per creature)
            var room = MaxArsenalAttacks - VillagerMoves.Styles.Max(st => st.Landing.Count);
            if (bh.Attacks is { Count: var count } && count > room)
                throw new BlockError(ctx.Block, "behaviour.attacks", $"{count} attacks: his arsenal holds {MaxArsenalAttacks}, and his fight style's moves take up to {MaxArsenalAttacks - room} of them, so {room} are his");
            brain = NpcRuntime.Callback(NpcRuntime.Brains, bh.Brain, bh.BrainName, source, out brainContext);
            pickAttack = NpcRuntime.Callback(NpcRuntime.AttackPicks, bh.PickAttack, bh.PickAttackName, source, out attackContext);
            if (brain == null && bh.BrainName != null)
                throw new BlockError(ctx.Block, "behaviour.brain", "the brain was unloaded");
            if (pickAttack == null && bh.PickAttackName != null)
                throw new BlockError(ctx.Block, "behaviour.pickAttack", "the attack picker was unloaded");
            var list = bh.Attacks ?? [];
            for (var i = 0; i < list.Count; i++)
            {
                var path = $"behaviour.attacks[{i}]";
                var a = ctx.Part(list[i], path);
                // without a sequence, Kiln makes one that plays this state: as on a creature with a game's body, a state of the game's graph
                if (a.Sequence == null && a.Plays is { IsGame: false, EngineName: null } state)
                    throw new BlockError(ctx.Block, $"{path}.plays", $"\"{state}\" is a state of this mod's, and his graph is the game's: name one of its states by GUID (one of the player's melee states his styles bring, say), or give the attack a game sequence");
                ownAttacks.Add((a.Name ?? $"attack{i}", a, i));
            }
            if (pickAttack != null && ownAttacks.Count == 0)
                throw new BlockError(ctx.Block, "behaviour.pickAttack", "a villager's attack picker names one of the behaviour's attacks, and it has none");
            if (NpcPerception.Problem(bh.Perception) is { } wrong) throw new BlockError(ctx.Block, "behaviour.perception", wrong);
            if (bh.Perception != new NpcPerceptionPolicy() && brain == null)
                throw new BlockError(ctx.Block, "behaviour.perception", "perception is how a brain sees: this behaviour has no brain, and his enemy brain sees as the game decides");
        }
        var pickEvery = bh?.PickEvery ?? ai?.PickEvery ?? 0.25;

        // The NPC owns its layers. Code runs under its own load, even in a referenced part.
        var info = new NpcCreature
        {
            Mod = mod, Name = name, Variant = $"{mod}:{name}", Template = cloneName, Owner = Creatures.OwnerKey.Named($"blocks:{mod}:npc:{key}"),
            // no TemplateGuid: NpcRuntime's poll never takes him; VillagerMinds starts his brain while he fights, and stops it after
            Brain = brain, Sight = ai?.Sight ?? 30, Faction = ai?.Faction, Perception = bh?.Perception ?? new NpcPerceptionPolicy(), Context = brainContext,
        };
        foreach (var (aname, a, i) in ownAttacks)
        {
            var sequence = a.Sequence ?? AttackSequence(ctx, low, mod, key, name, aname, a, $"behaviour.attacks[{i}]", null, info);
            attacks[aname] = new VillagerMindAttack(sequence, a.Range, a.MinRange, a.Cooldown, a.Chance);
            info.AttackSequences[aname] = sequence;
        }

        // ---- his own attacks, rules and phases: on the arsenal his fight order gives him ----
        VillagerAdditions? own = null;
        var ownRules = new List<ArsenalRule>();
        var shown = on;
        var flees = fleeRules.Count > 0;
        if (ownAttacks.Count > 0 || bh?.Rules is { Count: > 0 } || flees)
        {
            var names = ownAttacks.Select(x => x.Name).ToList();
            var phases = bh?.Phases?.ToHashSet(StringComparer.Ordinal);
            var after = AfterFlee(name);
            ownRules = ArsenalRules(ctx, low, mod, key, name, bh?.Rules ?? [], phases, names, info, [.. fleeRules, after], act =>
            {
                flees |= Flees(act);
                shown |= TurnsOn(act);
            });
            var below = fleeRules.Count > 0;
            if (flees && !ownRules.Any(EndsFleeWait)) fleeRules.Add(after);
            if (ownRules.Count + fleeRules.Count > MaxArsenalRules)
                throw new BlockError(ctx.Block, below ? "ai.flee.below" : "behaviour.rules",
                    $"his arsenal holds {MaxArsenalRules} rules (the game keeps that many per creature), the behaviour has {ownRules.Count}, and running away adds {fleeRules.Count}: " +
                    (below ? "one that starts it and one that takes him back after it" : "one that takes him back after it"));
            ownRules.AddRange(fleeRules);
            own = new VillagerAdditions
            {
                Name = $"{mod}: npc {name}", Mod = mod, Key = key, Owner = info.Owner, Context = live,
                Attacks = ownAttacks.Select(x => ArsenalAttackOf(mod, x.Name, x.Block, attacks[x.Name].Sequence)).ToList(),
                Rules = ownRules,
            };
        }

        // ---- the motions of his enemy brain ----
        bool Tuned(string field) => values.Keys.Any(k => VillagerMind.Bare(k).Equals(field, StringComparison.OrdinalIgnoreCase));
        if (flees && !Tuned(FleeMotion)) values[FleeMotion] = AnimState.Walk.Guid(mod)!.Value.ToString();
        var without = EnemyFeatures.None;
        foreach (var (feature, field, of) in VillagerLacks)
        {
            if ((shown & feature) == 0 || of != null && of != brainAi.Key || Tuned(field)) continue;
            without |= feature;
            low.AfterCommit(() => BlocksBridge.Log(LogLevel.Warn,
                $"blocks: {mod}: npc {name}: {feature}: {brainAi.Template}'s motion for it is a state his graph does not have, so nothing is seen of it. Set ai.tune[\"{field}\"] to a game sequence his graph can play"));
        }
        low.Json["villagerMind"] = new JsonObject
        {
            ["brainOf"] = brainAi.Key,
            ["values"] = new JsonObject(values.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
            ["enable"] = on.ToString(), ["disable"] = off.ToString(), ["withoutMotion"] = without.ToString(), ["faction"] = ai?.Faction?.ToString(),
            ["relations"] = ai?.Relations is { Count: > 0 }, ["senseFilter"] = ai?.SenseFilter != null || ai?.SenseFilterName != null,
            ["pickTarget"] = pickTarget != null, ["pickAttack"] = pickAttack != null, ["pickEvery"] = pickEvery, ["brain"] = brain != null,
            ["attacks"] = new JsonObject(attacks.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value.Sequence.ToString()))),
            ["rules"] = new JsonArray(ownRules.Select(r => (JsonNode)new JsonObject { ["name"] = r.Name, ["on"] = r.When.ToString(), ["every"] = r.Every, ["cooldown"] = r.Cooldown,
                ["when"] = new JsonArray(r.If.Select(x => (JsonNode)Shown(x.Json)).ToArray()), ["do"] = new JsonArray(r.Do.Select(x => (JsonNode)Shown(x.Json)).ToArray()) }).ToArray()),
            ["phases"] = new JsonArray((bh?.Phases ?? []).Select(x => (JsonNode)x).ToArray()),
            ["ownArsenal"] = own != null,
        };
        return new VillagerMind
        {
            Mod = mod, Name = name, Key = key, Clone = cloneGuid, Info = info, Ai = ai, Values = values, Enable = on, Disable = off, Faction = ai?.Faction,
            PickTarget = pickTarget, PickAttack = pickAttack, PickEvery = pickEvery, Attacks = attacks, Own = own,
            Definition = live, TargetContext = targetContext, AttackContext = attackContext, FilterContext = filterContext,
            Owners = new[] { live, brainContext, targetContext, attackContext, filterContext }.OfType<ModContext>().Distinct().ToArray(),
            Instance = live?.Info ?? Mods.Get(mod)?.Info,
        };
    }

    // The game's per-creature tables (DynamicEnemy01BehaviorState.attackExecutionCount, nextBehaviorCheckTime) have 32 places each.
    private const int MaxArsenalAttacks = 32, MaxArsenalRules = 32;

    // The game's flee ends in WaitAfterFlee, and there a creature cowers until something hits it: only IsFinished takes it on, and that state
    // never raises it (docs/re/villager-combat.md 1.6). This is the game's own rule for the creatures it does not let cower (its birds).
    private static ArsenalRule AfterFlee(string name) => new()
    {
        Name = $"{name}.afterFlee", When = RuleMode.OnEnterState, Every = 0,
        If = [Is.InState(EnemyState.WaitAfterFlee)], Do = [Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))],
    };

    // A rule of the mod's own that ends that wait: the mod decides when.
    private static bool EndsFleeWait(ArsenalRule r) =>
        r.If.Any(c => Text(c.Json["type"]) == "StateConstrain" && c.Json["negated"]?.ToString() != "true" && c.Json["states"] is JsonArray states && states.Any(x => Text(x) == nameof(EnemyState.WaitAfterFlee))) &&
        r.Do.Any(a => Text(a.Json["type"]) == "TriggerStateConditionAction" && Text(a.Json["condition"]) == "IsFinished");

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;

    private static bool Flees(RuleAction act) => Text(act.Json["type"]) == "TriggerStateConditionAction" && Text(act.Json["condition"]) == "WantsToFlee";

    private static EnemyFeatures TurnsOn(RuleAction act) =>
        Text(act.Json["type"]) == "EnableFeatureAction" && Enum.TryParse<EnemyFeatures>(Text(act.Json["feature"]), out var f) ? f : EnemyFeatures.None;
}
