// SPDX-License-Identifier: MIT
// Custom humanoid body parts on the existing 102-joint player rig (0.2.0-dev.33.18, experimental KILNX037, char-3-parts):
// BodyPartBlock compiles a WornLook into a keen::ItemInfo for any of the 15 BodyPartSlot slots (Head, Hair, EyeBrow, Beard,
// Neck, Collar, Chest, Waist, Crotch, UpperArms, LowerArms, Hands, UpperLegs, LowerLegs, Feet) and registers it with
// CharacterCatalog so mods, UIs and server character profiles can list and resolve it by name or block key.
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A custom humanoid body part on the existing player rig: a <see cref="WornLook"/> for one of the 15
/// <see cref="BodyPartSlot"/> slots (for example <see cref="BodyPartSlot.Head"/>, <see cref="BodyPartSlot.EyeBrow"/>,
/// <see cref="BodyPartSlot.Chest"/> or <see cref="BodyPartSlot.Hands"/>). Reuse a game item's model
/// (<see cref="WornLook.Like"/> or <see cref="WornLook.Model"/> = <c>"item:&lt;name&gt;"</c>) or ship a glTF/GLB mesh
/// weighted to the player skeleton (<c>kiln skeleton player</c>, cooked with <c>kiln cook</c>, or attached rigidly to a
/// bone with <see cref="WornLook.Attach"/>; needs <c>clients: mod</c>). Assign to a character through
/// <see cref="Appearance.Set"/> (<see cref="CharacterLook.WithPart"/>), <see cref="BodyParts.Wear(EntityId, BlockHandle)"/>,
/// or <see cref="Visuals.Set(EntityId, VisualOverride)"/>. Registered automatically in <see cref="CharacterCatalog"/>.
/// Since 0.2.0-dev.33.18 (experimental).
/// <para>With <see cref="Place"/> instead of <see cref="Part"/> it goes in a place of a mod's (<see cref="BodyPlaceBlock"/>)
/// and adds to the character instead of replacing one of the game's parts: <see cref="BodyPlaces.Set(EntityId, BodyPlaceRef,
/// LookItemRef, PartColors)"/> puts it there, and it is listed there (<see cref="BodyPlaces.PartsFor"/>), not in
/// <see cref="CharacterCatalog"/>. Since 0.2.0-dev.33.34; not yet seen in a real game.</para></summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record BodyPartBlock : IBlock, ITweakable
{
    /// <summary>The body part's display name, as players read it in <see cref="CharacterCatalog"/> and on its item. Required.</summary>
    public required string Name { get; init; }

    /// <summary>What the item says about the body part. Null: none.</summary>
    public string? Description { get; init; }

    private readonly BodyPartSlot? _part;

    /// <summary>Which of the game's 15 humanoid body slots this part occupies, replacing the game's part there. A part says
    /// this or <see cref="Place"/>, never both (before 0.2.0-dev.33.34 every part said it).</summary>
    [JsonConverter(typeof(NamedEnumConverter<BodyPartSlot>))]
    public BodyPartSlot Part
    {
        get => _part ?? default;
        init => _part = value;
    }

    /// <summary><see cref="Part"/> as written: null for a part that names none.</summary>
    internal BodyPartSlot? PartSet => _part;

    /// <summary>The place of a mod's this part goes in (<see cref="BodyPlaceBlock"/>): the block's name for a place of this
    /// mod, <c>mod-id:name</c> for another mod's. A part says this or <see cref="Part"/>. Since 0.2.0-dev.33.34
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public BodyPlaceRef? Place { get; init; }

    /// <summary>A part in a place: not drawn while what the character wears hides any of these body parts (a chest piece that
    /// covers the waist hides what is there). What the part's own look hides doesn't count, what the character's other parts
    /// hide does. Null: never for that. Since 0.2.0-dev.33.34 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(NamedEnumListConverter<BodyPart>))]
    public IReadOnlyList<BodyPart>? HiddenWith { get; init; }

    /// <summary>A part in a place: not drawn while any of these equipment slots draws something (<c>armorUpperBody</c>,
    /// <c>shield</c>). Null: never for that. Since 0.2.0-dev.33.34 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(NamedEnumListConverter<BodyPart>))]
    public IReadOnlyList<BodyPart>? HiddenBy { get; init; }

    /// <summary>A part in a place: not drawn while any of these fits is raised (<c>hat</c>, <c>hood</c>). Null: never for
    /// that. Since 0.2.0-dev.33.34 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(FitsConverter))]
    public Fit? HiddenFor { get; init; }

    /// <summary>A part in a place: not drawn on the player's own character in first person. Since 0.2.0-dev.33.34
    /// (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public bool HideInFirstPerson { get; init; }

    /// <summary>A part in a place: the gradient of the character's hair or beard colour, for a material of the game's that
    /// takes one, or a mod's own with <see cref="MaterialBlock.Gradient"/>. Since 0.2.0-dev.33.34 (experimental).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(NamedEnumConverter<PartGradient>))]
    public PartGradient Gradient { get; init; }

    /// <summary>What the body part looks like on the player rig: a <see cref="WornLook"/> written in place, by handle or
    /// by block name. Required.</summary>
    public required PartRef<WornLook> Look { get; init; }

    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }

    /// <summary>Game fields this block does not cover, set on the item it makes.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>Assigning custom body parts on characters on the server world through <see cref="Appearance"/>.
/// Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class BodyParts
{
    /// <summary>Assigns a <see cref="BodyPartBlock"/>, <see cref="HairBlock"/> or <see cref="BeardBlock"/> to a character
    /// (player or villager) through <see cref="Appearance.Set"/>: keeps the game's bytes vanilla-valid and draws the custom
    /// part on Kiln clients via the carried look overlay. False when the entity has no character setup, a handler of
    /// <see cref="CharacterLookChangingEvent"/> canceled, this is not the server world, or the block was left out
    /// (<see cref="BlockHandle.LeftOut"/>: the character then keeps the look it has).</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="part">A handle returned by <see cref="Blocks.Define{T}"/> for a <see cref="BodyPartBlock"/>,
    /// <see cref="HairBlock"/> or <see cref="BeardBlock"/>. A part in a place (<see cref="BodyPartBlock.Place"/>, since
    /// 0.2.0-dev.33.34) is put in its place, as <see cref="BodyPlaces.Set(EntityId, BodyPlaceRef, LookItemRef,
    /// PartColors)"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="part"/> is not a body part, hair or beard block.</exception>
    public static bool Wear(EntityId character, BlockHandle part) => part switch
    {
        BlockHandle<BodyPartBlock> or BlockHandle<HairBlock> or BlockHandle<BeardBlock> when LeftOutBlocks.SkipLook(part, "BodyParts.Wear") => false,
        BlockHandle<BodyPartBlock> { Block.Place: not null } bp => WearPlaced(character, bp),
        BlockHandle<BodyPartBlock> bp => AppearanceRuntime.WearPart(character, bp.Block.Part, new LookItemRef(bp.Id), "BodyParts.Wear"),
        BlockHandle<HairBlock> h => AppearanceRuntime.WearPart(character, BodyPartSlot.Hair, new LookItemRef(h.Id), "BodyParts.Wear"),
        BlockHandle<BeardBlock> b => AppearanceRuntime.WearPart(character, BodyPartSlot.Beard, new LookItemRef(b.Id), "BodyParts.Wear"),
        _ => throw new ArgumentException($"{part} is not a body part, hair or beard block", nameof(part)),
    };

    // the place as the part's commit registered it: its own mod's short name is resolved there
    private static bool WearPlaced(EntityId character, BlockHandle<BodyPartBlock> part)
    {
        if (BodyPlaceCatalog.PartByItem(part.Id) is not { } def) return false;
        var place = BodyPlaceCatalog.ResolvePlace(def.Place);
        if (BodyPlaceCatalog.Place(place) is null)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"looks: BodyParts.Wear: no loaded mod has the place {place} of {part}");
            return false;
        }
        return BodyPlaces.Set(character, new BodyPlaceRef(place), new LookItemRef(part.Id));
    }

    /// <summary>Assigns a body part item (a game part from <see cref="CharacterCatalog"/>, a mod part, or
    /// <see cref="LookItemRef.None"/> to hide the slot) to <paramref name="slot"/> on <paramref name="character"/>
    /// through <see cref="Appearance.Set"/>.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="slot">The humanoid body slot.</param>
    /// <param name="item">The body part item, or <see cref="LookItemRef.None"/> to hide the slot.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public static bool Wear(EntityId character, BodyPartSlot slot, LookItemRef item)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a valid BodyPartSlot");
        return AppearanceRuntime.WearPart(character, slot, item, "BodyParts.Wear");
    }

    /// <summary>Removes any custom body-part override for <paramref name="slot"/> on <paramref name="character"/> so the
    /// character's preset part draws again.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="slot">The humanoid body slot.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot"/> is not a valid <see cref="BodyPartSlot"/>.</exception>
    public static bool Clear(EntityId character, BodyPartSlot slot)
    {
        if (!Enum.IsDefined(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a valid BodyPartSlot");
        return AppearanceRuntime.WearPart(character, slot, item: null, "BodyParts.Clear");
    }
}

internal static partial class Compiler
{
    private static string BodyPartStarter(BodyPartSlot part) => part switch
    {
        BodyPartSlot.Head => "VC_Body_Head_Male_01_young_caucasian",
        BodyPartSlot.Hair => HairStarter,
        BodyPartSlot.EyeBrow => "VC_Body_Chest_01", // no vanilla EyeBrow item; equipment.slot is set to BodyPart_EyeBrow below
        BodyPartSlot.Beard => BeardStarter,
        BodyPartSlot.Neck => "VC_Body_Neck_01",
        BodyPartSlot.Collar => "VC_Body_Collar_01",
        BodyPartSlot.Chest => "VC_Body_Chest_01",
        BodyPartSlot.Waist => "VC_Body_Waist_01",
        BodyPartSlot.Crotch => "VC_Body_Crotch_01",
        BodyPartSlot.UpperArms => "VC_Body_UpperArms_01",
        BodyPartSlot.LowerArms => "VC_Body_LowerArms_01",
        BodyPartSlot.Hands => "VC_Body_Hands_01",
        BodyPartSlot.UpperLegs => "VC_Body_UpperLegs_01",
        BodyPartSlot.LowerLegs => "VC_Body_LowerLegs_01",
        BodyPartSlot.Feet => "VC_Body_Feet_01",
        _ => "VC_Body_Chest_01",
    };

    // The flags the client looks at when choosing a body slot's visual model (docs/re/building.md 3.2; visuals.body_masks since 0.2.0-dev.33.34):
    // Hair: Female|Hat|Hood|Jaw01..16; all other body slots (Head, EyeBrow, Beard, Neck..Feet): Female|Jaw01..16.
    private static Fit FitsOfBodyPart(BodyPartSlot part) => part switch
    {
        BodyPartSlot.Hair => Fit.Female | Fit.Hat | Fit.Hood | Jaws,
        _ => Fit.Female | Jaws,
    };

    private static readonly Fit[] JawBits = Enum.GetValues<Fit>().Where(f => f != Fit.None && (f & Jaws) != 0).ToArray();

    internal static List<(uint Mask, string Model)> ExpandBodyVariants(Fit heard, Dictionary<Fit, string> files, bool alwaysExpandJaws)
    {
        // Only enumerate Jaw01..16 combinations when a variant uses a Jaw flag, or on Beard (which vanilla always masks with Jaw01..16).
        // Other body slots without Jaw variants keep plain Female / Hat / Hood entries.
        var hasJaw = alwaysExpandJaws || files.Keys.Any(k => (k & Jaws) != 0);
        var baseBits = Enum.GetValues<Fit>().Where(f => f != Fit.None && (heard & f) != 0 && (f & Jaws) == 0).ToArray();
        var jawChoices = hasJaw ? JawBits.Prepend(Fit.None).ToArray() : [Fit.None];
        var variants = new List<(uint Mask, string Model)>();
        foreach (var jaw in jawChoices)
        {
            for (var set = 0; set < 1 << baseBits.Length; set++)
            {
                var mask = jaw;
                for (var b = 0; b < baseBits.Length; b++)
                    if ((set >> b & 1) != 0) mask |= baseBits[b];
                if (mask == Fit.None) continue;
                var best = files.Where(v => (v.Key & ~mask) == 0)
                    .OrderByDescending(v => BitOperations.PopCount((uint)v.Key))
                    .ThenByDescending(v => (v.Key & Fit.Female) != 0)
                    .ThenBy(v => (uint)v.Key)
                    .Select(v => v.Value)
                    .FirstOrDefault();
                if (best != null) variants.Add(((uint)mask, best));
            }
        }
        return variants;
    }

    private static void WriteWornMaterials(JsonObject worn, WornLook look)
    {
        if (look.Materials.Count == 0) return;
        var mats = new JsonObject();
        foreach (var (k, v) in look.Materials) mats[k] = v;
        worn["materials"] = mats;
    }

    // Whether the look's materials and the place it is worn in agree about the hair or beard colour (MaterialBlock.Gradient). The client gives
    // the colour's gradient to the hair and beard slots and to placed parts that ask for it, whatever their material is, so a mismatch is never
    // an error: the material then keeps its own colour. Only material blocks that are there already are looked at; a game material is not known here.
    private static void WarnGradient(BlockContext ctx, WornLook look, string owner, string path, bool given, string cure)
    {
        var known = 0;
        var takes = new List<string>();
        foreach (var name in look.Materials.Values.Distinct(StringComparer.Ordinal))
        {
            var colon = name.IndexOf(':');
            var (mod, local) = colon > 0 ? (name[..colon], name[(colon + 1)..]) : (owner, name);
            var ledger = mod == ctx.Mod.Id ? ctx.Mod : Blocks.AllMods.FirstOrDefault(m => m.Id == mod);
            if (ledger == null || !ledger.TryHandle(local, out var handle) || handle is not MaterialBlockHandle { Block: { } block }) continue;
            known++;
            if (block.Gradient == true) takes.Add(name);
        }
        if (!given && takes.Count > 0)
            ctx.Warn($"{path}.materials", $"\"{takes[0]}\" takes the hair or beard colour (gradient), and nothing gives one here: it keeps the colour it is painted in, mostly grey. {cure}");
        else if (given && takes.Count == 0 && known > 0 && known == look.Materials.Values.Distinct(StringComparer.Ordinal).Count() && look.Materials.ContainsKey("*"))
            ctx.Warn("gradient", $"no material of this part takes the colour: give the material block \"{look.Materials["*"]}\" \"gradient\": true");
    }

    private static BlockHandle DefineBodyPart(BlockContext ctx, Lowered low, string name, BodyPartBlock bp)
    {
        RequireName(ctx, bp.Name, "a body part");
        if (bp.PartSet is null && bp.Place is null)
            throw new BlockError(ctx.Block, "part", "a body part says where it goes: part (one of the game's 15 slots) or place (a place of a mod's)");
        if (bp.PartSet is not null && bp.Place is not null)
            throw new BlockError(ctx.Block, "place", "part and place both say where it goes: give one");
        if (bp.Place is { } place) return DefinePlacedPart(ctx, low, name, bp, PlaceOf(ctx, place, "place"));
        foreach (var field in PlacedOnly(bp))
            ctx.Warn(field, "counts only for a part in a place (place): in the game's own slots the game decides what hides a part and how it is coloured");
        if (!Enum.IsDefined(bp.Part))
            throw new BlockError(ctx.Block, "part", $"{bp.Part} is not a body part slot; there are {string.Join(", ", Enum.GetNames<BodyPartSlot>())}");
        var key = bp.Was ?? name;
        var d = new Draft(ctx, low, key, name, BodyPartStarter(bp.Part));
        d.Rows = new JsonArray();
        if (bp.Part == BodyPartSlot.EyeBrow) d.Fields["equipment.slot"] = "BodyPart_EyeBrow";
        var look = ctx.Part(bp.Look, "look");
        var owner = WornOwner(ctx, bp.Look);
        CheckPartLook(ctx, look);
        // in the game's own slot the game binds its own pose: only bones that swing can be on a part there
        if (look.Bones != null && BoneSetOf(ctx, owner, look).SwingsOnly == false)
            throw new BlockError(ctx.Block, "look.bones", $"\"{look.Bones}\" has bones that don't only swing, and in one of the game's slots the game poses the part itself: put the part in a place (place)");
        WarnGradient(ctx, look, owner, "look", bp.Part is BodyPartSlot.Hair or BodyPartSlot.Beard,
            "The game gives it to hair and beards; any other part gets it in a place of its own (\"place\" with \"gradient\")");
        var regions = RegionsOf(ctx, look, owner, "look");

        var worn = new JsonObject();
        if (look.Like is { } like)
        {
            var n = ctx.ItemName(like, "look.like");
            d.Model = "item:" + n;
            d.Icon = "item:" + n;
            worn["like"] = n;
        }
        if (look.Model is { } model)
        {
            var m = WornModel(ctx, low, look, owner, model, "look.model", null, true);
            worn["model"] = m;
            if (m.StartsWith("item:", StringComparison.Ordinal))
            {
                d.Model = m;
                d.Icon ??= m;
            }
            else
            {
                d.Refs["equipment.visualModel"] = m;
                d.Refs["iconModel"] = m;
                d.Refs["equipment.visualEntity"] = "none";
                d.VisualModels = [];
            }
        }
        for (var i = 0; i < (look.Lods?.Count ?? 0); i++)
        {
            if (!IsGltf(look.Lods![i]))
                throw new BlockError(ctx.Block, $"look.lods[{i}]", $"\"{look.Lods[i]}\": a .glb or .gltf file in the mod's folder");
            var dir = BlocksBridge.ModDirectory(owner);
            if (dir.Length > 0 && !File.Exists(Path.Combine(dir, look.Lods[i])))
                throw new BlockError(ctx.Block, $"look.lods[{i}]", $"\"{look.Lods[i]}\" is not in the mod's folder. {BlockFiles.NotPacked}");
        }
        var heard = FitsOfBodyPart(bp.Part);
        var files = new Dictionary<Fit, string>();
        if (look.Female is { } female) files[Fit.Female] = WornModel(ctx, low, look, owner, female, "look.female", null, false);
        foreach (var (fit, file) in look.Variants)
        {
            var p = $"look.variants[{FitConverter.Text(fit)}]";
            if (fit == Fit.None) throw new BlockError(ctx.Block, "look.variants", "a variant says which fit it is for: the plain case is model");
            if ((fit & ~heard) != 0)
                throw new BlockError(ctx.Block, p, $"body part {bp.Part} is never drawn for {string.Join(", ", FitNames(fit & ~heard))}, only for {string.Join(", ", FitNames(heard))}");
            if (files.ContainsKey(fit)) throw new BlockError(ctx.Block, p, "says the same as female");
            files[fit] = WornModel(ctx, low, look, owner, file, p, null, false);
        }
        if (files.Count > 0)
        {
            if (look.Model == null || look.Model.StartsWith("item:", StringComparison.Ordinal))
                throw new BlockError(ctx.Block, "look.model", "models for other fits need a model of the mod's own to be the plain case");
            var variants = ExpandBodyVariants(heard, files, alwaysExpandJaws: bp.Part == BodyPartSlot.Beard);
            d.VisualModels = variants;
            worn["visualModels"] = new JsonArray(variants.Select(v => (JsonNode)new JsonObject
            {
                ["mask"] = new JsonArray(FitNames((Fit)v.Mask).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["model"] = v.Model,
            }).ToArray());
        }
        WriteWornMaterials(worn, look);
        if (look.Hides != null || look.Like == null)
        {
            var hides = (look.Hides ?? []).Select(HideName).Distinct().ToArray();
            worn["hides"] = new JsonArray(hides.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            SetFlags(d, "equipment.hideMask", hides, d.Model?.StartsWith("item:", StringComparison.Ordinal) == true);
        }
        if (look.Fits != null || look.Like == null)
        {
            var fits = FitNames(look.Fits ?? Fit.None);
            worn["fits"] = new JsonArray(fits.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            SetFlags(d, "equipment.blendShapeMask", fits, d.Model?.StartsWith("item:", StringComparison.Ordinal) == true);
        }
        if (look.Icon is { } icon)
        {
            worn["icon"] = icon;
            SetIcon(d, icon, "look.icon", owner);
        }
        WriteWornBones(worn, look, owner);
        if (regions.Length > 0) worn["hidesRegions"] = Names(regions);
        low.Json["worn"] = worn;
        low.Json["bodyPart"] = bp.Part.ToString();
        d.Commit(bp.Name, bp.Description);
        var modId = ctx.Mod.Id;
        var blockKey = $"{modId}:{name}";
        var partId = new LookItemRef(BlockIds.Fnv(d.Guid));
        var partSlot = bp.Part;
        var displayName = bp.Name;
        low.AfterCommit(() => CharacterCatalog.RegisterPart(partId, partSlot, blockKey, displayName, modId));
        if (regions.Length > 0) low.AfterCommit(() => BodyPlaceCatalog.RegisterSlotRegions(modId, name, partId.Value, regions));
        return new BlockHandle<BodyPartBlock>(ctx.Mod.Id, name, d.Guid, d.Game, bp);
    }

    // worn["bones"] of the block report: the set by its full name, as the report's other names are, only where a look has one
    private static void WriteWornBones(JsonObject worn, WornLook look, string owner)
    {
        if (string.IsNullOrWhiteSpace(look.Bones)) return;
        var set = look.Bones.Trim();
        worn["bones"] = set.Contains(':') ? set : $"{owner}:{set}";
    }

    private static JsonArray Names(IEnumerable<string> names) => new(names.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    private static IEnumerable<string> PlacedOnly(BodyPartBlock bp)
    {
        if (bp.HiddenWith != null) yield return "hiddenWith";
        if (bp.HiddenBy != null) yield return "hiddenBy";
        if (bp.HiddenFor != null) yield return "hiddenFor";
        if (bp.HideInFirstPerson) yield return "hideInFirstPerson";
        if (bp.Gradient != PartGradient.None) yield return "gradient";
    }

    /// <summary>The number of the bone set a look's model is weighted to (0: the player's bones only), and whether all its
    /// bones only swing, as far as the model cooked on this PC says. The number is FNV-1a 32 of the set's full name; the
    /// cooked model's own wins (its set may keep an older name).</summary>
    private static (uint Number, bool? SwingsOnly) BoneSetOf(BlockContext ctx, string owner, WornLook look)
    {
        if (string.IsNullOrWhiteSpace(look.Bones)) return (0, null);
        var written = look.Bones.Trim();
        var number = BodyPlaceCatalog.NumberOf(written.Contains(':') ? written : $"{owner}:{written}");
        var dir = ctx.Mod.DirectoryOf(owner);
        if (dir.Length == 0 || look.Model == null || !IsGltf(look.Model)) return (number, null);
        try
        {
            var side = Path.Combine(ModFiles.ContentDirectory(dir), "assets", "cooked", WornStem(look.Model) + ".model.json");
            if (!File.Exists(side)) return (number, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(side));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("boneSet", out var set) || set.ValueKind != JsonValueKind.Object)
                return (number, null);
            if (set.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetUInt32(out var cooked) && cooked != 0) number = cooked;
            bool? swings = set.TryGetProperty("swingsOnly", out var s) && s.ValueKind is JsonValueKind.True or JsonValueKind.False ? s.GetBoolean() : null;
            return (number, swings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (number, null); }
    }

    // A part in a place (0.2.0-dev.33.34). Its item is what saves and the wire name; the game never draws it, Kiln does, so
    // only the author's own models are written as rows (it hears every fit: every combination would be millions) and native
    // picks among them. It is not in CharacterCatalog, whose parts are all of one of the game's slots.
    private static BlockHandle DefinePlacedPart(BlockContext ctx, Lowered low, string name, BodyPartBlock bp, string place)
    {
        if (!Enum.IsDefined(bp.Gradient)) throw new BlockError(ctx.Block, "gradient", "none, hair or beard");
        var key = bp.Was ?? name;
        var d = new Draft(ctx, low, key, name, BodyPartStarter(BodyPartSlot.Chest));
        d.Rows = new JsonArray();
        var look = ctx.Part(bp.Look, "look");
        var owner = WornOwner(ctx, bp.Look);
        CheckPartLook(ctx, look);
        WarnGradient(ctx, look, owner, "look", bp.Gradient != PartGradient.None, "Give the part \"gradient\": \"hair\" or \"beard\"");
        var shown = ApplyPlacedLook(d, look, owner, "look");
        var placed = new JsonObject { ["place"] = place };
        if (bp.HiddenWith is { } with) placed["hiddenWith"] = Names(with.Select(HideName));
        if (bp.HiddenBy is { } by) placed["hiddenBy"] = Names(by.Select(HideName));
        if (bp.HiddenFor is { } fitsHiding) placed["hiddenFor"] = Names(FitNames(fitsHiding));
        if (bp.HideInFirstPerson) placed["hideInFirstPerson"] = true;
        if (bp.Gradient != PartGradient.None) placed["gradient"] = bp.Gradient.ToString().ToLowerInvariant();
        low.Json["placedPart"] = placed;
        d.Commit(bp.Name, bp.Description);
        var flags = (bp.HideInFirstPerson ? 1u : 0u) | (bp.Gradient == PartGradient.Hair ? 2u : bp.Gradient == PartGradient.Beard ? 4u : 0u);
        var part = shown.In(ctx.Mod.Id, name, BlockIds.Fnv(d.Guid), place, bp.Name, Bits(bp.HiddenWith), Bits(bp.HiddenBy), bp.HiddenFor ?? Fit.None, flags);
        low.AfterCommit(() => BodyPlaceCatalog.Register(part));
        return new BlockHandle<BodyPartBlock>(ctx.Mod.Id, name, d.Guid, d.Game, bp);
    }

    private static uint Bits(IReadOnlyList<BodyPart>? list) => list?.Aggregate(0u, (m, p) => m | 1u << (int)p) ?? 0u;

    /// <summary>What Kiln draws of a look in a place on the body: the models by fit, and what the look hides and raises.</summary>
    private sealed record PlacedLook(List<PlacedModelDef> Models, string[] Regions, uint Hides, Fit Fits)
    {
        public ModPlacedPart In(string mod, string name, uint item, string place, string displayName, uint hiddenWith, uint hiddenBy, Fit hiddenFor, uint flags) =>
            new(mod, name, item, place, displayName,
                new PlacedPartDef(item, BodyPlaceCatalog.NumberOf(place), hiddenWith, hiddenBy, (uint)hiddenFor, flags, Hides, (uint)Fits, Models, []), Regions);
    }

    /// <summary>A look worn in a place, on its item: a body part's (<see cref="DefinePlacedPart"/>) and a cloak's (CloakCompiler.cs).</summary>
    private static PlacedLook ApplyPlacedLook(Draft d, WornLook look, string owner, string path)
    {
        var (ctx, low) = (d.Ctx, d.Low);
        var regions = RegionsOf(ctx, look, owner, path);
        var bones = BoneSetOf(ctx, owner, look).Number;

        var worn = new JsonObject();
        var plain = Guid.Empty;   // empty: the models of the item the look is like
        if (look.Like is { } like)
        {
            var n = ctx.ItemName(like, $"{path}.like");
            d.Model = "item:" + n;
            d.Icon = "item:" + n;
            worn["like"] = n;
        }
        if (look.Model is { } model)
        {
            var m = WornModel(ctx, low, look, owner, model, $"{path}.model", null, true);
            worn["model"] = m;
            if (m.StartsWith("item:", StringComparison.Ordinal))
            {
                d.Model = m;
                d.Icon ??= m;
            }
            else
            {
                plain = Guid.Parse(m);
                d.Refs["equipment.visualModel"] = m;
                d.Refs["iconModel"] = m;
                d.Refs["equipment.visualEntity"] = "none";
                d.VisualModels = [];
            }
        }
        for (var i = 0; i < (look.Lods?.Count ?? 0); i++)
        {
            if (!IsGltf(look.Lods![i]))
                throw new BlockError(ctx.Block, $"{path}.lods[{i}]", $"\"{look.Lods[i]}\": a .glb or .gltf file in the mod's folder");
            var dir = BlocksBridge.ModDirectory(owner);
            if (dir.Length > 0 && !File.Exists(Path.Combine(dir, look.Lods[i])))
                throw new BlockError(ctx.Block, $"{path}.lods[{i}]", $"\"{look.Lods[i]}\" is not in the mod's folder. {BlockFiles.NotPacked}");
        }
        var files = new Dictionary<Fit, string>();
        if (look.Female is { } female) files[Fit.Female] = WornModel(ctx, low, look, owner, female, $"{path}.female", null, false);
        foreach (var (fit, file) in look.Variants)
        {
            var p = $"{path}.variants[{FitConverter.Text(fit)}]";
            if (fit == Fit.None) throw new BlockError(ctx.Block, $"{path}.variants", "a variant says which fit it is for: the plain case is model");
            if (files.ContainsKey(fit)) throw new BlockError(ctx.Block, p, "says the same as female");
            files[fit] = WornModel(ctx, low, look, owner, file, p, null, false);
        }
        var models = new List<PlacedModelDef> { new(0, plain, bones) };
        if (files.Count > 0)
        {
            if (plain == Guid.Empty)
                throw new BlockError(ctx.Block, $"{path}.model", "models for other fits need a model of the mod's own to be the plain case");
            var rows = new JsonArray();
            d.VisualModels = [];
            foreach (var (fit, file) in files.OrderBy(f => (uint)f.Key))
            {
                if (!Guid.TryParse(file, out var variant))
                    throw new BlockError(ctx.Block, fit == Fit.Female && look.Female != null ? $"{path}.female" : $"{path}.variants[{FitConverter.Text(fit)}]",
                        $"\"{file}\": on a part in a place another fit's model is a file of the mod's own, or a model's GUID");
                d.VisualModels.Add(((uint)fit, file));
                models.Add(new((uint)fit, variant, bones));
                rows.Add(new JsonObject { ["mask"] = Names(FitNames(fit)), ["model"] = file });
            }
            worn["visualModels"] = rows;
        }
        WriteWornMaterials(worn, look);
        var hides = (look.Hides ?? []).Distinct().ToArray();
        if (look.Hides != null || look.Like == null)
        {
            var names = hides.Select(HideName).ToArray();
            worn["hides"] = Names(names);
            SetFlags(d, "equipment.hideMask", names, d.Model?.StartsWith("item:", StringComparison.Ordinal) == true);
        }
        if (look.Fits != null || look.Like == null)
        {
            var fits = FitNames(look.Fits ?? Fit.None);
            worn["fits"] = Names(fits);
            SetFlags(d, "equipment.blendShapeMask", fits, d.Model?.StartsWith("item:", StringComparison.Ordinal) == true);
        }
        if (look.Icon is { } icon)
        {
            worn["icon"] = icon;
            SetIcon(d, icon, $"{path}.icon", owner);
        }
        WriteWornBones(worn, look, owner);
        if (regions.Length > 0) worn["hidesRegions"] = Names(regions);
        low.Json["worn"] = worn;
        return new(models, regions, Bits(hides), look.Fits ?? Fit.None);
    }
}
