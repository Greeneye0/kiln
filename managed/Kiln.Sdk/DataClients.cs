// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln.Sdk;

/// <summary>
/// What a mod's data files ask of players' games (<c>clients</c> in kiln.mod.json), as Kiln.Blocks and the services check it when the mod
/// loads: <c>mod</c> when a player's game needs the mod's own files, <c>kiln</c> when Kiln clients need definitions the server sends, and
/// null when the files ask no more than <c>none</c>. What blocks in code ask comes from Kiln.Analyzers; the build takes the higher of the two.
/// Kiln.Analyzers.Tests (DataClientsTests) keeps the sections and fields here in step with Kiln.Blocks' block types.
/// </summary>
internal static class DataClients
{
    public const string None = "none", Kiln = "kiln", Mod = "mod";

    /// <summary>What a block of each section of blocks/*.json asks on its own: its type's [BlockClients], else kiln (a new item, spell,
    /// status or part: Kiln clients get the definition from the server). A field can ask for more (<see cref="ModFields"/>).</summary>
    public static readonly IReadOnlyDictionary<string, string> Sections = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["statuses"] = Kiln, ["spells"] = Kiln, ["weapons"] = Kiln, ["perks"] = Kiln,
        ["items"] = Kiln, ["wands"] = Kiln, ["armor"] = Kiln, ["stations"] = Kiln, ["cosmetics"] = Kiln, ["wornLooks"] = Kiln, ["looks"] = Kiln,
        ["weaponStats"] = Kiln, ["armorStats"] = Kiln, ["weaponClasses"] = Kiln, ["armorSlots"] = Kiln, ["armorSets"] = Kiln, ["onHits"] = Kiln,
        ["props"] = Kiln, ["placements"] = Kiln, ["comforts"] = Kiln, ["processing"] = Kiln, ["menus"] = Kiln,
        ["containers"] = Kiln, ["doors"] = Kiln, ["beds"] = Kiln, ["seats"] = Kiln, ["interactions"] = Kiln, ["hair"] = Kiln, ["beards"] = Kiln, ["bodyParts"] = Kiln, ["bodyPlaces"] = Kiln, ["boneSets"] = Mod, ["boneClips"] = Mod,
        ["recipes"] = Kiln,
        // nothing a player's game has to know, unless a field says so (an ability that places something, an NPC attack of its own: kiln)
        ["effects"] = None, ["abilities"] = None, ["triggers"] = None, ["screenEffects"] = None,
        ["materialTweaks"] = None, ["strengths"] = None, ["surfaces"] = None, ["lootTables"] = None,
        ["creatures"] = None, ["bodies"] = None, ["animations"] = None, ["npcMotions"] = None, ["ais"] = None, ["behaviours"] = None, ["attacks"] = None, ["rules"] = None,
        // affix kinds and pools: Kiln's own on the server; the rolls reach Kiln clients as item data, and vanilla clients need nothing
        ["affixes"] = None, ["affixPools"] = None,
        // a villager's day plan: only the server chooses tasks
        ["routines"] = None,
        // a pet: Kiln's records and protection on the server; a pet on a game creature is that creature to every player (a creature block of the mod's own says more)
        ["pets"] = None,
        // a taming: Kiln.Taming's attempts on the server (the game's own taming is the game's); asks nothing of players' games
        ["tamings"] = None,
        // rarity at creation and rarity upgrades: the server's rules (kiln.items); the rarity they give is the game's own item state
        ["rarityRolls"] = None, ["rarityUpgrades"] = None,
        // the game's own furniture made useful: the server puts the prompt and the place on each piece, as the game does for its own
        ["gameFurniture"] = None,
        // a mod's named character colours and presets: Kiln's look layer on the server; a Kiln client draws a mod colour from the colour
        // sent with the look, and players without Kiln see each one's vanilla base
        ["characterColors"] = None, ["characterPresets"] = None,
        // built by every player's game from the mod's own files (a region's shape is made on each player's PC)
        ["bodyRegions"] = Mod, ["vfx"] = Mod, ["windows"] = Mod, ["hudLines"] = Mod, ["keyBindings"] = Mod, ["sounds"] = Mod, ["materials"] = Mod, ["talents"] = Mod, ["talentTrees"] = Mod, ["buildingMaterialPools"] = Mod, ["buildingMaterials"] = Mod, ["blueprints"] = Mod, ["scaledShapes"] = Mod, ["npcs"] = Mod, ["terrainMaterials"] = Mod,
        ["buildingTools"] = Mod, ["terrainBrushes"] = Mod, ["toolMaterialPools"] = Mod,
        // the game's own journal and NPC menu, built from the mod's files at start
        ["quests"] = Mod, ["dialogues"] = Mod, ["guides"] = Mod,
        // the game's knowledge table (a tracked item or recipe), built from the mod's files at start
        ["knowledge"] = Mod,
    };

    /// <summary>The fields whose value can name the mod's own file, cue, VFX or key ([ClientsModWhen], and what the compilers check):
    /// a VFX of a mod (<c>vfx</c>, <c>light</c>; a game VFX asks kiln), a cue that is not a GUID, a status's or a perk's PNG icon, a model's GUID or glTF file, a
    /// model with moving parts (<c>animated</c>: its model and graph), an NPC body's model and an animation's clips, an ability's key.</summary>
    public static readonly IReadOnlyCollection<string> ModFields = ["vfx", "light", "sound", "icon", "model", "female", "graph", "clips", "key"];

    /// <summary>The fields that hold an item's look (a VisualBlock or a WornLook, or an armor set's slot that takes either), and the sections whose blocks are one. A
    /// PNG <c>icon</c> there asks nothing: a player's game without the file draws the icon the item has without it. A PNG icon anywhere else (a status, a perk)
    /// asks mod.</summary>
    public static readonly IReadOnlyCollection<string> LookFields = ["visual", "look", "head", "chest", "arms", "legs", "feet", "cloak"], LookSections = ["looks", "wornLooks"];

    public static string? Max(string? a, string? b) => Rank(a) >= Rank(b) ? a : b;

    private static int Rank(string? level) => level switch { None => 0, Kiln => 1, Mod => 2, _ => -1 };

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The mod folder's data files: blocks/*.json, skills/*.json, quests/*.json (and quests/generated), content/*.json, assets/assets.json,
    /// assets/cook.json and assets/player-states.json. A file that does not parse is skipped (kiln lint and the loader say why).</summary>
    public static string? OfFolder(string dir, Action<string>? log = null)
    {
        string? level = null;
        foreach (var (sub, of) in new (string, Func<JsonElement, string?>)[] { ("blocks", OfBlocks), ("skills", OfSkills), ("quests", OfQuests), ("quests/generated", OfQuests), ("content", OfContent) })
        {
            var d = Path.Combine(dir, sub);
            if (!Directory.Exists(d)) continue;
            foreach (var file in Directory.GetFiles(d, "*.json").OrderBy(f => f, StringComparer.Ordinal))
                if ((level = Max(level, Read(file, of, log))) == Mod) return Mod;
        }
        level = Max(level, Read(Path.Combine(dir, "assets", "assets.json"), OfAssets, log));
        level = Max(level, Read(Path.Combine(dir, "assets", "cook.json"), OfCook, log));
        return Max(level, Read(Path.Combine(dir, "assets", "player-states.json"), OfPlayerStates, log));
    }

    /// <summary>Whether an item of the folder's data files (blocks/*.json, content/*.json) has a PNG icon. For a folder that asks no more than kiln: every PNG
    /// icon left in its blocks is an item's, any other asks mod.</summary>
    public static bool ItemPng(string dir)
    {
        static bool Png(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => Text(e, "icon").EndsWith(".png", StringComparison.OrdinalIgnoreCase) || e.EnumerateObject().Any(p => Png(p.Value)),
            JsonValueKind.Array => e.EnumerateArray().Any(Png),
            _ => false,
        };
        static bool Added(JsonElement root) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object
            && items.TryGetProperty("add", out var add) && Png(add);
        bool Any(string folder, Func<JsonElement, bool> has) => Directory.Exists(Path.Combine(dir, folder))
            && Directory.EnumerateFiles(Path.Combine(dir, folder), "*.json").Any(f => Read(f, root => has(root) ? Kiln : null, null) != null);
        return Any("blocks", Png) || Any("content", Added);
    }

    private static string? Read(string file, Func<JsonElement, string?> of, Action<string>? log)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), Options);
            return of(doc.RootElement);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            log?.Invoke($"cannot read {file}: {e.Message}");
            return null;
        }
    }

    /// <summary>One blocks/*.json document: { "section": { "name": { block } } }.</summary>
    public static string? OfBlocks(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? level = null;
        foreach (var section in root.EnumerateObject())
        {
            if (section.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var block in section.Value.EnumerateObject())
                if ((level = Max(level, OfBlock(section.Name, block.Value))) == Mod) return Mod;
        }
        return level;
    }

    /// <summary>One block of a section.</summary>
    public static string? OfBlock(string section, JsonElement b)
    {
        string? level = Sections.TryGetValue(section, out var own) && own != None ? own : null;
        if (level == Mod) return Mod;
        if (b.ValueKind != JsonValueKind.Object) return level;
        switch (section)
        {
            case "abilities":
                if (Text(b, "key").Length > 0) return Mod;
                // an item to use it from is a new item; a delivery other than effects on the caster places new data, as a cast motion does
                if (b.TryGetProperty("item", out _)) level = Max(level, Kiln);
                if (b.TryGetProperty("delivery", out var d) && !PlainSelf(d)) level = Max(level, Kiln);
                if (b.TryGetProperty("cast", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("animation", out _)) level = Max(level, Kiln);
                break;
            case "bodies" when Text(b, "model").Length > 0:
                return Mod;
            case "animations" when Text(b, "clips").Length > 0:
                return Mod;
            case "attacks" when !b.TryGetProperty("sequence", out _):
                level = Max(level, Kiln);  // an attack of its own is a new sequence
                break;
        }
        return Max(level, Fields(b, section, null));
    }

    // effects on the caster alone, with no VFX and no tweak: the game's generic impact runs them
    private static bool PlainSelf(JsonElement d) =>
        d.ValueKind == JsonValueKind.Object && Text(d, "type") == "self" && !d.TryGetProperty("vfx", out _)
        && !(d.TryGetProperty("tweak", out var t) && t.ValueKind == JsonValueKind.Object && t.EnumerateObject().Any());

    private static string? Fields(JsonElement e, string section, string? parent)
    {
        string? level = null;
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in e.EnumerateArray())
                if ((level = Max(level, Fields(x, section, parent))) == Mod) return Mod;
            return level;
        }
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
        {
            var text = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : "";
            switch (p.Name)
            {
                case "vfx" or "light":
                    var name = p.Value.ValueKind == JsonValueKind.Object ? Text(p.Value, "name") : text;
                    if (name.Length == 0) break;
                    if (!name.StartsWith("game:", StringComparison.Ordinal) && !Guid.TryParse(name, out _)) return Mod;
                    level = Max(level, Kiln);  // new data that names a game VFX reaches players' games from the server
                    continue;
                case "sound" when text.Length > 0 && !Guid.TryParse(text, out _):
                case "icon" when text.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !(parent == null ? LookSections.Contains(section) : LookFields.Contains(parent)):
                case "model" or "female" when Guid.TryParse(text, out _) || Gltf(text):
                case "model" when parent == "body" && text.Length > 0:
                case "clips" when parent == "animation" && text.Length > 0:
                case "animated" when p.Value.ValueKind == JsonValueKind.Object && (Text(p.Value, "model").Length > 0 || Text(p.Value, "graph").Length > 0):
                    return Mod;
                // a crafting prop has its place in a table every game merges from the mods' files at its start
                case "provides" when parent == null && p.Value.ValueKind == JsonValueKind.True && section is "props" or "stations" or "containers" or "doors" or "beds" or "seats":
                    return Mod;
                case "attacks" when section is "creatures" or "behaviours" && p.Value.ValueKind == JsonValueKind.Array:
                    if (p.Value.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.Object && !a.TryGetProperty("sequence", out _))) level = Max(level, Kiln);
                    break;
            }
            if ((p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) && (level = Max(level, Fields(p.Value, section, p.Name))) == Mod) return Mod;
        }
        return level;
    }

    /// <summary>skills/*.json: a node in the game's tree or a tree of the mod's, which every player's game builds from the mod's files.</summary>
    public static string? OfSkills(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var game = root.TryGetProperty("gameTree", out var g) ? g.ValueKind == JsonValueKind.Object && g.TryGetProperty("nodes", out var n) ? n : g : default;
        if (game.ValueKind == JsonValueKind.Array && game.GetArrayLength() > 0) return Mod;
        return root.TryGetProperty("trees", out var t) && t.ValueKind == JsonValueKind.Array && t.GetArrayLength() > 0 ? Mod : null;
    }

    /// <summary>quests/*.json: a quest in the game's journal (the default), a dialogue in the game's NPC menu, an NPC clone or a voice of the
    /// mod's: a client builds them at start from the mod's files. Quests that only talk in chat, and dialogues with "native": false, ask nothing.</summary>
    public static string? OfQuests(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var q in Entries(root, "quests"))
            if (Text(q, "journal") != "chat") return Mod;
        if (Entries(root, "guides").Any()) return Mod;
        foreach (var n in Entries(root, "npcs"))
            if (n.TryGetProperty("clone", out var c) && c.ValueKind != JsonValueKind.False) return Mod;
        foreach (var d in Entries(root, "dialogues"))
        {
            if (!(d.TryGetProperty("native", out var nat) && nat.ValueKind == JsonValueKind.False)) return Mod;
            foreach (var node in Entries(d, "nodes"))
                if (Text(node, "voice") is { Length: > 0 } v && !Guid.TryParse(v, out _)) return Mod;
        }
        return null;
    }

    /// <summary>content/*.json: a new item, recipe, template, sequence, perk or status (kiln). An item's PNG icon asks nothing more: a game without the file
    /// draws the base item's.</summary>
    public static string? OfContent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        string? level = null;
        foreach (var ns in new[] { "items", "recipes", "templates", "sequences", "perks", "buffs" })
        {
            if (!root.TryGetProperty(ns, out var s) || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("add", out var add) || add.ValueKind != JsonValueKind.Array) continue;
            if (add.GetArrayLength() > 0) level = Kiln;
        }
        return level;
    }

    /// <summary>assets/assets.json: an icon, a texture, a model or a material, which only a player's game draws and the server never sends.</summary>
    public static string? OfAssets(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("entries", out var es) || es.ValueKind != JsonValueKind.Array) return null;
        foreach (var e in es.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var kind = Text(e, "kind");
            var type = Text(e, "type");
            if (kind is "icon" or "texture" || kind == "resource" && (type.Contains("RenderModel") || type.Contains("UiTexture") || type.Contains("RenderMaterial"))) return Mod;
        }
        return null;
    }

    /// <summary>assets/cook.json: a cooked model, sound or voice-over (the Impact cook makes programs, which the server sends).</summary>
    public static string? OfCook(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "tool") == "impact" || !root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) return null;
        foreach (var s in steps.EnumerateArray())
            if (s.ValueKind == JsonValueKind.Object && Text(s, "op") is "model" or "worn" or "sound" or "cue" or "voiceover") return Mod;
        return null;
    }

    /// <summary>assets/player-states.json: states in the player's animation graph, which every player's game builds at start from the mod's file.</summary>
    public static string? OfPlayerStates(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("states", out var s) && s.ValueKind == JsonValueKind.Object && s.EnumerateObject().Any() ? Mod : null;

    private static IEnumerable<JsonElement> Entries(JsonElement e, string name) =>
        e.TryGetProperty(name, out var s) ? s.ValueKind switch
        {
            JsonValueKind.Object => s.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Object),
            JsonValueKind.Array => s.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object),
            _ => [],
        } : [];

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool Gltf(string s) => s.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase);
}
