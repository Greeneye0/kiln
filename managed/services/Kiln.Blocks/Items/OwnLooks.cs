// SPDX-License-Identifier: MIT
// Looks that wear one model file in different ways (other materials, another attach, other levels). The first look to name a file has the file's model; the cook makes each other one a model of
// its own, whose name ends in a hash of what the look says (tools/modelcook, cook/worn.py look_key: the same text, byte for byte). Only a player's game draws them, so only there is one chosen, and
// only when this PC's cook made it and kiln.assets serves it: else the look shows the file's model, as in every version until 0.2.0-dev.33.42.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>Whether this process draws what a character wears. Tests set it.</summary>
    internal static Func<bool> LooksDrawnHere = () => BlocksBridge.IsClient;

    private sealed record WornBy(string Block, WornLook Look, bool IsModel);

    /// <summary>Of each mod, the first look that shows a file's own model: (the mod whose file it is, the file) to the look.</summary>
    private static readonly ConditionalWeakTable<ModBlocks, ConcurrentDictionary<(string Owner, string File), WornBy>> FirstWorn = new();

    /// <summary>What tells the looks of one file apart. isModel: the file is the look's model, whose levels are its own; another body's file has none.</summary>
    internal static string LookKey(WornLook look, bool isModel)
    {
        var said = new List<string> { "attach", look.Attach ?? "", "lods" };
        if (isModel) said.AddRange((look.Lods ?? []).Select(f => f.Replace('\\', '/')));
        said.Add("pixelSizes");
        if (isModel) said.AddRange((look.PixelSizes ?? []).Select(s => BitConverter.SingleToUInt32Bits(s == 0 ? 0 : (float)s).ToString("x8", CultureInfo.InvariantCulture)));
        said.Add("materials");
        foreach (var (name, material) in look.Materials.OrderBy(m => Encoding.UTF8.GetBytes(m.Key), Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b))))
        {
            said.Add(name);
            said.Add(material);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', said))))[..8];
    }

    /// <summary>The GUID and the cooked files' name of the model a look shows of a file: its own, or the file's.</summary>
    private static (Guid Model, string Stem, JsonElement? Side) WornModelOf(BlockContext ctx, Lowered low, WornLook look, string owner, string file, string path, bool isModel)
    {
        var plain = (WornModelGuid(owner, file), WornStem(file), (JsonElement?)null);
        var dir = LooksDrawnHere() ? ModFiles.ContentDirectory(ctx.Mod.DirectoryOf(owner)) : "";
        if (dir.Length == 0) return plain;
        isModel |= look.Model is { } model && model.Replace('\\', '/') == file.Replace('\\', '/');
        var end = "-look-" + LookKey(look, isModel);
        var own = BlockIds.Derive(owner, "model", WornModelName(file) + end);
        var side = Path.Combine(dir, "assets", "cooked", plain.Item2 + end + ".model.json");
        if (File.Exists(side) && Served(own, ModelType))
        {
            // A regular glTF can already have this suffix. Check the original name and GUID, then use
            // this same snapshot for the skeleton check even if another cook replaces the file.
            try
            {
                using var input = File.OpenRead(side);
                if (input.Length <= 1 << 20)
                {
                    using var doc = JsonDocument.Parse(input);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("name", out var name) && name.ValueEquals(WornModelName(file))
                        && root.TryGetProperty("guid", out var id) && id.TryGetGuid(out var guid) && guid == own)
                        return (own, plain.Item2 + end, root.Clone());
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
        var here = new WornBy(ctx.Block, look, isModel);
        var first = FirstWorn.GetOrCreateValue(ctx.Mod).AddOrUpdate((owner, file), here, (_, f) => f.Block == here.Block ? here : f);
        if (first.Block != here.Block && !WornAlike(here, first))
            WarnWorn(ctx, low, $"block {ctx.Block}, {path}: {file} is worn by {first.Block} too, with other materials, another attach or other levels, and this look has no cooked model of its own, so both show " +
                "the same one. Run kiln cook. A look in blocks/*.json is found by itself, unless assets/cook.json has a step for the file: then every look needs its line in the steps, as one in code does: " +
                WornStep(look, file, isModel));
        return plain;
    }

    /// <summary>Whether two looks ask for the same model of a file. Levels count only where both looks have some to say.</summary>
    private static bool WornAlike(WornBy a, WornBy b)
    {
        static bool Same<T>(IReadOnlyList<T>? x, IReadOnlyList<T>? y) => x is not { Count: > 0 } || y is not { Count: > 0 } || x.SequenceEqual(y);
        return (a.Look.Attach == null || b.Look.Attach == null || a.Look.Attach == b.Look.Attach)
            && (a.Look.Materials.Count == 0 || b.Look.Materials.Count == 0 || a.Look.Materials.Count == b.Look.Materials.Count
                && a.Look.Materials.All(m => b.Look.Materials.TryGetValue(m.Key, out var other) && other == m.Value))
            && (!a.IsModel || !b.IsModel || Same(a.Look.Lods, b.Look.Lods) && Same(a.Look.PixelSizes, b.Look.PixelSizes));
    }
}
