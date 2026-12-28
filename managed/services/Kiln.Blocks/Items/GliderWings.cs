// SPDX-License-Identifier: MIT
// A glider's wing from its look. The game shows no held model for a glider: while a player glides it spawns the template in the item's
// equipment.placedEntity, a skinned model with the graph that poses it. So a look with moving parts (VisualBlock.Animated) or an effect (VisualBlock.Vfx) gets
// a copy of the starter's wing, <mod>.<item>.wing, and the item points at it; a look like another glider (VisualBlock.Like) points at that glider's wing. A
// block that says none of these compiles as before. GliderWing.Set and VisualOverride.Show(VisualSlot.Glider, item) follow the item's placedEntity, so they
// work with these wings too. docs/kiln/modding/item-blocks.md, "A glider's wing".
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Which wing a glider block shows, for a block that looks like it: a template of a mod's, else the wing of a game glider.</summary>
internal sealed record WingOf(Guid Template, string? GameItem);

/// <summary>A game glider's wing, as content ready reads it.</summary>
internal sealed record WingRow(bool Glider, Guid Template, Guid Model, Guid Graph);

internal static partial class Compiler
{
    private const string WingField = "equipment.placedEntity", WingModel = "ModelResource.model", WingGraph = "AnimationGraphResourceComponent2.animationGraph";
    private const string OwnWing = "a glider's wing is a skinned model that the glider's animation graph poses: name one in animated.model " +
                                   "(docs/kiln/modding/item-blocks.md, \"A glider's wing\")";

    /// <summary>The wing of a glider block's look. Returns what a block that looks like this one shows.</summary>
    private static WingOf ApplyWing(Draft d, ItemBlock b) =>
        ApplyWing(d, b.Visual is { } part ? d.Ctx.Part(part, "visual") : null, PartOwner(b.Visual?.Name, d.Ctx.Mod.Id), b.Tweak, "visual");

    /// <summary>The same for any block whose item opens a wing: <paramref name="look"/> is its look (null: the starter's), read from
    /// <paramref name="path"/>, and <paramref name="owner"/> the mod that wrote it.</summary>
    private static WingOf ApplyWing(Draft d, VisualBlock? look, string owner, FieldValues tweak, string path)
    {
        var ctx = d.Ctx;
        var starter = new WingOf(Guid.Empty, d.Starter);
        // the block's own tweak goes over its look, as everywhere
        var tweaked = tweak.Json.FirstOrDefault(x => x.Key == WingField).Value;
        var after = tweaked is JsonValue tv && tv.TryGetValue<string>(out var text) && Guid.TryParse(text, out var own) ? new WingOf(own, null) : null;
        if (look is not { } v) return after ?? starter;
        if (v.Animated == null && v.Model != null && tweaked == null)
            ctx.Warn($"{path}.model", (Guid.TryParse(v.Model, out _) ? "this model does not become the wing: it shows where the item lies on the ground. " : "this does not change the wing: for another glider's wing say like. ") + OwnWing);
        var like = v.Like is { } l && v.Animated == null ? LikedWing(ctx, l, $"{path}.like") : null;
        if (v.Animated == null && v.Vfx == null)
        {
            if (like == null || like.GameItem == d.Starter) return after ?? starter;
            if (like.GameItem == null) d.Refs[WingField] = like.Template.ToString();
            else GameWing(d, like.GameItem, template: null, tweaked != null, path);
            return after ?? like;
        }

        var mod = ctx.Mod;
        var name = $"{d.Game}.wing";
        var guid = BlockIds.Derive(mod.Id, "template", $"{d.Key}.wing");
        // "item:": the template that item places
        var from = like is { GameItem: null } ? like.Template.ToString() : "item:" + d.Starter;
        if (like?.GameItem is { } source && GameGliders.Known(source))
        {
            // A model and graph alone would leave the starter's GliderTier (streaks) and sound.
            // Only clone known wings here. Other items still need GameWing's live equipment check.
            from = "item:" + source;
            d.Low.Json["wingLike"] = source;
            like = null;  // no late patch on top of this copy
        }
        var fields = new JsonObject();
        var add = new List<string>();
        var json = new JsonObject { ["template"] = name, ["guid"] = guid.ToString(), ["base"] = from };
        if (v.Animated is { } a)
        {
            var (model, graph, _, _) = AnimatedParts(ctx, a, $"{path}.animated", twoHands: false, owner, graphNeeded: false);
            ctx.Need(ClientsLevel.Mod, $"{path}.animated", "a model of the mod's own has to be on every player's game: nothing can send it");
            var ownGraph = graph != Guid.Empty;
            // Not cooked on this machine (a dedicated server never has the model): the template is there all the same, with the starter's wing.
            var cooked = Served(model, ModelType) && (!ownGraph || Served(graph, GraphType));
            if (cooked)
            {
                fields[WingModel] = model.ToString();
                if (ownGraph) fields[WingGraph] = graph.ToString();
            }
            json["model"] = model.ToString();
            if (ownGraph) json["graph"] = graph.ToString();
            json["cooked"] = cooked;
            // as a held model's (AnimatedHeld.cs): each machine keeps the pair it cooked, a server's must not go over a player's
            json["machineLocal"] = new JsonArray(MachineLocalPaths.Select(f => (JsonNode)new JsonObject { ["template"] = guid.ToString(), ["field"] = f }).ToArray());
            var block = ctx.Block;
            d.Low.AfterCommit(() =>
            {
                foreach (var field in MachineLocalPaths) ContentSync.MarkMachineLocal("templates", guid, field);
                if (cooked) BlockRuntime.AddReady(mod, _ => CheckWingSkeleton(mod, $"{block}, {path}", name, model, a.Model!, graph));
            });
        }
        if (v.Vfx is { } vfx)
        {
            add.AddRange(["VfxComponent", "VfxComponentResource"]);
            fields["VfxComponent.attachmentOffset.orientationOffset.w"] = 1;
            var (effect, more) = HeldEffect(ctx, QualifyVfx(vfx, owner, mod.Id), $"{path}.vfx", name, Slot.Root);
            Merge(fields, effect);
            if (more != null) add.AddRange(more);
            json["vfx"] = vfx.Name;
        }
        d.Low.Clone("templates", guid, name, from, fields, addComponents: add.Count == 0 ? null : add);
        d.Refs[WingField] = guid.ToString();
        d.Low.Json["wing"] = json;
        if (like?.GameItem is { } game && game != d.Starter) GameWing(d, game, name, tweaked != null, path);
        return after ?? new WingOf(guid, null);
    }

    // The wing of the glider a look names. Null, with a warning, for a block that is no glider; what a game item is, only the running game knows (GameWing).
    private static WingOf? LikedWing(BlockContext ctx, ItemRef like, string path)
    {
        if (ctx.Find(like.Value, path) is not { } h) return new WingOf(Guid.Empty, like.Value);
        if (h.Wing is { } wing) return wing;
        ctx.Warn(path, NoGlider(like.Value));
        return null;
    }

    private static string NoGlider(string name) => $"\"{name}\" is no glider: the item takes its look on the ground and its icon, and the wing stays the starter's";

    // A look like a game glider, once the game's items are there: the item points at that glider's wing, or its own copy (template) takes that wing's model and graph.
    private static void GameWing(Draft d, string item, string? template, bool tweaked, string path)
    {
        var (mod, block, game) = (d.Ctx.Mod, d.Ctx.Block, d.Game);
        d.Low.Json["wingLike"] = item;
        d.Low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
        {
            WingRow? row;
            try { row = ReadWing(item); }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                problem($"block {block}, {path}.like: the game's data could not be read: {e.Message}");
                return;
            }
            if (row == null) problem($"block {block}, {path}.like: {RunningGame.NoNamed("item", item)}");
            else if (!row.Glider || row.Template == Guid.Empty) WarnWing(mod, $"{block}, {path}.like: {NoGlider(item)}");
            else if (template != null)
            {
                if (row.Model != Guid.Empty && row.Graph != Guid.Empty)
                    BlockRuntime.AddRules(mod, "templates", template, new JsonObject { [WingModel] = row.Model.ToString(), [WingGraph] = row.Graph.ToString() });
            }
            else if (!tweaked) BlockRuntime.AddRules(mod, "itemdata", game, new JsonObject { [WingField] = row.Template.ToString() });
        }));
    }

    // The game poses a model only when its skeleton is the graph's (docs/kiln/modding/models.md): on another one the wing would stand still or not show.
    private static void CheckWingSkeleton(ModBlocks mod, string look, string template, Guid model, string written, Guid graph)
    {
        if (!FurnitureMotion.Draws()) return;   // a dedicated server draws no wing
        try
        {
            if (graph == Guid.Empty) graph = WingGraphOf(template);
            if (graph == Guid.Empty || WingSkeleton(graph, GraphType) is not { } wants || WingSkeleton(model, ModelType) is not { } has || wants == has) return;
            WarnWing(mod, $"{look}.animated.model: \"{written}\" " + (has == Guid.Empty ? "has no skeleton" : $"is made on the skeleton {has}") +
                          $", and the wing's animation graph moves the skeleton {wants}: the game would not pose it. Give its model step in assets/cook.json " +
                          $"\"skeleton\": \"@wing\", with the input \"wing\": {{ \"type\": \"keen::ModelHierarchyResource\", \"guid\": \"{wants}\" }}, or give animated a graph made for the model's own skeleton");
        }
        catch (Exception e) when (e is KeyNotFoundException or ArgumentException or InvalidOperationException or NotSupportedException or InvalidDataException or InvalidCastException)
        {
            // only a check: what can't be read here is not wrong
            BlocksBridge.Log(LogLevel.Info, $"blocks: {mod.Id}: {look}: the skeleton of its wing could not be compared ({e.Message})");
        }
    }

    private static void WarnWing(ModBlocks mod, string text)
    {
        lock (mod.Warnings)
        {
            if (mod.Warnings.Contains(text)) return;
            mod.Warnings.Add(text);
        }
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
    }

    // ---- the game's data, when content is ready. Tests set these. ----

    /// <summary>A game item's wing. Null: there is no such item.</summary>
    internal static Func<string, WingRow?> ReadWing = item =>
    {
        if (Content.ItemData.Get(item) is not { } i) return null;
        if (i.Get("equipment.slot").Name != "Glider") return new(false, Guid.Empty, Guid.Empty, Guid.Empty);
        var template = i.Get(WingField).Guid;
        var t = template == Guid.Empty ? null : Content.Templates.Get(template.ToString());
        return new(true, template, Leaf(t, WingModel), Leaf(t, WingGraph));
    };

    /// <summary>The animation graph a template has now, or the empty GUID.</summary>
    internal static Func<string, Guid> WingGraphOf = template => Leaf(Content.Templates.Get(template), WingGraph);

    /// <summary>The skeleton of a model or a graph (the empty GUID: a model without one). Null: it can't be read here.</summary>
    internal static Func<Guid, string, Guid?> WingSkeleton = (guid, type) =>
        ReflectedResources.Available && ReflectedResources.Get(guid, type) is { } r && r["hierarchy"] is Guid skeleton ? skeleton : null;

    private static Guid Leaf(GameDataEntry? t, string field)
    {
        try { return t?.Get(field).Guid ?? Guid.Empty; }
        catch (KeyNotFoundException) { return Guid.Empty; }
    }
}
