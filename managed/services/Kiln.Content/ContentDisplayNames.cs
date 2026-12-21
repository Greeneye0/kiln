// SPDX-License-Identifier: MIT
// What players call a registry entry (since 0.2.0-dev.31.35): ContentEntry.DisplayName and GameDataEntry.DisplayName. The
// chain is docs/kiln/modding/display-names.md's: the game's text, Kiln's shipped names, the mod's names, a derived name.
namespace Kiln;

internal static class ContentDisplayNames
{
    private const string PerkType = "keen::Perk";

    /// <summary>An item, a recipe, an item's loot data or a drop table. Never throws.</summary>
    internal static (string Name, DisplayNameSource Source) Of(ContentEntry e)
    {
        try
        {
            switch (e.Kind)
            {
                case ContentKind.Items or ContentKind.Loot:
                    return ItemNames.Of(e.Id, null, e.Name);
                case ContentKind.Recipes:
                    var recipe = GameNames.Recipe(e.Id);
                    var first = e.FirstRecipeOutput() ?? (e.Modified ? null : recipe?.FirstOutput);
                    if (first is { IsNone: false } item && ItemNames.Known(item.Value, null) is { } output) return output;
                    if (recipe is { } r && DisplayNames.GameText(r.NameTag) is { } text) return (text, DisplayNameSource.Game);
                    break;
            }
        }
        catch (Exception x) when (x is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException
                                       or KeyNotFoundException)
        {
            // the derived name below
        }
        return (DisplayNames.Derived(e.Name, $"{e.Kind}_{e.Id:x8}"), DisplayNameSource.Derived);
    }

    /// <summary>A gamedata entry: a buff, perk, skill node or item by its game name; the rest derived. In <paramref name="language"/> (null: the
    /// game's text language). Never throws.</summary>
    internal static (string Name, DisplayNameSource Source) Of(GameDataEntry e, string? language = null)
    {
        try
        {
            switch (e.Section)
            {
                case GameDataSection.Buffs:
                    if (!e.IsClone && DisplayNames.EditedBuff(e.Id, false, language) is { } editedBuff)
                        return (editedBuff, DisplayNameSource.Mod);
                    return DisplayNames.Pick(DisplayNames.GameText(GameNameTags.Buffs.Tag(e.Id), language), null, CloneName(e, language), e.Name, $"buff_{e.Id:x8}");
                case GameDataSection.Perks:
                    if (!e.IsClone && DisplayNames.EditedPerk(e.Id, false, language) is { } editedPerk)
                        return (editedPerk, DisplayNameSource.Mod);
                    return DisplayNames.Pick(DisplayNames.GameText(DisplayNames.ResourceNameTag(e.Guid, PerkType), language), null, CloneName(e, language), e.Name,
                        $"perk_{e.Id:x8}");
                case GameDataSection.Skills:
                    return DisplayNames.SkillNode(e.Id, e.Name, language);
                case GameDataSection.Items:
                    return ItemNames.Of(e.Id, null, e.Name, language);
            }
        }
        catch (Exception x) when (x is InvalidOperationException or ArgumentException or NotSupportedException or KilnUnavailableException)
        {
            // the derived name below
        }
        return (DisplayNames.Derived(e.Name, $"{e.Section}_{e.Id:x8}"), DisplayNameSource.Derived);
    }

    // A perk or buff clone's name: the one its mod's definition gives (its texts in the language, else its displayName; null: the player's).
    private static string? CloneName(GameDataEntry e, string? language) =>
        e.IsClone ? GameDataCloneNames.Of(e.Id, GameTextStore.Resolve(language)) : null;
}

/// <summary>The names mods give their perk and buff clones (kiln.gamedata's definitions: <c>displayName</c>, <c>texts</c>),
/// by id. The definitions are read at most every 5 s (one JSON listing from kiln.gamedata).</summary>
internal static class GameDataCloneNames
{
    /// <summary>Tests: what the definitions would say.</summary>
    internal static Func<uint, string, string?>? Override;

    private sealed record Snapshot(long At, Dictionary<uint, string> Definitions);

    private static Snapshot? _snapshot;

    public static string? Of(uint id, string language)
    {
        if (Override is { } o) return o(id, language);
        var s = Volatile.Read(ref _snapshot);
        if (s is null || Environment.TickCount64 - s.At > 5_000)
        {
            var map = new Dictionary<uint, string>();
            foreach (var d in Content.GameDataDefinitions())
                if (d.Section is GameDataSection.Perks or GameDataSection.Buffs && !d.IsPlaceholder) map[d.Id] = d.DefinitionJson;
            Volatile.Write(ref _snapshot, s = new Snapshot(Environment.TickCount64, map));
        }
        return s.Definitions.TryGetValue(id, out var json) ? NameIn(json, language) : null;
    }

    /// <summary>A definition's name in a language: its texts of that language, of its primary language, its displayName,
    /// its texts for every language ("*"), its English texts. Null for none (pure; host-tested).</summary>
    internal static string? NameIn(string definitionJson, string language)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(definitionJson) is not System.Text.Json.Nodes.JsonObject o) return null;
            var texts = o["texts"] as System.Text.Json.Nodes.JsonObject;
            string? Text(string key) => texts?.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?["name"] is
                System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t) ? t : null;
            var dash = language.IndexOf('-');
            return Text(language) ?? (dash > 0 ? Text(language[..dash]) : null) ??
                   (o["displayName"] is System.Text.Json.Nodes.JsonValue d && d.TryGetValue<string>(out var n) && !string.IsNullOrWhiteSpace(n) ? n : null) ??
                   Text("*") ?? Text("en");
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
