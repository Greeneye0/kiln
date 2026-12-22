// SPDX-License-Identifier: MIT
// NpcBlock.AI and NpcBlock.Behaviour on a villager without a combat body (1.0). He has one brain, the villagers' worker (the game's program
// npc_active_behavior): it reads ActiveNpcState, NpcState, PathWalker and MovementColliderConfig through his own template slot, so a value for
// him alone is a layer as a creature's is, and it has no senses, no target, no health and no flight. What lowers here:
//   ai.faction                     his Faction, all the time
//   ai.roam.fromHome, Roaming      how far from home he wanders, and whether he does (the weights its DecideTask draws from)
//   Interact, ai.moves, Move       his walks to places of work, and all walks of his own
//   ai.tune["Component.path"]      any field of a component he has
//   behaviour.brain                a brain of the mod's drives him whenever nothing before it wants him (VillagerMinds, VillagerHolds.Brain)
// Everything else is the enemy brain's, which a combat body gives him: refused by field, never dropped (docs/kiln/modding/npc-blocks.md,
// "AI and behaviour for a villager"; docs/re/villager-combat.md has the evidence).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class NpcCompiler
{
    private const string Decides = "ActiveNpcState.decisionSetup.", RoamWeight = Decides + "roamWeight", InspectWeight = Decides + "inspectWeight",
        SitWeight = Decides + "sitWeight", WanderRadius = "ActiveNpcState.roamingSetup.maxRadiusFromSpawn";

    // kiln-game-value: kept: the weights all 58 villager templates of build 27410843 have (idle 2, inspect 6, sit 3, roam 1;
    // docs/re/villager-combat.md 1.7): what "on" means. On a build whose villagers have others, he still does it, as often as these say.
    // Reviewed in the v1 fresh-look 5a review 12-21: tools/kfc read every template's decisionSetup on server 27410843, each the same.
    private const string RoamsAsTheGames = "1", InspectsAsTheGames = "6";

    // Not 0: the game's Roam state, which every walk of his is in, a GoTo's too, ends at once with a range of 0. This one only ever takes him
    // to his home (after a talk the game walks him a little within his range).
    // kiln-game-value: not a game value: Kiln's smallest range above the game's 0, a centimetre
    private const double WandersNowhere = 0.01;

    // The components only an enemy brain's body has.
    private static readonly string[] EnemyComponents =
        ["Enemy01BehaviorState", "EnemyArsenalReference", "EnemySettings", "EnemyScaling", "EnemyAiming", "EnemyPhases", "Aggro", "FleeSensor", "FriendSensor", "HitReactionBehavior"];

    private const EnemyFeatures CivilianFeatures = EnemyFeatures.Move | EnemyFeatures.Roaming | EnemyFeatures.Interact;
    private const string VillagersDontFly = "a villager doesn't fly: leave flight out";

    private static VillagerMind CivilianMindOf(BlockContext ctx, Lowered low, string name, string key, NpcBlock n, string cloneName, Guid cloneGuid)
    {
        var mod = ctx.Mod.Id;
        var live = ContextOf(mod);
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        AIBlock? ai = null;
        double? wanders = null;
        if (n.AI != null)
        {
            ai = PartOf<AIBlock>(ctx, n.AI, null, name, "ai").Block;
            CivilianAi(ctx, ai, hasBrain: n.Behaviour != null);
            wanders = CivilianValues(ctx, ai, values);
        }

        BehaviourBlock? bh = null;
        Func<NpcBrain>? brain = null;
        ModContext? brainContext = null;
        if (n.Behaviour != null)
        {
            var part = PartOf<BehaviourBlock>(ctx, n.Behaviour, null, name, "behaviour");
            bh = part.Block;
            CivilianBehaviour(ctx, bh);
            brain = NpcRuntime.Callback(NpcRuntime.Brains, bh.Brain, bh.BrainName, ContextOf(part.Mod), out brainContext);
            if (brain == null && bh.BrainName != null)
                throw new BlockError(ctx.Block, "behaviour.brain", "the brain was unloaded");
            if (NpcPerception.Problem(bh.Perception) is { } wrong) throw new BlockError(ctx.Block, "behaviour.perception", wrong);
            if (bh.Perception != new NpcPerceptionPolicy() && brain == null)
                throw new BlockError(ctx.Block, "behaviour.perception", "perception is how a brain of yours sees, and this behaviour has no brain");
            if (brain != null && n.Routine != null)
                throw new BlockError(ctx.Block, "behaviour.brain",
                    "a routine goes before a brain, so one with a routine would never be driven by it: leave routine out, or give the routine what the brain does");
        }
        if (ai?.Sight != null && brain == null) throw NoSight(ctx);

        low.Json["villagerMind"] = new JsonObject
        {
            ["civilian"] = true, ["values"] = new JsonObject(values.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
            ["faction"] = ai?.Faction?.ToString(), ["wanders"] = wanders, ["brain"] = brain != null,
        };
        return new VillagerMind
        {
            Civilian = true, Mod = mod, Name = name, Key = key, Clone = cloneGuid, Ai = ai, Values = values, Faction = ai?.Faction, Wanders = wanders,
            Info = new NpcCreature
            {
                Mod = mod, Name = name, Variant = $"{mod}:{name}", Template = cloneName, Owner = Creatures.OwnerKey.Named($"blocks:{mod}:npc:{key}"),
                Brain = brain, Sight = ai?.Sight ?? 30, Faction = ai?.Faction, Perception = bh?.Perception ?? new NpcPerceptionPolicy(), Context = brainContext,
                NoRules = true,
            },
            Definition = live, Owners = new[] { live, brainContext }.OfType<ModContext>().Distinct().ToArray(),
            Instance = live?.Info ?? Mods.Get(mod)?.Info,
        };
    }

    internal static ModContext? ContextOf(string id) => ModContext.CurrentMod is { } current && current.Info.Id == id
        ? current : Mods.Get(id)?.Info is { } info ? ModContext.FindLive(info) : null;

    private static BlockError NoSight(BlockContext ctx) => new(ctx.Block, "ai.sight",
        "the villagers' own brain looks for no one. Give him a brain of yours that does (behaviour.brain), or an enemy brain: add combat");

    /// <summary>What his own brain has no such thing as, by field.</summary>
    private static void CivilianAi(BlockContext ctx, AIBlock a, bool hasBrain)
    {
        void Combat(bool set, string field, string what)
        {
            if (set) throw new BlockError(ctx.Block, $"ai.{field}", $"{what}, and a villager without a combat body has no enemy brain: add combat, or leave it out");
        }
        if (a.Flight != null) throw new BlockError(ctx.Block, "ai.flight", VillagersDontFly);
        // AIs.Still is the one premade that asks for nothing an enemy brain has to do
        if (a.Template != null && !(a.Key == AIs.Still.Key && a.Template == AIs.Still.Template))
            throw new BlockError(ctx.Block, "ai.template",
                $"{a.Template}'s AI is an enemy brain, and he runs the villagers' own: add combat for an enemy brain (combat.brain says which), or leave template out");
        Combat(a.Fights == true, "fights", "his enemy brain fights");
        if (a.Sight != null && !hasBrain) throw NoSight(ctx);
        Combat(a.SightAngle != null, "sightAngle", "it is how an enemy brain sees");
        Combat(a.Aggro != null, "aggro", "it is when an enemy brain engages");
        Combat(a.Leash != null, "leash", "it is how far an enemy brain chases");
        Combat(a.NightSight != null, "nightSight", "it is how an enemy brain sees");
        Combat(a.Hears != null, "hears", "an enemy brain hears");
        Combat(a.Hearing != null, "hearing", "an enemy brain hears");
        Combat(a.Threat != null, "threat", "enemies weigh fighters by it");
        Combat(a.Flee != null, "flee", "an enemy brain flees, from its fights");
        Combat(a.ReturnsHome != null, "returnsHome", "it is an enemy brain's walk home after a fight (how far a villager may be from home: Villager.SetRanges)");
        Combat(a.CallsForHelp != null, "callsForHelp", "an enemy brain calls for help");
        Combat(a.HelpRadius != null, "helpRadius", "an enemy brain calls for help");
        Combat(a.Relations is { Count: > 0 }, "relations", "it is whom an enemy brain fights (his side is ai.faction)");
        Combat(a.SenseFilter != null || a.SenseFilterName != null, "senseFilter", "it filters what an enemy brain notices");
        Combat(a.SenseEvery != null, "senseEvery", "it is how often an enemy brain's senseFilter looks");
        Combat(a.PickTarget != null || a.PickTargetName != null, "pickTarget", "it picks an enemy brain's target");
        Combat(a.PickEvery != null, "pickEvery", "it is how often an enemy brain's pickers are asked");
        Combat(((a.Enable ?? 0) & ~CivilianFeatures) != 0, "enable", $"{(a.Enable ?? 0) & ~CivilianFeatures}: an enemy brain's (he has {CivilianFeatures})");
        Combat(((a.Disable ?? 0) & ~CivilianFeatures & ~EnemyFeatures.Combat) != 0, "disable",
            $"{(a.Disable ?? 0) & ~CivilianFeatures & ~EnemyFeatures.Combat}: an enemy brain's (he has {CivilianFeatures})");
        if (a.Roam is { } r && (r.Min != null || r.Max != null))
            throw new BlockError(ctx.Block, r.Min != null ? "ai.roam.min" : "ai.roam.max", "the villagers' own brain has no shortest or longest walk: roam.fromHome says how far from home he wanders");
        foreach (var path in (a.Tune ?? new Dictionary<string, string>()).Keys)
        {
            var dot = path?.IndexOf('.') ?? -1;
            var component = dot > 0 && char.IsUpper(path![0]) ? path[..dot] : "Enemy01BehaviorState";
            if (EnemyComponents.Contains(component, StringComparer.OrdinalIgnoreCase))
                throw new BlockError(ctx.Block, $"ai.tune[{path}]",
                    $"a field of {component}, which only a combat body has: add combat. Name the component for a field of his own brain, such as \"{WanderRadius}\"");
        }
        CheckAi(ctx, a, "ai");
        var still = a.Moves == false || ((a.Disable ?? 0) & EnemyFeatures.Move) != 0;
        if (still && a.Roam != null) throw new BlockError(ctx.Block, "ai.roam", "he stands where he is (moves: false), so he never wanders");
        if (still && a.Enable is { } on && on != EnemyFeatures.None) throw new BlockError(ctx.Block, "ai.enable", $"{on}: he stands where he is (moves: false)");
    }

    /// <summary>His values; returns how far from home he wanders by the block, when it says so.</summary>
    private static double? CivilianValues(BlockContext ctx, AIBlock a, IDictionary<string, string> v)
    {
        static string N(double d) => d.ToString("R", CultureInfo.InvariantCulture);
        var on = a.Enable ?? EnemyFeatures.None;
        var off = a.Disable ?? EnemyFeatures.None;
        if (a.Moves == false) off |= EnemyFeatures.Move;
        double? wanders = a.Roam?.FromHome is > 0 and { } far ? Math.Max(far, WandersNowhere) : null;
        if (a.Roam?.FromHome == 0) off |= EnemyFeatures.Roaming;
        if ((off & EnemyFeatures.Move) != 0)
        {
            off |= EnemyFeatures.Roaming | EnemyFeatures.Interact;
            v[SitWeight] = "0";
        }
        if ((off & EnemyFeatures.Roaming) != 0)
        {
            v[RoamWeight] = "0";
            v[WanderRadius] = N(WandersNowhere);
        }
        else
        {
            if (a.Roam != null || (on & EnemyFeatures.Roaming) != 0) v[RoamWeight] = RoamsAsTheGames;
            if (wanders is { } w) v[WanderRadius] = N(w);
        }
        if ((off & EnemyFeatures.Interact) != 0) v[InspectWeight] = "0";
        else if ((on & EnemyFeatures.Interact) != 0) v[InspectWeight] = InspectsAsTheGames;
        foreach (var (k, x) in a.Tune ?? new Dictionary<string, string>()) v[k] = x;
        return wanders;
    }

    private static void CivilianBehaviour(BlockContext ctx, BehaviourBlock b)
    {
        void Combat(bool set, string field, string what)
        {
            if (set) throw new BlockError(ctx.Block, $"behaviour.{field}",
                $"{what}, and a villager without a combat body has none: add combat, or give him a brain of yours that does it (behaviour.brain)");
        }
        Combat(b.Template != null, "template", "a creature's attacks and rules run in an enemy brain");
        Combat(b.Attacks is { Count: > 0 }, "attacks", "attacks go on the arsenal of an enemy brain");
        Combat(b.Rules is { Count: > 0 }, "rules", "rules run in an enemy brain's arsenal");
        Combat(b.Phases is { Count: > 0 }, "phases", "phases are the rules' of an enemy brain");
        Combat(b.PickAttack != null || b.PickAttackName != null, "pickAttack", "it picks an attack of an enemy brain");
        Combat(b.PickEvery != null, "pickEvery", "it is how often an enemy brain's pickers are asked");
        CheckBehaviour(ctx, b, "behaviour", used: true);
    }
}
