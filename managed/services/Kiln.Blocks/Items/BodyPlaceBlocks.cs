// SPDX-License-Identifier: MIT
// Places on the player character that mods' body parts go in, and regions of the game's own body that a worn part can hide
// (0.2.0-dev.33.34, experimental KILNX037). A BodyPlaceBlock makes a place (BodyPlaces, registry kiln:bodyPlaces); a
// BodyRegionBlock describes a region of one of the game's parts, for which the cook on each player's PC makes a shape.
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A place on the character that holds one body part: a spot of a mod's own beside the game's 15 slots. A mod makes
/// as many as it wants; a <see cref="BodyPartBlock"/> goes in one by naming it in <see cref="BodyPartBlock.Place"/>, and any
/// mod can offer parts for it (<c>mod-id:name</c>). Code puts a part in with <see cref="BodyPlaces.Set(EntityId, BodyPlaceRef,
/// LookItemRef, PartColors)"/> and lists places with <see cref="BodyPlaces.All"/>. In <c>blocks/*.json</c> under
/// <c>"bodyPlaces"</c>. Since 0.2.0-dev.33.34 (experimental); not yet seen in a real game.
/// <code>
/// { "bodyPlaces": { "back": { "name": "Back" } },
///   "bodyParts": { "pack": { "name": "Leather Pack", "place": "back",
///       "look": { "model": "models/pack.glb", "attach": "Chest" } } } }
/// </code>
/// </summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record BodyPlaceBlock : IBlock
{
    /// <summary>The place's name, as pickers show it (its <c>DisplayName</c>). Required.</summary>
    public required string Name { get; init; }

    /// <summary>What the place is for, as pickers show it. Null: none.</summary>
    public string? Description { get; init; }

    /// <summary>Who may pick a part for it in Kiln's pickers (null: anyone). Mods always may.</summary>
    [JsonConverter(typeof(LookUnlockConverter))]
    public LookUnlock? Unlock { get; init; }

    /// <summary>The block's earlier name, after a rename: saved characters keep the parts they have in the place.</summary>
    public string? Was { get; init; }
}

/// <summary>A region of one of the game's own body parts that a worn part can hide (<see cref="WornLook.HidesRegions"/>), or
/// code (<see cref="BodyRegions.Hide"/>): the ears of the head, say, without replacing the head, so the character keeps their
/// face, skin and settings. The region is written in the rest pose of <c>kiln skeleton player</c>'s GLB (metres, y up,
/// +z forward) as volumes, a closed mesh or a bone; several of them count together. The cook on each player's PC makes the
/// shape from that player's own game files, so no game data ships with the mod and every player needs the mod. In
/// <c>blocks/*.json</c> under <c>"bodyRegions"</c>. Since 0.2.0-dev.33.34 (experimental); not yet seen in a real game.
/// <code>
/// { "bodyRegions": { "human-ears": { "name": "Ears", "of": "head",
///     "volumes": [ { "center": [0.1, 1.733, -0.024], "radii": [0.034, 0.076, 0.056], "mirror": true } ] } } }
/// </code>
/// </summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
[BlockClients(ClientsLevel.Mod)]
public sealed record BodyRegionBlock : IBlock
{
    /// <summary>The region's name, as tools show it (its <c>DisplayName</c>). Required.</summary>
    public required string Name { get; init; }

    /// <summary>Which of the game's body parts the region is on: every model the game has for that slot gets the region.
    /// Required.</summary>
    [JsonConverter(typeof(NamedEnumConverter<BodyPartSlot>))]
    public required BodyPartSlot Of { get; init; }

    /// <summary>Ellipsoids that hold the region. Null: none.</summary>
    public IReadOnlyList<RegionVolume>? Volumes { get; init; }

    /// <summary>A closed mesh of the mod's own (a .glb or .gltf file) that holds the region, in the same space as the
    /// volumes. Null: none.</summary>
    public string? Model { get; init; }

    /// <summary>A joint of the player's skeleton: everything weighted at least half to it belongs to the region. Null:
    /// none.</summary>
    public string? Bone { get; init; }

    /// <summary>The block's earlier name, after a rename: saved characters keep the region hidden.</summary>
    public string? Was { get; init; }
}

/// <summary>One ellipsoid of a <see cref="BodyRegionBlock"/>. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record RegionVolume
{
    /// <summary>The middle, in metres: x, y (up), z (forward).</summary>
    public required IReadOnlyList<double> Center { get; init; }

    /// <summary>The half widths along x, y and z, in metres, each above 0.</summary>
    public required IReadOnlyList<double> Radii { get; init; }

    /// <summary>Also the same volume on the other side of the body (x mirrored).</summary>
    public bool Mirror { get; init; }
}

/// <summary>Which of the character's colours a part in a place takes a gradient from, as the game's own hair and beards have
/// one (<see cref="BodyPartBlock.Gradient"/>). A game material that takes one shows it, and a mod's own with
/// <see cref="MaterialBlock.Gradient"/>. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum PartGradient
{
    /// <summary>No gradient: the part's three colours as they are.</summary>
    None,

    /// <summary>The gradient of the character's hair colour.</summary>
    Hair,

    /// <summary>The gradient of the character's beard colour.</summary>
    Beard,
}

internal static partial class Compiler
{
    private static BlockHandle DefineBodyPlace(BlockContext ctx, Lowered low, string name, BodyPlaceBlock p)
    {
        RequireName(ctx, p.Name, "a body place");
        var key = $"{ctx.Mod.Id}:{p.Was ?? name}";
        if (BodyPlaceCatalog.ClashOf(key) is { } other) throw new BlockError(ctx.Block, "name", PlaceClash(key, other));
        var handle = new BlockHandle<BodyPlaceBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "body-place", p.Was ?? name), key, p);
        var unlock = p.Unlock ?? LookUnlock.Always;
        low.Json["bodyPlace"] = new JsonObject { ["key"] = key, ["name"] = p.Name, ["description"] = p.Description, ["unlock"] = unlock.DisplayName };
        var place = new ModPlace(ctx.Mod.Id, name, key, p.Name, p.Description, unlock);
        low.AfterCommit(() =>
        {
            if (!BodyPlaceCatalog.TryRegister(place, out var clash))
                BlocksBridge.Log(LogLevel.Error, $"blocks: {place.Mod}: body place {PlaceClash(place.Key, clash!)}");
        });
        return handle;
    }

    private static string PlaceClash(string key, string other) =>
        $"{key} and {other} have the same number (FNV-1a 32 of the name): rename one of them";

    private static BlockHandle DefineBodyRegion(BlockContext ctx, Lowered low, string name, BodyRegionBlock r)
    {
        RequireName(ctx, r.Name, "a body region");
        if (!Enum.IsDefined(r.Of))
            throw new BlockError(ctx.Block, "of", $"{r.Of} is not a body part slot; there are {string.Join(", ", Enum.GetNames<BodyPartSlot>())}");
        var volumes = r.Volumes ?? [];
        if (volumes.Count == 0 && r.Model == null && string.IsNullOrWhiteSpace(r.Bone))
            throw new BlockError(ctx.Block, "volumes", "a region says which part of the body it is: volumes, a closed mesh (model) or a bone");
        for (var i = 0; i < volumes.Count; i++)
        {
            Triple(ctx, volumes[i]?.Center, $"volumes[{i}].center", positive: false);
            Triple(ctx, volumes[i]?.Radii, $"volumes[{i}].radii", positive: true);
        }
        byte[]? mesh = null;
        if (r.Model is { } file)
        {
            if (!IsGltf(file)) throw new BlockError(ctx.Block, "model", $"\"{file}\": a closed mesh of your own, a .glb or .gltf file in the mod's folder");
            var path = BlockFiles.InMod(ctx, file, "model");
            try { mesh = File.ReadAllBytes(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new BlockError(ctx.Block, "model", $"\"{file}\": cannot read it ({e.Message})");
            }
        }
        var shape = RegionShape(r.Of, volumes, mesh, r.Bone);
        var key = $"{ctx.Mod.Id}:{r.Was ?? name}";
        var handle = new BlockHandle<BodyRegionBlock>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "body-region", r.Was ?? name), key, r);
        low.Json["bodyRegion"] = new JsonObject { ["key"] = key, ["name"] = r.Name, ["of"] = r.Of.ToString(), ["shape"] = shape.ToString() };
        var region = new ModRegion(ctx.Mod.Id, name, key, r.Name, r.Of, shape);
        low.AfterCommit(() => BodyPlaceCatalog.Register(region));
        return handle;
    }

    private static void Triple(BlockContext ctx, IReadOnlyList<double>? v, string path, bool positive)
    {
        if (v is not { Count: 3 } || v.Any(x => !double.IsFinite(x) || Math.Abs(x) > 1e6 || positive && x <= 0))
            throw new BlockError(ctx.Block, path, positive ? "three numbers above 0, in metres: x, y, z" : "three numbers, in metres: x, y, z");
    }

    /// <summary>What a region's shape is made of, as a GUID: equal regions of two mods are one shape. The cook works out the
    /// same (tools/modelcook cook/region.py): the two must not differ.</summary>
    internal static Guid RegionShape(BodyPartSlot of, IReadOnlyList<RegionVolume> volumes, byte[]? mesh, string? bone)
    {
        var text = new StringBuilder("kiln-region-1|").Append(of.ToString()).Append('|');
        foreach (var v in volumes)
        {
            foreach (var x in v.Center.Concat(v.Radii))
                text.Append(((long)Math.Round(x * 10000, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',');
            text.Append(v.Mirror ? '1' : '0').Append(';');
        }
        text.Append('|');
        if (mesh != null) text.Append(Convert.ToHexString(SHA256.HashData(mesh)).ToLowerInvariant());
        text.Append('|').Append(bone ?? "");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
    }

    /// <summary>The full name of the place <paramref name="place"/> means: a short name is a place of this mod, "mod-id:name"
    /// another mod's (it need not be installed: the part then waits).</summary>
    private static string PlaceOf(BlockContext ctx, BodyPlaceRef place, string path)
    {
        var written = place.Key?.Trim() ?? "";
        if (written.Length == 0) throw new BlockError(ctx.Block, path, "a place's name is required");
        if (written.Contains(':')) return written;
        if (ctx.Find(written, path) is not { } h)
            throw new BlockError(ctx.Block, path, $"no body place \"{written}\" in this mod: a bodyPlaces block makes one, or name another mod's as \"mod-id:{written}\"");
        return h is BlockHandle<BodyPlaceBlock> ? h.GameName : throw new BlockError(ctx.Block, path, $"\"{written}\" is no body place");
    }

    /// <summary>The full names of the regions a look hides. <paramref name="owner"/>: the mod that wrote the look, whose
    /// region a short name is.</summary>
    private static string[] RegionsOf(BlockContext ctx, WornLook look, string owner, string path)
    {
        var names = new List<string>();
        for (var i = 0; i < (look.HidesRegions?.Count ?? 0); i++)
        {
            var written = look.HidesRegions![i]?.Trim() ?? "";
            var at = $"{path}.hidesRegions[{i}]";
            if (written.Length == 0) throw new BlockError(ctx.Block, at, "a region's name is required");
            var full = written;
            if (!written.Contains(':'))
            {
                if (owner != ctx.Mod.Id) full = $"{owner}:{written}";
                else if (ctx.Find(written, at) is BlockHandle<BodyRegionBlock> h) full = h.GameName;
                else throw new BlockError(ctx.Block, at, $"no body region \"{written}\" in this mod: a bodyRegions block makes one, or name another mod's as \"mod-id:{written}\"");
            }
            if (!names.Contains(full)) names.Add(full);
        }
        return [.. names];
    }
}
