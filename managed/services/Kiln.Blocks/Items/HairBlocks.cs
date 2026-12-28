// SPDX-License-Identifier: MIT
// Hair and beards: items of the game's own kind (category Customization, slot BodyPart_Hair or BodyPart_Beard), drawn on the head by every player's game from
// CharacterSetup.hair and .beard, as any worn item's look is (docs/re/building.md 3.2, 3.3). A look is a WornLook, cooked for the player's skeleton like a cosmetic's.
// The client's barber and character screens list the game's own (CharacterCustomizationResource in its UI data); Barber.Wear puts one on a character from the server.
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A hair style: a <see cref="WornLook"/> on the head. A morph target named <c>Female</c> is its shape on a female head, <c>Hat</c> and <c>Hood</c> the cut the game
/// raises under a hat or a hood, and (since 0.2.0-dev.33.34) <c>Jaw01</c>..<c>Jaw16</c> its shape on each of the game's jaw shapes; <see cref="WornLook.Variants"/> take the same flags for whole models.
/// It is worn through <see cref="Barber.Wear(EntityId, BlockHandle)"/>.</summary>
public sealed record HairBlock : IBlock, ITweakable
{
    /// <summary>The hair style's name, as players read it on its item. Required.</summary>
    public required string Name { get; init; }
    /// <summary>What the item says about the style, as players read it. Null: none.</summary>
    public string? Description { get; init; }
    /// <summary>The look worn on the head: a <see cref="WornLook"/> written in place, by handle or by block name.</summary>
    public required PartRef<WornLook> Look { get; init; }
    /// <summary>The colours pickers offer with it: hair <see cref="CharacterColorBlock"/>s (beards: hair or beard ones) or the
    /// game's hair colours ("Hair Colour 12"). Empty (the default): every colour. Pickers' list (<see cref="LookItemInfo.Colors"/>);
    /// a look may still name any colour. Since 0.2.0-dev.33.18 (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public IReadOnlyList<LookRef> Colors { get; init; } = [];
    /// <summary>Who may pick it at the barber (Kiln clients list it there) and in Kiln's pickers; null: anyone. A barber pick the
    /// rule refuses is put back, and a character that joins with it refused gets its base; mods always may
    /// (<see cref="Barber.Wear(EntityId, BlockHandle)"/>). Since 0.2.0-dev.33.18
    /// (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(LookUnlockConverter))]
    public LookUnlock? Unlock { get; init; }
    /// <summary>Its picture for Kiln's pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left out
    /// with an error); null: the picture of the game style its look is like. The game's barber list keeps that style's picture
    /// for now. Since 0.2.0-dev.33.18 (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public string? Preview { get; init; }
    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
    /// <summary>Game fields this block does not cover, set on the item it makes.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>A beard: a <see cref="WornLook"/> on the jaw. A morph target named <c>Female</c> is its shape on a female head, and <c>Jaw01</c>..<c>Jaw16</c> its shape on each of the
/// game's jaw shapes, which the character's head raises; <see cref="WornLook.Variants"/> take the same flags for whole models.</summary>
public sealed record BeardBlock : IBlock, ITweakable
{
    /// <summary>The beard's name, as players read it on its item. Required.</summary>
    public required string Name { get; init; }
    /// <summary>What the item says about the beard, as players read it. Null: none.</summary>
    public string? Description { get; init; }
    /// <summary>The look worn on the jaw: a <see cref="WornLook"/> written in place, by handle or by block name.</summary>
    public required PartRef<WornLook> Look { get; init; }
    /// <summary>The colours pickers offer with it: hair <see cref="CharacterColorBlock"/>s (beards: hair or beard ones) or the
    /// game's hair colours ("Hair Colour 12"). Empty (the default): every colour. Pickers' list (<see cref="LookItemInfo.Colors"/>);
    /// a look may still name any colour. Since 0.2.0-dev.33.18 (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public IReadOnlyList<LookRef> Colors { get; init; } = [];
    /// <summary>Who may pick it at the barber (Kiln clients list it there) and in Kiln's pickers; null: anyone. A barber pick the
    /// rule refuses is put back, and a character that joins with it refused gets its base; mods always may
    /// (<see cref="Barber.Wear(EntityId, BlockHandle)"/>). Since 0.2.0-dev.33.18
    /// (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    [JsonConverter(typeof(LookUnlockConverter))]
    public LookUnlock? Unlock { get; init; }
    /// <summary>Its picture for Kiln's pickers: a PNG in the mod's folder (at most 1024x1024; a missing or broken one is left out
    /// with an error); null: the picture of the game style its look is like. The game's barber list keeps that style's picture
    /// for now. Since 0.2.0-dev.33.18 (experimental KILNX037).</summary>
    [Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
    public string? Preview { get; init; }
    /// <inheritdoc cref="WeaponBlock.Was"/>
    public string? Was { get; init; }
    /// <summary>Game fields this block does not cover, set on the item it makes.</summary>
    [JsonConverter(typeof(ItemTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

internal enum BodyLook { Hair, Beard }

/// <summary>Hair and beards on characters, on the server world. A character's choice is <c>CharacterSetup</c> on its entity, saved with the character and sent to every player's game.</summary>
/// <remarks>Since 0.2.0-dev.33.17 a hairstyle or beard the game's own lists don't have (a <see cref="HairBlock"/>, a <see cref="BeardBlock"/>) goes into Kiln's look overlay
/// (<see cref="Appearance"/>): Kiln clients draw it, and the game's bytes keep a game style (the character's own, or its preset's) that players without Kiln see, and that stays
/// when the mod is removed. Characters that already have a mod style in the game's bytes keep drawing it while the mod is installed.</remarks>
public static class Barber
{
    /// <summary>Puts a hair or beard block on a character: a player, or a villager. False: it has no character setup, a handler of
    /// <see cref="CharacterLookChangingEvent"/> canceled it, this is not the server world, or the block was left out
    /// (<see cref="BlockHandle.LeftOut"/>: the character then keeps the look it has).</summary>
    public static bool Wear(EntityId character, BlockHandle look) => look switch
    {
        BlockHandle<HairBlock> or BlockHandle<BeardBlock> when LeftOutBlocks.SkipLook(look, "Barber.Wear") => false,
        BlockHandle<HairBlock> => AppearanceRuntime.WearStyle(character, look.Id, beard: false),
        BlockHandle<BeardBlock> => AppearanceRuntime.WearStyle(character, look.Id, beard: true),
        _ => throw new ArgumentException($"{look} is no hair or beard", nameof(look)),
    };

    /// <summary>The same with an item id: a game hair or beard (<c>VC_Hair_*</c>, <c>VC_Beard_*</c>), a mod's, or 0 for none.</summary>
    public static bool Wear(EntityId character, uint item, bool beard) => AppearanceRuntime.WearStyle(character, item, beard);

    /// <summary>The item ids a character wears as hair and beard (the overlay's, else the game's). Null: it has no character setup.</summary>
    public static (uint Hair, uint Beard)? Of(EntityId character)
    {
        CharacterLook? look;
        try { look = Appearance.Of(character); }
        catch (InvalidOperationException) { look = AppearanceRuntime.GameLookAnySide(character); }  // a joined client: the game's bytes
        return look is null ? null : (look.Hair.Value, look.Beard.Value);
    }
}

internal static partial class Compiler
{
    // Items of the game's that are hair and beards, with no flags of their own.
    private const string HairStarter = "VC_Hair_04_01_pixie", BeardStarter = "VC_Beard01_full";

    private const Fit Jaws = Fit.Jaw01 | Fit.Jaw02 | Fit.Jaw03 | Fit.Jaw04 | Fit.Jaw05 | Fit.Jaw06 | Fit.Jaw07 | Fit.Jaw08 | Fit.Jaw09 | Fit.Jaw10 | Fit.Jaw11 | Fit.Jaw12 | Fit.Jaw13 | Fit.Jaw14 | Fit.Jaw15 | Fit.Jaw16;

    // The flags a hair or a beard model is chosen by (docs/re/building.md 3.2; visuals.body_masks since 0.2.0-dev.33.34):
    // hair Female|Hat|Hood|Jaw01..16, a beard Female|Jaw01..16.
    private static Fit FitsOf(BodyLook kind) => kind == BodyLook.Hair ? Fit.Female | Fit.Hat | Fit.Hood | Jaws : Fit.Female | Jaws;

    private static BlockHandle DefineBodyLook(BlockContext ctx, Lowered low, string name, string display, string? description, PartRef<WornLook> part, string? was, IBlock block, BodyLook kind,
        IReadOnlyList<LookRef>? colors = null, LookUnlock? unlock = null, string? preview = null)
    {
        RequireName(ctx, display, kind == BodyLook.Hair ? "a hair style" : "a beard");
        var key = was ?? name;
        var d = new Draft(ctx, low, key, name, kind == BodyLook.Hair ? HairStarter : BeardStarter);
        d.Rows = new JsonArray();
        var look = ctx.Part(part, "look");
        var owner = WornOwner(ctx, part);
        CheckPartLook(ctx, look);
        if (look.Attach != null) throw new BlockError(ctx.Block, "look.attach", "hair and beards are skinned on the player's skeleton: weight the mesh to the head joint instead");
        if (look.Fits is { } raises && raises != Fit.None) throw new BlockError(ctx.Block, "look.fits", "hair and beards raise no flags: hats and hoods raise them for hair");
        var regions = RegionsOf(ctx, look, owner, "look");
        var worn = new JsonObject();
        string? likeName = null;
        if (look.Like is { } like)
        {
            var n = ctx.ItemName(like, "look.like");
            likeName = n;
            d.Model = "item:" + n;
            d.Icon = "item:" + n;
            worn["like"] = n;
        }
        if (look.Model is { } model)
        {
            var m = WornModel(ctx, low, look, owner, model, "look.model", null, true, gameSlot: true);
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
                d.VisualModels = [];
            }
        }
        var heard = FitsOf(kind);
        var variants = new List<(uint Mask, string Model)>();
        var files = new Dictionary<Fit, string>();
        if (look.Female is { } female) files[Fit.Female] = WornModel(ctx, low, look, owner, female, "look.female", null, false, gameSlot: true);
        foreach (var (fit, file) in look.Variants)
        {
            var p = $"look.variants[{FitConverter.Text(fit)}]";
            if (fit == Fit.None) throw new BlockError(ctx.Block, "look.variants", "a variant says which fit it is for: the plain case is model");
            if ((fit & ~heard) != 0) throw new BlockError(ctx.Block, p, $"{(kind == BodyLook.Hair ? "hair" : "a beard")} is never drawn for {string.Join(", ", FitNames(fit & ~heard))}, only for {string.Join(", ", FitNames(heard))}");
            if (files.ContainsKey(fit)) throw new BlockError(ctx.Block, p, "says the same as female");
            files[fit] = WornModel(ctx, low, look, owner, file, p, null, false, gameSlot: true);
        }
        if (files.Count > 0)
        {
            if (look.Model == null || look.Model.StartsWith("item:", StringComparison.Ordinal))
                throw new BlockError(ctx.Block, "look.model", "models for other fits need a model of the mod's own to be the plain case");
            // the client draws the first entry whose flags are exactly the raised ones: every set gets the most specific file that applies
            variants = ExpandBodyVariants(heard, files, alwaysExpandJaws: kind == BodyLook.Beard);
            d.VisualModels = variants;
            worn["visualModels"] = new JsonArray(variants.Select(v => (JsonNode)new JsonObject { ["mask"] = new JsonArray(FitNames((Fit)v.Mask).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()), ["model"] = v.Model }).ToArray());
        }
        WriteWornMaterials(worn, look);
        if (look.Hides is { Count: > 0 } hides)
        {
            var names = hides.Select(HideName).Distinct().ToArray();
            worn["hides"] = new JsonArray(names.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            SetFlags(d, "equipment.hideMask", names, d.Model?.StartsWith("item:", StringComparison.Ordinal) == true);
        }
        if (look.Icon is { } icon)
        {
            worn["icon"] = icon;
            if (icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ctx.Need(ClientsLevel.Mod, "look.icon", "a PNG icon has to be on every player's game: nothing can send it (an item's icon, \"item:<name>\", asks no more than kiln)");
            d.Icon = BlockIcons.ItemIcon(ctx, icon, "look.icon", owner);
        }
        WriteWornBones(worn, look, owner);
        if (regions.Length > 0) worn["hidesRegions"] = Names(regions);
        low.Json["worn"] = worn;
        low.Json["bodyLook"] = kind == BodyLook.Hair ? "hair" : "beard";
        // the look layer's entry (char-3-looks): its colours, unlock rule and picture, and the game style the bytes keep
        var styleKind = kind == BodyLook.Hair ? LookItemKind.Hair : LookItemKind.Beard;
        var colorIds = new List<uint>();
        for (var i = 0; i < (colors?.Count ?? 0); i++)
            colorIds.Add(LookColor(ctx, colors![i], kind == BodyLook.Hair ? CharacterColorKind.Hair : CharacterColorKind.Beard, $"colors[{i}]").Value);
        var previewFile = preview is { } png ? BlockIcons.OptionalPng(ctx, png, "preview") : null;
        if (colorIds.Count > 0 || unlock != null || preview != null)
            low.Json["lookLayer"] = new JsonObject
            {
                ["colors"] = new JsonArray(colorIds.Select(c => (JsonNode?)JsonValue.Create($"0x{LookApi.Hex(c)}")).ToArray()),
                ["unlock"] = unlock?.DisplayName,
                ["preview"] = preview,
            };
        d.Commit(display, description);
        BlockHandle handle = block switch
        {
            HairBlock h => new BlockHandle<HairBlock>(ctx.Mod.Id, name, d.Guid, d.Game, h),
            _ => new BlockHandle<BeardBlock>(ctx.Mod.Id, name, d.Guid, d.Game, (BeardBlock)block),
        };
        var baseStyle = likeName is null ? 0u : CharacterCatalog.GameStyleNamed(likeName)?.Value ?? 0u;
        var style = new ModStyle(ctx.Mod.Id, name, handle.Id, styleKind, baseStyle, colorIds, previewFile, unlock ?? LookUnlock.Always, display);
        low.AfterCommit(() => ModLooks.Register(style));
        if (regions.Length > 0)
        {
            var (mod, item) = (ctx.Mod.Id, BlockIds.Fnv(d.Guid));
            low.AfterCommit(() => BodyPlaceCatalog.RegisterSlotRegions(mod, name, item, regions));
        }
        return handle;
    }
}
