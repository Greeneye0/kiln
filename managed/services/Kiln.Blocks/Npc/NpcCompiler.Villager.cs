// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour (1.0): a villager's fighting mind. A villager has two brains (docs/kiln/services/villager-combat.md,
// "The two brains"): his villager worker, which runs his day (routine, work, sleep, talk, the way home) and which nothing here touches, and
// the enemy brain his combat body (NpcCombat) gives him, which runs only while a mod's order makes him fight. These fields tune that second
// brain as they tune a creature's: its AI values and feature switches as layers on his entity, his faction and a target picker while he
// fights, a brain of Kiln's that drives him while he fights, and an attack picker over game sequences (VillagerMinds runs them). What has
// no reader on a villager is refused by field, with the reason, never dropped. The npc file the boot build reads stays as it was.
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class NpcCompiler
{
    // Enemy brain features a villager's mind may not turn on. Combat: he fights only when a mod's order turns it on for him (VillagerCombat),
    // and its being off in his body is the guard where the brain switch is missing. The others play a motion of his brain's creature (its
    // taunt, block, spawn show, call for help, idle turn, sleep) in a state his graph (the player's, with the fight styles' moves) does not
    // have, or (Interact) start the enemy brain's own interactions beside his villager talk.
    private const EnemyFeatures VillagerNeverOn = OwnStatesOff | EnemyFeatures.Interact | EnemyFeatures.Combat;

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
            const string fights = "a villager with a combat body fights when a mod's order makes him (VillagerCombat.Fight), and only then: one who never fights needs no combat body; leave combat out";
            if (ai.Fights == false) throw new BlockError(ctx.Block, "ai.fights", fights);
            off = AiLowering.Disabled(ai);
            if ((off & EnemyFeatures.Combat) != 0) throw new BlockError(ctx.Block, "ai.disable", fights);
            if (ai.CallsForHelp == true)
                throw new BlockError(ctx.Block, "ai.callsForHelp", $"a call for help plays {brainAi.Template}'s call, a state his graph (the player's) does not have: leave it out, or false");
            on = AiLowering.Enabled(ai);
            if ((on & VillagerNeverOn) is var never and not EnemyFeatures.None)
                throw new BlockError(ctx.Block, "ai.enable", (never & EnemyFeatures.Combat) != 0
                    ? "Combat: a villager fights only when a mod's order turns it on for him (VillagerCombat.Fight)"
                    : $"{never & ~EnemyFeatures.Combat}: each plays a motion of {brainAi.Template} in a state his graph (the player's) does not have, or starts the enemy brain's own interactions beside his talk");
            if (ai.Flee?.Below != null)
                throw new BlockError(ctx.Block, "ai.flee.below",
                    "running away below a share of health is a rule of an arsenal of his own; a villager fights with his fight style's arsenal, which takes no " +
                    "block's rules in this version. flee.min, flee.max and flee.seconds tune the game's own flee and are taken");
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
                    $"a villager's own attacks are his fight style's moves (combat.styles); {bh.Template}'s play that creature's states, which his graph does not have");
            if (bh.Rules is { Count: > 0 })
                throw new BlockError(ctx.Block, "behaviour.rules",
                    "rules run in an arsenal of his own; a villager fights with his fight style's arsenal, which takes no block's rules in this version. " +
                    "A brain (brain) or an attack picker (pickAttack) decides for him in code");
            if (bh.Phases is { Count: > 0 })
                throw new BlockError(ctx.Block, "behaviour.phases", "phases are what rules name, and a villager's behaviour takes no rules in this version");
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
                if (a.Sequence is not { } sequence)
                    throw new BlockError(ctx.Block, $"{path}.sequence",
                        "an attack of its own is a sequence Kiln makes from a creature's attack, on that creature's skeleton; a villager plays game sequences: " +
                        "give it sequence, a game sequence's GUID (one of the player's moves, say)");
                if (a.Style is { Count: > 0 } style && style.Any(s => s != AttackStyle.Normal))
                    throw new BlockError(ctx.Block, $"{path}.style",
                        "a villager's attack picker is asked each time his brain starts an attack, whatever the game's style: Normal is the one style Kiln can keep");
                attacks[a.Name ?? $"attack{i}"] = new VillagerMindAttack(sequence, a.Range, a.MinRange, a.Cooldown, a.Chance);
            }
            if (attacks.Count > 0 && pickAttack == null && brain == null)
                throw new BlockError(ctx.Block, "behaviour.attacks",
                    "nothing chooses these attacks: on a villager they are what pickAttack or a brain (NpcControl.Attack) names, and his brain's own attacks are his fight style's moves");
            if (pickAttack != null && attacks.Count == 0)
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
        foreach (var (attack, a) in attacks) info.AttackSequences[attack] = a.Sequence;
        low.Json["villagerMind"] = new JsonObject
        {
            ["brainOf"] = brainAi.Key,
            ["values"] = new JsonObject(values.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
            ["enable"] = on.ToString(), ["disable"] = off.ToString(), ["faction"] = ai?.Faction?.ToString(),
            ["relations"] = ai?.Relations is { Count: > 0 }, ["senseFilter"] = ai?.SenseFilter != null || ai?.SenseFilterName != null,
            ["pickTarget"] = pickTarget != null, ["pickAttack"] = pickAttack != null, ["pickEvery"] = pickEvery, ["brain"] = brain != null,
            ["attacks"] = new JsonObject(attacks.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value.Sequence.ToString()))),
        };
        return new VillagerMind
        {
            Mod = mod, Name = name, Key = key, Clone = cloneGuid, Info = info, Ai = ai, Values = values, Enable = on, Disable = off, Faction = ai?.Faction,
            PickTarget = pickTarget, PickAttack = pickAttack, PickEvery = pickEvery, Attacks = attacks,
            Definition = live, TargetContext = targetContext, AttackContext = attackContext, FilterContext = filterContext,
            Owners = new[] { live, brainContext, targetContext, attackContext, filterContext }.OfType<ModContext>().Distinct().ToArray(),
            Instance = live?.Info ?? Mods.Get(mod)?.Info,
        };
    }
}
