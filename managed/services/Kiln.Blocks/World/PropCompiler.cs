// SPDX-License-Identifier: MIT
// Props and stations -> an item that places a template of its own, and recipes. What it derives:
//  - the starter: a station's kind; a prop's look, or else the surface it sits on.
//  - a workshop: the id is FNV-1a of a GUID from the mod id and the block's name, as the game pairs its own. Crafting.workshopId is the one the server's gate compares a recipe with;
//    CraftingInteraction.workshopId is the one a client opens the menu of (it copies it to ClientCraftingInteraction, and the HUD reads that). So a station can run its own recipes and
//    show an existing station's menu, with no hook. kiln.content lists its recipes in that menu.
//  - comfort: a ComfortProvider of its own when the starter has none.
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    private const string RowComfort = "0xf2b8d8e0";      // the tooltip row of the game's comfort props
    private const double NeverOut = 1e9;                  // above any rain: Extinguish.extinguishAboveRainAmount
    private const int MaxSlots = 64;

    /// <summary>The prop and station blocks. Null: not one of them.</summary>
    private static BlockHandle? DefineWorldBlock<T>(BlockContext ctx, Lowered low, string name, T block) where T : class, IBlock =>
        DefinePlacedTexts(ctx, low, block, DefineWorldKind(ctx, low, name, block));

    private static BlockHandle? DefineWorldKind<T>(BlockContext ctx, Lowered low, string name, T block) where T : class, IBlock => DefineContainerLooks(ctx, low, block, DefineContainerRules(ctx, low, name, block, DefineFurnitureBlock(ctx, low, name, block))) ?? DefineTerrainBlock(ctx, low, name, block) ?? block switch
    {
        StationBlock s => DefineStation(ctx, low, name, s),
        PropBlock p => DefineProp(ctx, low, name, p),
        PlacementBlock p => Part(ctx, low, name, p, (x, b) => CheckPlacement(x, b, "")),
        ComfortBlock c => Part(ctx, low, name, c, (x, b) => CheckComfort(x, b, "")),
        ProcessingBlock p => Part(ctx, low, name, p, CheckProcessingPart),
        MenuBlock m => Part(ctx, low, name, m, (x, b) => CheckMenu(x, b, "")),
        _ => null,
    };

    // ---- what is placed ----------------------------------------------------------------------------------------

    /// <summary>A template being put together, for the item a <see cref="Draft"/> holds.</summary>
    private sealed class Placed(Draft item, string template, Guid guid, string starter)
    {
        public readonly Draft Item = item;
        public readonly string Template = template, Starter = starter;
        public readonly Guid Guid = guid;
        public readonly JsonObject Fields = new();
        public readonly List<string> Add = [];
        /// <summary>Components of its starter it does without.</summary>
        public readonly List<string> Remove = [];
        /// <summary>Components deep-copied whole from donor templates (component type -> donor template).</summary>
        public readonly Dictionary<string, string> Copy = new();
        /// <summary>The template's own texts, by slot: language -> slot -> text. Its loca fields name them by a tag derived from its GUID.</summary>
        public readonly JsonObject Texts = new();
        /// <summary>A glTF of the mod's own that it shows, in the mod's folder: its box is the default collision.</summary>
        public string? ModelFile;
        /// <summary>Component arrays its template needs longer than the starter's: path -> how many elements. kiln.gamedata makes them (growArrays).</summary>
        public readonly Dictionary<string, int> Grow = new();
        /// <summary>Its model comes with an animation (FurnitureMotion), which puts both on the template: the look's own model is the item's only.</summary>
        public bool Moves;
        /// <summary>It provides a crafting prop that has no place in this game's table yet (a block of code, the first start): nothing is made until it has.</summary>
        public bool Waiting;

        /// <summary>What it is and which parts its look has, when it started from a thing that is <paramref name="root"/>.</summary>
        public FurnitureKinds.Parts Is(FurnitureKinds.Parts root)
        {
            if (root == FurnitureKinds.Parts.None) return root;
            foreach (var c in Remove) root &= ~FurnitureKinds.PartOf(c);
            foreach (var c in Add.Concat(Copy.Keys)) root |= FurnitureKinds.PartOf(c);
            return root;
        }
    }

    /// <summary>What every placed thing says, on its item and its template.</summary>
    private static void PlacedParts(Placed p, PropBlock b, bool starterIsLook, StationKind? stationKind = null)
    {
        if (b is not (ContainerBlock or DoorBlock) && b.Visual != null && p.Item.Ctx.Part(b.Visual, "visual").Animated != null)
            throw new BlockError(p.Item.Ctx.Block, "visual.animated", $"{b.Name}: an animated model is for what is held (a weapon, a wand, a tool); a placed thing shows its model as it stands");
        if ((b.Collider != null || b.Colliders != null) && b.GetType() != typeof(PropBlock))
            throw new BlockError(p.Item.Ctx.Block, b.Collider != null ? "collider" : "colliders", "a station or a piece of furniture keeps the collision of the game's it starts from: a box of yours is for a prop with a model of yours");
        PlacedVisual(p, b, starterIsLook);
        if (b.Provides) ProvideProp(p, b);
        ApplyLoot(p.Item, b.Loot);
        if (b.Placement != null) ApplyPlacement(p.Item, p.Item.Ctx.Part(b.Placement, "placement"));
        if (b.Comfort != null)
        {
            var c = p.Item.Ctx.Part(b.Comfort, "comfort");
            CheckComfort(p.Item.Ctx, c, "comfort.");
            p.Add.Add("ComfortProvider");
            p.Fields["ComfortProvider.comfort"] = c.Amount;
            p.Fields["ComfortProvider.category"] = c.Category.ToString();
            p.Fields["ComfortProvider.range"] = c.Range;
            p.Fields["ComfortProvider.freezingResistance"] = c.Warmth;
            p.Item.Rows = new JsonArray { Row(RowComfort, "Normal", c.Amount) };
        }
        if (b.OnInteract != null) ApplyInteract(p, p.Item.Ctx.Part(b.OnInteract, "onInteract"), "onInteract.");
        // a look's VFX on a placed thing is carried by what stands there, as a light is
        var lookVfx = b.Visual != null ? p.Item.Ctx.Part(b.Visual, "visual").Vfx : null;
        if (lookVfx != null && b.Light != null) throw new BlockError(p.Item.Ctx.Block, "visual.vfx", "it has a light already: one VFX on what stands there, say it in light or in visual.vfx");
        if ((b.Light ?? lookVfx) is { } light)
        {
            var field = b.Light != null ? "light" : "visual.vfx";
            if (b.Light == null) light = QualifyVfx(light, PartOwner(b.Visual?.Name, p.Item.Ctx.Mod.Id), p.Item.Ctx.Mod.Id);
            // a station has these (except manual benches and Loom), a prop mostly doesn't. Added ones start zeroed, so the rotation is said.
            EnsureVfxComponents(p, stationKind);
            foreach (var (k, v) in VfxData.Component(p.Item.Ctx, VfxData.Lower(p.Item.Ctx, light, field), p.Template, p.Add)) p.Fields[k] = v?.DeepClone();
            // A placed light stays on when the station stops, including on Loom's newly added component.
            if (stationKind is { Timed: true })
                p.Fields["VfxComponent.toggleModifier"] = new JsonArray("IgnoreToggle");
        }
    }

    private static void EnsureVfxComponents(Placed p, StationKind? stationKind = null)
    {
        // T2_Fireplace_Factory is the only station starter carrying VfxParametersTemplateComponent; strip its
        // starter block before addComponents/fields so replacement VFX does not inherit Fireplace parameter bytes.
        if (stationKind == StationKind.Fireplace && !p.Remove.Contains(Vfx.TemplateParametersComponent))
            p.Remove.Add(Vfx.TemplateParametersComponent);
        if (!p.Add.Contains("VfxComponent")) p.Add.Add("VfxComponent");
        if (!p.Add.Contains("VfxComponentResource")) p.Add.Add("VfxComponentResource");
        p.Fields["VfxComponent.attachmentOffset.orientationOffset.w"] = 1;
    }

    private static string PartOwner(string? partName, string fallback) =>
        partName is { } n && n.IndexOf(':') is > 0 and var colon ? n[..colon] : fallback;

    private static VfxRef QualifyVfx(VfxRef vfx, string owner, string currentMod)
    {
        if (owner == currentMod) return vfx;
        var name = vfx.Name?.Trim();
        return string.IsNullOrEmpty(name) || name.Contains(':') || Guid.TryParse(name, out _)
            ? vfx
            : vfx with { Name = $"{owner}:{name}" };
    }

    private static SoundRef QualifySound(SoundRef sound, string owner, string currentMod)
    {
        if (owner == currentMod) return sound;
        var s = sound.Value?.Trim();
        return string.IsNullOrEmpty(s) || s.Contains(':') || Guid.TryParse(s, out _)
            ? sound
            : new SoundRef($"{owner}:{s}");
    }

    private static void CommitPlaced(BlockContext ctx, Lowered low, Placed p, PropBlock b, string name, string key)
    {
        // a prop that provides a crafting prop is made once the game's table has its place: the item would place a thing whose id the game can't read (see ProvideProp)
        if (p.Waiting) return;
        low.Clone("templates", p.Guid, p.Template, p.Starter, p.Fields, addComponents: p.Add.Count > 0 ? p.Add : null, removeComponents: p.Remove.Count > 0 ? p.Remove : null, texts: p.Texts.Count > 0 ? p.Texts : null,
            growArrays: p.Grow.Count > 0 ? p.Grow : null, copyComponents: p.Copy.Count > 0 ? p.Copy : null);
        p.Item.Refs["equipment.placedEntity"] = p.Guid.ToString();
        p.Item.Commit(b.Name, b.Description);
        if (b.TweakPlaced.Count > 0) low.Tweak(ctx.Block, "templates", p.Template, b.TweakPlaced);
        OfferDistance(ctx, low, p, b);
        if (b.Recipe != null) DefineRecipe(ctx, low, key, p.Item.Game, b.Recipe);
    }

    // Animated starters (Forge, Grinder, Tannery, TableSaw, Loom, storage chests, animated props) carry an animation
    // graph bound to their own skeleton. When a block replaces its model with a rigid or differently-rigged model,
    // pose_model_2 still binds the instance to that pose while the pose updater skips it (hierarchy mismatch or
    // jointCount == 0), leaving its skin matrix offset 0 so the render-scene flush skips drawing it altogether.
    // Removing these lets the replacement render.
    internal static readonly string[] StationAnimationComponents =
    [
        "AnimationGraphComponent2",
        "AnimationGraphResourceComponent2",
        "AnimationGraphSlotComponent",
        "ClientAnimationGraphInput",
        "ClientAnimationGraphInputLerp",
        "NetworkAnimationGraphInput",
        "ServerAnimationGraphComponent2",
        "ServerAnimationGraphInput",
        "ServerAnimationGraphSlotComponent",
        "ToggleAnimation",
    ];

    private static void RemoveStationAnimation(Placed p)
    {
        foreach (var c in StationAnimationComponents)
            if (!p.Remove.Contains(c)) p.Remove.Add(c);
    }

    // The model of a placed thing is on three things: what stands there, the ghost under the cursor, and the picture of the item.
    private static void PlacedVisual(Placed p, PropBlock b, bool starterIsLook)
    {
        var part = b.Visual;
        if (part == null) return;
        var station = b is StationBlock;
        var d = p.Item;
        var ctx = d.Ctx;
        var v = ctx.Part(part, "visual");
        string? from = null;
        if (v.Like is { } like)
        {
            if (station && string.IsNullOrWhiteSpace(like.Value))
                throw v.Model == null ? StationModels.Invalid(ctx, like.Value) : new BlockError(ctx.Block, "visual.like", "a look's like needs an item's name");
            var n = ctx.ItemName(like, "visual.like");
            d.Icon = "item:" + n;
            if (station && v.Model == null)
            {
                // Keep the workshop and its collision. The inventory picture is not the placed model.
                // Copy the latter as part of the clone, before any station can use it.
                var handle = FindBlockHandle(ctx, like, n);
                if (handle != null && PropOf(handle) == null)
                    throw StationModels.Invalid(ctx, like.Value);
                var source = handle switch
                {
                    StationHandle => $"{handle.Mod}.{handle.Name}.station",
                    { } => $"{handle.Mod}.{handle.Name}.prop",
                    _ => "item:" + n,
                };
                if (handle == null) StationModels.Check(ctx, n);
                p.Copy["ModelResource"] = source;
                if (!string.Equals(n, d.Starter, StringComparison.OrdinalIgnoreCase)) RemoveStationAnimation(p);
                d.Refs["iconModel"] = $"item:{n}.iconModel";
                d.Refs["equipment.cursorModel"] = $"item:{n}";
                d.Refs["equipment.cursorSkinnedModel"] = $"item:{n}";
            }
            else if (!starterIsLook && !station) from = n;
        }
        var stripModelAnimation = station;
        var plainGhost = station;   // the ghost under the cursor is not the starter's skinned model
        if (v.Model is { } model)
        {
            var gltf = IsGltf(model);
            var byItem = !gltf && model.StartsWith("item:", StringComparison.Ordinal);
            var byGuid = !gltf && !byItem && Guid.TryParse(model, out _);
            var itemFrom = byItem ? model[5..].Trim() : null;
            if (byItem && itemFrom!.Length == 0)
                throw new BlockError(ctx.Block, "visual.model", "\"item:\" needs an item's name");
            if (!gltf && !byItem && !byGuid)
                throw new BlockError(ctx.Block, "visual.model", $"\"{model}\" is neither \"item:<name>\" nor the GUID of a model your assets/assets.json serves");

            // With a model and an animation of its own (visual.animated) this one is a picture only: what stands there keeps its animation.
            if (p.Moves)
                plainGhost = !byItem || !FurnitureRigs.MatchesStarter(d.Starter, itemFrom!);
            else if (b is DoorBlock)
                ctx.Warn("visual.model", "a door's opening, moving collision panel and path blocking run through its starter's animation graph, so Kiln keeps that graph; a rigid model on a door most likely won't draw in a player's game (use visual.like to name a game door instead, or visual.animated for a model with an animation of its own)");
            else if (b is ContainerBlock { Lid: { Moves: true } lid } && (lid.Graph != null || lid.OpenState != null || lid.ShutState != null))
            {
                if (byItem && FurnitureRigs.MatchesGraph(d.Starter, lid.Graph, itemFrom!))
                {
                    // Exact rig match with the chosen lid graph: keep the animation graph without warning.
                }
                else if (gltf || (byItem && FurnitureRigs.IsKnownRigid(itemFrom!)))
                    ctx.Warn(lid.Graph != null ? "lid.graph" : "lid", "a lid animation graph and a rigid visual.model contradict each other; Kiln leaves the animation graph in place, so a rigid model most likely won't draw in a player's game (drop lid.graph or set lid.moves = false for a rigid model)");
                else
                    ctx.Warn(lid.Graph != null ? "lid.graph" : "lid", "keeps the animation graph; a model that isn't skinned for it most likely won't draw");
            }
            else if (station || !byItem || !FurnitureRigs.MatchesStarter(d.Starter, itemFrom!))
                stripModelAnimation = plainGhost = true;
            if (gltf)
            {
                // a model of the mod's own: kiln cook makes it from the file (tools/modelcook finds it in blocks/*.json), under the GUID that follows from its path
                var full = BlockFiles.InMod(ctx, model, "visual.model");
                ctx.Need(ClientsLevel.Mod, "visual.model", "a model of the mod's own has to be on every player's game: nothing can send it (an item's look, \"item:<name>\", asks no more than kiln)");
                var dir = BlocksBridge.ModDirectory(ctx.Mod.Id);
                if (dir.Length > 0)
                {
                    p.ModelFile = full;
                    if (BlocksBridge.IsClient && !File.Exists(Path.Combine(dir, "assets", "cooked", WornStem(model) + ".bin")))
                        lock (ctx.Mod.Warnings) ctx.Mod.Warnings.Add($"block {ctx.Block}, visual.model: {model} is not cooked, so it shows the look it starts from. Run kiln cook: a model in blocks/*.json is found by itself, one in code needs a model step in assets/cook.json");
                }
                var guid = WornModelGuid(ctx.Mod.Id, model).ToString();
                if (!p.Moves) p.Fields["ModelResource.model"] = guid;
                if (stripModelAnimation) RemoveStationAnimation(p);
                d.Refs["iconModel"] = guid;
                d.Refs["equipment.cursorModel"] = guid;
                if (plainGhost) d.Refs["equipment.cursorSkinnedModel"] = "none";
                d.Low.Json["model"] = new JsonObject { ["file"] = model, ["guid"] = guid };
            }
            else if (byItem)
            {
                from = itemFrom;
            }
            else
            {
                ctx.Need(ClientsLevel.Mod, "visual.model", "a model of the mod's own has to be on every player's game: nothing can send it (an item's look, \"item:<name>\", asks no more than kiln)");
                if (!p.Moves) p.Fields["ModelResource.model"] = model;
                if (stripModelAnimation) RemoveStationAnimation(p);
                d.Refs["iconModel"] = model;
                d.Refs["equipment.cursorModel"] = model;
                if (plainGhost) d.Refs["equipment.cursorSkinnedModel"] = "none";
            }
        }
        if (from != null)
        {
            // what that item shows, wherever it came from: on a client too, as these are rules
            var shows = $"item:{from}.iconModel";
            d.Refs["iconModel"] = shows;
            d.Refs["equipment.cursorModel"] = shows;
            if (stripModelAnimation) RemoveStationAnimation(p);
            if (plainGhost) d.Refs["equipment.cursorSkinnedModel"] = "none";
            if (!p.Moves) ctx.Low!.TemplateRules(p.Template, new JsonObject { ["ModelResource.model"] = shows });
        }
        if (v.Icon is { } icon) SetIcon(d, icon, "visual.icon", PartOwner(part.Name, ctx.Mod.Id));
        if (v.Dropped is { } dropped) d.Refs["iconModel"] = "item:" + ctx.ItemName(dropped, "visual.dropped");
        if (v.Tint is { } t)
        {
            if (!IsColour(t)) throw new BlockError(ctx.Block, "visual.tint", $"\"{t}\" is not a colour: #rrggbb");
            d.Fields["itemColorCombinationSetup.color0"] = (double)KeenColour(t);
            d.Fields["itemColorCombinationSetup.isSet"] = true;
        }
    }

    // A prop with a model of its own starts from a plain game prop with one collider: a box (floor, wall) or a capsule (ceiling). The box becomes the model's, or the boxes
    // the block says (a game collider holds a list of shapes: Kiln lengthens the starter's list, kiln.gamedata's growArrays), on what is placed and on the item's placement check alike
    // (that one stays a single box: the box around them all). Each collider names a physics shape by a hash; the clone's has its own, so the game can't take it for the starter's shape.
    private const int MaxColliders = 16;

    private static void ApplyColliders(Placed p, PropBlock b, PlacementBlock? placement, string key)
    {
        var ctx = p.Item.Ctx;
        if (b.Collider != null && b.Colliders != null) throw new BlockError(ctx.Block, "colliders", "one box in collider, or several in colliders: not both");
        if (b.Colliders is { Count: 0 }) throw new BlockError(ctx.Block, "colliders", "a list of boxes has at least one; leave it out for the box around the model");
        if (b.Colliders is { Count: > MaxColliders } many) throw new BlockError(ctx.Block, "colliders", $"{many.Count} boxes: at most {MaxColliders}");
        var capsule = placement?.On is { } on && !on.HasFlag(Surface.Floor) && !on.HasFlag(Surface.Wall);
        if (b.Colliders is { Count: > 1 } && capsule)
            throw new BlockError(ctx.Block, "colliders", "a prop on a ceiling starts from a prop with one capsule: several boxes need a floor or a wall (placement.on)");
        var boxes = new List<(Vector3 Centre, Vector3 Half)>();
        string? from = null;
        if (b.Collider != null || b.Colliders != null)
        {
            var list = b.Colliders ?? [b.Collider!];
            for (var i = 0; i < list.Count; i++)
            {
                var path = b.Colliders != null ? $"colliders[{i}]" : "collider";
                var c = list[i] ?? throw new BlockError(ctx.Block, path, "a box that is empty");
                if (c.Size.X <= 0 || c.Size.Y <= 0 || c.Size.Z <= 0 || float.IsNaN(c.Size.X + c.Size.Y + c.Size.Z))
                    throw new BlockError(ctx.Block, $"{path}.size", $"[{c.Size.X}, {c.Size.Y}, {c.Size.Z}]: a size in metres is more than 0 each way");
                if (Math.Max(c.Size.X, Math.Max(c.Size.Y, c.Size.Z)) > MaxColliderSize)
                    throw new BlockError(ctx.Block, $"{path}.size", $"[{c.Size.X}, {c.Size.Y}, {c.Size.Z}]: at most {MaxColliderSize} m each way");
                var half = c.Size / 2;
                var centre = c.Center ?? new Vector3(0, half.Y, 0);
                if (!Finite(centre)) throw new BlockError(ctx.Block, $"{path}.center", "a center in metres must be finite each way");
                boxes.Add((centre, half));
            }
            from = "block";
        }
        else if (p.ModelFile != null && GltfBounds.Of(p.ModelFile) is var (min, max))
        {
            var half = Vector3.Max((max - min) / 2, new Vector3(MinHalf));
            var centre = (min + max) / 2;
            if (!Finite(centre)) throw new BlockError(ctx.Block, "collider.center", "a center in metres must be finite each way");
            if (!Finite(half) || Math.Max(half.X, Math.Max(half.Y, half.Z)) > MaxColliderSize / 2)
                throw new BlockError(ctx.Block, "collider.size", $"the model's collision is at most {MaxColliderSize} m each way; give it a smaller collider");
            boxes.Add((centre, half));
            from = "model";
        }
        else return;
        // the box around them all: what the placement check and the cursor's box have
        var lo = boxes.Select(x => x.Centre - x.Half).Aggregate(Vector3.Min);
        var hi = boxes.Select(x => x.Centre + x.Half).Aggregate(Vector3.Max);
        var (centreAll, halfAll) = ((lo + hi) / 2, (hi - lo) / 2);
        if (!Finite(halfAll) || Math.Max(halfAll.X, Math.Max(halfAll.Y, halfAll.Z)) > MaxColliderSize / 2)
            throw new BlockError(ctx.Block, b.Colliders != null ? "colliders" : "collider.size", $"the boxes together are at most {MaxColliderSize} m each way");
        // Jolt caches shapes by hash across reloads: changing the geometry must change the hash too.
        var shape = string.Join(":", boxes.SelectMany(x => new[] { x.Centre.X, x.Centre.Y, x.Centre.Z, x.Half.X, x.Half.Y, x.Half.Z }).Select(v => BitConverter.SingleToInt32Bits(v).ToString("x8")));
        var hash = (double)BlockIds.Fnv(BlockIds.Derive(ctx.Mod.Id, "collider", $"{key}:{capsule}:{shape}"));
        void Offset(Action<string, double> set, string at, Vector3 centre)
        {
            set($"{at}.offset.x", centre.X);
            set($"{at}.offset.y", centre.Y);
            set($"{at}.offset.z", centre.Z);
        }
        void Shape(Action<string, double> set, string at, Vector3 half)
        {
            if (capsule)
            {
                var r = Math.Max(half.X, half.Z);
                set($"{at}.shape.radius", r);
                set($"{at}.shape.length", Math.Max(0, 2 * half.Y - 2 * r));
            }
            else
            {
                set($"{at}.shape.halfSize.x", half.X);
                set($"{at}.shape.halfSize.y", half.Y);
                set($"{at}.shape.halfSize.z", half.Z);
            }
        }
        const string Group = "ColliderResourceComponent.colliders[0]";
        for (var i = 0; i < boxes.Count; i++)
        {
            Offset((k, v) => p.Fields[k] = v, $"{Group}.dataArray[{i}]", boxes[i].Centre);
            Shape((k, v) => p.Fields[k] = v, $"{Group}.dataArray[{i}]", boxes[i].Half);
        }
        // Physics uses the Jolt object's indices, not every entry of dataArray automatically. Extend both lists and name each box.
        if (boxes.Count > 1)
        {
            p.Grow[$"{Group}.dataArray"] = boxes.Count;
            p.Grow[$"{Group}.joltObjects[0].shapeIndexList"] = boxes.Count;
            for (var i = 0; i < boxes.Count; i++) p.Fields[$"{Group}.joltObjects[0].shapeIndexList[{i}]"] = i;
        }
        p.Fields[$"{Group}.joltObjects[0].hash"] = hash;
        const string Placing = "equipment.placementColliders[0]";
        Offset((k, v) => p.Item.DataRules[k] = v, $"{Placing}.dataArray[0]", centreAll);
        Shape((k, v) => p.Item.DataRules[k] = v, $"{Placing}.dataArray[0]", halfAll);
        // Several placed boxes and the cursor's bounding box are different shapes; they must not share a physics-cache key.
        p.Item.DataRules[$"{Placing}.joltObjects[0].hash"] = boxes.Count == 1 ? hash : (double)BlockIds.Fnv(BlockIds.Derive(ctx.Mod.Id, "collider", $"{key}:placement:{shape}"));
        if (placement?.Size == null)
        {
            foreach (var (axis, l, h) in new[] { ("x", lo.X, hi.X), ("y", lo.Y, hi.Y), ("z", lo.Z, hi.Z) })
            {
                p.Item.Fields[$"equipment.placementAABBmin.{axis}"] = (double)l;
                p.Item.Fields[$"equipment.placementAABBmax.{axis}"] = (double)h;
            }
        }
        var json = new JsonObject
        {
            ["shape"] = capsule ? "capsule" : "box", ["center"] = new JsonArray(centreAll.X, centreAll.Y, centreAll.Z), ["half"] = new JsonArray(halfAll.X, halfAll.Y, halfAll.Z),
            ["from"] = from,
        };
        if (boxes.Count > 1)
            json["boxes"] = new JsonArray(boxes.Select(x => (JsonNode)new JsonObject { ["center"] = new JsonArray(x.Centre.X, x.Centre.Y, x.Centre.Z), ["half"] = new JsonArray(x.Half.X, x.Half.Y, x.Half.Z) }).ToArray());
        p.Item.Low.Json["collider"] = json;
    }

    private const float MaxColliderSize = 32, MinHalf = 0.02f;

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static void CheckPlacement(BlockContext ctx, PlacementBlock p, string path)
    {
        if (p.On is { } on && (on == 0 || (on & ~(Surface.Floor | Surface.Wall | Surface.Ceiling)) != 0)) throw new BlockError(ctx.Block, $"{path}on", $"{(int)on}: say floor, wall, ceiling, or several of them");
        if (p.Size is { } s && (s.X <= 0 || s.Y <= 0 || s.Z <= 0)) throw new BlockError(ctx.Block, $"{path}size", $"[{s.X}, {s.Y}, {s.Z}]: a size in metres is more than 0 each way");
    }

    private static void CheckComfort(BlockContext ctx, ComfortBlock c, string path)
    {
        if (c.Amount < 0) throw new BlockError(ctx.Block, $"{path}amount", $"{c.Amount} is less than 0");
        if (c.Range <= 0) throw new BlockError(ctx.Block, $"{path}range", $"{c.Range} must be more than 0");
        if (c.Warmth < 0) throw new BlockError(ctx.Block, $"{path}warmth", $"{c.Warmth} is less than 0");
    }

    private static void CheckProcessing(BlockContext ctx, ProcessingBlock p, string path)
    {
        if (p.Slots is < 1 or > MaxSlots) throw new BlockError(ctx.Block, $"{path}slots", $"{p.Slots} is outside 1..{MaxSlots}");
    }

    private static void CheckProcessingPart(BlockContext ctx, ProcessingBlock p)
    {
        CheckProcessing(ctx, p, "");
        if (p.Running is not { } running) return;
        if (running.Vfx is { } vfx) VfxData.Lower(ctx, vfx, "running.vfx");
        if (running.Sound is { } sound) RunningSound(ctx, sound, "running.sound");
    }

    private static void ApplyPlacement(Draft d, PlacementBlock p)
    {
        CheckPlacement(d.Ctx, p, "placement.");
        const string Attach = "equipment.cursorConfig.attachAngleConfig";
        if (p.On is { } on)
        {
            string Angle(Surface s) => on.HasFlag(s) ? "Narrow" : "Disabled";
            d.Fields[$"{Attach}.floorAngle"] = Angle(Surface.Floor);
            d.Fields[$"{Attach}.wallAngle"] = Angle(Surface.Wall);
            d.Fields[$"{Attach}.ceilingAngle"] = Angle(Surface.Ceiling);
            var order = new[] { Surface.Floor, Surface.Wall, Surface.Ceiling }.Where(s => on.HasFlag(s)).ToList();
            d.Fields[$"{Attach}.defaultAttachDirection"] = order[0].ToString();
            d.Fields[$"{Attach}.hasSecondaryAttachDirection"] = order.Count > 1;
            if (order.Count > 1) d.Fields[$"{Attach}.secondaryAttachDirection"] = order[1].ToString();
        }
        if (p.InBase is { } inBase) d.Fields["equipment.buildZoneRequired"] = inBase;
        if (p.Size is { } s)
        {
            d.Fields["equipment.placementAABBmin.x"] = (double)(-s.X / 2);
            d.Fields["equipment.placementAABBmin.y"] = 0.0;
            d.Fields["equipment.placementAABBmin.z"] = (double)(-s.Z / 2);
            d.Fields["equipment.placementAABBmax.x"] = (double)(s.X / 2);
            d.Fields["equipment.placementAABBmax.y"] = (double)s.Y;
            d.Fields["equipment.placementAABBmax.z"] = (double)(s.Z / 2);
        }
        if (p.Snap is { } snap) d.Fields["equipment.cursorConfig.translationConfig.defaultSnapping"] = snap;
        if (p.Water is { } water)
        {
            d.Fields["equipment.cursorConfig.allowWaterPlacement"] = water;
            d.Fields["equipment.waterUsability.outsideBuildzone.allowInsideWater"] = water;
            d.Fields["equipment.waterUsability.insideBuildzone.allowInsideWater"] = water;
        }
        if (p.Fog is { } fog) d.Fields["equipment.allowPlacementBelowFog"] = fog;
        if (p.Consumed is { } consumed) d.Fields["equipment.placementConsume"] = consumed;
    }

    // ---- props --------------------------------------------------------------------------------------------------

    // With only a cooked model, the rest comes from a plain prop of the game that sits on that surface: its collision, the way it attaches, and what breaks it.
    private static string PropStarter(Surface? on) =>
        on is { } s && !s.HasFlag(Surface.Floor)
            ? (s.HasFlag(Surface.Wall) ? "Prop_Decoration_T4_Banner_Wall" : "Prop_Decoration_T4_Ceiling_Chain")
            : "Prop_Decoration_T2_Vase_Clay_01";

    private static BlockHandle? FindBlockHandle(BlockContext ctx, ItemRef like, string item) =>
        ctx.Find(like.Value, "visual.like")
        ?? ctx.Mod.Handles.Values.FirstOrDefault(h => h.GameName == item)
        ?? Blocks.AllMods.SelectMany(m => m.Handles.Values).FirstOrDefault(h => h.GameName == item);

    private static string PlacedSource(BlockContext ctx, ItemRef like, string item) =>
        // A block's item may not be registered yet. Refer directly to the template it defines.
        FindBlockHandle(ctx, like, item) switch
        {
            StationHandle s => $"{s.Mod}.{s.Name}.station",
            { } h when PropOf(h) != null => $"{h.Mod}.{h.Name}.prop",
            _ => "item:" + item,
        };

    /// <summary>What the look of a block is (an item of the game, or another block's) and which parts it has. None: not known.</summary>
    private static FurnitureKinds.Parts LookParts(BlockHandle? source, string item) =>
        source != null && PropOf(source) != null ? source.Placed : FurnitureKinds.Of(item);

    private static BlockHandle DefineProp(BlockContext ctx, Lowered low, string name, PropBlock b)
    {
        RequireName(ctx, b.Name, "a prop");
        var look = b.Visual != null ? ctx.Part(b.Visual, "visual") : null;
        if (look?.Like == null && look?.Model == null)
            throw new BlockError(ctx.Block, "visual", "a prop needs a look: like (a game item that places something), or model");
        var placement = b.Placement != null ? ctx.Part(b.Placement, "placement") : null;

        var key = b.Was ?? name;
        var mod = ctx.Mod.Id;
        var starter = look.Like is { } like ? ctx.ItemName(like, "visual.like") : PropStarter(placement?.On);
        var d = new Draft(ctx, low, key, name, starter);
        var p = new Placed(d, $"{mod}.{name}.prop", BlockIds.Derive(mod, "template", $"{key}.prop"),
            look.Like is { } self ? PlacedSource(ctx, self, starter) : "item:" + starter);
        PlacedParts(p, b, starterIsLook: look.Like != null);
        if (look.Like != null && (b.Collider != null || b.Colliders != null))
            throw new BlockError(ctx.Block, b.Collider != null ? "collider" : "colliders", "a game item's look brings its own collision: a box of yours goes with a model of yours (visual.model)");
        if (look.Like == null) ApplyColliders(p, b, placement, key);
        var source = look.Like is { } l ? FindBlockHandle(ctx, l, starter) : null;
        var has = LookParts(source, starter);
        var upgrade = KeepsItsKind(p, b, has, source?.UpgradeSource);
        CommitPlaced(ctx, low, p, b, name, key);
        return new BlockHandle<PropBlock>(mod, name, d.Guid, d.Game, b) { Placed = p.Is(has), UpgradeSource = upgrade };
    }

    // ---- stations -----------------------------------------------------------------------------------------------

    private static StationKind KindOf(StationBlock s, ProcessingBlock? processing) => s.Kind ?? (processing != null ? StationKind.DryingRack : StationKind.Workbench);

    /// <summary>Parses a workshop hex id ("0x…") or throws a <see cref="BlockError"/> on <paramref name="field"/>.</summary>
    internal static uint ParseWorkshopHex(BlockContext ctx, string value, string field)
    {
        if (value is { Length: >= 3 and <= 10 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var id) &&
            id != 0)
            return id;
        throw new BlockError(ctx.Block, field, $"\"{value}\": a non-zero workshop 0x id (such as a GameWorkshops constant)");
    }

    /// <summary>Resolves the game workshop whose crafting menu tabs and icons a <see cref="MenuBlock"/> borrows.</summary>
    internal static (string Text, uint Id) ResolveMenuWorkshop(BlockContext ctx, MenuBlock? menu, string fallbackWorkshop, string path)
    {
        if (menu?.Like != null && menu.Workshop != null)
            throw new BlockError(ctx.Block, $"{path}.workshop", "choose either menu.like or menu.workshop, not both");
        if (menu?.Like is { } like)
            return (like.Workshop, Convert.ToUInt32(like.Workshop, 16));
        if (menu?.Workshop is { } ws)
        {
            var id = ParseWorkshopHex(ctx, ws, $"{path}.workshop");
            return ($"0x{id:x8}", id);
        }
        return (fallbackWorkshop, Convert.ToUInt32(fallbackWorkshop, 16));
    }

    /// <summary>A menu block on its own (a part): its tabs and workshop are checked where they are written; a station or villager that uses it checks them again as its own.</summary>
    private static void CheckMenu(BlockContext ctx, MenuBlock m, string path)
    {
        if (m.Like != null && m.Workshop != null)
            throw new BlockError(ctx.Block, $"{path}workshop", "choose either like or workshop, not both");
        if (m.Workshop != null)
            ParseWorkshopHex(ctx, m.Workshop, $"{path}workshop");
        if (m.Tabs is not { } tabs) return;
        try { StationMenuCompiler.Check(ctx.Mod.Id, "menu", ctx.Mod.Id, tabs, path); }
        catch (StationMenuCompiler.MenuError e) { throw new BlockError(ctx.Block, e.Field, e.Message); }
    }

    /// <summary>A station's or villager's own tabs (MenuBlock.Tabs), checked: its definition is "&lt;key&gt;.menu" of its mod. Tabs on a game workshop are refused:
    /// the game's own workshops keep the game's tabs on every player's game, a vanilla one included.</summary>
    internal static StationMenuCompiler.Menu CheckStationTabs(BlockContext ctx, StationMenuCompiler.Station station, IReadOnlyList<StationMenuTabBlock> tabs, string path = "menu", bool isNpc = false)
    {
        if (!station.Own)
            throw new BlockError(ctx.Block, $"{path}.tabs", isNpc
                ? "tabs are for a villager with a workshop of its own (roster.ownWorkshop): a game workshop keeps the game's tabs"
                : "tabs are for a station with a workshop of its own (ownWorkshop, or a kind that works on its own with processing or recipes): a game workshop keeps the game's tabs");
        var definition = $"{station.Key}.menu";
        if (!StationMenuCompiler.ValidKey(definition))
            throw new BlockError(ctx.Block, $"{path}.tabs", $"the {(isNpc ? "villager's" : "station's")} name \"{station.Key}\" is too long for its menu's key \"{definition}\" (at most 64 characters): give it a shorter one");
        try { return StationMenuCompiler.Check(station.Mod, definition, station.Mod, tabs, $"{path}."); }
        catch (StationMenuCompiler.MenuError e) { throw new BlockError(ctx.Block, e.Field, e.Message); }
    }

    private static BlockHandle DefineStation(BlockContext ctx, Lowered low, string name, StationBlock s)
    {
        RequireName(ctx, s.Name, "a station");
        var mod = ctx.Mod.Id;
        var key = s.Was ?? name;
        var processing = s.Processing != null ? ctx.Part(s.Processing, "processing") : null;
        var kind = KindOf(s, processing);
        if (processing != null)
        {
            CheckProcessing(ctx, processing, "processing.");
            if (!kind.Timed)
                throw new BlockError(ctx.Block, "processing", $"a {kind.Key} doesn't work on its own: a player crafts at it at once. Give it a kind that does ({string.Join(", ", StationKind.All.Where(k => k.Timed).Select(k => k.Key))}), or leave processing out");
        }
        var timed = kind.Timed;
        var menuBlock = s.Menu != null ? ctx.Part(s.Menu, "menu") : null;
        var (shownWorkshop, shownWorkshopId) = ResolveMenuWorkshop(ctx, menuBlock, kind.Workshop, "menu");
        // Where its recipes go: the id its template carries, what kiln.content takes for a recipe at it, and the menu that lists them when it isn't that workshop's own.
        var own = s.OwnWorkshop ?? (timed && (processing != null || s.Recipes is { Count: > 0 }));
        var workshopGuid = BlockIds.Derive(mod, "workshop", key);
        var workshop = own ? BlockIds.Fnv(workshopGuid) : Convert.ToUInt32(kind.Workshop, 16);
        var station = own ? $"workshop:{workshopGuid}" : kind.Workshop;
        var menu = own || !string.Equals(shownWorkshop, kind.Workshop, StringComparison.OrdinalIgnoreCase) ? shownWorkshop : null;
        // what a menu with tabs of its own lays out (StationMenus.Define reads it from the handle): the station's own workshop and the one its menu is like
        var menuStation = new StationMenuCompiler.Station(mod, key, workshopGuid, own ? workshop : 0, shownWorkshopId, own);
        var tabs = menuBlock?.Tabs is { } authored ? CheckStationTabs(ctx, menuStation, authored) : null;

        var d = new Draft(ctx, low, key, name, kind.Item);
        // What is placed: a template of its own. Crafting.workshopId is the workshop it runs, CraftingInteraction.workshopId the one its screens
        // show: a workshop of its own has a menu of its own in a player's game, laid out as the shown station's and listing only its recipes.
        var p = new Placed(d, $"{mod}.{name}.station", BlockIds.Derive(mod, "template", $"{key}.station"), kind.Template);
        if (own) p.Fields["Crafting.workshopId"] = workshop;
        if (own || !string.Equals(shownWorkshop, kind.Workshop, StringComparison.OrdinalIgnoreCase)) p.Fields["CraftingInteraction.workshopId"] = own ? workshop : shownWorkshopId;
        if (processing?.Running?.Vfx != null)
        {
            var lookVfx = s.Visual != null ? ctx.Part(s.Visual, "visual").Vfx : null;
            if (s.Light != null && lookVfx != null)
                throw new BlockError(ctx.Block, "visual.vfx",
                    "it already has light and processing.running.vfx: a station carries one VFX component; keep processing.running.vfx alone for a timed station's running effect");
            if (s.Light != null)
                throw new BlockError(ctx.Block, "light",
                    "it has processing.running.vfx already: a station carries one VFX component, so light would overwrite processing.running.vfx (and a timed station's crafting toggle drives that slot). Keep processing.running.vfx alone, or remove it if you only want one effect");
            if (lookVfx != null)
                throw new BlockError(ctx.Block, "visual.vfx",
                    "it has processing.running.vfx already: a station carries one VFX component, so visual.vfx would overwrite processing.running.vfx (and a timed station's crafting toggle drives that slot). Keep processing.running.vfx alone, or remove it if you only want one effect");
        }
        if (processing != null) ApplyProcessing(p, processing, kind, PartOwner(s.Processing!.Name, mod));
        PlacedParts(p, s, starterIsLook: false, stationKind: kind);
        CommitPlaced(ctx, low, p, s, name, key);

        var made = new HashSet<string>();
        var menuKeys = new Dictionary<string, string>(StringComparer.Ordinal);  // a MenuKey of this list -> the recipe that has it
        for (var i = 0; i < (s.Recipes?.Count ?? 0); i++)
        {
            var r = s.Recipes![i];
            var path = $"recipes[{i}]";
            if (r.Output is not { } output) throw new BlockError(ctx.Block, $"{path}.output", "a station's recipe says what it makes");
            if (r.Station.Value != Stations.Hand) throw new BlockError(ctx.Block, $"{path}.station", "a recipe in a station's list is at that station: leave this out");
            if (!timed && r.Seconds != null) throw new BlockError(ctx.Block, $"{path}.seconds", $"a {kind.Key} doesn't work on its own, so its recipes take no time: give it a kind that does, or leave this out");
            var item = ctx.ItemName(output, $"{path}.output");
            // ids follow from what it makes: reordering the list changes nothing. A second recipe for the same thing is numbered.
            var entry = item.StartsWith(mod + ".", StringComparison.Ordinal) ? item[(mod.Length + 1)..] : item;
            for (var n = 2; !made.Add(entry); n++) entry = n == 2 ? $"{entry}.{n}" : $"{entry[..entry.LastIndexOf('.')]}.{n}";
            if (timed && r.Sheltered != null)
                throw new BlockError(ctx.Block, $"{path}.sheltered", $"a {kind.Key} works on its own, and the game's stations that do never check a roof: rain is what puts them out (GoesOutInRain). Leave this out");
            if (r.MenuKey is { } menuKey && menuKeys.TryGetValue(menuKey, out var before))
                throw new BlockError(ctx.Block, $"{path}.menuKey", $"\"{menuKey}\" is the menuKey of {before} too: give each recipe its own");
            if (r.MenuKey is { } mk) menuKeys[mk] = $"{mod}.{name}.makes.{entry}";
            LowerRecipe(ctx, low, $"{key}.makes.{entry}", $"{mod}.{name}.makes.{entry}", item, r, path, new ResolvedStation(station, menu, own ? d.Game : null, NeedsTime: timed && own), timed && own, r.Sheltered, factory: timed);
        }
        low.Json["workshop"] = new JsonObject { ["id"] = $"0x{workshop:x8}", ["station"] = station, ["menu"] = menu, ["own"] = own };
        if (tabs != null)
        {
            // the tabs are shown from content ready on, once every recipe they name is lowered and registered (StationMenuRuntime)
            low.Json["menuTabs"] = new JsonObject { ["definition"] = tabs.Id.ToString(), ["key"] = tabs.Key, ["tabs"] = tabs.Tabs.Count };
            var ledger = ctx.Mod;
            low.AfterCommit(() => StationMenuRuntime.AddInline(ledger, menuStation, tabs));
        }
        return new StationHandle(mod, name, d.Guid, d.Game, s, station, menu, own ? d.Game : null, timed) { MenuStation = menuStation, Placed = p.Is(FurnitureKinds.Of(kind.Item)) };
    }

    private static void ApplyProcessing(Placed p, ProcessingBlock b, StationKind kind, string owner)
    {
        var ctx = p.Item.Ctx;
        if (b.Slots is { } slots)
        {
            p.Fields["InventorySetup.genericSlotCount"] = slots;
            p.Fields["InventorySetup.availableSlotCount"] = slots;
        }
        if (b.GoesOutInRain == false) p.Fields["Extinguish.extinguishAboveRainAmount"] = NeverOut;
        if (b.Running is not { } running) return;
        if (running.Vfx is { } vfx)
        {
            // Most timed starters carry VfxComponent + VfxComponentResource (with IgnoreToggle), while Loom
            // (T4_Loom_Factory) has neither. addComponents is idempotent and leaves existing starter components intact.
            EnsureVfxComponents(p, kind);
            // Stock factory effects also take a running parameter. A substituted torch has no such
            // parameter and needs the component to follow ClientToggleState directly.
            p.Fields["VfxComponent.toggleModifier"] = new JsonArray();
            foreach (var (k, v) in VfxData.Component(ctx, VfxData.Lower(ctx, QualifyVfx(vfx, owner, ctx.Mod.Id), "processing.running.vfx"), p.Template, p.Add)) p.Fields[k] = v?.DeepClone();
        }
        if (running.Sound is { } sound) p.Fields["FactoryStationClient.soundLoopRunning"] = RunningSound(ctx, QualifySound(sound, owner, ctx.Mod.Id)).ToString();
    }

    private static Guid RunningSound(BlockContext ctx, SoundRef sound, string path = "processing.running.sound")
    {
        var s = sound.Value;
        if (Guid.TryParse(s, out var guid)) return guid;
        if (string.IsNullOrWhiteSpace(s)) throw new BlockError(ctx.Block, path, "a sound needs a name: a cue of this mod, \"other-mod:name\", or a cue's GUID");
        ctx.Need(ClientsLevel.Mod, path, "a cue of a mod has to be on every player's game: nothing can send it");
        // a sound block of this mod or another loaded mod: its GUID is known without the cooked index, which a server doesn't have
        var colon = s.IndexOf(':');
        if (colon > 0 && Blocks.AllMods.FirstOrDefault(m => m.Id == s[..colon])?.Handles.TryGetValue(s[(colon + 1)..], out var cross) == true && cross is BlockHandle<SoundBlock> crossBlock)
            return crossBlock.Guid;
        if (colon < 0 && ctx.Find(s, path) is BlockHandle<SoundBlock> block) return block.Guid;
        try
        {
            return (colon > 0 ? SoundId.Named(s[..colon], s[(colon + 1)..]) : SoundId.Named(ctx.Mod.Id, s)).Cue;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            throw new BlockError(ctx.Block, path, e.Message);
        }
    }

    // ---- recipes ------------------------------------------------------------------------------------------------

    /// <summary>A recipe's GUID: its legacy identity (claimed), or the one derived from its key.</summary>
    private static Guid RecipeGuid(BlockContext ctx, string key, RecipeBlock r, string path) =>
        LegacyIdentities.Claim(ctx, "recipe", r.Identity, $"{path}.identity", BlockIds.Derive(ctx.Mod.Id, "recipe", key));

    /// <summary>A recipe that makes <paramref name="item"/>. <paramref name="at"/>: the station, when the block's list says it, not the recipe; with a workshop of its own, the item that
    /// places it, which names that workshop in a player's game. <paramref name="needsTime"/>: a timed workshop of its own has no recipes of the game to take a time from, and a cycle of no
    /// time would run every step. Burns are inputs: fuel is an input in the game's data too.</summary>
    private static void LowerRecipe(BlockContext ctx, Lowered low, string key, string name, string item, RecipeBlock r, string path, ResolvedStation? at, bool needsTime, bool? sheltered, bool factory = false)
    {
        if (r.NeedsProps is { Count: > 0 } && (factory || (at == null && FactoryStation(ctx, r.Station, $"{path}.station"))))
            throw new BlockError(ctx.Block, $"{path}.needsProps", "a station that works on its own has no nearby-prop context in the game's craft check: needsProps is for a player's craft at a workbench or another manual station");
        if (r.Makes is < 1 or > 65535) throw new BlockError(ctx.Block, $"{path}.makes", $"{r.Makes} is outside 1..65535");
        if (r.Needs.Count == 0 && r.Burns.Count == 0) throw new BlockError(ctx.Block, $"{path}.needs", "a recipe that needs nothing is not listed by the game");
        if (r.Seconds is <= 0) throw new BlockError(ctx.Block, $"{path}.seconds", $"{r.Seconds} must be more than 0");
        if (r.Comfort is < 0) throw new BlockError(ctx.Block, $"{path}.comfort", $"{r.Comfort} is less than 0");
        var inputs = new List<RecipeIngredient>();
        void Add(ItemRef what, int count, string field)
        {
            var p = $"{path}.{field}[{what}]";
            if (count < 1) throw new BlockError(ctx.Block, p, $"{count} is less than 1");
            var game = ctx.ItemName(what, p);
            var i = inputs.FindIndex(x => x.Item == game);
            if (i >= 0) inputs[i] = new RecipeIngredient(game, inputs[i].Count + count);
            else inputs.Add(new RecipeIngredient(game, count));
        }
        foreach (var (what, count) in r.Needs) Add(what, count, "needs");
        foreach (var (what, count) in r.Burns) Add(what, count, "burns");
        var target = at ?? ctx.StationOf(r.Station, $"{path}.station");
        var (station, menu, stationItem) = (target.Station, target.Menu, target.Item);
        // a name in a station's or villager's menu with tabs: metadata only, the recipe's name and GUID stay what they are
        Guid? menuWorkshop = null;
        if (r.MenuKey is { } menuKey)
        {
            if (station == GemForgeRecipes.Workshop)
                throw new BlockError(ctx.Block, $"{path}.menuKey", "a menuKey names a recipe in a menu with tabs of a mod's own; every mod's recipes at the Gem Forge share one menu: leave it out");
            if (StationMenuCompiler.KeyProblem(menuKey, "menuKey") is { } bad) throw new BlockError(ctx.Block, $"{path}.menuKey", bad);
            if (!station.StartsWith("workshop:", StringComparison.Ordinal) || !Guid.TryParse(station.AsSpan("workshop:".Length), out var w))
                throw new BlockError(ctx.Block, $"{path}.menuKey", $"a menuKey names a recipe in the menu of a station or villager with a workshop of its own; this recipe is made at {station}: leave it out");
            menuWorkshop = w;
        }
        if (r.Seconds == null && (at != null ? needsTime : target.NeedsTime))
            throw new BlockError(ctx.Block, $"{path}.seconds", "a station of its own has no recipes of the game to take a time from: say how many seconds");
        var fields = new Dictionary<string, object>();
        if (sheltered is { } roof) fields["requiresSheltered"] = roof;
        if (r.Comfort is { } comfort) fields["comfortLevel"] = comfort;
        var unlockedBy = RecipeKnowledge.Require(ctx, low, r.Unlock, $"{path}.unlock", fields);
        var props = NeededProps(ctx, r.NeedsProps, $"{path}.needsProps", out var waiting);
        if (props == null)
        {
            // a prop of code that the game's table doesn't have yet: the recipe is made from the next start, with the prop
            low.Json["recipeWaits"] = waiting;
            var (mod, block) = (ctx.Mod, ctx.Block);
            low.AfterCommit(() =>
            {
                var text = $"block {block}: recipe {name} is made from the next start: {waiting}";
                lock (mod.Warnings)
                    if (!mod.Warnings.Contains(text)) mod.Warnings.Add(text);
                mod.ReportDirty = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
            });
            return;
        }
        if (props.Count > 0) low.Json["needsProps"] = new JsonArray(props.Select(x => (JsonNode)new JsonObject { ["id"] = $"0x{x.Id:x8}", ["index"] = x.Index }).ToArray());
        var def = new RecipeDefinition
        {
            Guid = RecipeGuid(ctx, key, r, path), Name = name, Station = station, Menu = menu, StationItem = stationItem,
            NpcWorkshop = target.IsNpc, WorkshopNameTag = target.WorkshopNameTag, Inputs = inputs,
            Outputs = [new RecipeIngredient(item, r.Makes)], Duration = r.Seconds is { } d ? TimeSpan.FromSeconds(d) : null, Fields = fields.Count > 0 ? fields : null,
            Props = props.Count > 0 ? props : null, MenuGroup = r.MenuGroup, TrackCrafted = r.TrackCrafted, UnlockedBy = unlockedBy,
        };
        if (r.MenuGroup is { } group)
        {
            if (group.Group == Guid.Empty) throw new BlockError(ctx.Block, $"{path}.menuGroup", "names no tab: say a CraftingGroups constant");
            if (NewContent.MenuWorkshop(def) is not { } shown)
                throw new BlockError(ctx.Block, $"{path}.menuGroup", "a station of this mod has a menu of its own, with no tabs of the game's: menuGroup is for a game workshop's menu");
            if (shown != group.Workshop)
                throw new BlockError(ctx.Block, $"{path}.menuGroup", $"{group} is a tab of workshop 0x{group.Workshop:x8}'s menu, and this recipe is crafted at 0x{shown:x8}: name a tab of its station's menu");
        }
        low.Recipe(def);
        if (menuWorkshop is { } at2 && r.MenuKey is { } boundKey)
        {
            // the binding table: (the station's own workshop, this mod, the key) -> this recipe, once the block is committed
            var ledger = ctx.Mod;
            low.AfterCommit(() => StationMenuCompiler.Bind(new StationMenuCompiler.Binding(at2, ledger.Id, boundKey, def.Name, def.Guid, ledger, ledger.Owner)));
        }
    }
}

/// <summary>A station's handle: where a recipe that names it goes.</summary>
/// <param name="mod">The mod's id.</param>
/// <param name="name">The block's name.</param>
/// <param name="guid">The station's game GUID.</param>
/// <param name="gameName">The block's debug name in the game.</param>
/// <param name="block">The station block.</param>
/// <param name="station">The station's id that recipes name.</param>
/// <param name="menu">The station's menu, when it has one of its own.</param>
/// <param name="item">With a workshop of its own: the item that places it, which names that workshop in a player's game.</param>
internal sealed class StationHandle(string mod, string name, Guid guid, string gameName, StationBlock block, string station, string? menu, string? item, bool timed = false) : BlockHandle<StationBlock>(mod, name, guid, gameName, block)
{
    public string Station { get; } = station;
    public string? Menu { get; } = menu;
    public string? Item { get; } = item;
    public bool Timed { get; } = timed;
    /// <summary>What a menu with tabs of its own lays out: the station's own workshop (if it has one) and the workshop its menu is like.</summary>
    public StationMenuCompiler.Station? MenuStation { get; init; }
}
