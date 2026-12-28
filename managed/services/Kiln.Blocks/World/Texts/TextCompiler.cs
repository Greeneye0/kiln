// SPDX-License-Identifier: MIT
// PropBlock.Texts and InteractBlock.Write, checked and handed to PlacedTextRules once the block is made (since 1.0).
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    private const int TextTriedLetters = 500;
    private const float TextTriedMetres = 64;

    private static BlockHandle? DefinePlacedTexts<T>(BlockContext ctx, Lowered low, T block, BlockHandle? made) where T : class, IBlock
    {
        if (block is not PropBlock b || made is null) return made;
        var places = b.Texts is { Count: > 0 } written ? CompileTexts(ctx, written) : null;
        if (b.OnInteract != null && ctx.Part(b.OnInteract, "onInteract").Write is { } write && places?.Any(p => p.Name == write) != true)
            throw new BlockError(ctx.Block, "onInteract.write", places is null
                ? $"\"{write}\" is a text place, and the block has none: give it texts"
                : $"no text place \"{write}\" in texts: {string.Join(", ", places.Select(p => $"\"{p.Name}\""))}");
        if (places != null) low.Json["texts"] = TextsJson(places);
        var (mod, template, item, shown) = (ctx.Mod.Id, made.PlacedBy(b), made.Id, ctx.Block);
        low.AfterCommit(() => PlacedTextRules.SetKind(mod, template, item, shown, places));
        return made;
    }

    private static IReadOnlyList<TextPlace> CompileTexts(BlockContext ctx, IReadOnlyList<TextPlace> texts)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < texts.Count; i++)
        {
            var (at, place) = ($"texts[{i}]", texts[i]);
            if (place is null) throw new BlockError(ctx.Block, at, "a text place needs its position and size");
            if (place.Problem() is { } wrong) throw new BlockError(ctx.Block, $"{at}.{wrong.Field}", wrong.Why);
            if (!names.Add(place.Name)) throw new BlockError(ctx.Block, $"{at}.name", $"two text places are called \"{place.Name}\": the second needs a name of its own");
            if (place.MaxLetters > TextTriedLetters) ctx.Warn($"{at}.maxLetters", $"{place.MaxLetters} letters on one thing: up to {TextTriedLetters} is what was tried");
            if (place.SeenFrom > TextTriedMetres) ctx.Warn($"{at}.seenFrom", $"seen from {place.SeenFrom} m: up to {TextTriedMetres} is what was tried, and the game may draw the thing itself only nearer");
            if (place.At.Length() > 100 || place.Width > 100 || place.Height > 100 || place.LetterSize > 100 || place.SmallestLetters > 100 ||
                place.Lines > 1000 || place.DepthBias > 1)
                ctx.Warn(at, "outside the usual size, offset, line count or depth range: check the text on the placed model, including through a wall");
        }
        return [.. texts];
    }

    private static JsonArray TextsJson(IReadOnlyList<TextPlace> places) => new(places.Select(p => (JsonNode)new JsonObject
    {
        ["name"] = p.Name,
        ["at"] = new JsonArray(p.At.X, p.At.Y, p.At.Z),
        ["width"] = p.Width,
        ["height"] = p.Height,
        ["lines"] = p.Lines,
        ["maxLetters"] = p.MaxLetters,
        ["glows"] = p.Glows,
        ["formatting"] = p.Formatting,
        ["nightBrightness"] = p.NightBrightness,
    }).ToArray());
}
