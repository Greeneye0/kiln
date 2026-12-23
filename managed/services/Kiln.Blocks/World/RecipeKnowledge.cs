// SPDX-License-Identifier: MIT
// A recipe's "unlock": the requirement of the game's own recipes (keen::KnowledgeQueryData), on a knowledge a mod's quests/*.json declares.
using System.Text.Json;

namespace Kiln;

internal static class RecipeKnowledge
{
    private const string Prefix = "knowledge:";

    public static void Require(BlockContext ctx, Lowered low, string? unlock, string path, Dictionary<string, object> fields)
    {
        if (unlock is null or "always") return;
        if (!unlock.StartsWith(Prefix, StringComparison.Ordinal) || unlock.Length == Prefix.Length)
            throw new BlockError(ctx.Block, path, $"\"{unlock}\": use \"always\" or \"knowledge:<name>\"");
        var name = unlock[Prefix.Length..];
        var colon = name.IndexOf(':');
        var (owner, local) = colon < 0 ? (ctx.Mod.Id, name) : (name[..colon], name[(colon + 1)..]);
        // another mod's knowledge is that mod's to bring to the players
        if (owner == ctx.Mod.Id) ctx.Need(ClientsLevel.Mod, path, "the player's game shows the recipe by a knowledge its own table has to hold");
        var declared = Declared(ctx.Mod.DirectoryOf(owner), local);
        var type = declared?.Type ?? "bool";
        if (type == "flags") throw new BlockError(ctx.Block, path, $"knowledge \"{name}\" is flags: a recipe asks for a bool or a counter");
        var counter = type == "counter";
        fields["knowledgeRequirement.knowledgeOrQueryId"] = NativeQuests.KnowledgeId(owner, local) ?? NativeIds.Knowledge(owner, local);
        fields["knowledgeRequirement.compareValue"] = counter ? 0 : 1;
        fields["knowledgeRequirement.compareOperator"] = counter ? "GreaterThan" : "Equals";
        fields["knowledgeRequirement.type"] = counter ? "SimpleCount" : "SimpleBool";
        // as the quest build asks: the player's own object, except for a knowledge of the world
        fields["knowledgeRequirement.isExplicitPlayerKnowledgeQuery"] = declared?.Scope != "world";
        if (declared != null) return;
        var (mod, block) = (ctx.Mod, ctx.Block);
        low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
        {
            if (NativeQuests.KnowledgeId(owner, local) == null)
                problem($"block {block}: {path}: the quests of \"{owner}\" declare no knowledge \"{local}\": no player gets the recipe");
        }));
    }

    /// <summary>The knowledge as a mod's quests/*.json declares it under "knowledge"; null when no file there does.</summary>
    internal static (string Type, string Scope)? Declared(string directory, string name)
    {
        var quests = directory.Length == 0 ? "" : Path.Combine(directory, "quests");
        if (quests.Length == 0 || !Directory.Exists(quests)) return null;
        foreach (var file in Directory.EnumerateFiles(quests, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("knowledge", out var all)
                    || all.ValueKind != JsonValueKind.Object || !all.TryGetProperty(name, out var k) || k.ValueKind != JsonValueKind.Object) continue;
                string Say(string key, string or) => k.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : or;
                return (Say("type", "bool"), Say("scope", "player"));
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                // the quest build reports a file it cannot read
            }
        }
        return null;
    }
}
