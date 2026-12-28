// SPDX-License-Identifier: MIT
// Furniture and interactions -> a template clone of a game item's placed thing, and fields of the game's interaction components:
//  - InteractionOfferRuntime.defaultVerbId / defaultSequence: the prompt's loca tag and the sequence the player plays (FNV-1a of its GUID). Template values start every placed entity.
//  - InteractionToggle (+ ServerToggleState): two states, flipped by the guest's sequence (Interaction_Toggle's ToggleInteractionActionEvent), as a door's. Its words are
//    LocaTagReferences: a game word's GUID, or 16 bytes with its id (the game only hashes them).
//  - a prompt of your own: a tag derived from the template's GUID and "kiln:<slot>", which the template's texts answer (kiln.gamedata publishes them to the loca hooks).
//  - InteractionLock: the game's own refusal (an item in the bag, used up or not; a time of day). A player's game shows it locked.
//  - InteractionAttachment.guestOffset: where a seat's or a bed's guest sits or lies.
// What the game's components can't say (effects on the player, checks of their state, a bed as a spawn point, sleeping through the night) is InteractRuntime's, on the server.
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    // The game items each kind starts from: their templates have the parts that make the kind (docs/re/building.md 2.5).
    private const string ContainerStarter = "Prop_Storage_24_T1_Box", DoorStarter = "Prop_Decoration_T0_Door_Wooden", BedStarter = "Prop_Decoration_Comfort2_T1_Bed", SeatStarter = "Prop_Decoration_Comfort1_T1_Chair";
    // the game links at most 16 pages of 8 slots to a chest
    private const int SlotRow = 8, MaxContainerSlots = 128;

    /// <summary>Furniture, interactions, shapes, hair and beards. Null: not one of them.</summary>
    private static BlockHandle? DefineFurnitureBlock<T>(BlockContext ctx, Lowered low, string name, T block) where T : class, IBlock => block switch
    {
        ContainerBlock c => DefineFurniture(ctx, low, name, c, ContainerStarter, "a container"),
        DoorBlock d => DefineFurniture(ctx, low, name, d, DoorStarter, "a door"),
        BedBlock b => DefineFurniture(ctx, low, name, b, BedStarter, "a bed"),
        SeatBlock s => DefineFurniture(ctx, low, name, s, SeatStarter, "a seat"),
        InteractBlock i => Part(ctx, low, name, i, (x, b) => CheckInteract(x, b, "")),
        BlueprintBlock b => DefineBlueprint(ctx, low, name, b),
        ScaledShapeBlock s => DefineScaledShape(ctx, low, name, s),
        HairBlock h => DefineBodyLook(ctx, low, name, h.Name, h.Description, h.Look, h.Was, h, BodyLook.Hair, h.Colors, h.Unlock, h.Preview),
        BeardBlock b => DefineBodyLook(ctx, low, name, b.Name, b.Description, b.Look, b.Was, b, BodyLook.Beard, b.Colors, b.Unlock, b.Preview),
        BodyPartBlock bp => DefineBodyPart(ctx, low, name, bp),
        BodyPlaceBlock p => DefineBodyPlace(ctx, low, name, p),
        BodyRegionBlock r => DefineBodyRegion(ctx, low, name, r),
        _ => null,
    };

    private static BlockHandle DefineFurniture(BlockContext ctx, Lowered low, string name, PropBlock b, string kindStarter, string what)
    {
        RequireName(ctx, b.Name, what);
        var look = b.Visual != null ? ctx.Part(b.Visual, "visual") : null;
        var key = b.Was ?? name;
        var mod = ctx.Mod.Id;
        // Its look's item when it names one, else its kind's: what it starts from keeps the parts that make it a bed, a door, ...
        var starter = look?.Like is { } like ? ctx.ItemName(like, "visual.like") : kindStarter;
        var d = new Draft(ctx, low, key, name, starter);
        var placed = look?.Like is { } self ? ctx.Find(self.Value, "visual.like") : null;
        var from = placed switch
        {
            StationHandle => $"{placed.Mod}.{placed.Name}.station",
            BlockHandle<PropBlock> or BlockHandle<ContainerBlock> or BlockHandle<DoorBlock> or BlockHandle<BedBlock> or BlockHandle<SeatBlock> => $"{placed.Mod}.{placed.Name}.prop",
            _ => "item:" + starter,
        };
        // a look that isn't of its kind has no slots, no place to sit or lie: it gets the game's
        var source = look?.Like is { } worn ? FindBlockHandle(ctx, worn, starter) : null;
        var has = LookParts(source, starter);
        var change = look?.Like is { } shown ? ChangeToKind(ctx, b, look, PlacedSource(ctx, shown, starter), starter, has) : null;
        var p = new Placed(d, $"{mod}.{name}.prop", BlockIds.Derive(mod, "template", $"{key}.prop"), change?.Base ?? from);
        if (change != null)
        {
            has = change.Is;
            p.Remove.AddRange(change.Remove);
            foreach (var (component, donor) in change.Copy) p.Copy[component] = donor;
            foreach (var (field, value) in change.Fields) p.Fields[field] = value?.DeepClone();
        }
        else if (has == FurnitureKinds.Parts.None) CheckKind(ctx, low, b, p.Template, starter);
        // a look that moves: its pair waits for content, and the template stays the complete starter until then
        var motion = b is ContainerBlock or DoorBlock ? AnimatedFurniture(ctx, b, look, p, name) : null;
        p.Moves = motion != null;
        var kind = new JsonObject { ["kind"] = b.GetType().Name.Replace("Block", "").ToLowerInvariant(), ["starter"] = starter };
        switch (b)
        {
            case ContainerBlock c:
                if (c.Slots is { } asked)
                {
                    var slots = ContainerSlots(asked);
                    if (slots != asked) ctx.Warn("slots", SlotsSaid(asked, slots));
                    // Vanilla chest templates also carry InventorySetupOverwrite.genericSlotCount, which overrides InventorySetup on placement.
                    // addComponents is idempotent: it preserves the component when the starter has it and adds it zeroed when the starter lacks it.
                    Components(p, "InventorySetupOverwrite");
                    p.Fields["InventorySetup.genericSlotCount"] = slots;
                    p.Fields["InventorySetup.availableSlotCount"] = slots;
                    p.Fields["InventorySetupOverwrite.genericSlotCount"] = slots;
                    kind["slots"] = slots;
                }
                ApplyContainerStock(p, low, ctx, c, kind);
                // Opt-in: only a block that sets a title has one (and only those cost a search, ContainerRuntime.StepTitles).
                if (ResolveWindowTitle(ctx, c.WindowTitle) is { } windowTitle)
                {
                    kind["windowTitle"] = windowTitle;
                    var (template, block, mod2) = (p.Guid, ctx.Block, ctx.Mod);
                    low.AfterCommit(() => ContainerRuntime.RegisterTitle(mod2, template, block, windowTitle));
                }
                if (c.DefaultLoot is { } defaultLoot)
                {
                    var plan = LootPlanOf(ctx, low, defaultLoot, "defaultLoot");
                    kind["defaultLoot"] = plan.ToJson();
                    var (template, block, mod2) = (p.Guid, ctx.Block, ctx.Mod);
                    low.AfterCommit(() => ContainerRuntime.Register(mod2, template, block, plan));
                }
                if (c.Lid is { } lid) ApplyLid(p, ctx, lid, kind, motion);
                break;
            case DoorBlock door:
                ApplyDoor(p, low, ctx, door, kind);
                break;
            case BedBlock bed:
                if (bed.Lies is { } lies) Spot(p, ctx, lies, "lies");
                kind["spawnPoint"] = bed.SpawnPoint;
                kind["skipsNight"] = bed.SkipsNight;
                if (bed.SpawnPoint || bed.SkipsNight)
                {
                    var guid = p.Guid;
                    var (spawn, night, block) = (bed.SpawnPoint, bed.SkipsNight, ctx.Block);
                    low.AfterCommit(() => InteractRuntime.AddBed(ctx.Mod, guid, block, spawn, night));
                }
                break;
            case SeatBlock seat when seat.Sits is { } sits:
                Spot(p, ctx, sits, "sits");
                break;
        }
        low.Json["furniture"] = kind;
        PlacedParts(p, b, starterIsLook: look?.Like != null);
        var upgrade = KeepsItsKind(p, b, has, source?.UpgradeSource);
        CommitPlaced(ctx, low, p, b, name, key);
        if (motion != null) CommitMotion(ctx, low, motion, kind);
        has = p.Is(has);
        return b switch
        {
            ContainerBlock c => new BlockHandle<ContainerBlock>(mod, name, d.Guid, d.Game, c) { Placed = has, UpgradeSource = upgrade },
            DoorBlock x => new BlockHandle<DoorBlock>(mod, name, d.Guid, d.Game, x) { Placed = has, UpgradeSource = upgrade },
            BedBlock x => new BlockHandle<BedBlock>(mod, name, d.Guid, d.Game, x) { Placed = has, UpgradeSource = upgrade },
            SeatBlock x => new BlockHandle<SeatBlock>(mod, name, d.Guid, d.Game, x) { Placed = has, UpgradeSource = upgrade },
            _ => new BlockHandle<PropBlock>(mod, name, d.Guid, d.Game, b) { Placed = has, UpgradeSource = upgrade },
        };
    }

    // What its look needs to be a chest, a seat or a bed. Null: it is one already, or a door, or a look Kiln doesn't know.
    private static FurnitureChange? ChangeToKind(BlockContext ctx, PropBlock b, VisualBlock look, string from, string item, FurnitureKinds.Parts has)
    {
        var toggle = b.OnInteract != null && ctx.Part(b.OnInteract, "onInteract").Toggle != null;
        switch (b)
        {
            case ContainerBlock c:
                if (has.HasFlag(FurnitureKinds.Parts.Inventory) && !has.HasFlag(FurnitureKinds.Parts.Container))
                {
                    ctx.Warn("visual.like", $"\"{item}\" keeps things in its own way (a station, a creature), so it stays that and is no chest: take the look of a chest, or of something that holds nothing");
                    return null;
                }
                var ownLight = b.Light != null || look.Vfx != null;
                var ownLid = c.Lid is { Moves: true } lid && (lid.Graph != null || lid.OpenState != null || lid.ShutState != null);
                var change = FurnitureParts.ChestOf(from, has, vfx: !ownLight, lid: ownLid);
                if (change == null) return null;
                if (look.Model == null && !has.HasFlag(FurnitureKinds.Parts.ModelResource))
                    ctx.Warn("visual.like", $"\"{item}\" has no model to copy. The chest keeps its own model. Set visual.model to give it another one.");
                // a chest is switched on while it is open: a light of its own burns all the time, as on any other prop
                if (ownLight) change.Fields["VfxComponent.toggleModifier"] = new JsonArray("IgnoreToggle");
                if (ownLid && look.Model == null && !FurnitureRigs.MatchesGraph(ContainerStarter, c.Lid!.Graph, item))
                    ctx.Warn(c.Lid.Graph != null ? "lid.graph" : "lid", $"\"{item}\" has no lid; Kiln keeps the animation graph you name, so a look that isn't skinned for it most likely won't draw in a player's game (leave lid out for this look)");
                return change;
            case SeatBlock:
                return FurnitureParts.SeatOf(from, has, toggle);
            case BedBlock:
                return FurnitureParts.BedOf(from, has, toggle);
            default:
                return null;
        }
    }

    // The game's storage upgrade replaces the chest with the one in the player's request (docs/re/rules.md 3.1).
    // Omit the inherited upgrade unless its author sets it, and protect the chest on the server too.
    private static string? KeepsItsKind(Placed p, PropBlock b, FurnitureKinds.Parts has, string? removed)
    {
        const string Upgrade = "UpgradeStorage";
        if (b.TweakPlaced.Keys.Any(k => k == Upgrade || k.StartsWith(Upgrade + ".", StringComparison.Ordinal)))
        {
            // The parent was stripped before this clone was made. Restore its original values before applying the author's fields.
            if (!has.HasFlag(FurnitureKinds.Parts.UpgradeStorage) && removed != null) p.Copy[Upgrade] = removed;
            return null;
        }
        if (has.HasFlag(FurnitureKinds.Parts.UpgradeStorage) || (b is ContainerBlock && has == FurnitureKinds.Parts.None))
        {
            p.Remove.Add(Upgrade);
            removed ??= p.Starter;
        }
        if (removed != null)
        {
            var (mod, template) = (p.Item.Ctx.Mod.Id, p.Guid);
            p.Item.Low.AfterCommit(() => ContainerRuntime.KeepChest(mod, template));
        }
        return removed;
    }

    // A look Kiln's table doesn't have (an item of a later game, or of a mod's own data) is taken as it is, and asked once it is there.
    private static void CheckKind(BlockContext ctx, Lowered low, PropBlock b, string template, string item)
    {
        var (component, what) = b switch
        {
            ContainerBlock => ("InventorySetup", "a chest"),
            SeatBlock => ("InteractionAttachment", "a seat"),
            BedBlock => ("InteractionAttachment", "a bed"),
            _ => ("", ""),
        };
        if (component.Length == 0) return;
        var (block, mod) = (ctx.Block, ctx.Mod);
        low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
        {
            if (Content.Templates.Get(template) is { } t && !HasComponent(t, component))
                problem($"block {block}, visual.like: \"{item}\" is not {what} and Kiln doesn't know it, so what stands there has no {component}: take the look of {what} of the game");
        }));
    }

    // ---- a container's crafting stock, area deposit, window title, lid, a door's swing and sides ---------------------

    private static void ApplyContainerStock(Placed p, Lowered low, BlockContext ctx, ContainerBlock c, JsonObject kind)
    {
        if (c.CraftingStock == false && c.AreaDeposit == true)
            throw new BlockError(ctx.Block, "areaDeposit", "areaDeposit cannot be true when craftingStock is false: only crafting stock containers take area deposits");
        if (c.CraftingStock == true || (c.CraftingStock == null && c.AreaDeposit == true))
        {
            Components(p, "InventoryCraftingStock");
            if (c.AreaDeposit is { } deposit) p.Fields["InventoryCraftingStock.canReceiveAreaDeposit"] = deposit;
        }
        else if (c.CraftingStock == false)
        {
            if (!p.Remove.Contains("InventoryCraftingStock")) p.Remove.Add("InventoryCraftingStock");
        }
        else if (c.AreaDeposit == false)
        {
            // Keep craftingStock unchanged: only turn area deposits off when the starter actually carries InventoryCraftingStock.
            var (template, mod2) = (p.Template, ctx.Mod);
            low.AfterCommit(() => BlockRuntime.AddReady(mod2, _ =>
            {
                if (Content.Templates.Get(template) is { } t && HasComponent(t, "InventoryCraftingStock"))
                    BlockRuntime.AddRules(mod2, "templates", template, new JsonObject { ["InventoryCraftingStock.canReceiveAreaDeposit"] = false });
            }));
        }
        if (c.CraftingStock is { } stock) kind["craftingStock"] = stock;
        if (c.AreaDeposit is { } area) kind["areaDeposit"] = area;
    }

    // Matches kiln.items rename_logic.h check_text: at most 48 Unicode code points, 64 UTF-8 bytes, no lone surrogates,
    // and no ASCII control character other than TAB (0x09) or DEL (0x7F). Null or "": no title.
    internal static string? ResolveWindowTitle(BlockContext ctx, string? windowTitle)
    {
        if (string.IsNullOrEmpty(windowTitle)) return null;
        int chars = 0, bytes = 0;
        for (var i = 0; i < windowTitle.Length;)
        {
            if (Rune.DecodeFromUtf16(windowTitle.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                throw new BlockError(ctx.Block, "windowTitle", "the title is not valid text (a lone UTF-16 surrogate)");
            var cp = rune.Value;
            if ((cp < 0x20 && cp != 0x09) || cp == 0x7F)
                throw new BlockError(ctx.Block, "windowTitle", $"the title holds a control character (U+{cp:X4}); the game's Rename field drops it");
            chars++;
            bytes += rune.Utf8SequenceLength;
            if (chars > Items.ContainerNameMaxChars)
                throw new BlockError(ctx.Block, "windowTitle", $"the title is longer than {Items.ContainerNameMaxChars} characters (the game's Rename field limit)");
            if (bytes > Items.ContainerNameMaxBytes)
                throw new BlockError(ctx.Block, "windowTitle", $"the title is more than {Items.ContainerNameMaxBytes} bytes of UTF-8 (the game's Rename field limit)");
            i += consumed;
        }
        return windowTitle;
    }

    // The lid is the game's toggle animation (ToggleAnimation: two states of the entity's animation graph), which the container's use flips. A client sight; the template says it.
    private static void ApplyLid(Placed p, BlockContext ctx, LidBlock lid, JsonObject kind, FurnitureMotion? motion)
    {
        var json = new JsonObject { ["moves"] = lid.Moves };
        if (motion != null)
        {
            if (!lid.Moves) throw new BlockError(ctx.Block, "lid.moves", "visual.animated brings a lid that moves: leave one of the two out");
            if (lid.Graph is { } other && other != motion.Graph.Guid) throw new BlockError(ctx.Block, "lid.graph", "visual.animated.graph is the lid's graph: leave lid.graph out, or name the same one");
            foreach (var (field, state, own) in new[] { ("openState", lid.OpenState, LidBlock.Open), ("shutState", lid.ShutState, LidBlock.Shut) })
                if (state is { } s && s != own) throw new BlockError(ctx.Block, $"lid.{field}", $"the graph of visual.animated has the states of the game's own lids: leave lid.{field} out");
            // the graph goes on the template with its model, not before (FurnitureMotion)
            json["graph"] = motion.Graph.Guid.ToString();
            kind["lid"] = json;
            return;
        }
        if (!lid.Moves)
        {
            if (lid.Graph != null || lid.OpenState != null || lid.ShutState != null)
                throw new BlockError(ctx.Block, "lid", "it doesn't move (moves = false), so a graph and states have nothing to do: leave them out");
            // nothing flips a lid that has no toggle animation to play: the container still opens its screen
            if (!p.Remove.Contains("ToggleAnimation")) p.Remove.Add("ToggleAnimation");
            kind["lid"] = json;
            return;
        }
        foreach (var (field, guid) in new[] { ("graph", lid.Graph), ("openState", lid.OpenState), ("shutState", lid.ShutState) })
            if (guid == Guid.Empty) throw new BlockError(ctx.Block, $"lid.{field}", "a GUID of the game's animation graph or one of its states; the empty GUID names nothing");
        if (lid.Graph is { } graph)
        {
            p.Fields["AnimationGraphResourceComponent2.animationGraph"] = graph.ToString();
            json["graph"] = graph.ToString();
        }
        if (lid.Graph != null || lid.OpenState != null || lid.ShutState != null)
        {
            Components(p, "ToggleAnimation");
            var open = lid.OpenState ?? LidBlock.Open;
            var shut = lid.ShutState ?? LidBlock.Shut;
            p.Fields["ToggleAnimation.animationStateOn"] = open.ToString();
            p.Fields["ToggleAnimation.animationStateOff"] = shut.ToString();
            json["openState"] = open.ToString();
            json["shutState"] = shut.ToString();
        }
        kind["lid"] = json;
    }

    // A model and an animation of the mod's own (or of the block this one looks like): checked here as far as the block says it; the rest is read when the block is
    // committed and when content is ready (FurnitureMotion).
    private static FurnitureMotion? AnimatedFurniture(BlockContext ctx, PropBlock b, VisualBlock? look, Placed p, string name)
    {
        const string Path = "visual.animated";
        ((Guid Guid, string Name) Model, (Guid Guid, string Name) Graph, string Owner) pair;
        if (look?.Animated is { } a)
        {
            var owner = PartOwner(b.Visual?.Name, ctx.Mod.Id);
            var (model, graph, _, _) = AnimatedParts(ctx, a, Path, twoHands: false, owner);
            pair = ((model, a.Model!), (graph, a.Graph!), owner);
        }
        else if (FurnitureMotion.Of(p.Starter) is { } like && like.Door == b is DoorBlock)
        {
            if (!Takes(ctx, b, look!, like)) return null;
            pair = (like.Model, like.Graph, like.Owner);
        }
        else return null;
        ctx.Need(ClientsLevel.Mod, Path, "a model of the mod's own has to be on every player's game: nothing can send it");
        foreach (var field in MachineLocalPaths)
            if (b.TweakPlaced.ContainsKey(field)) throw new BlockError(ctx.Block, "tweakPlaced", $"visual.animated sets {field}: a tweak of it would split the model from its graph");
        return new(ctx.Mod.Id, name, p.Template, p.Guid, p.Item.Starter, b is DoorBlock, pair.Model, pair.Graph, pair.Owner);
    }

    // Whether a block takes the pair of the one it looks like. That block may be another mod's and may have got its pair in an update, so what this one says
    // itself always goes first and is never an error: it stays the block it was, and players' worlds have it.
    private static bool Takes(BlockContext ctx, PropBlock b, VisualBlock look, FurnitureMotion like)
    {
        if (look.Model != null) return false;   // it shows that one
        var lid = b is ContainerBlock c ? c.Lid : null;
        var why = lid is { Moves: false } ? "lid.moves is false"
            : lid?.Graph is { } graph && graph != like.Graph.Guid ? "lid.graph names another graph"
            : (lid?.OpenState ?? LidBlock.Open) != LidBlock.Open || (lid?.ShutState ?? LidBlock.Shut) != LidBlock.Shut ? "lid names other states"
            : MachineLocalPaths.FirstOrDefault(b.TweakPlaced.ContainsKey) is { } field ? $"tweakPlaced sets {field}"
            : (ctx.Mod.ManifestClients ??= BlocksBridge.ManifestClients(ctx.Mod.Id)) != "mod" ? "its mod does not say \"clients\": \"mod\", and the model has to be on every player's game"
            : null;
        if (why == null) return true;
        var text = $"block {ctx.Block}, visual.like: it does not take the model and the animation of {like.Mod}:{like.Block}, as {why}. It keeps the look of the game's own it starts from";
        lock (ctx.Mod.Warnings) ctx.Mod.Warnings.Add(text);
        ctx.Mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {ctx.Mod.Id}: {text}");
        return false;
    }

    private static void CommitMotion(BlockContext ctx, Lowered low, FurnitureMotion motion, JsonObject kind)
    {
        kind["animated"] = new JsonObject { ["model"] = motion.Model.Guid.ToString(), ["graph"] = motion.Graph.Guid.ToString(), ["machineLocal"] = !motion.Door };
        var mod = ctx.Mod;
        low.AfterCommit(() =>
        {
            // a lid is only seen: each machine keeps the pair it cooked, as a held model's. A door's leaf is solid, so the server's pair goes to the players' games.
            if (!motion.Door)
                foreach (var field in MachineLocalPaths) ContentSync.MarkMachineLocal("templates", motion.Guid, field);
            FurnitureMotion.Add(mod, motion);
        });
    }

    // The game's door has two ways to swing, DirectionalInteraction's front and back: each plays its own state of the door's graph, the one on the side the player is. The game's doors
    // that swing one way only play the same state from both. Sides is Kiln's: a player on the other side is declined, as every check of Kiln's declines.
    internal static readonly Guid DoorSwingBack = new("03deda2f-3d10-4127-96bb-12d438533e4f");

    private static void ApplyDoor(Placed p, Lowered low, BlockContext ctx, DoorBlock door, JsonObject kind)
    {
        if (door.Opens is { } opens)
        {
            if (!Enum.IsDefined(opens)) throw new BlockError(ctx.Block, "opens", $"{(int)opens} is not both, front or back");
            var (front, back) = opens switch
            {
                DoorSide.Front => (LidBlock.Open, LidBlock.Open),
                DoorSide.Back => (DoorSwingBack, DoorSwingBack),
                _ => (LidBlock.Open, DoorSwingBack),
            };
            p.Fields["DirectionalInteraction.frontInteraction.animationState"] = front.ToString();
            p.Fields["DirectionalInteraction.backInteraction.animationState"] = back.ToString();
            kind["opens"] = opens.ToString().ToLowerInvariant();
            // a look with no directional interaction (a game item that is no door) has nothing to turn
            var (template, block, mod) = (p.Template, ctx.Block, ctx.Mod);
            low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
            {
                if (Content.Templates.Get(template) is { } t && !HasComponent(t, "DirectionalInteraction"))
                    problem($"block {block}, opens: {template} has no DirectionalInteraction: start from a game door (visual.like), whose swing it turns");
            }));
        }
        if (door.Sides is { } sides)
        {
            if (!Enum.IsDefined(sides)) throw new BlockError(ctx.Block, "sides", $"{(int)sides} is not both, front or back");
            kind["sides"] = sides.ToString().ToLowerInvariant();
            if (sides != DoorSide.Both)
            {
                var (template, block, mod) = (p.Guid, ctx.Block, ctx.Mod);
                low.AfterCommit(() => InteractRuntime.AddDoor(mod, template, block, sides));
            }
        }
    }

    internal static bool HasComponent(GameDataEntry t, string component)
    {
        try { return t.GetJson(component) != null; }
        catch (KeyNotFoundException) { return false; }
    }

    /// <summary>The slots a chest gets for a number its author wrote: the next whole row, within what the game takes. With a number that is no whole row the
    /// game never sets the chest up, and it has no slot at all.</summary>
    private static int ContainerSlots(int asked) => (Math.Clamp(asked, 1, MaxContainerSlots) + SlotRow - 1) / SlotRow * SlotRow;
    private static int? WholeRows(int? asked) => asked is { } n ? ContainerSlots(n) : null;
    private static string SlotsSaid(int asked, int gets) => asked > MaxContainerSlots
        ? $"{asked}: the game gives a chest at most {MaxContainerSlots} slots, so it gets {gets}"
        : $"{asked}: the game counts a chest's slots in rows of {SlotRow}, so it gets {gets}";

    // The guest's offset: in the thing's own axes, turned about its vertical.
    private static void Spot(Placed p, BlockContext ctx, SpotBlock s, string path)
    {
        if (!float.IsFinite(s.At.X) || !float.IsFinite(s.At.Y) || !float.IsFinite(s.At.Z) || Math.Abs(s.At.X) > 10 || Math.Abs(s.At.Y) > 10 || Math.Abs(s.At.Z) > 10)
            throw new BlockError(ctx.Block, $"{path}.at", $"[{s.At.X}, {s.At.Y}, {s.At.Z}]: metres from the thing's origin, within 10 each way");
        if (!double.IsFinite(s.Facing)) throw new BlockError(ctx.Block, $"{path}.facing", $"{s.Facing} is not a number of degrees");
        const string O = "InteractionAttachment.guestOffset";
        p.Fields[$"{O}.localOffset.x"] = (double)s.At.X;
        p.Fields[$"{O}.localOffset.y"] = (double)s.At.Y;
        p.Fields[$"{O}.localOffset.z"] = (double)s.At.Z;
        var half = s.Facing * Math.PI / 360;
        p.Fields[$"{O}.orientationOffset.x"] = 0.0;
        p.Fields[$"{O}.orientationOffset.y"] = Math.Sin(half);
        p.Fields[$"{O}.orientationOffset.z"] = 0.0;
        p.Fields[$"{O}.orientationOffset.w"] = Math.Cos(half);
    }

    // ---- interactions ---------------------------------------------------------------------------------------------

    /// <summary>A text of the template's own, for every language: its tag, as kiln.gamedata derives it from the template's GUID and "kiln:&lt;slot&gt;".</summary>
    private static Guid Text(Placed p, string slot, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new BlockError(p.Item.Ctx.Block, slot == "verb" ? "onInteract.prompt" : $"onInteract.toggle.{slot}Prompt", "a prompt needs words");
        ((p.Texts["*"] ??= new JsonObject()).AsObject())[slot] = text;
        return LocaTag(p.Guid, "kiln:" + slot);
    }

    /// <summary>kiln.gamedata's tag of a clone's text (gamedata_clones.cpp derive_guid): two FNV-64 lanes over the GUID's bytes and the salt, version 4.</summary>
    internal static Guid LocaTag(Guid clone, string salt)
    {
        ulong a = 0xcbf29ce484222325, b = 0x84222325cbf29ce4;
        void Eat(uint c)
        {
            a = (a ^ c) * 0x100000001b3;
            b = (b ^ (c + 0x5b)) * 0x100000001b3;
        }
        Span<byte> g = stackalloc byte[16];
        clone.TryWriteBytes(g);
        foreach (var c in g) Eat(c);
        foreach (var c in System.Text.Encoding.UTF8.GetBytes(salt)) Eat(c);
        var o = new byte[16];
        BitConverter.TryWriteBytes(o.AsSpan(0, 8), a);
        BitConverter.TryWriteBytes(o.AsSpan(8, 8), b);
        o[7] = (byte)((o[7] & 0x0F) | 0x40);
        return new Guid(o);
    }

    /// <summary>Components the clone needs: those its base has stay as they are, the others are added zeroed for its fields to fill.</summary>
    private static void Components(Placed p, params string[] names)
    {
        foreach (var n in names)
            if (!p.Add.Contains(n)) p.Add.Add(n);
    }

    private static void CheckInteract(BlockContext ctx, InteractBlock i, string path)
    {
        if (i.Requires is { } r)
        {
            if (r.Count is < 1 or > 65535) throw new BlockError(ctx.Block, $"{path}requires.count", $"{r.Count} is outside 1..65535");
            if (r.Uses && r.Item == null) throw new BlockError(ctx.Block, $"{path}requires.uses", "uses takes the item it requires: say which, in item");
            if (r.Count != 1 && r.Item == null) throw new BlockError(ctx.Block, $"{path}requires.count", "a count of an item: say which, in item");
            if (r.Item is { Value: { Length: 0 } }) throw new BlockError(ctx.Block, $"{path}requires.item", "takes an item: a GameItems name or an item of this mod");
            if (r.Time is { } time && !Enum.IsDefined(time)) throw new BlockError(ctx.Block, $"{path}requires.time", $"{(int)time} is not day or night");
            if (r.Item == null && r.Time == null && r.When is not { Count: > 0 } && r.Unless is not { Count: > 0 } && r.If == null)
                throw new BlockError(ctx.Block, $"{path}requires", "a requirement with nothing in it: give it item, time, when, unless or if");
        }
        if (i.OnRefused is { Count: > 0 } && i.Requires is not { When: { Count: > 0 } } and not { Unless: { Count: > 0 } } and not { If: not null })
            throw new BlockError(ctx.Block, $"{path}onRefused", "only Kiln's checks (requires.when, unless, if) can refuse with effects: the game's own lock refuses in the player's game, where nothing runs");
        if (i.Verb != null && i.Prompt != null) throw new BlockError(ctx.Block, $"{path}prompt", "a prompt of your own or the game's verb: not both");
        if (i.Upgrade is { } up)
        {
            if (string.IsNullOrWhiteSpace(up.Rule)) throw new BlockError(ctx.Block, $"{path}upgrade.rule", "names a rarity upgrade (rarityUpgrades): a block of this mod or \"other-mod:name\"");
            if (!Enum.IsDefined(up.Target)) throw new BlockError(ctx.Block, $"{path}upgrade.target", $"{(int)up.Target} is not held or choose");
            if (!double.IsFinite(up.Range) || up.Range is < 1 or > 64) throw new BlockError(ctx.Block, $"{path}upgrade.range", $"{up.Range} is outside 1 to 64 metres");
            if (i.Toggle != null) throw new BlockError(ctx.Block, $"{path}upgrade", "an upgrade and a toggle: each use would flip it too; use one interaction for each");
        }
        if (i.Write is { } write)
        {
            if (string.IsNullOrWhiteSpace(write)) throw new BlockError(ctx.Block, $"{path}write", "names a text place of the block (texts)");
            if (i.Toggle != null || i.Upgrade != null) throw new BlockError(ctx.Block, $"{path}write", "the text window and a toggle or an upgrade: each use would do both; use one interaction for each");
        }
        if (i.Verb == null && i.Prompt == null && i.Plays == null && i.Toggle == null && i.Requires == null && i.Effects is not { Count: > 0 } && i.Upgrade == null && i.Write == null)
            throw new BlockError(ctx.Block, path.TrimEnd('.'), "an interaction that changes nothing: give it verb, prompt, plays, toggle, requires, effects, upgrade or write");
    }

    /// <summary>What a placed thing does when used, on its template; and what Kiln does on the server.</summary>
    private static void ApplyInteract(Placed p, InteractBlock i, string path)
    {
        var ctx = p.Item.Ctx;
        var low = p.Item.Low;
        CheckInteract(ctx, i, path);
        var json = new JsonObject();
        if (i.Verb is { } verb)
        {
            p.Fields["InteractionOfferRuntime.defaultVerbId"] = verb.Id;
            json["verb"] = verb.Key;
        }
        if (i.Prompt is { } prompt)
        {
            p.Fields["InteractionOfferRuntime.defaultVerbId"] = BlockIds.Fnv(Text(p, "verb", prompt));
            json["prompt"] = prompt;
        }
        if (i.Plays is { } plays)
        {
            p.Fields["InteractionOfferRuntime.defaultSequence"] = plays.Id;
            json["plays"] = plays.Sequence.ToString();
        }
        else if (i.Upgrade != null || i.Write != null)
        {
            // the hand on it: an upgrade's or a text's use opens nothing of the game's (a station's menu would open over the toast or the window)
            p.Fields["InteractionOfferRuntime.defaultSequence"] = InteractPlay.Toggle.Id;
        }
        if (i.Toggle is { } t)
        {
            Components(p, "InteractionToggle", "ServerToggleState");
            var words = new JsonObject();
            void Word(string field, string slot, InteractVerb? verb, string? text)
            {
                if (text != null) words[slot] = text;
                else if (verb != null) words[slot] = verb.Key;
                else return;
                p.Fields[$"InteractionToggle.{field}"] = (text != null ? Text(p, slot, text) : verb!.Reference is { } r ? Guid.Parse(r) : BlockIds.WithFnv(verb.Id)).ToString();
            }
            Word("offToOnVerb", "on", t.On, t.OnPrompt);
            Word("onToOffVerb", "off", t.Off, t.OffPrompt);
            if (t.StartsOn) p.Fields["ServerToggleState.state"] = true;
            // a toggle with no sequence of its own: the hand on it, as a door's
            if (i.Plays == null) p.Fields["InteractionOfferRuntime.defaultSequence"] = InteractPlay.Toggle.Id;
            words["startsOn"] = t.StartsOn;
            json["toggle"] = words;
        }
        Guid? effects = null, refused = null;
        PlayerStateId[]? when = null, unless = null;
        if (i.Requires is { } r)
        {
            var req = new JsonObject();
            if (r.Item != null || r.Time != null)
            {
                // the lock alone: the game has no ClientInteractionLock any more, and a clone that names a component the game lacks is not made
                Components(p, "InteractionLock");
                const string L = "InteractionLock";
                if (r.Item is { } item)
                {
                    var name = ctx.ItemName(item, $"{path}requires.item");
                    p.Fields[$"{L}.requiredItemAmount"] = r.Count;
                    p.Fields[$"{L}.lockMask"] = r.Uses ? new JsonArray(JsonValue.Create("Consume")) : new JsonArray();
                    req["item"] = name;
                    req["count"] = r.Count;
                    req["uses"] = r.Uses;
                    // the lock compares the item's id; the id of a game item is known when the game's items are
                    var template = p.Template;
                    var block = ctx.Block;
                    var mod = ctx.Mod;
                    low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
                    {
                        if (Content.Items.Get(name) is not { } entry)
                        {
                            problem($"block {block}, {path}requires.item: {RunningGame.NoNamed("item", name)}");
                            return;
                        }
                        BlockRuntime.AddRules(mod, "templates", template, new JsonObject { [$"{L}.requiredItem"] = entry.Id });
                    }));
                }
                if (r.Time is { } time)
                {
                    p.Fields[$"{L}.enableDaytimeLock"] = true;
                    // the game's lock names the time it is locked in
                    p.Fields[$"{L}.daytimeLock.lockedTime"] = time == DayPart.Day ? "Nighttime" : "Daytime";
                    req["time"] = time == DayPart.Day ? "day" : "night";
                }
            }
            when = r.When is { Count: > 0 } ? r.When.Select((s, n) => PlayerTriggers.Resolve(ctx, s, $"{path}requires.when[{n}]")).ToArray() : null;
            unless = r.Unless is { Count: > 0 } ? r.Unless.Select((s, n) => PlayerTriggers.Resolve(ctx, s, $"{path}requires.unless[{n}]")).ToArray() : null;
            if (when != null) req["when"] = new JsonArray(when.Select(s => (JsonNode?)JsonValue.Create(PlayerStates.NameOf(s) is { Length: > 0 } n ? n : $"0x{(ushort)s:x4}")).ToArray());
            if (unless != null) req["unless"] = new JsonArray(unless.Select(s => (JsonNode?)JsonValue.Create(PlayerStates.NameOf(s) is { Length: > 0 } n ? n : $"0x{(ushort)s:x4}")).ToArray());
            if (r.If != null) req["if"] = "code";
            json["requires"] = req;
        }
        var key = $"{p.Item.Key}.interact";
        if (i.Effects is { Count: > 0 })
        {
            var (program, blob, _, listing) = EffectEmitter.SelfProgram(ctx, $"{key}.effects", i.Effects, $"{path}effects");
            low.Program(program, $"{key}.effects", blob, listing);
            effects = program;
        }
        if (i.OnRefused is { Count: > 0 })
        {
            var (program, blob, _, listing) = EffectEmitter.SelfProgram(ctx, $"{key}.refused", i.OnRefused, $"{path}onRefused");
            low.Program(program, $"{key}.refused", blob, listing);
            refused = program;
        }
        UpgradeStations.Station? upgrade = null;
        if (i.Upgrade is { } up)
        {
            upgrade = UpgradeStations.StationOf(up, ctx.Mod.Id, ctx.Block, i.Prompt ?? "Rarity upgrade", ModContext.CurrentMod);
            json["upgrade"] = new JsonObject { ["rule"] = upgrade.Rule, ["target"] = up.Target == UpgradeTarget.Choose ? "choose" : "held", ["range"] = up.Range };
            // the rule is a block too, maybe of another mod or of a data file compiled later: looked up once the mods' pass is over
            var (rule, block, mod) = (upgrade.Rule, ctx.Block, ctx.Mod);
            low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
            {
                if (ItemUpgrades.Find(rule, null) == null)
                    problem($"block {block}, {path}upgrade.rule: no loaded mod defines the rarity upgrade \"{rule}\" (rarityUpgrades)");
            }));
        }
        if (i.Write != null) json["write"] = i.Write;
        low.Json["interact"] = json;
        if (effects != null || refused != null || when != null || unless != null || i.Requires?.If != null || upgrade != null || i.Write != null)
        {
            var guid = p.Guid;
            var entry = new InteractRuntime.Entry(ctx.Mod.Id, ctx.Block, effects, refused, when, unless, i.Requires?.If, upgrade, i.Write);
            low.AfterCommit(() => InteractRuntime.Add(ctx.Mod, guid, entry));
        }
        // a look with no interaction of its own says what the player plays, or there is nothing to start
        if (i.Plays == null && i.Toggle == null && i.Upgrade == null && i.Write == null)
        {
            var (template, block, mod) = (p.Template, ctx.Block, ctx.Mod);
            low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
            {
                long sequence;
                try { sequence = Content.Templates.Get(template)?.Get("InteractionOfferRuntime.defaultSequence").Integer ?? -1; }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or ArgumentException) { sequence = 0; }
                if (sequence == 0)
                    problem($"block {block}, {path.TrimEnd('.')}: {template} starts from a look with no interaction of its own: say what the player plays (plays), or start from a game item that has one");
            }));
        }
        if (i.Toggle != null || i.Verb != null || i.Prompt != null || i.Plays != null || i.Upgrade != null || i.Write != null || i.Requires is { Item: not null } or { Time: not null })
            Components(p, "InteractionOfferRuntime", "ClientInteractionOffer", "CheckPlayerInRange");
    }

    private const string OfferDistanceField = "CheckPlayerInRange.distanceInMeter";
    private const int GameOfferDistance = 32;       // what the game's chests, doors and stations have

    /// <summary>A placed template's own <see cref="OfferDistanceField"/>, below every rule; null: no such template or component. Tests replace it.</summary>
    internal static Func<string, long?> PlacedOfferDistance = static template =>
    {
        try { return Content.Templates.Get(template)?.Original(OfferDistanceField).Integer; }
        catch (KeyNotFoundException) { return null; }
    };

    // A look with no interaction of its own (a banner, a vase) has no CheckPlayerInRange, and an added one starts at 0: the game then offers it only
    // to a player in the same metre, and with four or more players to nobody (docs/re/gameplay.md, "Who sets PlayerInRange"). The game never has
    // 0 there, so a 0 is one Kiln added: here, or on the block this one looks like. Any other distance is the look's own and stays.
    private static void OfferDistance(BlockContext ctx, Lowered low, Placed p, PropBlock b)
    {
        if (b.TweakPlaced.ContainsKey(OfferDistanceField)) return;
        if (!p.Add.Contains("CheckPlayerInRange") && p.Starter.StartsWith("item:", StringComparison.Ordinal)) return;
        var (template, mod) = (p.Template, ctx.Mod);
        low.AfterCommit(() => BlockRuntime.AddReady(mod, _ =>
        {
            if (PlacedOfferDistance(template) == 0)
                BlockRuntime.AddRules(mod, "templates", template, new JsonObject { [OfferDistanceField] = GameOfferDistance });
        }));
    }
}
