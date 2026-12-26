// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln.Host;

internal enum ServerCookKind
{
    /// <summary>No cook recipe or cookable block files at all.</summary>
    None,
    /// <summary>Only client-only recipes/blocks (meshes, worn looks, regions, bone sets/clips, icons): a server never
    /// needs them and never refuses the mod for them.</summary>
    ClientOnly,
    /// <summary>Has recipes or blocks that a dedicated server needs cooked (impact programs, animations/bodies/visuals,
    /// voice-overs, or sound/cue index metadata).</summary>
    ServerNeeded,
}

internal enum ServerCookReason
{
    NotCooked,
    ModChanged,
    GameChanged,
    LastFailed,
    NewerKiln,
    FilesGone,
}

internal sealed record ServerCookJob(
    string Id,
    string Name,
    string Folder,
    string? PackagePath,
    string Identity,
    string? KilnRange,
    ServerCookReason Reason,
    ServerCookHash.CookedModRecord? Last,
    bool HasSoundBlocks,
    bool HasServerLooks,
    bool SoundsOnly,
    IReadOnlyList<string> Recipes);

internal sealed record ServerCookInspection(
    ServerCookKind Kind,
    ServerCookJob? DueJob,
    string? WaitForKilnReason,
    string? SkippedReason);

/// <summary>Classifies mods on a dedicated server (Point 1 &amp; Point 3): skips plain mods and purely client-only
/// recipes (meshes, worn looks, body regions, bone sets/clips) so servers without a due server cook do nothing and
/// never refuse a mod for client-only assets.</summary>
internal static class ServerCookAnalyzer
{
    private const string KilnKeptFrom = "0.2.0-dev.33.28";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    internal static string ReasonText(ServerCookReason reason) => reason switch
    {
        ServerCookReason.NotCooked => "it was not cooked for this server yet",
        ServerCookReason.ModChanged => "the mod changed since its last cook",
        ServerCookReason.GameChanged => "the server build changed since its last cook",
        ServerCookReason.LastFailed => "its last cook failed",
        ServerCookReason.NewerKiln => "it needs a newer Kiln than the one it was cooked with",
        ServerCookReason.FilesGone => "its cooked files are gone or were changed",
        _ => "a cook is due",
    };

    /// <summary>Point 1: one clear kiln.log line naming the mod, why its cook is due, and what the owner can do.</summary>
    internal static string FormatDueLine(ServerCookJob job, string action) =>
        $"cook: mod {job.Id}: cook is due ({ReasonText(job.Reason)}); {action}";

    /// <summary>Inspects one enabled server-side mod folder (or unpacked package folder) and decides whether a server
    /// cook is due.</summary>
    internal static ServerCookInspection Inspect(
        string gameDir,
        string modId,
        string modName,
        string folder,
        string? packagePath,
        bool packageShipsCooked,
        string? kilnRange,
        string? runtimeKilnVersion,
        string gameBuild,
        ServerCookHash.CookedStateDoc cookedState)
    {
        if (packagePath is not null && packageShipsCooked)
            return new ServerCookInspection(ServerCookKind.None, null, null, "package ships assets/cooked");

        if (ServerCookHash.IsLinkOrReparse(folder)) throw new IOException("the mod folder is a link");
        var recipes = FindRecipes(folder);
        var blocks = ScanBlocks(folder);
        if (recipes.Count == 0 && !blocks.HasAnyCookable)
            return new ServerCookInspection(ServerCookKind.None, null, null, null);

        var hasServerNeeded = blocks.HasServerBlocks || blocks.HasSoundBlocks;
        var hasNonSoundServer = blocks.HasServerBlocks;
        var hasClientOnly = blocks.HasClientOnlyLooks;
        var hasTopModelcook = false;

        foreach (var r in recipes)
        {
            var rClass = ClassifyRecipe(folder, r);
            if (rClass.TopTool == "modelcook") hasTopModelcook = true;
            if (rClass.ServerNeeded) hasServerNeeded = true;
            if (rClass.NonSoundServerNeeded) hasNonSoundServer = true;
            if (rClass.ClientOnly) hasClientOnly = true;
        }

        if (!hasServerNeeded)
        {
            return new ServerCookInspection(
                hasClientOnly ? ServerCookKind.ClientOnly : ServerCookKind.None,
                null,
                null,
                hasClientOnly ? "only client-only visuals/meshes/looks (not needed on a dedicated server)" : null);
        }

        if (WaitsForKiln(kilnRange, runtimeKilnVersion) is { } waitWhy)
            return new ServerCookInspection(ServerCookKind.ServerNeeded, null, waitWhy, null);

        var identity = ServerCookHash.ModIdentity(folder);
        cookedState.Mods.TryGetValue(modId, out var last);
        var intact = true;
        if (last is { Ok: true } && last.Identity == identity && last.GameBuild == gameBuild)
        {
            var receipts = ServerCookHash.ReceiptsOf(gameDir, folder);
            intact = receipts.Any(r => r.Files.Count > 0)
                ? receipts.All(r => ServerCookHash.AsMade(folder, r)) && RecipesCovered(folder, recipes, receipts)
                : !last.Files && !ServerCookHash.HasCookedFiles(folder);
        }

        var reason = NeedsCook(last, identity, gameBuild, kilnRange, runtimeKilnVersion, intact)
            ?? LeftOutByAnotherKiln(last, folder, runtimeKilnVersion);

        if (reason is null)
            return new ServerCookInspection(ServerCookKind.ServerNeeded, null, null, null);

        var hasServerLooks = blocks.HasServerBodies && !hasTopModelcook;
        var job = new ServerCookJob(
            Id: modId,
            Name: string.IsNullOrWhiteSpace(modName) ? modId : modName,
            Folder: folder,
            PackagePath: packagePath,
            Identity: identity,
            KilnRange: kilnRange,
            Reason: reason.Value,
            Last: last,
            HasSoundBlocks: blocks.HasSoundBlocks || RecipeHasBlockSounds(folder),
            HasServerLooks: hasServerLooks,
            SoundsOnly: !hasNonSoundServer && (blocks.HasSoundBlocks || recipes.Count > 0),
            Recipes: recipes);

        return new ServerCookInspection(ServerCookKind.ServerNeeded, job, null, null);
    }

    internal static bool RecipesCovered(string folder, IEnumerable<string> recipes, List<ServerCookHash.CookReceipt> receipts)
    {
        foreach (var path in recipes)
        {
            var recipe = Path.GetRelativePath(folder, path).Replace('\\', '/');
            var classification = ClassifyRecipe(folder, path);
            if (!classification.ServerNeeded) continue;
            bool Has(string tool) => receipts.Any(r => r.Recipe == recipe && r.Tool == tool && r.Files.Count > 0);
            if (!Has(classification.TopTool) && !(classification.TopTool == "modelcook" && Has("modelcook.looks"))) return false;
            if (new FileInfo(path).Length > 4L << 20) return false;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (!doc.RootElement.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) continue;
                foreach (var step in steps.EnumerateArray())
                    if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("tool", out var tool) &&
                        tool.ValueKind == JsonValueKind.String && tool.GetString() is "animcook" or "impact" or "soundcook" &&
                        !Has(tool.GetString()!)) return false;
            }
            catch (JsonException) { return false; }
        }
        return true;
    }

    internal static ServerCookReason? NeedsCook(
        ServerCookHash.CookedModRecord? last,
        string identity,
        string gameBuild,
        string? kilnRange,
        string? currentKiln,
        bool filesIntact)
    {
        if (last is null) return ServerCookReason.NotCooked;
        if (last.Identity != identity) return ServerCookReason.ModChanged;
        if (last.GameBuild != gameBuild) return ServerCookReason.GameChanged;
        if (!last.Ok) return ServerCookReason.LastFailed;
        if (kilnRange is not null && AsksNewerKilnThan(kilnRange, last.Kiln, currentKiln)) return ServerCookReason.NewerKiln;
        if (!filesIntact) return ServerCookReason.FilesGone;
        return null;
    }

    private static ServerCookReason? LeftOutByAnotherKiln(ServerCookHash.CookedModRecord? last, string folder, string? currentKiln) =>
        last is not null && currentKiln is not null && last.Kiln != currentKiln &&
        File.Exists(Path.Combine(folder, "assets", "cooked", "left-out.json"))
            ? ServerCookReason.LastFailed
            : null;

    internal static bool AsksNewerKilnThan(string rangeText, string? cookedBy, string? currentKiln)
    {
        if (string.IsNullOrEmpty(currentKiln) || cookedBy == currentKiln) return false;
        if (!VersionRange.TryParse(rangeText, out var range, out _)) return false;
        if (!string.IsNullOrEmpty(cookedBy) && SemVersion.TryParse(cookedBy, out var by))
            return !range.SatisfiesKiln(by) && !range.AdmitsKilnBefore(by);
        return SemVersion.TryParse(KilnKeptFrom, out var kept) && !range.AdmitsKilnBefore(kept);
    }

    internal static string? WaitsForKiln(string? rangeText, string? runtimeKiln)
    {
        if (string.IsNullOrEmpty(rangeText) || string.IsNullOrEmpty(runtimeKiln)) return null;
        if (!VersionRange.TryParse(rangeText, out var range, out _) || !SemVersion.TryParse(runtimeKiln, out var has)) return null;
        return !range.SatisfiesKiln(has) && !range.AdmitsKilnBefore(has)
            ? $"it needs Kiln {rangeText} and this server has Kiln {has}: update Kiln first, then it is cooked"
            : null;
    }

    internal static List<string> FindRecipes(string modDir)
    {
        var list = new List<string>();
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(modDir))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.')) continue;
                var candidate = Path.Combine(sub, "cook.json");
                if (!File.Exists(candidate)) continue;
                if (!ServerCookHash.PlainPathUnder(modDir, candidate))
                    throw new InvalidDataException("a cook recipe is reached through a link");
                list.Add(candidate);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static bool RecipeHasBlockSounds(string modDir)
    {
        var path = Path.Combine(modDir, "assets", "cook.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 4L << 20) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("blockSounds", out _);
        }
        catch { return false; }
    }

    private readonly record struct RecipeClassification(string TopTool, bool ServerNeeded, bool NonSoundServerNeeded, bool ClientOnly);

    private static RecipeClassification ClassifyRecipe(string modDir, string recipePath)
    {
        try
        {
            var info = new FileInfo(recipePath);
            if (info.Length > 4L << 20) return new RecipeClassification("modelcook", true, true, false);
            using var doc = JsonDocument.Parse(File.ReadAllText(recipePath), JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new RecipeClassification("modelcook", true, true, false);
            var topTool = root.TryGetProperty("tool", out var tv) && tv.ValueKind == JsonValueKind.String
                ? tv.GetString()! : "modelcook";
            if (topTool == "impact") return new RecipeClassification("impact", true, true, false);
            if (topTool == "animcook" && (!root.TryGetProperty("steps", out var st0) || st0.ValueKind != JsonValueKind.Array || st0.GetArrayLength() == 0))
            {
                // An animcook recipe may carry player-states.json or blocks animations without explicit steps.
                if (File.Exists(Path.Combine(Path.GetDirectoryName(recipePath)!, "player-states.json")))
                    return new RecipeClassification("animcook", true, true, false);
            }

            if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
                return new RecipeClassification(topTool, topTool != "modelcook", topTool is not ("modelcook" or "soundcook"), topTool == "modelcook");

            var serverNeeded = false;
            var nonSoundServer = false;
            var clientOnly = false;
            foreach (var st in steps.EnumerateArray())
            {
                if (st.ValueKind != JsonValueKind.Object) { serverNeeded = nonSoundServer = true; continue; }
                var tool = st.TryGetProperty("tool", out var stv) && stv.ValueKind == JsonValueKind.String
                    ? stv.GetString()! : topTool;
                var op = st.TryGetProperty("op", out var opv) && opv.ValueKind == JsonValueKind.String
                    ? opv.GetString()! : "";
                if (tool is "animcook" or "impact")
                {
                    serverNeeded = true;
                    nonSoundServer = true;
                }
                else if (tool == "soundcook")
                {
                    serverNeeded = true;
                    if (op == "voiceover") nonSoundServer = true;
                    else clientOnly = true;
                }
                else if (tool == "modelcook")
                {
                    if (op == "visual")
                    {
                        serverNeeded = true;
                        nonSoundServer = true;
                    }
                    else if (op == "model")
                    {
                        if (MayBeBodyStep(st))
                        {
                            serverNeeded = true;
                            nonSoundServer = true;
                        }
                        else if (NeedsGltfMaterialsBlock(modDir, st))
                        {
                            serverNeeded = true;
                            nonSoundServer = true;
                        }
                        else
                        {
                            clientOnly = true;
                        }
                    }
                    else if (op is "worn" or "region" or "boneSet" or "boneClip")
                    {
                        clientOnly = true;
                    }
                    else
                    {
                        // Unknown op: let the cook tool validate and diagnose it.
                        serverNeeded = true;
                        nonSoundServer = true;
                    }
                }
                else
                {
                    serverNeeded = true;
                    nonSoundServer = true;
                }
            }
            return new RecipeClassification(topTool, serverNeeded, nonSoundServer, clientOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Malformed cook.json: treat as server-needed so the cook fails cleanly and logs why.
            return new RecipeClassification("modelcook", true, true, false);
        }
    }

    /// <summary>Matches <c>tools/modelcook/cook/recipe.py::_may_be_a_body</c>: creature body models write
    /// <c>&lt;stem&gt;.model.json</c> metadata needed by Kiln.Blocks on both sides.</summary>
    private static bool MayBeBodyStep(JsonElement st)
    {
        if (!st.TryGetProperty("skeleton", out var sk) || sk.ValueKind != JsonValueKind.String) return false;
        var skeleton = sk.GetString()!;
        if (skeleton == "@player") return false;
        if (skeleton.StartsWith('@') && st.TryGetProperty("attach", out var att) && att.ValueKind != JsonValueKind.Null) return false;
        return true;
    }

    private static bool NeedsGltfMaterialsBlock(string modDir, JsonElement st)
    {
        if (!st.TryGetProperty("materials", out var mv) || mv.ValueKind != JsonValueKind.String || mv.GetString() != "gltf")
            return false;
        var stem = (st.TryGetProperty("stem", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null)
            ?? (st.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() : null)
            ?? (st.TryGetProperty("gltf", out var gv) && gv.ValueKind == JsonValueKind.String ? Path.GetFileNameWithoutExtension(gv.GetString()) : null);
        if (string.IsNullOrEmpty(stem)) return true;
        if (stem.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return true;
        return !File.Exists(Path.Combine(modDir, "blocks", stem + ".materials.json"));
    }

    private readonly record struct BlocksScan(bool HasServerBlocks, bool HasServerBodies, bool HasSoundBlocks, bool HasClientOnlyLooks)
    {
        public bool HasAnyCookable => HasServerBlocks || HasSoundBlocks || HasClientOnlyLooks;
    }

    private static BlocksScan ScanBlocks(string modDir)
    {
        var blocksDir = Path.Combine(modDir, "blocks");
        if (!Directory.Exists(blocksDir)) return default;
        if (!ServerCookHash.PlainPathUnder(modDir, blocksDir)) throw new InvalidDataException("the blocks folder is a link");
        var hasServer = false;
        var hasBodies = false;
        var hasSounds = false;
        var hasClientLooks = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(blocksDir, "*.json"))
            {
                if (Path.GetFileName(file).StartsWith('.')) continue;
                try
                {
                    if (ServerCookHash.IsLinkOrReparse(file)) throw new InvalidDataException("a blocks file is a link");
                    if (new FileInfo(file).Length > 4L << 20) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(file), JsonOptions);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (root.TryGetProperty("sounds", out var snd) && snd.ValueKind == JsonValueKind.Object && snd.EnumerateObject().Any())
                        hasSounds = true;
                    if (HasSectionWithField(root, "animations", "clips"))
                        hasServer = true;
                    if (HasSectionWithField(root, "bodies", "model"))
                    {
                        hasServer = true;
                        hasBodies = true;
                    }
                    foreach (var inlineSec in new[] { "creatures", "npcs" })
                    {
                        if (!root.TryGetProperty(inlineSec, out var sec) || sec.ValueKind != JsonValueKind.Object) continue;
                        foreach (var prop in sec.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                            if (prop.Value.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object &&
                                b.TryGetProperty("model", out var bm) && bm.ValueKind == JsonValueKind.String && bm.GetString()!.Length > 0)
                            {
                                hasServer = true;
                                hasBodies = true;
                            }
                            if (prop.Value.TryGetProperty("animation", out var a) && a.ValueKind == JsonValueKind.Object &&
                                a.TryGetProperty("clips", out var ac) && ac.ValueKind == JsonValueKind.String && ac.GetString()!.Length > 0)
                            {
                                hasServer = true;
                            }
                        }
                    }
                    foreach (var clientSec in new[] { "wornLooks", "armorLooks", "bodyPartLooks", "placedLooks", "bodyRegions", "boneSets", "boneClips", "looks" })
                        if (root.TryGetProperty(clientSec, out var cs) && cs.ValueKind == JsonValueKind.Object && cs.EnumerateObject().Any())
                            hasClientLooks = true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new BlocksScan(hasServer, hasBodies, hasSounds, hasClientLooks);
    }

    private static bool HasSectionWithField(JsonElement root, string section, string field)
    {
        if (!root.TryGetProperty(section, out var sec) || sec.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in sec.EnumerateObject())
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                prop.Value.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0)
                return true;
        return false;
    }
}
