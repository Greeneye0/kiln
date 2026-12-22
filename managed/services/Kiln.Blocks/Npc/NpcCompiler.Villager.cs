// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour (1.0) on a villager with a combat body: his fighting mind (without one: NpcCompiler.Civilian.cs). He has two brains (docs/kiln/services/villager-combat.md,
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
    // game's data. The rest of them (sleep, idle turn, block) are there. Without a state he does it with no motion to see. This is what that data
    // says; the warning asks the running game (VillagerMinds.Look).
    private static readonly (EnemyFeatures Feature, string Field, string? Brain)[] VillagerLacks =
    [
        (EnemyFeatures.UseTaunt, "tauntSetup.tauntSequence", null),
        (EnemyFeatures.CallForHelp, "callForHelpSequence", null),
        (EnemyFeatures.ShowSpawnSequence, "spawnSequence", "companion"),   // the other brains' show plays Idle
    ];
    // What a flee plays: the brains' own is a state of their creature's graph. His has Walk, as a body of a mod's own does (TemplateFields).
    private const string FleeMotion = "fleeSetup.fleeAnimation";

    /// <summary>His mind, or null when the block has neither <c>ai</c> nor <c>behaviour</c>.</summary>
    private static VillagerMind? VillagerMindOf(BlockContext ctx, Lowered low, string name, string key, NpcBlock n, string cloneName, Guid cloneGuid)
    {
        if (n.AI == null && n.Behaviour == null) return null;
        if (n.Combat is not { } combat) return CivilianMindOf(ctx, low, name, key, n, cloneName, cloneGuid);  // his one brain: NpcCompiler.Civilian.cs
        var mod = ctx.Mod.Id;
        var live = ContextOf(mod);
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
            var source = ContextOf(part.Mod);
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
            if (ai.Flight != null) throw new BlockError(ctx.Block, "ai.flight", VillagersDontFly);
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
            if (ai.Moves == false) off |= EnemyFeatures.Move | EnemyFeatures.Roaming | EnemyFeatures.Patrol | EnemyFeatures.Run;
            on &= ~off;
            foreach (var (k, v) in AiValues(ai)) values[k] = v;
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
            var source = ContextOf(part.Mod);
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
            ownRules = ArsenalRules(ctx, low, mod, key, name, bh?.Rules ?? [], phases, names, info, fleeRules, act =>
            {
                flees |= Flees(act);
                shown |= TurnsOn(act);
            });
            var below = fleeRules.Count > 0;
            if (flees && !ownRules.Any(NamesFleeWait)) fleeRules.Add(AfterFlee(name, [.. ownRules, .. fleeRules]));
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
        var motions = attacks.Select(x => new VillagerMotion(x.Key, Sequence: x.Value.Sequence)).ToList();
        if (flees) motions.Add(new VillagerMotion("running away", FleeMotion, State: true));
        var without = EnemyFeatures.None;
        foreach (var (feature, field, of) in VillagerLacks)
        {
            if ((shown & feature) == 0) continue;
            var lacks = (of == null || of == brainAi.Key) && !Tuned(field);
            if (lacks) without |= feature;
            motions.Add(new VillagerMotion(feature.ToString(), field, Lacks: lacks));  // said once he is there (VillagerMinds.Look)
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
            ["ownArsenal"] = own != null, ["leash"] = ai?.Leash is > 0 ? ai.Leash : null,
        };
        return new VillagerMind
        {
            Mod = mod, Name = name, Key = key, Clone = cloneGuid, Info = info, Ai = ai, Values = values, Enable = on, Disable = off, Faction = ai?.Faction,
            Leash = ai?.Leash is > 0 ? ai.Leash : null,  // not a value of his brain: it counts from where his order has him (VillagerFights.Leash.cs)
            PickTarget = pickTarget, PickAttack = pickAttack, PickEvery = pickEvery, Attacks = attacks, Motions = motions, Own = own,
            Definition = live, TargetContext = targetContext, AttackContext = attackContext, FilterContext = filterContext,
            Owners = new[] { live, brainContext, targetContext, attackContext, filterContext }.OfType<ModContext>().Distinct().ToArray(),
            Instance = live?.Info ?? Mods.Get(mod)?.Info,
        };
    }

    // The game's per-creature tables (DynamicEnemy01BehaviorState.attackExecutionCount, nextBehaviorCheckTime) have 32 places each.
    private const int MaxArsenalAttacks = 32, MaxArsenalRules = 32;

    // The game's flee ends in WaitAfterFlee, and there a creature cowers until something hits it: only IsFinished takes it on, and that state
    // never raises it (docs/re/villager-combat.md 1.6). This is the game's own rule for the creatures it does not let cower (its birds).
    // A name a rule of the block's has already stays that rule's: Kiln's takes a number (as for a creature block, where a 33.x rule of that
    // name keeps its id).
    private static ArsenalRule AfterFlee(string name, IEnumerable<ArsenalRule> taken)
    {
        var names = taken.Select(r => r.Name).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var free = $"{name}.afterFlee";
        for (var n = 2; names.Contains(free); n++) free = $"{name}.afterFlee#{n}";
        return new()
        {
            Name = free, When = RuleMode.OnEnterState, Every = 0,
            If = [Is.InState([EnemyState.WaitAfterFlee])], Do = [Act.Game("TriggerStateConditionAction", ("condition", "IsFinished"))],
        };
    }

    // A rule of the mod's own on that wait (a StateConstrain that names WaitAfterFlee, not negated): the mod decides there, whether its rule
    // ends the wait (IsFinished) or does something else while the creature waits, and Kiln adds none, which would end the wait before it.
    // Read as kiln.creatures writes it, so every spelling the game takes counts: Is.InState and JSON's "state" and "not", and the game's own
    // StateConstrain written out by hand (Is.Game, a data file's { "type": ... }).
    private static bool NamesFleeWait(ArsenalRule r) => r.If.Any(c => OnFleeWait(c.Json));

    // kiln.creatures' reading of a game constraint (arsenal.cpp encode_game_variant): no "kiln" kind; the type from "$type", else "type", with or
    // without keen::enemy01::; the fields in "value" where that is an object, else beside the type, by name in any case (refl.cpp field_named).
    // Each field's value as text (leaf_text), then as refl.cpp parses it: "negated" a bool (true, 1, yes, on in any case), "states" a StateMask
    // (a whole number is the mask; else names in any case or numbers, between spaces, commas or |, each one added, or taken away after a -).
    private static bool OnFleeWait(JsonObject c)
    {
        if (c.ContainsKey("kiln")) return false;
        var type = c["$type"] is JsonValue d && d.TryGetValue<string>(out var dollar) ? dollar : Text(c["type"]);
        if (type is not ("StateConstrain" or "keen::enemy01::StateConstrain")) return false;
        var fields = c["value"] as JsonObject ?? c;
        if (LeafText(GameField(fields, "negated"))?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on") return false;
        if (LeafText(GameField(fields, "states"))?.Trim() is not { } states) return false;
        const int wait = (int)EnemyState.WaitAfterFlee;
        if (Whole(states) is { } whole) return (whole >> wait & 1) != 0;
        var mask = 0UL;
        for (var i = 0; i < states.Length;)
        {
            if (states[i] is ' ' or ',' or '|') { i++; continue; }
            var take = states[i] == '-';
            if (states[i] is '+' or '-') i++;
            var j = i;
            while (j < states.Length && states[j] is not (' ' or ',' or '|' or '+' or '-')) j++;
            var token = states[i..j];
            var bit = string.Equals(token, nameof(EnemyState.WaitAfterFlee), StringComparison.OrdinalIgnoreCase) ? 1UL << wait : (ulong)(Whole(token) ?? 0);
            mask = take ? mask & ~bit : mask | bit;
            i = j;
        }
        return (mask >> wait & 1) != 0;
    }

    // A whole number as refl.cpp's parse_int reads it: an optional sign, then decimal digits or 0x and hexadecimal ones; null for anything else.
    private static long? Whole(string text)
    {
        var t = text.Trim();
        var at = t.Length > 0 && t[0] is '+' or '-' ? 1 : 0;
        var hex = t.Length > at + 2 && t[at] == '0' && t[at + 1] is 'x' or 'X';
        var digits = t[(at + (hex ? 2 : 0))..];
        if (!ulong.TryParse(digits, hex ? System.Globalization.NumberStyles.AllowHexSpecifier : System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        return at == 1 && t[0] == '-' ? -(long)v : (long)v;
    }

    // A game record's field by its name in any case; of two spellings the one kiln.creatures sets last, as its JSON keeps keys in byte order.
    private static JsonNode? GameField(JsonObject o, string name) =>
        o.Where(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value).LastOrDefault();

    // A field's value as kiln.creatures reads it before it parses it (arsenal.cpp leaf_text): a string as it is, a bool as true or false, a
    // number as written, a list joined by |; null for anything else.
    private static string? LeafText(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue v => v.ToJsonString(),
        JsonArray a => a.Count == 0 ? "0" : string.Join("|", a.Select(LeafText)),
        _ => null,
    };

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;

    private static bool Flees(RuleAction act) => Text(act.Json["type"]) == "TriggerStateConditionAction" && Text(act.Json["condition"]) == "WantsToFlee";

    private static EnemyFeatures TurnsOn(RuleAction act) =>
        Text(act.Json["type"]) == "EnableFeatureAction" && Enum.TryParse<EnemyFeatures>(Text(act.Json["feature"]), out var f) ? f : EnemyFeatures.None;
}
