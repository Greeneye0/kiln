// SPDX-License-Identifier: MIT
// Custom humanoid body parts on the existing 102-joint player rig (0.2.0-dev.33.18, experimental KILNX037, char-3-parts):
// BodyPartBlock compiles a WornLook into a keen::ItemInfo for any of the 15 BodyPartSlot slots (Head, Hair, EyeBrow, Beard,
// Neck, Collar, Chest, Waist, Crotch, UpperArms, LowerArms, Hands, UpperLegs, LowerLegs, Feet) and registers it with
// CharacterCatalog so mods, UIs and server character profiles can list and resolve it by name or block key.
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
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
/// Since 0.2.0-dev.33.18 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record BodyPartBlock : IBlock, ITweakable
{
    /// <summary>The body part's display name, as players read it in <see cref="CharacterCatalog"/> and on its item. Required.</summary>
    public required string Name { get; init; }

    /// <summary>What the item says about the body part. Null: none.</summary>
    public string? Description { get; init; }

    /// <summary>Which humanoid body slot on the player rig this part occupies. Required.</summary>
    [JsonConverter(typeof(NamedEnumConverter<BodyPartSlot>))]
    public required BodyPartSlot Part { get; init; }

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
    /// <see cref="CharacterLookChangingEvent"/> canceled, or this is not the server world.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="part">A handle returned by <see cref="Blocks.Define{T}"/> for a <see cref="BodyPartBlock"/>,
    /// <see cref="HairBlock"/> or <see cref="BeardBlock"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="part"/> is not a body part, hair or beard block.</exception>
    public static bool Wear(EntityId character, BlockHandle part) => part switch
    {
        BlockHandle<BodyPartBlock> bp => AppearanceRuntime.WearPart(character, bp.Block.Part, new LookItemRef(bp.Id), "BodyParts.Wear"),
        BlockHandle<HairBlock> h => AppearanceRuntime.WearPart(character, BodyPartSlot.Hair, new LookItemRef(h.Id), "BodyParts.Wear"),
        BlockHandle<BeardBlock> b => AppearanceRuntime.WearPart(character, BodyPartSlot.Beard, new LookItemRef(b.Id), "BodyParts.Wear"),
        _ => throw new ArgumentException($"{part} is not a body part, hair or beard block", nameof(part)),
    };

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

    // The flags the client looks at when choosing a body slot's visual model (docs/re/building.md 3.2):
    // Hair: Female|Hat|Hood; Beard: Female|Jaw01..16; all other body slots: Female.
    private static Fit FitsOfBodyPart(BodyPartSlot part) => part switch
    {
        BodyPartSlot.Hair => Fit.Female | Fit.Hat | Fit.Hood,
        BodyPartSlot.Beard => Fit.Female | Jaws,
        _ => Fit.Female,
    };

    private static BlockHandle DefineBodyPart(BlockContext ctx, Lowered low, string name, BodyPartBlock bp)
    {
        RequireName(ctx, bp.Name, "a body part");
        if (!Enum.IsDefined(bp.Part))
            throw new BlockError(ctx.Block, "part", $"{bp.Part} is not a body part slot; there are {string.Join(", ", Enum.GetNames<BodyPartSlot>())}");
        var key = bp.Was ?? name;
        var d = new Draft(ctx, low, key, name, BodyPartStarter(bp.Part));
        d.Rows = new JsonArray();
        if (bp.Part == BodyPartSlot.EyeBrow) d.Fields["equipment.slot"] = "BodyPart_EyeBrow";
        var look = ctx.Part(bp.Look, "look");
        var owner = WornOwner(ctx, bp.Look);
        CheckWorn(ctx, look);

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
                throw new BlockError(ctx.Block, $"look.lods[{i}]", $"\"{look.Lods[i]}\" is not in the mod's folder");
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
            var variants = new List<(uint Mask, string Model)>();
            var bits = Enum.GetValues<Fit>().Where(f => f != Fit.None && (heard & f) != 0).ToArray();
            for (var set = 1; set < 1 << bits.Length; set++)
            {
                var mask = Fit.None;
                for (var b = 0; b < bits.Length; b++)
                    if ((set >> b & 1) != 0) mask |= bits[b];
                if (BitOperations.PopCount((uint)(mask & Jaws)) > 1) continue;
                var best = files.Where(v => (v.Key & ~mask) == 0)
                    .OrderByDescending(v => BitOperations.PopCount((uint)v.Key))
                    .ThenByDescending(v => (v.Key & Fit.Female) != 0)
                    .ThenBy(v => (uint)v.Key)
                    .Select(v => v.Value)
                    .FirstOrDefault();
                if (best != null) variants.Add(((uint)mask, best));
            }
            d.VisualModels = variants;
            worn["visualModels"] = new JsonArray(variants.Select(v => (JsonNode)new JsonObject
            {
                ["mask"] = new JsonArray(FitNames((Fit)v.Mask).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["model"] = v.Model,
            }).ToArray());
        }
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
            if (icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                ctx.Need(ClientsLevel.Mod, "look.icon", "a PNG icon has to be on every player's game: nothing can send it (an item's icon, \"item:<name>\", asks no more than kiln)");
            d.Icon = BlockIcons.ItemIcon(ctx, icon, "look.icon", owner);
        }
        low.Json["worn"] = worn;
        low.Json["bodyPart"] = bp.Part.ToString();
        d.Commit(bp.Name, bp.Description);
        var modId = ctx.Mod.Id;
        var blockKey = $"{modId}:{name}";
        var partId = new LookItemRef(BlockIds.Fnv(d.Guid));
        var partSlot = bp.Part;
        var displayName = bp.Name;
        low.AfterCommit(() => CharacterCatalog.RegisterPart(partId, partSlot, blockKey, displayName, modId));
        return new BlockHandle<BodyPartBlock>(ctx.Mod.Id, name, d.Guid, d.Game, bp);
    }
}
