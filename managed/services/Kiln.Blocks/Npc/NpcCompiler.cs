// SPDX-License-Identifier: MIT
// Creature and NPC blocks -> what the services take, and the agreement between their parts, checked here because the game checks none of it:
//   a body of its own   a template clone of the AI's creature (kiln.gamedata) whose graph and model are the cooked ones, with its state fields, size and
//                       collision; a game body stays the game's template
//   every creature      a kiln.creatures variant (level, faction, scale, features, AI values, arsenal) and its spawn rules
//   BehaviourBlock      an arsenal (kiln.creatures' writer): attacks with a generated sequence each (a clone of a game attack whose state is the attack's, and
//                       whose spawn event places the hit), rules with Kiln's kinds
//   Brain               the game's AI off for each creature, NpcRuntime drives it
//   NpcBlock            the quests' NPC (QuestNpcDefinition, DialogueDefinition: as they are), vendor recipes, and its roster entry for the boot build;
//                       its ai and behaviour, the fighting mind of a villager with a combat body (NpcCompiler.Villager.cs, VillagerMinds)
// docs/kiln/modding/npc-blocks.md.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>A creature, NPC or one of their parts, or null for another kind of block.</summary>
    internal static BlockHandle? DefineNpcBlock(BlockContext ctx, Lowered low, string name, IBlock block) =>
        block is INpcBlock ? NpcCompiler.Define(ctx, low, name, block) : null;
}

internal static partial class NpcCompiler
{
    // The game attack every generated attack is a clone of: a SetAnimationEvent at 0, a spawn event, turning to the target, nothing that names a state but its own.
    internal const string AttackBase = "Enemy_Vukah_Melee_Attack_ThrowStone";
    private const double AttackBaseLength = 1.55;
    private const string AiDefault = "Enemy_Vukah_Melee";
    // The game's motions a base creature plays as its own sequences, in states a graph of yours doesn't have: off on a creature with its own animation.
    private const EnemyFeatures OwnStatesOff = EnemyFeatures.UseTaunt | EnemyFeatures.UseBlocking | EnemyFeatures.ShowSpawnSequence | EnemyFeatures.CallForHelp | EnemyFeatures.IdleTurn | EnemyFeatures.Sleep;

    public static BlockHandle Define(BlockContext ctx, Lowered low, string name, IBlock b)
    {
        var mod = ctx.Mod.Id;
        switch (b)
        {
            case BodyBlock body:
                CheckBody(ctx, Liked(ctx, body, null), "", name);
                NpcPhysics.WarnHeld(ctx, low, body);
                low.Json["body"] = name;
                return new BlockHandle<BodyBlock>(mod, name, BlockIds.Derive(mod, "body", name), $"{mod}.{name}", body);
            case NpcMotionsBlock motions:
                NpcBodyRig.Shape(ctx, motions, "");
                low.Json["npcMotions"] = name;
                return new BlockHandle<NpcMotionsBlock>(mod, name, BlockIds.Derive(mod, "npcmotions", name), $"{mod}.{name}", motions);
            case AnimationBlock anim:
                CheckAnimation(ctx, Liked(ctx, anim, null), "");
                low.Json["animation"] = name;
                return new BlockHandle<AnimationBlock>(mod, name, BlockIds.Derive(mod, "graph", name), $"{mod}.{name}", anim);
            case AIBlock ai:
                CheckAi(ctx, Liked(ctx, ai, null), "");
                low.Json["ai"] = name;
                return new BlockHandle<AIBlock>(mod, name, BlockIds.Derive(mod, "ai", name), $"{mod}.{name}", ai);
            case BehaviourBlock bh:
                CheckBehaviour(ctx, Liked(ctx, bh, null), "", used: false);
                low.Json["behaviour"] = name;
                return new BlockHandle<BehaviourBlock>(mod, name, BlockIds.Derive(mod, "behaviour", name), $"{mod}.{name}", bh);
            case AttackBlock at:
                CheckAttack(ctx, at, "", 0);
                low.Json["attack"] = name;
                return new BlockHandle<AttackBlock>(mod, name, RuleIds.Derive(mod, "attack", at.Name ?? name), at.Name ?? name, at);
            case RuleBlock r:
                CheckRule(ctx, r, "", used: false);
                low.Json["rule"] = name;
                return new BlockHandle<RuleBlock>(mod, name, RuleIds.Derive(mod, "rule", r.Name ?? name), r.Name ?? name, r);
            case CreatureBlock c:
                return DefineCreature(ctx, low, name, c);
            case NpcBlock n:
                return DefineNpc(ctx, low, name, n);
        }
        throw new BlockError(ctx.Block, null, $"{b.GetType().Name} is not a block Kiln can compile yet");
    }

    // ---- parts --------------------------------------------------------------------------------------------------

    /// <summary>A part as written: the block, the mod whose files it names, and its block name (an inline one: "&lt;owner&gt;.&lt;field&gt;"; a premade: null).</summary>
    private sealed record Part<T>(T Block, string Mod, string? Name) where T : class, IBlock;

    private static Part<T> PartOf<T>(BlockContext ctx, PartRef<T>? r, T? fallback, string owner, string field) where T : class, IBlock
    {
        if (r == null)
            return fallback != null ? new Part<T>(fallback, ctx.Mod.Id, null) : throw new BlockError(ctx.Block, field, $"needs a {KindOf(typeof(T))}");
        var block = ctx.Part(r, field);
        string? name = null;
        var mod = ctx.Mod.Id;
        if (r.Name is { } n && !IsPremade<T>(n))
        {
            var colon = n.IndexOf(':');
            if (colon > 0) (mod, name) = (n[..colon], n[(colon + 1)..]);
            else name = n;
        }
        else if (r.Name == null) name = $"{owner}.{field}";
        return new Part<T>(Liked(ctx, block, field), mod, name);
    }

    private static bool IsPremade<T>(string key) =>
        (typeof(T).GetField("All", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as Array)?.Cast<object>().OfType<IPremade>().Any(p => p.Key == key) == true;

    private static string KindOf(Type t) => t.Name.Replace("Block", "").ToLowerInvariant();

    /// <summary>A block with <c>Like</c> is that premade with the block's own values on top.</summary>
    internal static T Liked<T>(BlockContext ctx, T block, string? path) where T : class, IBlock
    {
        var like = typeof(T).GetProperty("Like")?.GetValue(block) as string;
        if (like == null) return block;
        var all = (typeof(T).GetField("All", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as Array)?.Cast<T>().ToList() ?? [];
        var start = all.FirstOrDefault(p => ((IPremade)p).Key == like)
                    ?? throw new BlockError(ctx.Block, Join(path, "like"), $"\"{like}\" is not a {KindOf(typeof(T))} premade; there are {string.Join(", ", all.Select(p => ((IPremade)p).Key))}");
        var clone = (T)typeof(T).GetMethod("<Clone>$")!.Invoke(start, null)!;
        foreach (var p in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanWrite || p.Name is "Key" or "Like") continue;
            var v = p.GetValue(block);
            if (v == null || v is System.Collections.ICollection { Count: 0 }) continue;
            p.SetValue(clone, v);
        }
        return clone;
    }

    private static string Join(string? path, string field) => string.IsNullOrEmpty(path) ? field : $"{path}.{field}";

    // ---- checks of each part on its own ---------------------------------------------------------------------------

    private static void CheckBody(BlockContext ctx, BodyBlock b, string path, string? name)
    {
        if (b.Template == null && b.Model == null) throw new BlockError(ctx.Block, Join(path, "model"), "a body is a model of the mod (a glTF file) or a game creature's: say model, or start from a premade (like)");
        if (b.Template != null && b.Model != null) throw new BlockError(ctx.Block, Join(path, "model"), $"a body is the game's {b.Template} or a model of yours, not both");
        // The game consumes these dimensions as floats. A finite double can still
        // become infinity or lose a required positive extent during conversion.
        if (b.Scale is { } scale)
        {
            if (!float.IsFinite((float)scale) || (float)scale <= 0) throw new BlockError(ctx.Block, Join(path, "scale"), $"{scale} must be more than 0");
            if (scale > 20) ctx.Warn(Join(path, "scale"), $"{scale} is above 20, the largest known to work: it is used as written");
        }
        if (b.Model != null)
        {
            CheckFile(ctx, b.Model, Join(path, "model"));
            // MovementColliderConfig.width is the full diameter.
            if (b.Size is { } s && (!float.IsFinite((float)(s.Radius * 2)) || s.Radius < 0 ||
                !float.IsFinite((float)s.Height) || (float)s.Height <= 0))
                throw new BlockError(ctx.Block, Join(path, "size"), "a finite width of 0 or more and a finite height above 0");
        }
        else if (b.Colliders != null || b.Slots != null || b.Size != null || b.HitShapes != null)
            throw new BlockError(ctx.Block, Join(path, b.Colliders != null ? "colliders" : b.Slots != null ? "slots" : b.Size != null ? "size" : "hitShapes"), $"a game body has its own; this is for a model of yours");
        foreach (var (c, i) in (b.Colliders ?? []).Select((c, i) => (c, i)))
        {
            if (c is null) throw new BlockError(ctx.Block, Join(path, $"colliders[{i}]"), "a capsule or sphere is required");
            if (c.Shape is not ("capsule" or "sphere")) throw new BlockError(ctx.Block, Join(path, $"colliders[{i}].shape"), $"\"{c.Shape}\": capsule or sphere");
            if (!float.IsFinite((float)c.Radius) || (float)c.Radius <= 0 || !double.IsFinite(c.Height) ||
                c.Shape == "capsule" && (c.Height < c.Radius * 2 || !float.IsFinite((float)(c.Height - c.Radius * 2))))
                throw new BlockError(ctx.Block, Join(path, $"colliders[{i}]"), "a finite radius above 0, a finite height of 0 or more, and a capsule at least as high as it is wide");
            // a capsule below 0 is refused above (under twice its radius); a sphere's height is not used (lowered: length 0, offset its radius)
            if (c.Height < 0) ctx.Tolerate(Join(path, $"colliders[{i}].height"), $"{c.Height} must be at least 0; a sphere does not use its height, so it is ignored");
        }
        if (b.Colliders is { Count: > 2 }) throw new BlockError(ctx.Block, Join(path, "colliders"), "at most two: one for hits, one for what it bumps into");
        if (b.VisualBounds is { IsValid: false })
            throw new BlockError(ctx.Block, Join(path, "visualBounds"), "finite min and max coordinates in metres, ordered with a positive extent");
        BodyPoints.Validate(ctx, b, path);
        BodyHitShapes.Validate(ctx, b, path);
        NpcPhysics.Check(ctx, b, path);
    }

    private static void CheckFile(BlockContext ctx, string file, string path)
    {
        // rooted as the game's Windows runtime sees it, whatever this process runs on: /, \ or a drive (C:)
        var rooted = file.StartsWith('/') || file.StartsWith('\\') || (file.Length >= 2 && file[1] == ':' && char.IsAsciiLetter(file[0])) || Path.IsPathRooted(file);
        if (rooted || file.Contains("..", StringComparison.Ordinal)) throw new BlockError(ctx.Block, path, $"\"{file}\": a path in the mod's folder");
        if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            throw new BlockError(ctx.Block, path, $"\"{file}\" is not a glTF file (.glb or .gltf)");
        var dir = ctx.Mod.DirectoryOf(ctx.Mod.Id);
        if (dir.Length > 0 && !File.Exists(Path.Combine(dir, file))) throw new BlockError(ctx.Block, path, $"no file {file} in the mod's folder. {BlockFiles.NotPacked}");
    }

    private static IEnumerable<(string Field, Clip Clip)> EngineClips(AnimationBlock a) =>
        new (string, Clip?)[] { ("Idle", a.Idle), ("Walk", a.Walk), ("Run", a.Run), ("Sprint", a.Sprint), ("IdleCombat", a.IdleCombat), ("Fall", a.Fall), ("IdleSneak", a.IdleSneak), ("Sneak", a.Sneak), ("Dead", a.Dead), ("Stun", a.Stun) }
            .Where(x => x.Item2 != null).Select(x => (x.Item1, x.Item2!));

    private static void CheckAnimation(BlockContext ctx, AnimationBlock a, string path)
    {
        var gaits = Join(path, "gaits");
        SpeedGaits.Validate(ctx, a.Gaits, gaits);
        if (a.States == null) throw new BlockError(ctx.Block, Join(path, "states"), "a map of state names to clips is required");
        if (a.Template != null && a.Clips != null) throw new BlockError(ctx.Block, Join(path, "clips"), $"an animation is the game's graph of {a.Template} or clips of yours, not both");
        if (a.Template == null && a.Clips == null) throw new BlockError(ctx.Block, Join(path, "clips"), "an animation is a glTF of the mod with its clips, or a game creature's: say clips, or start from a premade (like)");
        if (a.Template != null)
        {
            if (a.Gaits is { Count: > 0 }) throw new BlockError(ctx.Block, gaits, "speed gaits need an authored graph");
            if (a.FlightRoles != null) throw new BlockError(ctx.Block, Join(path, "flightRoles"), "requires authored clips");
            if (a.Feet != null) throw new BlockError(ctx.Block, Join(path, "feet"), $"the game's graph of {a.Template} is as it is: a foot solver of your own needs clips of your own");
            if (EngineClips(a).Any() || a.States.Count > 0 || a.Hit != null || a.Layers is { Count: > 0 })
                throw new BlockError(ctx.Block, Join(path, "states"), $"the game's graph of {a.Template} is as it is: states of your own need clips of your own");
            if (a.Stagger != null) ctx.Tolerate(Join(path, "stagger"), $"the game's graph of {a.Template} is as it is: its own stagger plays, and this one is ignored");
            return;
        }
        CheckFile(ctx, a.Clips!, Join(path, "clips"));
        Retargets.Check(ctx, a, path);
        if (a.Idle == null) throw new BlockError(ctx.Block, Join(path, "idle"), "every graph needs the engine's Idle: the clip it stands in");
        foreach (var (state, clip) in a.States)
        {
            if (state.EngineName is { } e) throw new BlockError(ctx.Block, Join(path, $"states[{state}]"), $"the engine's {e} is a field of its own: {e} = ...");
            if (state.Name == "Stagger") throw new BlockError(ctx.Block, Join(path, "states[Stagger]"), "Stagger is a field of its own: Stagger = ...");
            if (state.IsGame) throw new BlockError(ctx.Block, Join(path, $"states[{state}]"), "a state of your own has a name; ids are the game's graphs'");
            CheckClip(ctx, clip, Join(path, $"states[{state}]"));
        }
        foreach (var (field, clip) in EngineClips(a)) CheckClip(ctx, clip, Join(path, field.ToLowerInvariant()));
        var names = a.States.Keys.Select(k => k.Name).Concat(EngineClips(a).Select(x => x.Field)).ToHashSet(StringComparer.Ordinal);
        foreach (var (state, clip) in a.States.Select(x => (x.Key.Name, x.Value)).Concat(EngineClips(a)))
            if (clip.Then is { } then && !names.Contains(then.ToString()))
                throw new BlockError(ctx.Block, Join(path, $"states[{state}].then"), $"\"{then}\" is not a state of this animation; it has {string.Join(", ", names.Order())}");
        if (a.Hit is { } hit) CheckClip(ctx, hit, Join(path, "hit"));
        if (a.Hit is { Blend: not null }) throw new BlockError(ctx.Block, Join(path, "hit"), "a clip, not a blend");
        if (a.Stagger is { } stg) CheckClip(ctx, stg, Join(path, "stagger"));
        for (var i = 0; i < (a.Layers?.Count ?? 0); i++)
            if (a.Layers![i] is { } layer) CheckLayer(ctx, a, layer, Join(path, $"layers[{i}]"));
    }

    // A layer's "mode" and its "states" (tools/animcook/anicook/graphgen.py state_layer refuses the same).
    private static void CheckLayer(BlockContext ctx, AnimationBlock a, LayerBlock layer, string path)
    {
        if (layer.Mode is { } mode && mode is not ("override" or "additive"))
            throw new BlockError(ctx.Block, $"{path}.mode", $"\"{mode}\" is not a mode: override or additive");
        if (layer.Mode == "additive" && string.IsNullOrEmpty(layer.Reference))
            throw new BlockError(ctx.Block, $"{path}.reference", "an additive layer needs the animation whose pose it is relative to");
        if (layer.States is not { } states) return;
        if (layer.Clip != null || layer.Blend != null || layer.Overlay != null)
            throw new BlockError(ctx.Block, $"{path}.states", "a layer has states, or a clip or blend (with or without an overlay): not both");
        foreach (var (field, said) in new (string, bool)[] { ("loop", layer.Loop != null), ("speed", layer.Speed != null), ("events", layer.Events != null) })
            if (said) throw new BlockError(ctx.Block, $"{path}.{field}", $"with states, {field} goes in a state's entry");
        foreach (var (field, said) in new (string, bool)[] { ("fadeIn", layer.FadeIn != null), ("fadeOut", layer.FadeOut != null) })
            if (said) throw new BlockError(ctx.Block, $"{path}.{field}", $"with states there is no {field}: the layer changes over the graph's own time, a state's blendIn");
        if (states.Count == 0) throw new BlockError(ctx.Block, $"{path}.states", "states of this animation and what the layer plays in them");
        // the states of the graph: yours, the engine's that have a clip, and those every graph gets (as the cook, anicook/blocks.py)
        var names = a.States.Keys.Select(k => k.Name).Concat(EngineClips(a).Select(x => x.Field))
            .Concat(["IdleCombat", "Fall", "Stagger", "Stun", "Dead"]).ToHashSet(StringComparer.Ordinal);
        foreach (var (state, clip) in states)
        {
            var at = $"{path}.states[{state}]";
            if (!names.Contains(state.ToString()))
                throw new BlockError(ctx.Block, at, $"\"{state}\" is not a state of this animation; it has {string.Join(", ", names.Order())}");
            CheckClip(ctx, clip, at);
            if (clip.Then != null) throw new BlockError(ctx.Block, $"{at}.then", "then is the graph's own: the layer follows the state of that name");
            foreach (var (field, said) in new (string, bool)[] { ("rootMotion", clip.RootMotion != null), ("timed", clip.Timed != null), ("reference", clip.Reference != null), ("bones", clip.Bones != null) })
                if (said) throw new BlockError(ctx.Block, $"{at}.{field}", $"a layer's state has clip or blend, speed, loop, sync, blendIn and blendCurve, not {field}");
        }
    }

    // keen::anim_graph::AnimationBlendCurve, as the cook writes it (tools/kfc animgraph.CURVES)
    private static readonly string[] BlendCurves = ["Linear", "SmoothStep", "SmootherStep", "CubicInOut", "QuinticInOut", "SineIn", "SineOut",
        "CubicIn", "CubicOut", "QuinticIn", "QuinticOut", "ExponentialIn", "ExponentialOut"];

    private static void CheckClip(BlockContext ctx, Clip c, string path)
    {
        if (c == null || (c.Name == null && c.Blend == null)) throw new BlockError(ctx.Block, path, "a glTF animation's name, or a blend");
        if (c.Name is { Length: 0 }) ctx.Tolerate(path, "a glTF animation's name, or a blend; no glTF animation has an empty name, so the cook makes no clip of it");
        if (c.BlendIn is { } blendIn && !float.IsFinite((float)blendIn))
            throw new BlockError(ctx.Block, $"{path}.blendIn", "the blend time must be finite at game precision");
        if (c.BlendIn is < 0) ctx.Tolerate($"{path}.blendIn", $"{c.BlendIn} must be at least 0; the cook writes it into the graph as written");
        if (c.BlendCurve is { } curve && !BlendCurves.Contains(curve))
            throw new BlockError(ctx.Block, $"{path}.blendCurve", $"\"{curve}\" is not a curve of the engine; one of {string.Join(", ", BlendCurves)}");
        // refused on every clip, also a hit clip (0.2.0-dev.30.6 loaded one): at 0 or below the clip never ends, and the hit layer leaves its
        // play state only at the clip's end, so after the first hit the creature would stay in that pose
        if (c.Speed is { } speed && (!float.IsFinite((float)speed) || (float)speed <= 0))
            throw new BlockError(ctx.Block, $"{path}.speed", $"{speed} must be more than 0 and finite at game precision");
        if (c.Blend is { } b)
        {
            if (c.Name != null) throw new BlockError(ctx.Block, $"{path}.blend", "choose either a clip or a blend");
            CheckBlend(ctx, b, $"{path}.blend", []);
        }
    }

    // `outer`: the blends this one is inside of. C# can put a blend into its own dictionary, which would never end.
    private static void CheckBlend(BlockContext ctx, BlendSpace b, string path, List<BlendSpace> outer)
    {
        if (outer.Exists(o => ReferenceEquals(o, b))) throw new BlockError(ctx.Block, path, "a blend cannot be inside itself");
        outer.Add(b);
        if (string.IsNullOrWhiteSpace(b.Input)) throw new BlockError(ctx.Block, $"{path}.input", "a blend needs a named input");
        if ((b.Clips?.Count ?? 0) + (b.Nested?.Count ?? 0) < 2) throw new BlockError(ctx.Block, $"{path}.clips", "a blend mixes two animations or more");
        if (b.Smoothing is { } smoothing && !float.IsFinite((float)smoothing))
            throw new BlockError(ctx.Block, $"{path}.smoothing", "the smoothing must be finite at game precision");
        if (b.Smoothing is < -1) throw new BlockError(ctx.Block, $"{path}.smoothing", $"{b.Smoothing} must be at least -1 (none)");
        foreach (var k in (b.Clips?.Keys ?? []).Concat(b.Nested?.Keys ?? []))
        {
            // refused also when not finite (0.2.0-dev.30.6 loaded "NaN" and "1e999"): the cook wrote it into the game's blend space, NaN weights
            if (!float.TryParse(k, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var point) || !float.IsFinite(point))
                throw new BlockError(ctx.Block, $"{path}.clips", $"\"{k}\" must be a finite blend position");
        }
        foreach (var (k, name) in b.Clips ?? new Dictionary<string, string>())
            if (string.IsNullOrWhiteSpace(name)) throw new BlockError(ctx.Block, $"{path}.clips[{k}]", "a glTF animation name is required");
        foreach (var (k, inner) in b.Nested ?? new Dictionary<string, BlendSpace>())
        {
            if (b.Clips?.ContainsKey(k) == true) throw new BlockError(ctx.Block, $"{path}.clips[{k}]", "a value has a clip or a blend, not both");
            if (inner == null) throw new BlockError(ctx.Block, $"{path}.clips[{k}]", "a blend is required");
            CheckBlend(ctx, inner, $"{path}.clips[{k}].blend", outer);
        }
        outer.RemoveAt(outer.Count - 1);
    }

    private static void CheckAi(BlockContext ctx, AIBlock a, string path)
    {
        if (a.Tune != null)
        {
            foreach (var (key, value) in a.Tune)
            {
                if (string.IsNullOrWhiteSpace(key)) throw new BlockError(ctx.Block, Join(path, "tune"), "a field path is required");
                if (value == null || (double.TryParse(value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var d) && !double.IsFinite(d)))
                    throw new BlockError(ctx.Block, Join(path, $"tune[{key}]"), "a string, boolean or finite number is required");
            }
        }
        foreach (var (field, v) in new[] { ("sight", a.Sight), ("aggro", a.Aggro), ("leash", a.Leash) })
        {
            if (v is not { } m) continue;
            if (!double.IsFinite(m) || !float.IsFinite((float)m) || m < 0)
                throw new BlockError(ctx.Block, Join(path, field), $"{m} must be finite and at least 0 metres");
            if (m > 1000)
                ctx.Warn(Join(path, field), $"{m} m is above 1000 m, the most known to work: it is used as written");
        }
        // 0.2.0-dev.30.6 took 0 to 1000 and used it as written (0: a decision at every AI update), and so does this release
        if (a.PickEvery is double.NaN or < 0 or > 1000) throw new BlockError(ctx.Block, Join(path, "pickEvery"), $"{a.PickEvery} must be more than 0 and at most 60 seconds");
        if (a.PickEvery is 0 or > 60) ctx.Tolerate(Join(path, "pickEvery"), $"{a.PickEvery} must be more than 0 and at most 60 seconds; it is used as written{(a.PickEvery == 0 ? ": a decision at every AI update" : "")}");
        if (a.SightAngle is double.NaN or < 0 or > 180) throw new BlockError(ctx.Block, Join(path, "sightAngle"), $"{a.SightAngle} is outside 0..180 degrees");
        if (a.PickTargetName is { } n && NpcRuntime.Lookup(NpcRuntime.Targets, n) == null)
            throw new BlockError(ctx.Block, Join(path, "pickTarget"), $"no target picker \"{n}\": register it with Blocks.Target(\"{n}\", npc => ...) in OnLoad");
        if (a.Template != null && Creatures.Available && Creatures.Template(a.Template) is null)
            throw new BlockError(ctx.Block, Join(path, "template"), RunningGame.NoNamed("creature", a.Template));
        AiLowering.Check(ctx, a, path);   // npcai's fields (Ai/AiLowering.cs)
    }

    /// <param name="ctx">The block being compiled.</param>
    /// <param name="b">The behaviour.</param>
    /// <param name="path">Where it is in the block, for errors.</param>
    /// <param name="used">A creature's behaviour (its rules are checked as it lowers them), or one on its own: its rules only warn, as
    /// 0.2.0-dev.30.6 checked them only where a creature used it.</param>
    private static void CheckBehaviour(BlockContext ctx, BehaviourBlock b, string path, bool used)
    {
        if (b.Brain != null && b.BrainName != null) throw new BlockError(ctx.Block, Join(path, "brain"), "a brain from code or by name, not both");
        if (b.BrainName is { } bn && NpcRuntime.Lookup(NpcRuntime.Brains, bn) == null)
            throw new BlockError(ctx.Block, Join(path, "brain"), $"no brain \"{bn}\": register it with Blocks.Brain(\"{bn}\", () => new MyBrain()) in OnLoad");
        if (b.PickAttackName is { } pn && NpcRuntime.Lookup(NpcRuntime.AttackPicks, pn) == null)
            throw new BlockError(ctx.Block, Join(path, "pickAttack"), $"no attack picker \"{pn}\": register it with Blocks.AttackPicker(\"{pn}\", npc => ...) in OnLoad");
        if (b.PickEvery is double.NaN or <= 0 or > 60) throw new BlockError(ctx.Block, Join(path, "pickEvery"), $"{b.PickEvery} must be more than 0 and at most 60 seconds");
        var attacks = b.Attacks ?? [];
        if (attacks.Count > 32) throw new BlockError(ctx.Block, Join(path, "attacks"), $"{attacks.Count} attacks: an arsenal holds 32");
        if ((b.Rules?.Count ?? 0) > 32) throw new BlockError(ctx.Block, Join(path, "rules"), $"{b.Rules!.Count} rules: an arsenal holds 32");
        foreach (var (rule, i) in (b.Rules ?? []).Select((r, i) => (r, i)))
        {
            var at = Join(path, $"rules[{i}]");
            if (used) CheckRule(ctx, ctx.Part(rule, at), at, used: true);
            else
                try { CheckRule(ctx, ctx.Part(rule, at), at, used: false); }
                catch (BlockError e) { ctx.Tolerate(e.Field ?? at, $"{e.Problem}{UnusedRule}"); }
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < attacks.Count; i++)
        {
            var a = ctx.Part(attacks[i], Join(path, $"attacks[{i}]"));
            CheckAttack(ctx, a, Join(path, $"attacks[{i}]"), i);
            if (!names.Add(a.Name ?? $"attack{i}")) throw new BlockError(ctx.Block, Join(path, $"attacks[{i}].name"), $"two attacks are called {a.Name}");
        }
    }

    private static void CheckAttack(BlockContext ctx, AttackBlock a, string path, int index)
    {
        if (a.Name is { } n && (n.Length == 0 || n.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.')))
            throw new BlockError(ctx.Block, Join(path, "name"), "letters, digits, '-', '_' and '.'");
        if (a.Range is double.NaN or <= 0 or > 200) throw new BlockError(ctx.Block, Join(path, "range"), $"{a.Range} must be more than 0 and at most 200 metres");
        if (a.MinRange is { } min && (!double.IsFinite(min) || min < 0 || min >= a.Range)) throw new BlockError(ctx.Block, Join(path, "minRange"), $"{min} must be at least 0 and less than its range {a.Range}");
        if (a.Cooldown is { } cd && (!double.IsFinite(cd) || cd < 0)) throw new BlockError(ctx.Block, Join(path, "cooldown"), $"{a.Cooldown} must be finite and at least 0");
        if (a.Chance is double.NaN or < 0 or > 1) throw new BlockError(ctx.Block, Join(path, "chance"), $"{a.Chance} is outside 0..1");
        // NaN fails every comparison: written this way it is refused, not taken for a full circle
        if (!(a.Angle > 0 && a.Angle <= 360)) throw new BlockError(ctx.Block, Join(path, "angle"), $"{a.Angle} must be more than 0 and at most 360 degrees");
        if (a.Sequence == null)
        {
            if (a.Length is double.NaN or <= 0 or > 30) throw new BlockError(ctx.Block, Join(path, "length"), $"{a.Length} must be more than 0 and at most 30 seconds");
            if (!double.IsFinite(a.HitAt) || a.HitAt < 0) throw new BlockError(ctx.Block, Join(path, "hitAt"), $"{a.HitAt} must be finite and at least 0 seconds");
            if (a.Length is { } len && a.HitAt >= len) throw new BlockError(ctx.Block, Join(path, "hitAt"), $"{a.HitAt} must be less than the attack's length {len} seconds");
        }
        else
        {
            if (a.Sequence == Guid.Empty) throw new BlockError(ctx.Block, Join(path, "sequence"), "a game sequence needs a nonempty GUID");
            if (a.Plays != null || a.OnHit != null || a.Delivery != null) throw new BlockError(ctx.Block, Join(path, "sequence"), "a game sequence plays as it is: no plays, onHit or delivery with it");
            // 0.2.0-dev.30.6 returned here before checking them: a game sequence plays as it is and uses neither
            const string unused = "; a game sequence plays as it is, so it is ignored";
            if (a.Length is double.NaN or <= 0 or > 30) ctx.Tolerate(Join(path, "length"), $"{a.Length} must be more than 0 and at most 30 seconds{unused}");
            if (!double.IsFinite(a.HitAt) || a.HitAt < 0) ctx.Tolerate(Join(path, "hitAt"), $"{a.HitAt} must be finite and at least 0 seconds{unused}");
            else if (a.Length is { } slen && a.HitAt >= slen) ctx.Tolerate(Join(path, "hitAt"), $"{a.HitAt} must be less than the attack's length {slen} seconds{unused}");
            return;
        }
        if (a.Plays == null) throw new BlockError(ctx.Block, Join(path, "plays"), "the state the attack plays: one of the animation's");
        // Even without a readable game catalog, a sequence must name a state by GUID.
        if (a.Plays.Guid(ctx.Mod.Id) is not { } state || state == Guid.Empty)
            throw new BlockError(ctx.Block, Join(path, "plays"), $"a sequence names a state by GUID, and {a.Plays} has none known: play a state of your own, or a game state by its GUID");
        if (a.OnHit is not { Count: > 0 } && a.Delivery == null) throw new BlockError(ctx.Block, Join(path, "onHit"), "an attack that does nothing: give it onHit or a delivery");
        if (a.OnHit is { Count: > 0 } && a.Delivery != null) throw new BlockError(ctx.Block, Join(path, "delivery"), "a delivery carries its own effects: onHit is for a blow");
        if (a.OnHit != null && a.Delivery != null) ctx.Tolerate(Join(path, "onHit"), "a delivery carries its own effects: onHit is for a blow; this empty one is ignored");
    }

    private const string UnusedRule = "; a rule is checked where a creature's behaviour uses it, and that creature is refused";

    /// <param name="ctx">The block being compiled.</param>
    /// <param name="r">The rule.</param>
    /// <param name="path">Where it is in the block, for errors.</param>
    /// <param name="used">A creature lowers it: wrong values refuse the creature. A rule (or behaviour) block on its own only warns, as
    /// 0.2.0-dev.30.6 checked a rule only where a creature used it.</param>
    private static void CheckRule(BlockContext ctx, RuleBlock r, string path, bool used)
    {
        void Bad(string field, string problem)
        {
            if (used) throw new BlockError(ctx.Block, Join(path, field), problem);
            ctx.Tolerate(Join(path, field), problem + UnusedRule);
        }
        if (r.Every is double.NaN or <= 0 or > 3600) Bad("every", $"{r.Every} must be more than 0 and at most 3600 seconds");
        if (!double.IsFinite(r.Cooldown) || r.Cooldown < 0) Bad("cooldown", $"{r.Cooldown} must be finite and at least 0");
        if (r.Chance is double.NaN or < 0 or > 1) Bad("chance", $"{r.Chance} is outside 0..1");
        if (r.When == null) Bad("when", "a condition list is required");
        else for (var i = 0; i < r.When.Count; i++)
            if (r.When[i] == null) Bad($"when[{i}]", "a condition is required");
        if (r.Do is not { Count: > 0 }) Bad("do", "a rule that does nothing");
        else for (var i = 0; i < r.Do.Count; i++)
            if (r.Do[i] == null) Bad($"do[{i}]", "an action is required");
    }

    // ---- cooked files -----------------------------------------------------------------------------------------------

    /// <summary>What the cook made of an animation for one body: the graph's GUID, skeleton and states (name -> state input value and GUID).</summary>
    internal sealed record Graph(string Name, Guid Guid, Guid Skeleton, Dictionary<string, (uint Hash, Guid? Guid, string? Engine)> States,
        Dictionary<string, int> Slots, bool Game, Dictionary<string, string>? SlotJoints = null, int JointCount = 0, JsonObject? FlightRoles = null,
        (uint Solver, int Count)? Feet = null, IReadOnlyList<string>? Joints = null,
        IReadOnlyList<(System.Numerics.Vector3 Pos, System.Numerics.Quaternion Rot)>? JointRest = null);

    private static string Cooked(BlockContext ctx, string mod) => Path.Combine(ctx.Mod.DirectoryOf(mod), "assets", "cooked");

    private static JsonNode? ReadJson(string file)
    {
        // Reject duplicates while parsing, before lazy JsonObject lookup can throw on a field access.
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file),
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static bool ResourceId(JsonNode? node, out Guid id)
    {
        id = Guid.Empty;
        return node is JsonValue value && value.TryGetValue<string>(out var text) &&
            Guid.TryParse(text, out id) && id != Guid.Empty;
    }

    /// <summary>Why the player's cook went on without the block a missing cooked file is of (assets/cooked/left-out.json,
    /// tools/animcook/anicook/blocks.py), or null.</summary>
    private static string? CookLeftOut(BlockContext ctx, string mod, Func<string, bool> of)
    {
        if (ReadJson(Path.Combine(Cooked(ctx, mod), "left-out.json")) is not JsonObject said) return null;
        foreach (var (block, why) in said)
            if (of(block) && why is JsonValue v && v.TryGetValue<string>(out var text))
                return $"the cook on this computer left out {block}: {text}";
        return null;
    }

    private static Graph CookedGraph(BlockContext ctx, string mod, string graph, string path, string file)
    {
        var j = ReadJson(Path.Combine(Cooked(ctx, mod), $"{graph}.graph.json"))
                ?? throw new BlockError(ctx.Block, path, $"its graph {graph} is not cooked: " + (CookLeftOut(ctx, mod, b =>
                    b.StartsWith("animation ", StringComparison.Ordinal) && $"{graph}.".StartsWith($"{b[10..]}.", StringComparison.Ordinal) ||
                    b.StartsWith("body ", StringComparison.Ordinal) && graph.EndsWith($".{b[5..]}", StringComparison.Ordinal))
                    ?? $"an animation with clips is cooked from {file} when the mod builds (kiln build, or kiln cook in the mod's folder). An animation written in C# is not seen by the cook: put it in blocks/*.json and name it")) { NotHere = true };
        BlockError Invalid(string field) => new(ctx.Block, path, $"invalid {field} in cooked graph {graph}, cook the mod again") { NotHere = true };
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (j is not JsonObject || !ResourceId(j["guid"], out var guid) || !ResourceId(j["skeleton"], out var skeleton))
            throw Invalid("graph or skeleton GUID");
        if (j["states"] is not JsonObject rows) throw Invalid("states");
        var states = new Dictionary<string, (uint, Guid?, string?)>(StringComparer.Ordinal);
        foreach (var (k, v) in rows)
        {
            if (v is not JsonObject || Text(v["id"]) is not { } hash || !hash.StartsWith("0x", StringComparison.Ordinal) ||
                !uint.TryParse(hash.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var id)) throw Invalid($"state ID for {k}");
            states[k] = (id, Guid.TryParse(Text(v["guid"]), out var g) ? g : null, Text(v["engine"]));
        }
        if (j["slots"] is not (null or JsonObject)) throw Invalid("slots");
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, value) in (j["slots"] as JsonObject) ?? [])
        {
            if (value is not JsonValue index || !index.TryGetValue<int>(out var slot)) throw Invalid($"slot {key}");
            slots[key] = slot;
        }
        // Older cooks omit the joint metadata. If present it must describe a real skeleton.
        Dictionary<string, string>? slotJoints = null;
        if (j.AsObject().TryGetPropertyValue("slotJoints", out var names))
        {
            if (names is not JsonObject joints) throw Invalid("slotJoints");
            slotJoints = new(StringComparer.Ordinal);
            foreach (var (key, value) in joints)
            {
                var joint = Text(value);
                if (string.IsNullOrWhiteSpace(joint)) throw Invalid($"joint for {key}");
                slotJoints[key] = joint;
            }
        }
        var jointCount = 0;
        if (j.AsObject().TryGetPropertyValue("jointCount", out var size) &&
            (size is not JsonValue count || !count.TryGetValue(out jointCount) || jointCount is < 1 or > 255))
            throw Invalid("jointCount");
        List<string>? jointList = null;
        if (j.AsObject().TryGetPropertyValue("joints", out var jointsNode))
        {
            if (jointsNode is not JsonArray arr) throw Invalid("joints");
            jointList = new List<string>(arr.Count);
            foreach (var item in arr)
            {
                var jname = Text(item);
                if (string.IsNullOrWhiteSpace(jname)) throw Invalid("joints");
                jointList.Add(jname);
            }
        }
        List<(System.Numerics.Vector3 Pos, System.Numerics.Quaternion Rot)>? jointRest = null;
        if (j.AsObject().TryGetPropertyValue("jointRest", out var restNode))
        {
            if (restNode is not JsonArray arr) throw Invalid("jointRest");
            jointRest = new List<(System.Numerics.Vector3, System.Numerics.Quaternion)>(arr.Count);
            static bool ReadFloat(JsonNode? n, out float v)
            {
                v = 0f;
                return n is JsonValue jv && jv.TryGetValue<double>(out var d) && float.IsFinite((float)d) && (v = (float)d) == v;
            }
            foreach (var entry in arr)
            {
                if (entry is not JsonArray pair || pair.Count != 2 ||
                    pair[0] is not JsonArray t || t.Count != 3 ||
                    pair[1] is not JsonArray q || q.Count != 4 ||
                    !ReadFloat(t[0], out var tx) || !ReadFloat(t[1], out var ty) || !ReadFloat(t[2], out var tz) ||
                    !ReadFloat(q[0], out var qx) || !ReadFloat(q[1], out var qy) || !ReadFloat(q[2], out var qz) || !ReadFloat(q[3], out var qw))
                    throw Invalid("jointRest");
                var rot = new System.Numerics.Quaternion(qx, qy, qz, qw);
                rot = rot.LengthSquared() > 1e-12f ? System.Numerics.Quaternion.Normalize(rot) : System.Numerics.Quaternion.Identity;
                jointRest.Add((new System.Numerics.Vector3(tx, ty, tz), rot));
            }
        }
        // the foot solver the cook put into the graph; older cooks and graphs without one say nothing
        (uint, int)? feet = null;
        if (j.AsObject().TryGetPropertyValue("feet", out var solved))
        {
            if (solved is not JsonObject f || Text(f["solver"]) is not { } name || !name.StartsWith("0x", StringComparison.Ordinal) ||
                !uint.TryParse(name.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var solver) ||
                f["count"] is not JsonValue number || !number.TryGetValue<int>(out var legs) || legs is < 1 or > 255) throw Invalid("feet");
            feet = (solver, legs);
        }
        return new Graph(graph, guid, skeleton, states, slots, false, slotJoints, jointCount, j["flightRoles"] as JsonObject, feet, jointList, jointRest);
    }

    /// <summary>The creature catalog's template of a name (tests replace it).</summary>
    internal static Func<string, CreatureTemplate?> GameTemplate = name => Creatures.Available ? Creatures.Template(name) : null;

    /// <summary>A game creature's graph: its GUID from the creature catalog, the state ids it compares against (<c>usedInputIds.parameterIds</c>,
    /// a superset of its states) through the registry views (NpcGameGraph, the Gate's one reader since dev.32 G3b; before, the
    /// graph resource's bytes at +0x28). States unknown when the views do not read them here (kiln.log says why, once).</summary>
    internal static Graph? GameGraph(string template)
    {
        if (GameTemplate(template) is not { } t || t.AnimationGraph == Guid.Empty) return null;
        var states = new Dictionary<string, (uint, Guid?, string?)>(StringComparer.Ordinal);
        if (NpcGameGraph.InputIds(t, out var why) is { } ids)
            foreach (var h in ids)
            {
                var engine = AnimState.Engine.FirstOrDefault(e => e.Hash == h).Name;
                states[engine ?? $"0x{h:x8}"] = (h, null, engine);
            }
        else
            RegistryReads.LogOnce(LogLevel.Info, $"blocks: {template}'s animation states are not readable here ({why}): a sequence that names one of its states is taken as written");
        return new Graph(template, t.AnimationGraph, Guid.Empty, states, [], true);
    }

    private static (Guid Guid, Guid Skeleton, JsonNode? Box) CookedModel(BlockContext ctx, string mod, string model, string path, string file, BodyBlock? body = null,
        string? named = null)
    {
        var stem = model.Replace('/', '_');
        var j = ReadJson(Path.Combine(Cooked(ctx, mod), $"{stem}.model.json"))
                ?? throw new BlockError(ctx.Block, path, $"its model {model} is not cooked: " + (CookLeftOut(ctx, mod, b => b == $"body {named}")
                    ?? $"a body with a model is cooked from {file} when the mod builds (kiln build, or kiln cook in the mod's folder). A body written in C# is not seen by the cook: put it in blocks/*.json and name it")) { NotHere = true };
        if (j is not JsonObject || !ResourceId(j["guid"], out var guid) || !ResourceId(j["skeleton"], out var skeleton))
            throw new BlockError(ctx.Block, path, $"invalid model or skeleton GUID in cooked model {model}, cook the mod again") { NotHere = true };
        if (body != null) NpcPhysics.CheckCooked(ctx, body, j, model, "body");
        return (guid, skeleton, j["boundingBox"]);
    }

    /// <summary>On a dedicated server cooked before 0.2.0-dev.33.28, whose cook wrote no <c>&lt;stem&gt;.model.json</c>: the model's GUID from the body
    /// manifest assets/cooked/npc-bodies.v1.json, its <c>keen::RenderModel</c> row for <c>&lt;stem&gt;.bin</c> marked
    /// <c>skippedOnServer</c>. Null on a game client, with the sidecar there, or without such a row (then the sidecar is missing).</summary>
    private static Guid? ServerModel(BlockContext ctx, string mod, string model)
    {
        if (NpcServerSide.IsClient()) return null;
        var stem = model.Replace('/', '_');
        var dir = Cooked(ctx, mod);
        if (File.Exists(Path.Combine(dir, $"{stem}.model.json"))) return null;
        if (ReadJson(Path.Combine(dir, "npc-bodies.v1.json")) is not JsonObject manifest ||
            manifest["entries"] is not JsonArray entries) return null;
        foreach (var e in entries)
        {
            try
            {
                if (e is JsonObject row && (string?)row["type"] == "keen::RenderModel" && (bool?)row["skippedOnServer"] == true &&
                    ((string?)row["file"])?.Replace('\\', '/').EndsWith($"/{stem}.bin", StringComparison.Ordinal) == true &&
                    Guid.TryParse((string?)row["guid"], out var guid) && guid != Guid.Empty)
                    return guid;
            }
            catch (Exception x) when (x is InvalidOperationException or FormatException) { }  // a field of another type: not this row
        }
        return null;
    }

    private static string ModelName(string file) => file.Contains('.') ? file[..file.LastIndexOf('.')].Replace('\\', '/') : file;
    private static string Stem(string file) => Path.GetFileNameWithoutExtension(file);

    /// <summary>A clip's length in seconds, as the cook made it (clips.json), or null.</summary>
    private static double? ClipLength(BlockContext ctx, string mod, string skeleton, Clip c, bool loopDefault)
    {
        if (c.Name == null) return null;
        var key = $"{skeleton}.{c.Name}" + ((c.Loop ?? loopDefault) ? "" : ".once");
        if (c.RootMotion == true) key += ".rm";
        if (ReadJson(Path.Combine(Cooked(ctx, mod), "clips.json")) is not JsonObject sidecar ||
            sidecar["clips"] is not JsonObject clips || clips[key] is not JsonObject clip ||
            clip["duration"] is not JsonValue value || !value.TryGetValue<double>(out var duration)) return null;
        return duration / (c.Speed ?? 1);
    }

    // ---- creatures --------------------------------------------------------------------------------------------------

    private sealed record Parts(Part<BodyBlock> Body, Part<AnimationBlock> Anim, Part<AIBlock> Ai, Part<BehaviourBlock> Behaviour);

    private static Parts Resolve(BlockContext ctx, string name, PartRef<BodyBlock> bodyRef, PartRef<AnimationBlock>? animRef, PartRef<AIBlock>? aiRef, PartRef<BehaviourBlock>? bhRef)
    {
        var body = PartOf<BodyBlock>(ctx, bodyRef, null, name, "body");
        CheckBody(ctx, body.Block, "body", body.Name);
        var game = body.Block.Template;
        var anim = PartOf(ctx, animRef, game != null ? Animations.All.FirstOrDefault(a => a.Template == game) ?? new AnimationBlock { Template = game } : null, name, "animation");
        CheckAnimation(ctx, anim.Block, "animation");
        var ai = PartOf(ctx, aiRef, new AIBlock { Template = game ?? AiDefault }, name, "ai");
        CheckAi(ctx, ai.Block, "ai");
        var bh = PartOf(ctx, bhRef, game != null ? new BehaviourBlock { Template = game } : Behaviours.None, name, "behaviour");
        CheckBehaviour(ctx, bh.Block, "behaviour", used: true);
        return new Parts(body, anim, ai, bh);
    }

    private static BlockHandle DefineCreature(BlockContext ctx, Lowered low, string name, CreatureBlock c)
    {
        var mod = ctx.Mod.Id;
        var key = c.Was ?? name;
        var p = Resolve(ctx, name, c.Body, c.Animation, c.AI, c.Behaviour);
        var (body, anim, ai, bh) = (p.Body.Block, p.Anim.Block, p.Ai.Block, p.Behaviour.Block);
        NpcPhysics.WarnHeld(ctx, low, body);
        var own = body.Model != null || anim.Clips != null;
        if (body.Template != null && anim.Clips != null)
            throw new BlockError(ctx.Block, "animation", $"the game's {body.Template} is posed by its own skeleton, and this animation has a skeleton of its own: give the creature a body of its own on that skeleton");
        if (body.Model != null && anim.Template != null)
            throw new BlockError(ctx.Block, "animation", $"a body of your own is posed by its own skeleton, and {anim.Template}'s graph is for another: give it an animation of its own");
        if (body.Template != null && anim.Template != null && anim.Template != body.Template && GameGraph(anim.Template)?.Guid != GameGraph(body.Template)?.Guid)
            throw new BlockError(ctx.Block, "animation", $"{anim.Template}'s graph is not {body.Template}'s: a game body plays its own");
        if (own) ctx.Need(ClientsLevel.Mod, body.Model != null ? "body.model" : "animation.clips", "a body or an animation of its own has to be on every player's game: the template, model, skeleton, clips and graph are read at start");

        // the graph and what it answers to
        Graph graph;
        Guid model = Guid.Empty;
        JsonNode? box = null;
        if (own)
        {
            if (p.Anim.Name == null || p.Body.Name == null) throw new BlockError(ctx.Block, "animation", "a body and an animation of your own are blocks of this mod");
            var skeleton = anim.Skeleton ?? Stem(anim.Clips!);
            var bodySkeleton = body.Skeleton ?? Stem(body.Model!);
            NpcBodyRig.SkeletonNames(ctx, bodySkeleton, skeleton);
            var graphName = body.Slots is { Count: > 0 } ? $"{p.Anim.Name}.{p.Body.Name}" : p.Anim.Name;
            graph = CookedGraph(ctx, p.Anim.Mod, graphName, "animation", "blocks/*.json");
            if (anim.Feet != null && graph.Feet == null)
                ctx.Tolerate("animation.feet", $"its cooked graph {graphName} has no foot solver: a Kiln before 0.2.0-dev.33.28 cooked it and did not know the word. Cook the mod again");
            (model, var modelSkeleton, box) = CookedModel(ctx, p.Body.Mod, ModelName(body.Model!), "body.model", "blocks/*.json", body, p.Body.Name);
            NpcBodyRig.Cooked(ctx, body, graph, modelSkeleton);
        }
        else
        {
            graph = GameGraph(anim.Template!) ?? new Graph(anim.Template!, Guid.Empty, Guid.Empty, [], [], true);
        }

        var points = BodyPoints.Cooked(ctx, body, graph);
        var (hitShapes, hitShapeGroups) = BodyHitShapes.Cooked(ctx, mod, key, name, body, graph);
        var flight = NpcFlightRoles.Read(ctx, anim.FlightRoles, graph, p.Anim.Mod);

        // what the AI and the behaviour ask of the animation
        var moves = ai.Moves != false;
        if (own)
        {
            foreach (var need in moves ? new[] { "Walk", "Run" } : [])
                if (!graph.States.Values.Any(s => s.Engine == need))
                    throw new BlockError(ctx.Block, $"animation.{need.ToLowerInvariant()}", $"a creature that moves plays the engine's {need}; this animation has none. Give it one, or ai.moves = false");
            if (bh.Template != null)
                throw new BlockError(ctx.Block, "behaviour", $"behaviour {p.Behaviour.Name ?? ((IPremade)bh).Key} keeps the attacks of {bh.Template}, whose sequences play that creature's states; animation {p.Anim.Name} has none of them. Give it attacks of its own (Behaviours.None with attacks)");
        }
        var states = graph.States;
        var stateInputs = states.ToDictionary(x => x.Key, x => x.Value.Hash, StringComparer.Ordinal);
        var gaits = SpeedGaits.Resolve(ctx, anim.Gaits, stateInputs);
        string StateList() => string.Join(", ", states.Keys.Order());
        var attacks = (bh.Attacks ?? []).Select((a, i) => (Block: ctx.Part(a, $"behaviour.attacks[{i}]"), Index: i)).ToList();
        foreach (var (a, i) in attacks)
        {
            if (a.Plays is not { } plays) continue;
            var path = $"behaviour.attacks[{i}].plays";
            if (states.Count == 0)
            {
                if (!plays.IsGame && plays.EngineName == null) throw new BlockError(ctx.Block, path, $"\"{plays}\" is a state of this mod's, and {graph.Name}'s graph is the game's: name one of its states by id");
                continue;  // a game graph not readable here: the game's own ids, taken as they are
            }
            var hash = plays.Hash(own ? p.Anim.Mod : mod);
            if (!states.Values.Any(s => s.Hash == hash))
                throw new BlockError(ctx.Block, path, $"\"{plays}\" is not a state of {(own ? $"animation {p.Anim.Name}" : $"{graph.Name}'s graph")}; it has {StateList()}. A sequence that sets a state its graph lacks plays nothing, and the hit that follows the clip never comes");
        }
        var phases = bh.Phases?.ToHashSet(StringComparer.Ordinal);

        if (!own && ai.Flight != null)
            throw new BlockError(ctx.Block, "ai.flight", $"the game's {body.Template} is used as it is: flight tuning is for a body of your own");

        if (c.AddComponents?.Any(string.IsNullOrWhiteSpace) == true) throw new BlockError(ctx.Block, "addComponents", "a component is named by its type (\"GenericFeetIKComponent\")");
        if (!own && c.AddComponents is { Count: > 0 })
            throw new BlockError(ctx.Block, "addComponents", $"the game's {body.Template} is used as it is: components go on the template of a body of your own");
        if (!own && c.Tweak.Count > 0)
            throw new BlockError(ctx.Block, "tweak", $"the game's {body.Template} is used as it is: fields are set on the template of a body of your own");
        if (c.VisibilityRange is { } vr)
        {
            if (!double.IsFinite(vr) || !float.IsFinite((float)vr) || vr < 0)
                throw new BlockError(ctx.Block, "visibilityRange", $"{vr} must be finite and at least 0 metres");
            if (vr > VisibilityRangeRuntime.WarnAboveMeters)
                ctx.Warn("visibilityRange", $"{vr} m is above {VisibilityRangeRuntime.WarnAboveMeters} m: Kiln applies it as asked, but the server unloads 256 m cells once all four corners are over 258 m from every player (roughly 258-620 m depending on position in the cell, pausing AI and flight), volumetric fog fades contrast around 350 m, and many far creatures add client animation and network cost (docs/kiln/modding/limits.md)");
        }

        // the template: a game body's own, or a new one for a body of yours
        string template;
        var templateGuid = Guid.Empty;
        var aiBase = ai.Template ?? AiDefault;
        if (own)
        {
            templateGuid = BlockIds.Derive(mod, "template", key);
            template = $"{mod}.{name}";
            var fields = TemplateFields(ctx, body, ai, graph, model, box, moves);
            var flightBody = NpcFlightBody.Lower(ctx, fields, ai, flight, aiBase);
            var mine = NpcFeetBody.Lower(fields, graph).Concat(c.AddComponents ?? []).ToList();
            // the base creature's gear hangs on its own slots: a body of your own does without it
            var added = mine.Count > 0 ? (flightBody.Add ?? []).Concat(mine).Distinct(StringComparer.Ordinal).ToList() : flightBody.Add;
            low.Clone("templates", templateGuid, template, aiBase, fields, addComponents: added, removeComponents: GearOf(aiBase),
                startsOnGround: flightBody.StartsOnGround, stripCombatColliders: hitShapeGroups.Count > 0);
            BodyHitShapes.LowerTemplates(low, hitShapeGroups);
            if (c.Tweak.Count > 0) low.Tweak(ctx.Block, "templates", template, c.Tweak);
            // and its hit, stun and death sequences play this animation's states, not the base creature's
            low.AfterCommit(() => NpcReactions.Add(ctx.Mod, key, name, aiBase, template, graph));
        }
        else template = body.Template!;

        // how its brain sees: checked here, with no world; without a brain it would claim to change the game's own AI
        if (NpcPerception.Problem(bh.Perception) is { } wrong) throw new BlockError(ctx.Block, "behaviour.perception", wrong);
        if (bh.Perception != new NpcPerceptionPolicy() && bh.Brain == null && bh.BrainName == null)
            throw new BlockError(ctx.Block, "behaviour.perception", "perception is how a brain sees: this behaviour has no brain, and the game's own AI sees as the game decides");
        foreach (var w in NpcPerception.Warnings(bh.Perception)) ctx.Warn("behaviour.perception", w);
        var owner = OwnerFor(ctx);
        var live = ModContext.CurrentMod is { } current && current.Info.Id == mod ? current : Mods.Get(mod)?.Info is { } modInfo ? ModContext.FindLive(modInfo) : null;
        var info = new NpcCreature
        {
            Perception = bh.Perception, Context = live,
            Mod = mod, Name = name, Variant = $"{mod}:{name}", Template = template, TemplateGuid = templateGuid, Owner = owner,
            Sight = ai.Sight ?? 30, Faction = ai.Faction,
            Brain = bh.Brain ?? (bh.BrainName is { } bn ? NpcRuntime.Lookup(NpcRuntime.Brains, bn) : null),
            States = stateInputs, Gaits = gaits, HitShapeGroups = hitShapeGroups,
            PromptBody = own ? new OfferGeometry(body, graph, box) : null,
        };

        // the behaviour: an arsenal of its own when it adds anything; written now on the tick thread of a server world, else when one runs
        var writeNow = ArsenalsHere() && NpcServerSide.Now;
        var spec = Arsenal(ctx, low, mod, key, name, bh, ai, attacks, graph, own, p.Anim, phases, info, writeNow, out var kiln);
        if (spec != null)
        {
            info.Arsenal = RuleIds.Derive(mod, "arsenal", key);
            if (!own && attacks.Any(a => a.Block.Sequence == null)) ctx.Need(ClientsLevel.Kiln, "behaviour.attacks", "an attack of its own is a new sequence: Kiln clients get it from the server");
        }

        // what it drops when it dies: Kiln rolls the table where the death is reported (Items/LootTables.cs)
        var drops = c.Drops is { } dropsRef ? Compiler.LootPlanOf(ctx, low, dropsRef, "drops") : null;

        // the variant every creature of the block is, and where it turns up by itself
        var variant = Variant(ctx, c, info, body, ai, bh, own, moves);
        low.Json["creature"] = new JsonObject
        {
            ["variant"] = info.Variant, ["template"] = template, ["base"] = own ? aiBase : null, ["graph"] = graph.Guid == Guid.Empty ? null : graph.Guid.ToString(),
            ["model"] = model == Guid.Empty ? null : model.ToString(), ["states"] = new JsonArray(states.Keys.Order().Select(k => (JsonNode)k).ToArray()),
            ["arsenal"] = info.Arsenal?.ToString(), ["brain"] = info.Brain != null, ["clients"] = own ? "mod" : spec != null && attacks.Any(a => a.Block.Sequence == null) ? "kiln" : "none",
            ["variantValues"] = JsonSerializer.SerializeToNode(new { variant.Level, Faction = variant.Faction?.ToString(), variant.Scale, variant.DamageFactor, variant.XpFactor,
                Disable = variant.DisableFeatures.ToString(), Ai = new SortedDictionary<string, string>(variant.Ai), variant.Leash }),
        };
        if (drops != null) ((JsonObject)low.Json["creature"]!)["drops"] = drops.ToJson();
        if (c.VisibilityRange is { } vrJson) ((JsonObject)low.Json["creature"]!)["visibilityRange"] = vrJson;
        var spawns = c.Spawns ?? [];
        foreach (var (s, i) in spawns.Select((s, i) => (s, i)))
        {
            if (s == null) throw new BlockError(ctx.Block, $"spawns[{i}]", "a spawn rule is required");
            if (string.IsNullOrWhiteSpace(s.Replaces)) throw new BlockError(ctx.Block, $"spawns[{i}].replaces", "a game creature name is required");
            if (s.Chance is double.NaN or < 0 or > 1) throw new BlockError(ctx.Block, $"spawns[{i}].chance", $"{s.Chance} is outside 0..1");
            if (s.NightOnly && s.DayOnly) throw new BlockError(ctx.Block, $"spawns[{i}]", "night only or day only, not both");
            if (Creatures.Available && Creatures.Template(s.Replaces) is null) throw new BlockError(ctx.Block, $"spawns[{i}].replaces", RunningGame.NoNamed("creature", s.Replaces));
        }
        // The arsenal, the variant and the spawn rules are the server world's. On the tick thread (a server's OnLoad, a data file's block) they are
        // written now, and what the arsenal's writer refuses is refused by name before anything else of the block is registered. A game client runs
        // OnLoad off the tick thread and has no server world until it hosts one: there they wait for it (NpcServerSide).
        // A late call (code of a mod already gone: a boot author whose OnBoot ended passes Blocks.Define's live check) has a late owner key, whose
        // Native 0 is "no owner": the arsenal and variant writers take owners by Native, so it would remove and write Kiln's own layers there. The
        // server world gets nothing of it.
        var late = owner.Late;
        if (spec != null && writeNow && !late)
            DefineArsenal(ctx, info, spec, owner, mod, name, thrown: true, kiln);
        else if (spec != null && !late)
            NpcServerSide.Post(ctx.Mod, ctx.Block, () => DefineArsenal(ctx, info, spec, owner, mod, name, thrown: false, kiln));
        low.AfterCommit(() =>
        {
            NpcRuntime.Register(info);
            LootRuntime.Register(info.Variant, ctx.Mod.Id, name, drops);
            AiRuntime.Attach(info, ai);   // npcai: relations, sense filter (Ai/AiRuntime.cs)
            if (!late) NpcServerSide.Post(ctx.Mod, ctx.Block, () => Register(ctx, info, variant, spawns));
            if (!late && c.VisibilityRange is > 0) VisibilityRangeRuntime.Add(ctx.Mod, ctx.Block, templateGuid, template, (float)c.VisibilityRange.Value);
        });
        return new CreatureHandle(mod, name, templateGuid == Guid.Empty ? BlockIds.Derive(mod, "creature", key) : templateGuid, template, c, info)
        { AttachmentPoints = points, HitShapes = hitShapes, VisualBounds = body.VisualBounds, FlightStates = flight?.States };
    }

    /// <summary>What of a base creature's gear its template has: removed from a template on a body of your own.</summary>
    private static IReadOnlyList<string>? GearOf(string template)
    {
        // Before the game's templates are read, or off the tick thread (a game client's OnLoad), what the default base is known to have: a client and its
        // server must make the same clone, so the answer can't depend on where it was asked.
        IReadOnlyList<string>? Known() => template == AiDefault ? ["SubEntities", "HookShotAnchorSubEntity"] : null;
        if (template == AiDefault || !Game.IsTickThread) return Known();
        GameDataEntry? t;
        try { t = Content.Templates.Get(template); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException) { return Known(); }
        if (t == null) return Known();
        var gear = new List<string>();
        foreach (var c in new[] { "SubEntities", "HookShotAnchorSubEntity" })
        {
            try
            {
                if (t.GetJson(c) is { } j && j["absent"] is null) gear.Add(c);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) { }
        }
        return gear.Count > 0 ? gear : null;
    }

    // The calling mod's key when it defines its own block (a late call's is marked Late: see where it is used), else the named owner of the mod's
    // blocks (a data file compiled on Kiln's own tick).
    private static Creatures.OwnerKey OwnerFor(BlockContext ctx) =>
        BlocksBridge.CallerModId == ctx.Mod.Id ? Creatures.OwnerKey.Caller("Blocks.Define") : Creatures.OwnerKey.Named($"blocks:{ctx.Mod.Id}");

    /// <summary>The template a body of your own is: the AI's creature with the cooked graph and model, its own state fields and size.</summary>
    private static JsonObject TemplateFields(BlockContext ctx, BodyBlock body, AIBlock ai, Graph graph, Guid model, JsonNode? box, bool moves)
    {
        string? G(string engine) => AnimState.Engine.First(e => e.Name == engine).Guid?.ToString();
        var t = new JsonObject
        {
            ["AnimationGraphResourceComponent2.animationGraph"] = graph.Guid.ToString(),
            ["ModelResource.model"] = model.ToString(),
            // states the AI names by field: what this animation has. Run has no GUID a field can name, so fleeing walks.
            ["Enemy01BehaviorState.combatSetup.combatIdleAnimation"] = G("IdleCombat"),
            ["Enemy01BehaviorState.fleeSetup.fleeAnimation"] = G("Walk"),
            ["Enemy01BehaviorState.patrolSetup.patrolAnimation"] = G("Walk"),
            ["Enemy01BehaviorState.sleepSetup.sleepAnimation"] = G("Idle"),
            ["Locomotion.waterConfig.swimIdleAnimation"] = G("Idle"),
            ["Locomotion.waterConfig.swimMoveAnimation"] = G("Walk"),
            ["Locomotion.waterConfig.swimSprintAnimation"] = G("Walk"),
            ["Locomotion.waterConfig.diveIdleAnimation"] = G("Idle"),
            ["Locomotion.waterConfig.diveMoveAnimation"] = G("Walk"),
            ["Locomotion.waterConfig.diveSprintAnimation"] = G("Walk"),
        };
        var scale = body.Scale ?? 1;
        if (body.Scale is { } s) t["ScaleComponent.uniformScale"] = s;
        // what the server culls and aims by: the model's own bounds
        if (box != null)
        {
            double At(string end, string axis, int i)
            {
                var coordinate = (box as JsonObject)?[end] switch
                {
                    JsonArray { Count: >= 3 } a => a[i],
                    JsonObject v => v[axis],
                    _ => null,
                };
                return coordinate is JsonValue n && n.TryGetValue<double>(out var value) ? value * scale : double.NaN;
            }
            foreach (var (axis, i) in new[] { ("x", 0), ("y", 1), ("z", 2) })
            {
                var min = At("min", axis, i);
                var max = At("max", axis, i);
                if (!float.IsFinite((float)min) || !float.IsFinite((float)max) || min > max)
                    throw new BlockError(ctx.Block, "body.model", $"the cooked model needs finite, ordered {axis} bounds after scaling");
                t[$"Enemy01BehaviorState.defaultLocalBoundingBoxMin.{axis}"] = min;
                t[$"Enemy01BehaviorState.defaultLocalBoundingBoxMax.{axis}"] = max;
            }
        }
        if (body.Size is { } size)
        {
            t["PathWalker.horizontalRadius"] = size.Radius;
            t["PathWalker.height"] = size.Height;
            t["MovementColliderConfig.width"] = size.Radius * 2;
            t["MovementColliderConfig.height"] = size.Height;
        }
        if (body.Colliders is { Count: > 0 } cs)
        {
            // every collider mode's first two capsules (hits, then what it bumps into); a single shape is both
            for (var k = 0; k < 2; k++)
            {
                var c = cs[Math.Min(k, cs.Count - 1)];
                var at = $"ColliderResourceComponent.colliders[*].dataArray[CapsuleColliderData#{k}]";
                t[$"{at}.shape.radius"] = c.Radius;
                t[$"{at}.shape.length"] = c.Shape == "capsule" ? Math.Max(0, c.Height - 2 * c.Radius) : 0;
                // Enshrouded's CapsuleColliderData.offset.y is the bottom sphere center (height spans offset.y - r .. offset.y + length + r).
                t[$"{at}.offset.y"] = c.Radius;
                t[$"{at}.offset.z"] = 0.0;
            }
        }
        if (ai.Faction is { } f) t["Faction.faction"] = f.ToString();
        // an AI value names a component when it starts with one (upper case); without one it is Enemy01BehaviorState's
        foreach (var (k, v) in AiValues(ai)) t[char.IsUpper(k[0]) ? k : $"Enemy01BehaviorState.{k}"] = Number(v);
        return t;
    }

    private static JsonNode Number(string v) =>
        long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l) ? JsonValue.Create(l)
        : ulong.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var u) ? JsonValue.Create(u)
        : double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d)
        : v is "true" or "false" ? JsonValue.Create(v == "true") : JsonValue.Create(v);

    /// <summary>The AI's values by path, <c>Enemy01BehaviorState</c> paths without the component's name.</summary>
    private static SortedDictionary<string, string> AiValues(AIBlock ai)
    {
        var v = new SortedDictionary<string, string>(StringComparer.Ordinal);
        static string N(double d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        // The game's sight check reads combatCommitmentSetup. aggroSetup.viewRange is only the radius of the search for candidates (never below
        // 64 m), so it follows a sight beyond that; aggroSetup's aggroRange and viewConeHalfAngle are not read at all.
        if (ai.Sight is { } s)
        {
            v["combatCommitmentSetup.view.range"] = N(s);
            if (s > 64) v["aggroSetup.viewRange"] = N(s);
        }
        if (ai.SightAngle is { } sa) v["combatCommitmentSetup.view.coneHalfAngle"] = N(sa);
        if (ai.Aggro is { } ag) v["combatCommitmentSetup.gain.inRange.range"] = N(ag);
        AiLowering.Values(ai, v);   // npcai's fields; Tune still wins
        foreach (var (k, x) in ai.Tune ?? new Dictionary<string, string>()) v[k] = x;
        return v;
    }

    private static CreatureVariant Variant(BlockContext ctx, CreatureBlock c, NpcCreature info, BodyBlock body, AIBlock ai, BehaviourBlock bh, bool own, bool moves)
    {
        var stats = c.Stats ?? new CreatureStats();
        if (stats.Level is < 1 or > 60) throw new BlockError(ctx.Block, "stats.level", $"{stats.Level} is outside 1..60");
        if (stats.Damage is double.NaN or < 0 or > 100) throw new BlockError(ctx.Block, "stats.damage", $"{stats.Damage} is outside 0..100");
        if (stats.Experience is double.NaN or < 0 or > 100) throw new BlockError(ctx.Block, "stats.experience", $"{stats.Experience} is outside 0..100");
        var off = own ? OwnStatesOff : EnemyFeatures.None;
        if (!moves) off |= EnemyFeatures.Move | EnemyFeatures.Roaming | EnemyFeatures.Patrol | EnemyFeatures.Run;
        if (ai.Fights == false) off |= EnemyFeatures.Combat;
        off |= AiLowering.Disabled(ai);   // npcai
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!own)
            foreach (var (k, v) in AiValues(ai)) values[k] = v;   // a game body's template is the game's: the values go on each creature
        if (info.Arsenal is { } arsenal) values["EnemyArsenalReference.arsenal"] = arsenal.ToString();
        var resist = new Dictionary<DamageKind, float>();
        foreach (var (k, v) in stats.Takes ?? new Dictionary<DamageKind, double>())
        {
            if (!float.IsFinite((float)v) || v < 0) throw new BlockError(ctx.Block, $"stats.takes[{k}]", $"{v} must be a number, 0 or more");
            if (v > 10) ctx.Warn($"stats.takes[{k}]", $"{v} is above 10, the most known to work: it is used as written" + (v > 100 && k is DamageKind.Physical or DamageKind.Cut or DamageKind.Pierce or DamageKind.Blunt ? ", and the game stops at 100 for this kind" : ""));
            resist[k] = (float)v;
        }
        return new CreatureVariant
        {
            Id = info.Variant, Base = info.Template, Name = c.Name, Level = stats.Level, Faction = ai.Faction, Scale = own ? null : (float?)body.Scale,
            DamageFactor = (float?)stats.Damage, XpFactor = (float?)stats.Experience, Resistances = resist, DisableFeatures = off, EnableFeatures = AiLowering.Enabled(ai) & ~off, Ai = values,
            Leash = ai.Leash,   // each creature's own, on the game's body and on one of yours: no template has it
        };
    }

    // What writes a block's arsenal, how many rules the game's arsenal a behaviour starts from has, and whose additions an arsenal has, by owner and
    // source (tests put their own in).
    internal static Func<bool> ArsenalsHere = () => Creatures.Available;
    internal static Func<string, (int Rules, bool Exact)?> StartRulesOf = ReadStartRules;
    internal static Action<Guid, ArsenalSpec, Creatures.OwnerKey, string, string> WriteArsenal = (id, spec, owner, mod, source) => Arsenals.DefineFor(id, spec, owner, mod, source);
    internal static Func<Guid, IEnumerable<(ulong Owner, string Source)>> LayersOn = id => Arsenals.HandlesOf(id).Select(h => (h.Owner.Native, h.Source));

    private static void DefineArsenal(BlockContext ctx, NpcCreature info, ArsenalSpec spec, Creatures.OwnerKey owner, string mod, string name, bool thrown, AfterFleeRule? kiln = null)
    {
        if (!ArsenalsHere()) return;
        var id = info.Arsenal!.Value;
        var source = $"blocks:{name}";
        var put = kiln;
        if (kiln != null)
        {
            // where it is written: the rules of the arsenal it starts from (a game client's block), and any other owner's additions to this one
            var others = spec.Rules.Count + (spec.PickTarget != null ? 1 : 0);
            var why = kiln.Later ? NoRoomFor(kiln.Template == null ? (0, true) : StartRulesOf(kiln.Template), others) : null;
            if (why == null && LayersOn(id).Any(l => l.Owner != owner.Native)) why = NoRoom.Others;
            if (why is { } no)
            {
                SayNoRoom(ctx.Mod, NoRoomText(ctx.Block, kiln.Field, no, kiln.Template));
                put = null;
            }
            kiln.Shown.Decided(why, shown: kiln.Later);
        }
        try
        {
            WriteArsenal(id, put == null ? spec : WithRule(spec, put.Rule), owner, mod, source);
            if (put == null) KilnRuleIn.TryRemove(id, out _);
            else
            {
                if (Interlocked.Exchange(ref _hooked, 1) == 0) Arsenals.Writing += OnArsenalWrite;
                KilnRuleIn[id] = new KilnRuleWritten(spec, owner, mod, source, ctx.Mod, ctx.Block, put, ModContext.CurrentMod);
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            KilnRuleIn.TryRemove(id, out _);
            if (thrown) throw new BlockError(ctx.Block, "behaviour", e.Message);
            NpcServerSide.Fail(ctx.Mod, new BlockError(ctx.Block, "behaviour", e.Message).Message);
        }
    }

    // The block arsenals Kiln's rule went into, with what to write there without it, and the mod it was written as (null: Kiln's own work, as a
    // data file's block is). Only blocks of mods made for mod API 1.0 or later get the rule (MadeForAfterFlee), so a block of a mod made before
    // is never here, and the hook below is added only with the first rule that goes in: until then an arsenal write costs nothing more.
    private sealed record KilnRuleWritten(ArsenalSpec Spec, Creatures.OwnerKey Owner, string ModId, string Source, ModBlocks Mod, string Block, AfterFleeRule Rule,
        ModContext? WrittenAs);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, KilnRuleWritten> KilnRuleIn = new();
    private static int _hooked;

    /// <summary>Another owner is about to add to an arsenal (<c>Arsenals.Writing</c>). Where it is a block's that has Kiln's rule, the rule steps
    /// back first: the block's arsenal is written again without it, so neither the block's additions nor the other owner's go past the 32 because
    /// of it, in whichever order kiln.creatures applies them. Tick thread.</summary>
    internal static void OnArsenalWrite(Guid id, Creatures.OwnerKey writer, string source)
    {
        // the owner's own write takes the place of what it wrote there (kiln.creatures keeps one set of additions per owner): the block's decides again
        if (!KilnRuleIn.TryGetValue(id, out var w) || w.Owner.Native == writer.Native) return;
        if (!KilnRuleIn.TryRemove(new(id, w)) || w.Source == source) return;   // the block written again under a new owner: that write decides
        if (!LayersOn(id).Any(l => l.Owner == w.Owner.Native && l.Source == w.Source)) return;   // its mod has gone, and its additions with it
        SayNoRoom(w.Mod, NoRoomText(w.Block, w.Rule.Field, NoRoom.Others, w.Rule.Template));
        w.Rule.Shown.Decided(NoRoom.Others, shown: true);
        // written as the block's own write was, not as the other owner's call it runs in: what the block's rules run by code (a cast, an effect,
        // its target picker) goes with its own mod, or none, and the other owner's unload later stops none of it
        var outer = ModAttribution.Capture();
        outer.SwitchTo(w.WrittenAs);
        try { WriteArsenal(id, w.Spec, w.Owner, w.ModId, w.Source); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            NpcServerSide.Fail(w.Mod, new BlockError(w.Block, "behaviour", e.Message).Message);
        }
        finally { outer.Restore(); }
    }

    private static ArsenalSpec WithRule(ArsenalSpec spec, ArsenalRule rule) => new()
    {
        From = spec.From, Attacks = spec.Attacks, Rules = [.. spec.Rules, rule], PickAttack = spec.PickAttack, PickTarget = spec.PickTarget, PickEvery = spec.PickEvery,
    };

    private static void Register(BlockContext ctx, NpcCreature info, CreatureVariant variant, IReadOnlyList<SpawnBlock> spawns)
    {
        if (!Creatures.Available)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {ctx.Mod.Id}: {ctx.Block}: kiln.creatures is not here: the creature is defined, and nothing spawns it");
            return;
        }
        var source = $"blocks:{info.Name}";
        bool Add()
        {
            CreatureVariants.RemoveOwned(info.Owner, source);
            try { CreatureVariants.Add(variant, info.Owner, source); }
            catch (ArgumentException) when (variant.Base == info.Template && info.TemplateGuid != Guid.Empty) { return false; }  // its template is registered a little later
            foreach (var s in spawns)
                CreatureVariants.AddRule(new CreatureSpawnRule(s.Replaces, variant.Id, s.Chance, s.NightOnly, s.DayOnly), info.Owner, source);
            BlocksBridge.Log(LogLevel.Info, $"blocks: {ctx.Mod.Id}: {ctx.Block}: variant {variant.Id} on {variant.Base}{(spawns.Count > 0 ? $", {spawns.Count} spawn rule(s)" : "")}");
            return true;
        }
        if (Add()) return;
        var done = false;
        BlocksBridge.OnReady(() => done || (done = Add()), () => !done);
    }

    // ---- the arsenal ------------------------------------------------------------------------------------------------

    private static ArsenalSpec? Arsenal(BlockContext ctx, Lowered low, string mod, string key, string name, BehaviourBlock bh, AIBlock ai,
        List<(AttackBlock Block, int Index)> attacks, Graph graph, bool own, Part<AnimationBlock> anim, HashSet<string>? phases, NpcCreature info,
        bool writeNow, out AfterFleeRule? kiln)
    {
        kiln = null;
        var rules = bh.Rules ?? [];
        var aiRules = AiLowering.Rules(ai, name);   // npcai: the AI block's own rules (flee)
        var pickTarget = ai.PickTarget ?? (ai.PickTargetName is { } tn ? NpcRuntime.Lookup(NpcRuntime.Targets, tn) : null);
        var pickAttack = bh.PickAttack ?? (bh.PickAttackName is { } an ? NpcRuntime.Lookup(NpcRuntime.AttackPicks, an) : null);
        if (attacks.Count == 0 && rules.Count == 0 && aiRules.Count == 0 && pickTarget == null && pickAttack == null) return null;
        if (bh.Template != null && Creatures.Available && Creatures.Template(bh.Template) is null)
            throw new BlockError(ctx.Block, "behaviour.template", RunningGame.NoNamed("creature", bh.Template));

        var list = new List<ArsenalAttack>();
        var names = new List<string>();
        foreach (var (a, i) in attacks)
        {
            var aname = a.Name ?? $"attack{i}";
            names.Add(aname);
            var path = $"behaviour.attacks[{i}]";
            var sequence = a.Sequence ?? AttackSequence(ctx, low, mod, key, name, aname, a, path, own ? anim : null, info);
            info.AttackSequences[aname] = sequence;
            list.Add(ArsenalAttackOf(mod, aname, a, sequence));
        }

        var flees = aiRules.Count > 0;
        var outRules = ArsenalRules(ctx, low, mod, key, name, rules, phases, names, info, aiRules, act => flees |= Flees(act));
        var below = aiRules.Count > 0;
        var picker = pickTarget != null;
        // the game's arsenal the behaviour starts from, counted here only where its arsenal is written now (a game client's OnLoad has no world)
        var start = bh.Template != null && writeNow ? StartRulesOf(bh.Template) : null;
        CheckRuleCount(ctx, bh, start is { Exact: true } exact ? exact.Rules : 0, outRules.Count, aiRules.Count, below, picker);
        string? noRoom = null, afterFlee = null;   // afterFlee: Lowered's arsenal.afterFlee, for a block that runs away
        var field = below ? "ai.flee" : "behaviour.rules";
        if (flees && outRules.Any(NamesFleeWait)) afterFlee = AfterFleeOwn;   // a rule of its own on WaitAfterFlee: the mod decides there
        else if (flees && !MadeForAfterFlee(info.Context))
        {
            // A mod made before 1.0 keeps its block's arsenal as it loaded before 1.0, also what other owners build on it: no rule of Kiln's,
            // no hook, and one info line. Decided here, once.
            afterFlee = AfterFleeBefore;
            var made = info.Context?.BuiltForApi;
            var text = $"block {ctx.Block}: {field}: the mod is made for mod API {(made is { } v ? v.ToString() : "(not known)")}, before 1.0, so Kiln adds no rule that ends the game's WaitAfterFlee and its arsenal is as before 1.0. " +
                       $"After running away the creature waits where it is until something hits it, as the game has it. A rule of your own on EnemyState.WaitAfterFlee ends the wait, or a build for mod API {AfterFleeSince} gets Kiln's rule";
            var blocks = ctx.Mod;
            low.AfterCommit(() => BlocksBridge.Log(LogLevel.Info, $"blocks: {blocks.Id}: {text}"));
        }
        else if (flees)
        {
            // Kiln's rule takes no place and no name a block had for its own before 1.0 (each of its rules is one): where the 32 are full, the
            // creature waits as the game has it. They count with the rules of the game's arsenal the behaviour starts from, and with what other
            // owners add to the block's arsenal; both are counted where the arsenal is written (DefineArsenal): a game client's block when a
            // server world writes it. What is known here already decides.
            var after = AfterFlee(name, [.. outRules, .. aiRules]);
            var others = outRules.Count + aiRules.Count + (picker ? 1 : 0);
            var why = bh.Template == null ? NoRoomFor((0, true), others) : writeNow ? NoRoomFor(start, others) : null;
            if (why is { } no)
            {
                noRoom = NoRoomText(ctx.Block, field, no, bh.Template);
                afterFlee = AfterFleeOut(no);
            }
            else
            {
                kiln = new AfterFleeRule(after, bh.Template, field, Later: !writeNow);
                afterFlee = writeNow ? AfterFleeIn : AfterFleeIfRoom;
            }
        }
        if (noRoom != null) NoRoomAfterFlee(ctx, low, noRoom);
        outRules.AddRange(aiRules);   // npcai

        Func<NpcView, string?>? pick = null;
        if (pickAttack != null)
            pick = npc => pickAttack(npc) is { } n ? names.Contains(n) ? RuleIds.Derive(mod, "attack", n).ToString() : n : null;
        static JsonObject RuleShown(ArsenalRule r) => new()
        {
            ["name"] = r.Name, ["on"] = r.When.ToString(), ["every"] = r.Every, ["cooldown"] = r.Cooldown,
            ["when"] = new JsonArray(r.If.Select(x => (JsonNode)Shown(x.Json)).ToArray()), ["do"] = new JsonArray(r.Do.Select(x => (JsonNode)Shown(x.Json)).ToArray()),
        };
        var shownRules = new JsonArray(outRules.Select(r => (JsonNode)RuleShown(r)).ToArray());
        if (kiln != null)
        {
            var j = RuleShown(kiln.Rule);
            if (kiln.Later) j["ifRoom"] = true;   // the server world puts it in where the 32 have room when it writes the arsenal
            shownRules.Add(j);
            kiln.Shown = new AfterFleeShown(ctx.Mod, name, low.Json, j);   // Lowered by the block's name
        }
        low.Json["arsenal"] = new JsonObject
        {
            ["from"] = bh.Template,
            ["attacks"] = new JsonArray(list.Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["sequence"] = a.Sequence?.ToString(), ["style"] = string.Join(",", a.Style ?? []), ["range"] = a.MaxRange, ["chance"] = a.Chance }).ToArray()),
            ["rules"] = shownRules,
            ["pickAttack"] = pickAttack != null, ["pickTarget"] = pickTarget != null,
        };
        if (afterFlee != null) low.Json["arsenal"]!["afterFlee"] = afterFlee;
        return new ArsenalSpec
        {
            From = bh.Template is { } t ? Arsenals.OfTemplate(t) : null,
            Attacks = list, Rules = outRules, PickAttack = pick, PickTarget = pickTarget, PickEvery = bh.PickEvery ?? ai.PickEvery ?? 0.25,
        };
    }

    /// <summary>The rules of the game's arsenal a behaviour starts from, as the running game has them now (on the tick thread): exact while only the
    /// game's are there; with another mod's additions (<c>Arsenals.Extend</c>) more than the writer counts, which it does not add. Null where it cannot say.</summary>
    private static (int Rules, bool Exact)? ReadStartRules(string template)
    {
        if (!Creatures.Available || !Game.IsTickThread) return null;
        try
        {
            if (Arsenals.OfTemplate(template) is not { } id) return (0, true);   // nothing to start from
            return Arsenals.Info(id) is { } a ? (a.Rules.Count, !a.IsKiln) : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return null; }   // not readable now
    }

    /// <summary>Kiln's rule that ends the wait after running away, where the block's arsenal had room for it when it was defined: written with the
    /// arsenal where the rest is counted then (<c>Later</c>: the rules of the game's arsenal <c>Template</c>, for a block a game client defined) and no
    /// other owner adds to that arsenal. <c>Shown</c> is its entry in the block's Lowered.</summary>
    private sealed record AfterFleeRule(ArsenalRule Rule, string? Template, string Field, bool Later)
    {
        public AfterFleeShown Shown { get; set; } = null!;
    }

    /// <summary>Kiln's rule in the block's <c>Blocks.Lowered</c>, which shows it as written once it is decided: without its <c>ifRoom</c> mark where it
    /// went in, and not at all where it did not (as where it is decided when the block is defined); <c>arsenal.afterFlee</c> says which, and why.</summary>
    private sealed class AfterFleeShown(ModBlocks mod, string block, JsonObject json, JsonObject rule)
    {
        private readonly object _gate = new();

        /// <summary><paramref name="why"/>: null where the rule went in. <paramref name="shown"/>: decided after the block's Define has shown its
        /// document (where a server world writes the arsenal later, or another owner writes to it); otherwise while the Define runs on, before it
        /// is shown.</summary>
        public void Decided(NoRoom? why, bool shown)
        {
            lock (_gate)
            {
                if (!shown)
                {
                    if (rule.Parent is JsonArray mine) Apply(json, mine, rule, why);   // not shown yet: nothing else has this document
                    return;
                }
                // Lowered may be read on any thread, so the decision comes as a new document. One the block's mod has made again since (it loaded
                // again) is no longer Lowered's, and is left as it was: a reader may still hold it.
                if (!mod.Lowered.TryGetValue(block, out var cur) || !ReferenceEquals(cur, json) || json["arsenal"]?["rules"] is not JsonArray rules) return;
                var at = rules.IndexOf(rule);
                if (at < 0) return;
                var next = (JsonObject)json.DeepClone();
                var nextRules = (JsonArray)next["arsenal"]!["rules"]!;
                var nextRule = (JsonObject)nextRules[at]!;
                Apply(next, nextRules, nextRule, why);
                if (mod.Lowered.TryUpdate(block, next, json)) (json, rule) = (next, nextRule);
            }
        }

        private static void Apply(JsonObject doc, JsonArray list, JsonObject entry, NoRoom? why)
        {
            if (why == null) entry.Remove("ifRoom");
            else list.Remove(entry);
            if (doc["arsenal"] is JsonObject arsenal) arsenal["afterFlee"] = why is { } no ? AfterFleeOut(no) : AfterFleeIn;
        }
    }

    // What a block's Lowered says of Kiln's rule that ends the wait after running away (arsenal.afterFlee), for a block that runs away: it went in
    // (its entry is in arsenal.rules), it goes in where a server world writes the arsenal and the 32 have room then (ifRoom), or why there is none.
    internal const string AfterFleeIn = "in", AfterFleeIfRoom = "ifRoom", AfterFleeOwn = "ownRule", AfterFleeBefore = "notBuiltFor1.0";

    private static string AfterFleeOut(NoRoom why) => why switch
    {
        NoRoom.Full => "full",
        NoRoom.Uncounted => "uncounted",
        NoRoom.Extended => "extended",
        _ => "others",
    };

    /// <summary>The mod API from which Kiln adds its rule that ends the wait after running away to a creature block. A block of a mod made for an
    /// older one keeps its arsenal as it was before 1.0, and so does what other owners build on it (an arsenal that starts from it, an addition to
    /// it): decided once, when the block is defined. The release prep bumps Kiln.Mods.ApiVersion to it; change this with it if that number moves.</summary>
    internal static readonly Version AfterFleeSince = new(1, 0, 0);

    /// <summary>The block's mod is made for mod API <see cref="AfterFleeSince"/> or later (<c>ModContext.BuiltForApi</c>: kilnBuild.api, else the
    /// floor of apiVersion). Not known: no, as Kiln.Saves' Persist.Carried has it.</summary>
    private static bool MadeForAfterFlee(ModContext? mod) => mod?.BuiltForApi is { } v && v >= AfterFleeSince;

    private enum NoRoom { Full, Uncounted, Extended, Others }

    /// <summary>Why the 32 have no room for Kiln's rule, where the arsenal it starts from has <paramref name="start"/> rules (null: not countable now;
    /// not exact: with another mod's additions, which the writer does not add) and the block makes <paramref name="others"/>; null where they do.</summary>
    private static NoRoom? NoRoomFor((int Rules, bool Exact)? start, int others) =>
        start is not { } s ? NoRoom.Uncounted : s.Rules + others < MaxArsenalRules ? null : s.Exact ? NoRoom.Full : NoRoom.Extended;

    /// <summary>Why no rule of Kiln's ends the wait after running away.</summary>
    private static string NoRoomText(string block, string field, NoRoom why, string? template)
    {
        const string waits = "After running away the creature waits where it is until something hits it, as the game has it.";
        return why switch
        {
            NoRoom.Full => $"block {block}: {field}: its arsenal's {MaxArsenalRules} rules are full, so Kiln adds no rule that ends the game's WaitAfterFlee. {waits} One rule fewer makes room, or a rule of your own on EnemyState.WaitAfterFlee",
            NoRoom.Uncounted => $"block {block}: {field}: the rules of the arsenal of {template}, which the behaviour starts from, could not be counted, so Kiln adds no rule that ends the game's WaitAfterFlee: it could take the arsenal past its {MaxArsenalRules} rules. {waits} A rule of your own on EnemyState.WaitAfterFlee ends the wait",
            NoRoom.Extended => $"block {block}: {field}: another mod adds rules to the arsenal of {template}, which the behaviour starts from (Arsenals.Extend), and they cannot be told apart from its own, so Kiln adds no rule that ends the game's WaitAfterFlee: it could take the arsenal past its {MaxArsenalRules} rules. {waits} A rule of your own on EnemyState.WaitAfterFlee ends the wait",
            _ => $"block {block}: {field}: another owner adds to its arsenal (Arsenals.Extend or a data pack), and those rules count in its {MaxArsenalRules} too, so Kiln adds no rule that ends the game's WaitAfterFlee: it could take the arsenal past them. {waits} A rule of your own on EnemyState.WaitAfterFlee ends the wait",
        };
    }

    /// <summary>No rule of Kiln's ends the wait after running away: said once per load, in kiln.log and the mod's report.</summary>
    private static void NoRoomAfterFlee(BlockContext ctx, Lowered low, string text)
    {
        var mod = ctx.Mod;
        low.AfterCommit(() => SayNoRoom(mod, text));
    }

    private static void SayNoRoom(ModBlocks mod, string text)
    {
        lock (mod.Warnings)
        {
            if (mod.Warnings.Contains(text)) return;
            mod.Warnings.Add(text);
        }
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
    }

    /// <summary>The game keeps 32 rules for each creature. With one more, kiln.creatures refuses the whole arsenal when it writes it, attacks and
    /// all, so the block says which setting is one too many.</summary>
    private static void CheckRuleCount(BlockContext ctx, BehaviourBlock bh, int from, int rules, int flee, bool below, bool picker)
    {
        var all = from + rules + flee + (picker ? 1 : 0);
        if (all <= MaxArsenalRules) return;
        var field = from + rules > MaxArsenalRules || from + rules + flee > MaxArsenalRules && !below ? "behaviour.rules" : from + rules + flee > MaxArsenalRules ? "ai.flee.below" : "ai.pickTarget";
        var parts = new List<string> { $"the behaviour has {rules}" };
        if (from > 0) parts.Add($"the arsenal of {bh.Template} it starts from has {from}");
        if (flee > 0) parts.Add($"running away adds {flee}");
        if (picker) parts.Add("the target picker is one more");
        throw new BlockError(ctx.Block, field, $"its arsenal holds {MaxArsenalRules} rules (the game keeps that many per creature), and this makes {all}: {string.Join(", ", parts)}");
    }

    /// <summary>An attack of the behaviour as its arsenal's: chosen by the game's selection within its range, after its cooldown since
    /// the creature's last attack (the game's CooldownConstrain), by its chance and style.</summary>
    private static ArsenalAttack ArsenalAttackOf(string mod, string aname, AttackBlock a, Guid sequence)
    {
        var selection = new List<RuleCondition> { Is.TargetBetween(a.MinRange ?? 0, a.Range) };
        if (a.Cooldown is { } cd && cd > 0) selection.Add(Is.Game("CooldownConstrain", ("duration", cd)));
        return new ArsenalAttack
        {
            Name = aname, Id = RuleIds.Derive(mod, "attack", aname), Sequence = sequence,
            Style = (a.Style is { Count: > 0 } st ? st : [AttackStyle.Normal]).Select(x => x.ToString()).ToArray(),
            Chance = a.Chance, MinRange = a.MinRange, MaxRange = a.Range, Selection = selection,
        };
    }

    /// <summary>The behaviour's rules as its arsenal's: conditions and actions lowered, an effect made a program, a cast lowered, and a
    /// phase or attack a rule names checked against the behaviour's. A rule's name is its id, and an arsenal with two rules of one id is
    /// refused whole: a name taken before (or by <paramref name="after"/>, the rules that follow these) gets a number.
    /// <paramref name="see"/> is told each lowered action.</summary>
    private static List<ArsenalRule> ArsenalRules(BlockContext ctx, Lowered low, string mod, string key, string name, IReadOnlyList<PartRef<RuleBlock>> rules,
        HashSet<string>? phases, List<string> names, NpcCreature info, IReadOnlyList<ArsenalRule> after, Action<RuleAction>? see = null)
    {
        var outRules = new List<ArsenalRule>();
        var taken = after.Select(r => r.Name).OfType<string>().ToHashSet(StringComparer.Ordinal);
        string Free(string rule)
        {
            var free = rule;
            for (var n = 2; !taken.Add(free); n++) free = $"{rule}#{n}";
            return free;
        }
        for (var i = 0; i < rules.Count; i++)
        {
            var r = ctx.Part(rules[i], $"behaviour.rules[{i}]");
            var path = $"behaviour.rules[{i}]";
            CheckRule(ctx, r, path, used: true);
            var when = r.When.Select((x, k) => NpcRules.Condition(x, mod, ctx, $"{path}.when[{k}]")).ToList();
            var actions = new List<RuleAction>();
            for (var k = 0; k < r.Do.Count; k++)
            {
                var act = NpcRules.Action(r.Do[k], mod, ctx, $"{path}.do[{k}]");
                if (NpcRuntime.EffectOf(act) is { } eff) act = EffectAction(ctx, low, mod, key, eff.Effect, eff.On, $"{path}.do[{k}].effect", info);
                act = AiLowering.Lower(ctx, low, mod, key, name, act, $"{path}.do[{k}]", info) ?? act;   // npcai: casts
                CheckNames(ctx, act.Json, $"{path}.do[{k}]", mod, phases, names);
                see?.Invoke(act);
                actions.Add(act);
            }
            foreach (var (cond, k) in when.Select((x, k) => (x, k))) CheckNames(ctx, cond.Json, $"{path}.when[{k}]", mod, phases, null);
            outRules.Add(new ArsenalRule { Name = Free(r.Name ?? $"{name}.rule{i}"), When = r.On, Every = r.Every, Cooldown = r.Cooldown, Chance = r.Chance, If = when, Do = actions });
        }
        return outRules;
    }

    // What a rule's JSON shows in Lowered: names in place of process-local slots and ids.
    private static JsonNode Shown(JsonObject j)
    {
        var c = (JsonObject)j.DeepClone();
        c.Remove("slot");
        c.Remove("id");
        if (c["kiln"]?.GetValue<string>() == "queue") c["kiln"] = "code";
        if (c["kiln"]?.GetValue<string>() == "condition") c["kiln"] = "code";
        return c;
    }

    /// <summary>A phase or attack a rule names must be the behaviour's.</summary>
    private static void CheckNames(BlockContext ctx, JsonObject j, string path, string mod, HashSet<string>? phases, List<string>? attacks)
    {
        var kind = j["kiln"]?.GetValue<string>();
        if (kind == "phase" && phases != null && Guid.TryParse(j["phase"]?.GetValue<string>(), out var ph) && !phases.Any(n => RuleIds.Derive(mod, "phase", n) == ph))
            throw new BlockError(ctx.Block, path, $"a phase that is not one of the behaviour's: {string.Join(", ", phases.Order())}");
        if (kind == "attack" && attacks != null && Guid.TryParse(j["attack"]?.GetValue<string>(), out var at) && !attacks.Any(n => RuleIds.Derive(mod, "attack", n) == at))
            throw new BlockError(ctx.Block, path, $"an attack that is not one of the behaviour's: {string.Join(", ", attacks)}");
    }

    /// <summary>A rule's effect: a program run from the creature, on its target or on itself.</summary>
    private static RuleAction EffectAction(BlockContext ctx, Lowered low, string mod, string key, EffectRef effect, NpcEffectOn on, string path, NpcCreature info)
    {
        var e = ctx.Effect(effect, path);
        var tag = effect.Name ?? $"{path.Replace('[', '.').Replace("]", "")}";
        var pkey = $"{key}.{tag}.{on.ToString().ToLowerInvariant()}";
        Guid program;
        if (on == NpcEffectOn.Self)
        {
            var (g, blob, _, listing) = EffectEmitter.SelfProgram(ctx, pkey, [e], path);
            low.Program(g, pkey, blob, listing);
            program = g;
        }
        else
        {
            var b = new ProgramBuilder(pkey);
            var em = new EffectEmitter(b, ctx);
            var target = b.V("target", ImpactType.Entity, default, EffectEmitter.CfgTarget);
            b.BeginCode();
            b.Call("getRoot", null, em.Caster);
            b.Pop();
            em.OnTarget([e], target, path);
            b.DestroySelf();
            b.Halt();
            b.BeginShutdown();
            em.EmitShutdown();
            b.Halt();
            var (g, blob) = ctx.Build(b);
            low.Program(g, pkey, blob, b.Listing.ToString());
            program = g;
        }
        info.Effects[tag] = (program, on);
        return Act.Custom(npc => NpcRuntime.RunProgram(info, program, on, npc.Entity, npc.Target));
    }

    /// <summary>An attack's sequence (<paramref name="ownAnim"/>: the animation of a body of the mod's own, null on a game body): a clone of a game attack, whose states are the attack's and whose spawn event places its hit (a cone in front, or its delivery) at <see cref="AttackBlock.HitAt"/>.</summary>
    private static Guid AttackSequence(BlockContext ctx, Lowered low, string mod, string key, string name, string aname, AttackBlock a, string path, Part<AnimationBlock>? ownAnim, NpcCreature info)
    {
        var akey = $"{key}.{aname}";
        var stateMod = ownAnim?.Mod ?? mod;
        var state = a.Plays!.Guid(stateMod)!.Value;
        var length = a.Length;
        if (length == null && ownAnim is { } anim && anim.Block.States.TryGetValue(a.Plays!, out var clip))
        {
            length = ClipLength(ctx, anim.Mod, anim.Block.Skeleton ?? Stem(anim.Block.Clips!), clip, false);
            // Preserve the fallback for older packs without a clip sidecar, for blends, and for the tolerated empty name the cook makes no clip of.
            if (length == null && !string.IsNullOrEmpty(clip.Name) && File.Exists(Path.Combine(Cooked(ctx, anim.Mod), "clips.json")))
                throw new BlockError(ctx.Block, $"{path}.length", $"the cooked clips.json has no usable duration for {clip.Name}: cook again, or give the attack a length") { NotHere = true };
        }
        length ??= Math.Max(a.HitAt + 0.5, 1.2);
        if (!float.IsFinite((float)length.Value) || (float)length.Value <= 0)
            throw new BlockError(ctx.Block, $"{path}.length", "the effective sequence duration must be positive and finite at game precision");
        if (a.HitAt >= length) throw new BlockError(ctx.Block, $"{path}.hitAt", $"{a.HitAt} is not inside the attack's {length:0.###} seconds (its clip's length)");
        var delivery = a.Delivery ?? new ConeBlock { Range = (float)a.Range, Angle = (float)a.Angle, Effects = a.OnHit! };
        var lowered = Compiler.LowerDelivery(ctx, low, akey, $"{name}.{aname}", delivery, a.Delivery != null ? $"{path}.delivery" : $"{path}.onHit", primary: false);
        var seqGuid = BlockIds.Derive(mod, "sequence", akey);
        var seqName = $"{mod}.{name}.{aname}";
        // The base's events keep their order, stretched over the attack's length; its three state events all play the attack's state.
        var f = length.Value / AttackBaseLength;
        double T(double s) => Math.Round(s * f, 4);
        var fields = new JsonObject
        {
            ["length"] = length.Value,
            ["events[EnableAbilityEvent#1].time"] = T(0.883),
            ["events[SetAnimationEvent#0].animationName"] = state.ToString(),
            ["events[SetAnimationEvent#1].animationName"] = state.ToString(),
            ["events[SetAnimationEvent#1].retriggerAnimation"] = false,
            ["events[SetAnimationEvent#1].time"] = T(0.167),
            ["events[SetAnimationEvent#2].animationName"] = state.ToString(),
            ["events[SetAnimationEvent#2].retriggerAnimation"] = false,
            ["events[SetAnimationEvent#2].time"] = T(0.667),
            ["events[TriggerNoiseEvent#0].time"] = T(0.05),
            ["events[SfxNotifierEvent#0].time"] = T(0.05),
            ["events[SfxNotifierEvent#1].time"] = T(0.9),
            ["events[RotationLerpEvent#0].time"] = T(0.083),
            ["events[RotationLerpEvent#0].duration"] = Math.Min(T(0.65), Math.Max(0.05, a.HitAt - T(0.083))),
            ["events[SetTriggerStateEvent#0].time"] = T(0.15),
            ["events[SetTriggerStateEvent#1].time"] = T(0.767),
            ["events[DisableAbilityEvent#0].time"] = T(0.583),
            ["events[DisableAbilityEvent#1].time"] = T(0.733),
            ["events[EnemyCommandEvent#0].time"] = T(0.833),
            ["events[SpawnEntityEvent#0].time"] = a.HitAt,
        };
        low.Clone("sequences", seqGuid, seqName, AttackBase, fields);
        // a clone names another clone once both are registered: a rule
        var rules = new JsonObject
        {
            ["events[SpawnEntityEvent#0].templateReference"] = lowered.PlacedEntity.ToString(),
            ["events[SpawnEntityEvent#0].requiredEntityTag"] = "none",
            ["events[SpawnEntityEvent#0].useTargetingPosition"] = false,
            ["events[SpawnEntityEvent#0].spawnOffset.worldOffset.y"] = 1.0,
        };
        if (a.Delivery is ProjectileBlock)
        {
            rules["events[SpawnEntityEvent#0].ignoreSpawnVelocity"] = true;
            rules["events[SpawnEntityEvent#0].spawnVelocity.z"] = (double)lowered.Speed;
        }
        low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "sequences", seqName, rules));
        (low.Json["sequenceRules"] ??= new JsonObject()).AsObject()[aname] = rules.DeepClone();
        return seqGuid;
    }

    // ---- NPCs -------------------------------------------------------------------------------------------------------

    private static BlockHandle DefineNpc(BlockContext ctx, Lowered low, string name, NpcBlock n)
    {
        var mod = ctx.Mod.Id;
        var key = n.Was ?? name;
        if (string.IsNullOrWhiteSpace(n.Name)) throw new BlockError(ctx.Block, "name", "an NPC needs a name players can read");
        var body = PartOf<BodyBlock>(ctx, n.Body, null, name, "body");
        JsonObject? ownBody = null;
        IReadOnlyDictionary<string, BodyAttachmentPoint> points = System.Collections.Frozen.FrozenDictionary<string, BodyAttachmentPoint>.Empty;
        var authored = body.Block.Model != null;
        if (n.Combat is { } combat)
        {
            if (authored || !VillagerCombatBlock.SupportsTemplate(body.Block.Template))
                throw new BlockError(ctx.Block, "combat", "a combat body needs a supported game villager, such as Bodies.Fisher");
            if (VillagerCombatBlock.FightProblem(combat.Brain, combat.Styles) is { } problem)
                throw new BlockError(ctx.Block, "combat", problem);
        }
        NpcBodyCapRows.Rows.Ensure();  // an NPC block is a first use of Kiln.Blocks: blocks.npc_body from here
        if (authored)
        {
            // The chassis is Kiln's choice, never an author-facing reflection/template recipe.
            var row = BlockCapabilities.CurrentNpcBodyRow();
            if (row.State != CapabilityState.Available)
                throw new BlockError(ctx.Block, "body.model", "an NPC's body is a game NPC's for now (Bodies.Villager, Bodies.Fisher, ...): the game builds NPCs at start from a template, and a custom body there needs that build to set its graph and model. A body of your own fights as a creature block. " + BlockCapabilities.NpcBody + ": " + row.Text);
            NpcBodyRig.Geometry(ctx, body.Block);
            body = body with { Block = body.Block with { Template = null, Workshop = body.Block.Workshop ?? Bodies.Fisher.Workshop, Tool = body.Block.Tool ?? Bodies.Fisher.Tool } };
            CheckBody(ctx, body.Block, "body", body.Name);
            var animation = PartOf<AnimationBlock>(ctx, n.Animation, null, name, "animation");
            CheckAnimation(ctx, animation.Block, "animation");
            var motions = PartOf<NpcMotionsBlock>(ctx, n.Motions, null, name, "motions");
            if (body.Mod != mod || animation.Mod != mod || motions.Mod != mod)
                throw new BlockError(ctx.Block, "body.model", "a roster body's model, animation and motions must belong to this mod; cross-mod body dependencies are not supported");
            if (animation.Block.Clips == null || animation.Name == null || body.Name == null)
                throw new BlockError(ctx.Block, "animation", "an authored roster body needs this mod's cooked animation");
            NpcBodyRig.SkeletonNames(ctx, body.Block.Skeleton ?? Stem(body.Block.Model!), animation.Block.Skeleton ?? Stem(animation.Block.Clips));
            var graph = CookedGraph(ctx, mod, $"{animation.Name}.{body.Name}", "animation", "blocks/*.json");
            if (graph.Feet != null || animation.Block.Feet != null)
                ctx.Tolerate("animation.feet", "an NPC's template is the game's and gets no foot solver component: its feet stay as the clips have them");
            points = BodyPoints.Cooked(ctx, body.Block, graph);
            // A dedicated server's cook before 0.2.0-dev.33.28 wrote no <stem>.model.json: its model GUID is in the body manifest, and
            // the bounds are the client's to check (a game client always has the sidecar its cook made)
            Guid model, skeleton;
            JsonNode? box = null;
            if (ServerModel(ctx, mod, ModelName(body.Block.Model!)) is { } serverModel)
            {
                model = serverModel;
                skeleton = graph.Skeleton;
            }
            else
            {
                (model, skeleton, box) = CookedModel(ctx, mod, ModelName(body.Block.Model!), "body.model", "blocks/*.json", body.Block, body.Name);
                if (box == null) throw new BlockError(ctx.Block, "body.size", "the cooked model has no bounds; cook again") { NotHere = true };
            }
            NpcBodyRig.Cooked(ctx, body.Block, graph, skeleton);
            if (box != null) NpcBodyRig.Geometry(ctx, body.Block, box);
            ownBody = new JsonObject
            {
                ["model"] = model.ToString(), ["graph"] = graph.Guid.ToString(), ["skeleton"] = skeleton.ToString(),
                ["size"] = new JsonObject { ["radius"] = body.Block.Size!.Radius, ["height"] = body.Block.Size.Height },
                ["bindings"] = NpcBodyRig.Bindings(ctx, motions.Block, mod, animation.Block, graph,
                    (clip, loop) => ClipLength(ctx, mod, animation.Block.Skeleton ?? Stem(animation.Block.Clips), clip, loop)),
            };
        }
        else
        {
            CheckBody(ctx, body.Block, "body", body.Name);
            if (n.Animation != null || n.Motions != null)
                throw new BlockError(ctx.Block, n.Animation != null ? "animation" : "motions", "a game NPC body uses its own graph and motions; authored motions need a body.model of this mod");
        }
        if (n.Talk != null && n.TalkName != null) throw new BlockError(ctx.Block, "talk", "a dialogue from code or by name, not both");
        ctx.Need(ClientsLevel.Mod, null, "an NPC, its lines and its place in the roster are built by every player's game at start, from the mod");

        var fromData = ctx.Mod.Compiling.Contains(name);   // a data file's block compiles under its name; one from code does not
        var cloneGuid = BlockIds.Derive(mod, "npc", key);
        var cloneName = $"Kiln_{mod}_{key}";
        // ai and behaviour: his fighting mind, the enemy brain of his combat body (NpcCompiler.Villager.cs); null without them
        var mind = VillagerMindOf(ctx, low, name, key, n, cloneName, cloneGuid);
        var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = n.Name };
        foreach (var (lang, text) in n.Names ?? new Dictionary<string, string>()) names[lang] = text;
        // Native dialogue compilation runs per mod at startup: an NPC can use only this mod's dialogue definitions.
        if (n.Talk is { ModId.Length: > 0 } externalTalk && !externalTalk.ModId.Equals(mod, StringComparison.Ordinal))
            throw new BlockError(ctx.Block, "talk", "an NPC's native dialogue must belong to this mod; another mod's dialogue is not supported by the startup build");
        var dialogue = n.Talk?.Id ?? (n.TalkName is { } talkName ? QuestCompiler.NpcDialogue(ctx, talkName) : null);

        // Resolve roster workshop, profession label, menu and placement preview before lowering vendor recipes or writing the boot file.
        var roster = n.Roster;
        var ownWorkshop = roster?.OwnWorkshop == true;
        Guid? workshopGuid = null;
        uint workshopId = 0;
        uint workshopLabelTag = 0;
        string? workshopStation = null;
        string? workshopMenu = null;
        string? summonItemName = null;
        StationMenuCompiler.Station? menuStation = null;
        StationMenuCompiler.Menu? tabs = null;
        IReadOnlyList<KeyValuePair<string, string>>? professionEntries = null;
        (string Cursor, string CursorSkinned)? previewRefs = null;
        if (roster != null)
        {
            if (body.Block.Tool == null)
                throw new BlockError(ctx.Block, "roster", $"the body {body.Block.Template} has no summon tool Kiln knows to start from: a roster NPC needs one");
            if (roster.RoamingRange is < 0 or > 200)
                throw new BlockError(ctx.Block, "roster.roamingRange", $"{roster.RoamingRange} is outside 0..200");
            if (ownWorkshop && roster.Workshop != null)
                throw new BlockError(ctx.Block, "roster.workshop", "choose either roster.ownWorkshop or roster.workshop, not both");
            if (!ownWorkshop && roster.Menu != null)
                throw new BlockError(ctx.Block, "roster.menu", "roster.menu is for a villager with a workshop of its own (roster.ownWorkshop: true)");
            if (roster.Profession is { } prof)
            {
                try { professionEntries = StationMenuCompiler.Text(prof, "roster.profession"); }
                catch (StationMenuCompiler.MenuError e) { throw new BlockError(ctx.Block, e.Field, e.Message); }
            }
            if (roster.PreviewModel is { } pm) previewRefs = ResolvePreviewModel(ctx, pm, "roster.previewModel");
            if (ownWorkshop)
            {
                var g = BlockIds.Derive(mod, "npc-workshop", key);
                workshopGuid = g;
                workshopId = BlockIds.Fnv(g);
                workshopStation = $"workshop:{g}";
                summonItemName = $"{mod}.{key}.tool";
                var fallbackMenu = body.Block.Workshop ?? Bodies.Fisher.Workshop!;
                var menuBlock = roster.Menu != null ? ctx.Part(roster.Menu, "roster.menu") : null;
                var (shownMenu, shownMenuId) = Compiler.ResolveMenuWorkshop(ctx, menuBlock, fallbackMenu, "roster.menu");
                workshopMenu = shownMenu;
                workshopLabelTag = professionEntries != null
                    ? BlockIds.Fnv(BlockIds.Derive(mod, "npcworkshoplabel", key))
                    : BlockIds.Fnv(BlockIds.Derive(mod, "npcname", key));
                menuStation = new StationMenuCompiler.Station(mod, key, g, workshopId, shownMenuId, Own: true);
                tabs = menuBlock?.Tabs is { } authoredTabs ? Compiler.CheckStationTabs(ctx, menuStation, authoredTabs, "roster.menu", isNpc: true) : null;
            }
            else
            {
                var gameWs = roster.Workshop ?? body.Block.Workshop;
                if (gameWs != null)
                {
                    workshopId = Compiler.ParseWorkshopHex(ctx, gameWs, roster.Workshop != null ? "roster.workshop" : "body.workshop");
                    workshopStation = gameWs;
                }
                if (professionEntries != null)
                    workshopLabelTag = BlockIds.Fnv(BlockIds.Derive(mod, "npcworkshoplabel", key));
            }
        }
        else if (body.Block.Workshop is { } bw)
        {
            workshopId = Compiler.ParseWorkshopHex(ctx, bw, "body.workshop");
            workshopStation = bw;
        }

        // the vendor: recipes at the villager's own workshop (when roster.ownWorkshop is set and vendor.workshop is omitted) or the named/body workshop
        if (n.Vendor is { } v)
        {
            var useOwn = v.Workshop == null && ownWorkshop;
            var workshop = v.Workshop ?? (useOwn ? workshopStation : roster?.Workshop ?? body.Block.Workshop)
                           ?? throw new BlockError(ctx.Block, "vendor.workshop", $"the body {body.Block.Template} has no workshop Kiln knows: name it (\"0x…\", GameWorkshops)");
            if (!useOwn && !workshop.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                throw new BlockError(ctx.Block, "vendor.workshop", $"\"{workshop}\": a workshop's 0x id");
            if (v.Sells.Count == 0) throw new BlockError(ctx.Block, "vendor.sells", "a vendor that sells nothing");
            var i = 0;
            foreach (var (item, price) in v.Sells)
            {
                var path = $"vendor.sells[{item}]";
                if (price.Count < 1) throw new BlockError(ctx.Block, $"{path}.count", $"{price.Count} is less than 1");
                var gives = v.Gives != null && v.Gives.TryGetValue(item, out var g) ? g : 1;
                if (gives < 1) throw new BlockError(ctx.Block, $"vendor.gives[{item}]", $"{gives} is less than 1");
                low.Recipe(new RecipeDefinition
                {
                    Guid = BlockIds.Derive(mod, "recipe", $"{key}.sells.{item}"), Name = $"{mod}.{name}.sells{i++}", Station = workshop,
                    Menu = useOwn ? workshopMenu : null, StationItem = useOwn ? summonItemName : null,
                    NpcWorkshop = useOwn, WorkshopNameTag = useOwn && workshopLabelTag != 0 ? workshopLabelTag : null,
                    Inputs = [new RecipeIngredient(ctx.ItemName(price.Item, $"{path}.item"), price.Count)], Outputs = [new RecipeIngredient(ctx.ItemName(item, path), gives)],
                });
            }
        }

        // the quests' NPC, as it is: the engine finds it, and its roster entry goes to the boot build
        // 0.2.0-dev.30.6 ignored either when not of its length (below), and so does this release
        if (n.Place?.At is { Length: not 3 }) ctx.Tolerate("place.at", "takes [x, y, z]; it is ignored");
        if (n.Place?.Distance is { Length: not 2 }) ctx.Tolerate("place.distance", "takes [min, max]; it is ignored");
        if (n.Place is { Exact: true, At: null }) throw new BlockError(ctx.Block, "place.exact", "exactly where? It needs place.at");
        var place = n.Place is { } pl ? new QuestPlace
        {
            At = pl.At is { Length: 3 } at ? new WorldPosition(at[0], at[1], at[2]) : null, NearPlayer = pl.At == null,
            MinDistance = pl.Distance is { Length: 2 } d ? d[0] : 0, MaxDistance = pl.Distance is { Length: 2 } d2 ? d2[1] : 0,
            InBase = pl.InBase, Exact = pl.Exact,
        } : null;
        var def = new QuestNpcDefinition
        {
            Id = key, Template = authored ? Bodies.Fisher.Template! : body.Block.Template!, Clone = true, CloneGuid = cloneGuid, CloneName = cloneName, Dialogue = dialogue,
            Name = new UiText(names), Place = place,
        };
        RoutineNpc.ForNpc(ctx, low, name, key, n.Routine, cloneGuid);
        var file = NpcFile(ctx, key, n, body.Block, cloneGuid, cloneName, names, dialogue, ownWorkshop, workshopGuid, professionEntries, previewRefs);
        if (ownBody != null) file["body"] = ownBody;
        low.Json["npc"] = file.DeepClone();
        if (ownWorkshop)
            low.Json["workshop"] = new JsonObject
            {
                ["id"] = $"0x{workshopId:x8}", ["station"] = workshopStation, ["menu"] = workshopMenu,
                ["own"] = true, ["npc"] = true, ["labelTag"] = $"0x{workshopLabelTag:x8}",
            };
        if (tabs != null)
            low.Json["menuTabs"] = new JsonObject { ["definition"] = tabs.Id.ToString(), ["key"] = tabs.Key, ["tabs"] = tabs.Tabs.Count };
        var ledger = ctx.Mod;
        low.AfterCommit(() =>
        {
            if (n.Talk is { } talk && !Dialogues.Definitions.Any(x => ReferenceEquals(x, talk)))
            {
                if (talk.ModId.Length == 0) talk.ModId = mod;
                try { Dialogues.Define(talk); }
                catch (ArgumentException e) { throw new BlockError(ctx.Block, "talk", e.Message); }
            }
            def.ModId = mod;
            Quests.DefineNpc(def);
            VillagerMinds.Register(mod, key, mind);   // none: an earlier definition's mind goes
            if (tabs != null && menuStation != null) StationMenuRuntime.AddInline(ledger, menuStation, tabs);
            // one of a data file the game's start-up build reads from the mod's folder itself (native_pack.cpp): only one from code is written for
            // the next start, and never one with a body of its own: this version builds those from blocks/*.json only (NpcBodies.CodeReason, its status)
            if (!fromData && ownBody == null) NpcFiles.Put(mod, key, file);
            else NpcFiles.Forget(mod, key);
            if (ownBody == null || fromData) NpcBodies.FromData(mod, name);
            else
            {
                NpcBodies.DefinedFromCode(mod, name);
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod}: npc {name}: {NpcBodies.CodeReason}");
            }
        });
        return new NpcHandle(mod, name, cloneGuid, cloneName, n, points, body.Block.VisualBounds)
        {
            Mind = mind,
            HasOwnWorkshop = ownWorkshop,
            WorkshopId = workshopId,
            WorkshopGuid = workshopGuid,
            WorkshopLabelTag = workshopLabelTag,
            Station = workshopStation,
            Menu = workshopMenu,
            SummonItemName = summonItemName,
            MenuStation = menuStation,
        };
    }

    private static (string Cursor, string CursorSkinned) ResolvePreviewModel(BlockContext ctx, string previewModel, string path)
    {
        if (string.IsNullOrWhiteSpace(previewModel))
            throw new BlockError(ctx.Block, path, "a preview model needs \"item:<name>\", a model GUID, or a .glb/.gltf file in the mod's folder");
        if (previewModel.StartsWith("item:", StringComparison.Ordinal))
        {
            var rest = previewModel[5..].Trim();
            if (rest.Length == 0)
                throw new BlockError(ctx.Block, path, "\"item:\" needs an item's name");
            var spec = $"item:{rest}";
            return rest.Contains('.', StringComparison.Ordinal) ? (spec, "none") : (spec, spec);
        }
        if (Guid.TryParse(previewModel, out var g))
        {
            if (g == Guid.Empty)
                throw new BlockError(ctx.Block, path, "previewModel GUID cannot be empty");
            return (g.ToString("D"), "none");
        }
        if (previewModel.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || previewModel.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Mod.DirectoryOf(ctx.Mod.Id).Length > 0) BlockFiles.InMod(ctx, previewModel, path);
            else CheckFile(ctx, previewModel, path);
            return (Compiler.WornModelGuid(ctx.Mod.Id, previewModel).ToString(), "none");
        }
        throw new BlockError(ctx.Block, path, $"\"{previewModel}\" is neither \"item:<name>\", a model GUID, nor a .glb/.gltf file in the mod's folder");
    }

    /// <summary>The NPC in the quests' file format, for the boot build: what QuestNpcDefinition has, and its roster entry.</summary>
    private static JsonObject NpcFile(BlockContext ctx, string key, NpcBlock n, BodyBlock body, Guid cloneGuid, string cloneName, Dictionary<string, string> names, string? dialogue,
        bool ownWorkshop, Guid? workshopGuid, IReadOnlyList<KeyValuePair<string, string>>? professionEntries, (string Cursor, string CursorSkinned)? previewRefs)
    {
        var o = new JsonObject
        {
            ["template"] = body.Model != null ? Bodies.Fisher.Template : body.Template,
            ["clone"] = new JsonObject { ["guid"] = cloneGuid.ToString(), ["name"] = cloneName },
            ["names"] = new JsonObject(names.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
        };
        if (n.Combat != null) o["combat"] = JsonSerializer.SerializeToNode(n.Combat, BlockJson.SharedOptions);
        if (dialogue != null) o["dialogue"] = dialogue;
        if (n.Roster?.Description is { } desc) o["description"] = new JsonObject { ["en"] = desc };
        if (n.Place is { } p)
        {
            var po = new JsonObject { ["once"] = p.Once, ["unlock"] = false };
            if (p.At is { Length: 3 } at) po["at"] = new JsonArray(at[0], at[1], at[2]);
            else po["near"] = "player";
            if (p.Distance is { Length: 2 } d) po["distance"] = new JsonArray(d[0], d[1]);
            po["inBase"] = p.InBase;
            if (p.Exact) po["exact"] = true;
            o["place"] = po;
        }
        if (n.Roster is { } r)
        {
            var tool = body.Tool ?? throw new BlockError(ctx.Block, "roster", $"the body {body.Template} has no summon tool Kiln knows to start from: a roster NPC needs one");
            if (r.RoamingRange is < 0 or > 200) throw new BlockError(ctx.Block, "roster.roamingRange", $"{r.RoamingRange} is outside 0..200");
            var refs = new JsonObject { ["equipment.placedEntity"] = cloneGuid.ToString() };
            if (previewRefs is { } pr)
            {
                refs["equipment.cursorModel"] = pr.Cursor;
                refs["equipment.cursorSkinnedModel"] = pr.CursorSkinned;
            }
            var ro = new JsonObject
            {
                ["summonItem"] = new JsonObject
                {
                    ["guid"] = BlockIds.Derive(ctx.Mod.Id, "item", $"{key}.tool").ToString(), ["name"] = $"{ctx.Mod.Id}.{key}.tool", ["base"] = tool,
                    ["texts"] = new JsonObject { ["en"] = new JsonObject { ["caption"] = r.SummonTool ?? n.Name } },
                    ["refs"] = refs,
                },
            };
            if (r.UnlockedBy is { } u) ro["unlock"] = u;
            if (r.RoamingRange is { } rr) ro["roamingRange"] = rr;
            if (ownWorkshop && workshopGuid is { } wg) ro["workshop"] = $"workshop:{wg}";
            else if (r.Workshop is { } rw) ro["workshop"] = rw;
            else if (body.Workshop is { } w) ro["workshop"] = w;
            if (professionEntries != null)
            {
                if (professionEntries.Count == 1 && professionEntries[0].Key == "*") ro["workshopLabel"] = professionEntries[0].Value;
                else ro["workshopLabel"] = new JsonObject(professionEntries.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value)));
            }
            o["roster"] = ro;
        }
        return o;
    }
}

/// <summary>NPC blocks in the quests' file format, written to kiln/data/kiln-quests/native/&lt;mod&gt;.blocks.json, beside what the quests a mod defines in
/// code become: the game builds NPCs at start, so what changes is there from the next start, on a server and on a player's game alike. It lives in the data
/// folder, so a redeploy of the mod keeps it; a quests/*.json of the mod's own that names the same NPC wins.</summary>
internal static class NpcFiles
{
    private static readonly Dictionary<string, SortedDictionary<string, JsonObject>> ByMod = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Dirty = new(StringComparer.Ordinal);
    private static IDisposable? _tick;

    /// <summary>An NPC that is no longer one of code's: out of the file at its next write.</summary>
    public static void Forget(string mod, string npc)
    {
        lock (ByMod)
        {
            if (ByMod.TryGetValue(mod, out var m) && m.Remove(npc)) Dirty.Add(mod);
            else if (!ByMod.ContainsKey(mod)) { ByMod[mod] = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal); Dirty.Add(mod); }
            _tick ??= BlocksBridge.AddTick("kiln npc blocks", Flush);
        }
    }

    public static void Put(string mod, string npc, JsonObject entry)
    {
        lock (ByMod)
        {
            if (!ByMod.TryGetValue(mod, out var m)) ByMod[mod] = m = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
            m[npc] = entry;
            Dirty.Add(mod);
            _tick ??= BlocksBridge.AddTick("kiln npc blocks", Flush);
        }
    }

    private static void Flush(ulong step)
    {
        if (step % 25 != 11) return;
        List<(string Mod, JsonObject Doc)> work;
        lock (ByMod)
        {
            work = Dirty.Select(m => (m, new JsonObject { ["format"] = 1, ["comment"] = "written by Kiln from the mod's NPC blocks: docs/kiln/modding/npc-blocks.md",
                ["npcs"] = new JsonObject(ByMod[m].Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value.DeepClone()))) })).ToList();
            Dirty.Clear();
        }
        foreach (var (mod, doc) in work)
        {
            var file = Path.Combine(QuestsInternals.DataOwner.DataDirectoryPath, "native", mod + ".blocks.json");
            if (doc["npcs"] is JsonObject { Count: 0 })
            {
                try { if (File.Exists(file)) File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod}: {file}: {e.Message}"); }
                continue;
            }
            var text = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            try
            {
                if (File.Exists(file) && File.ReadAllText(file) == text) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file + ".tmp", text);
                File.Move(file + ".tmp", file, true);
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod}: its NPC blocks from code are written for the game's start: {file}. They are in the roster and the game's menus from the next start; one in blocks/*.json is there from the first");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                BlocksBridge.Log(LogLevel.Error, $"blocks: {mod}: its NPC blocks could not be written for the game's start ({file}): {e.Message}");
            }
        }
    }
}
