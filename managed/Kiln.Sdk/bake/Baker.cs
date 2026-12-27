// SPDX-License-Identifier: MIT
// Runs one mod folder under KilnHarness with the services' recorders on and writes what its code defined into the folder:
// docs/kiln/modding/baked.md. A boot mod's OnBoot runs first through the kit's boot phase (KilnHarness.BootPhase), as at a start: a failure
// there fails the bake; what it staged is not baked (the boot generation has it at every start). Route: the mod's own OnLoad, not attributes read by a generator, because a mod computes its
// definitions (loops over its data, names built from strings, a helper library's builders, blocks compiled from JSON); only
// running the code gives what the game gets at run time.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.TestKit;

namespace Kiln.Sdk.Bake;

/// <summary>One bake: the mod folder it ran, and what it wrote, removed, left alone and could not do.</summary>
internal sealed class BakeResult
{
    public string ModId { get; set; } = "";
    public List<string> Written { get; } = [];
    public List<string> Unchanged { get; } = [];
    public List<string> Removed { get; } = [];
    public List<string> Notes { get; } = [];
    public List<string> Warnings { get; } = [];
}

internal sealed class BakeOptions
{
    /// <summary>Server steps after the mod loaded: its OnLoad, the server's start and what a mod defines in its first steps.
    /// Below 11, the first step at which Kiln's services write their own files.</summary>
    public int Steps { get; init; } = 10;

    /// <summary>Where the harness makes its server folder (default the system's temp folder).</summary>
    public string? TempDirectory { get; init; }

    /// <summary>Make no files, say what would be written (tests and --check).</summary>
    public bool DryRun { get; init; }

    /// <summary>Opt into freezing this build's C# world-table declarations as boot data. Off for existing mods whose
    /// declarations may depend on the running game's configuration, world or available services.</summary>
    public bool WorldTables { get; init; }
}

internal static class Baker
{
    public const string Comment = "baked by the Kiln SDK at build from what the mod defines in code: docs/kiln/modding/baked.md";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions Relaxed = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>What <see cref="KilnUnavailableException"/> says of a capability ("kiln.gamedata is not available: ...").</summary>
    private static readonly System.Text.RegularExpressions.Regex NotHere = new(@"(?<=: |^)([a-z0-9_]+(?:[.-][a-z0-9_]+)+) is not available(?:: | here\.)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The mod id of a folder's kiln.mod.json; null when it has none.</summary>
    internal static string? ModIdOf(string folder) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "kiln.mod.json")), documentOptions: Relaxed)?["id"]?.GetValue<string>() is { Length: > 0 } id ? id : null;

    /// <summary>The three files, relative to the mod folder.</summary>
    public static string QuestsFile(string mod) => Path.Combine("quests", "generated", mod + ".json");
    public static string SkillsFile(string mod) => Path.Combine("skills", GameTree.BakedFileName(mod));
    public static string VfxFile(string mod) => Path.Combine("blocks", "generated", mod + ".json");

    public static BakeResult Run(string modFolder, BakeOptions? options = null)
    {
        options ??= new BakeOptions();
        var result = new BakeResult();
        var folder = Path.GetFullPath(modFolder);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "kiln.mod.json")), documentOptions: Relaxed) as JsonObject
                       ?? throw new InvalidDataException($"{folder}/kiln.mod.json is not a JSON object");
        var id = manifest["id"]?.GetValue<string>() is { Length: > 0 } i ? i : throw new InvalidDataException($"{folder}/kiln.mod.json has no id");
        result.ModId = id;
        if (manifest["entryAssembly"] is null)
        {
            result.Notes.Add("a data-only mod: nothing runs, so nothing is baked");
            Clean(folder, id, result, options);
            return result;
        }
        if ((string?)manifest["side"] == "client")
        {
            result.Notes.Add("a client-only mod: the bake runs a server, which does not load it; nothing is baked");
            Clean(folder, id, result, options);
            return result;
        }

        NativeExport.Baking = true;
        GameTree.Baking = true;
        VfxNative.Baking = true;
        WorldTablesNative.Baking = true;
        WorldTablesNative.ForgetBaked(id);
        GameTree.ForgetBaked(id);
        VfxNative.ForgetBaked(id);
        JsonObject? quests, skills, vfx, tables;
        try
        {
            using var harness = new KilnHarness(new KilnHarnessOptions
            {
                ThrowOnModFault = false,
                CrashReports = false,
                TempDirectory = options.TempDirectory,
                WaitForOtherHarness = TimeSpan.FromMinutes(5),
            });
            // a boot mod: its OnBoot runs first, as at a start (the kit's boot phase); what it stages is in the boot generation of every
            // start, the first included, so nothing of it is baked. A failure there fails the bake with its reason.
            if (manifest["boot"] is { } bootKey && !(bootKey is JsonValue off && off.TryGetValue<bool>(out var on) && !on))
            {
                var run = harness.BootPhase.Run(folder);
                if (!run.Ok)
                    throw new InvalidOperationException($"the OnBoot of {id} fails as it would at a start: {run.Reason}");
                result.Notes.Add(run.Staged.Count == 0
                    ? "a boot mod: its OnBoot staged nothing"
                    : $"a boot mod: its OnBoot staged {string.Join(", ", run.Staged.Select(d => $"{d.Kind}/{d.Key}"))}; they are in the boot generation of every " +
                      "start, the first included, so they are not baked (docs/kiln/modding/baked.md)");
                foreach (var issue in run.Issues) result.Warnings.Add($"OnBoot: {issue.Code} {issue.Kind}/{issue.Key}: {issue.Reason}");
            }
            // Items, recipes and clones are rebuilt by the mod at runtime, not boot-table bake outputs. Let their
            // declarative blocks lower without a game's content registry while recording explicitly opted-in tables.
            // The override lives only on this harness's tick thread and is restored before the harness is disposed.
            using var declarations = options.WorldTables ? new BakeDeclarations(harness) : null;
            var handle = harness.LoadFolder(folder);
            try
            {
                harness.Step(Math.Max(1, options.Steps));
            }
            catch (ModLoadException e)
            {
                // the loader refused it, or its OnLoad threw (most often: it needs a service only the game has): a limit of the bake,
                // not a fault of the mod, so a note and not a warning
                result.Notes.Add($"not baked: the mod does not load without the game ({e.Message}); what its code defines is there from the next " +
                                 "start, as without the bake (docs/kiln/modding/baked.md, \"What is not baked\")");
                Clean(folder, id, result, options);
                return result;
            }
            var needsGame = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var line in harness.LogsOf(id).Concat(harness.Logs.Where(l => l.ModId is null && l.Text.Contains(id, StringComparison.Ordinal))))
                if (line.Level == LogLevel.Error)
                {
                    // KilnUnavailableException's words: the block asked for a service that only the running game has. No fault of the mod's
                    if (NotHere.Match(line.Text) is { Success: true } m) needsGame.Add(m.Groups[1].Value);
                    else result.Warnings.Add($"[{line.Source}] {line.Text}");
                }
            if (needsGame.Count > 0)
                result.Notes.Add($"some of the mod's blocks are made when the game starts, not in a build, which runs no game and so checks only a part of them " +
                                 $"(they need {string.Join(", ", needsGame)}): nothing to repair (docs/kiln/modding/baked.md)");
            if (!handle.IsLoaded)
            {
                result.Notes.Add($"not baked: the mod does not load without the game ({handle.State.ToString().ToLowerInvariant()}: {handle.Error ?? "no reason given"}); " +
                                 "what its code defines is there from the next start, as without the bake (docs/kiln/modding/baked.md, \"What is not baked\")");
                Clean(folder, id, result, options);
                return result;
            }
            quests = QuestsDocument(id);
            skills = SkillsDocument(id, result);
            vfx = VfxDocument(id, folder);
            tables = options.WorldTables ? TablesDocument(id) : null;
            if (!options.WorldTables && WorldTablesNative.BakedDocument(id) is not null)
                result.Notes.Add("C# world-table blocks keep their runtime next-start behavior; set KilnBakeWorldTables=true only for definitions independent of runtime conditions");
        }
        finally
        {
            NativeExport.Baking = false;
            GameTree.Baking = false;
            VfxNative.Baking = false;
            WorldTablesNative.Baking = false;
        }
        Write(folder, id, quests, skills, vfx, result, options);
        Put(folder, "blocks.tables.json", tables, "world tables", result, options);
        RemoveOtherIds(folder, id, result, options);
        return result;
    }

    /// <summary>Nothing baked this time (the mod did not load, a data-only or client-only mod, or the bake failed): what an
    /// earlier bake wrote goes, so it does not win at start over what the code defines now; the author's files stay.</summary>
    internal static void Clean(string folder, string id, BakeResult result, BakeOptions options)
    {
        Write(folder, id, null, null, null, result, options);
        Put(folder, "blocks.tables.json", null, "world tables", result, options);
        RemoveOtherIds(folder, id, result, options);
    }

    /// <summary>Baked files named for another mod id (left from a rename: the start-up builds read every file there under
    /// this mod's name) go; the author's files stay.</summary>
    internal static void RemoveOtherIds(string folder, string id, BakeResult result, BakeOptions options)
    {
        foreach (var (dir, pattern, mine) in new[]
                 {
                     (Path.Combine(folder, "quests", "generated"), "*.json", QuestsFile(id)),
                     (Path.Combine(folder, "skills"), "*.generated.json", SkillsFile(id)),
                     (Path.Combine(folder, "blocks", "generated"), "*.json", VfxFile(id)),
                 })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, pattern).Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(folder, file);
                if (string.Equals(relative, mine, StringComparison.Ordinal) || !IsBaked(folder, relative)) continue;
                if (!options.DryRun) File.Delete(file);
                result.Removed.Add(relative.Replace('\\', '/'));
            }
        }
    }

    /// <summary>The files this bake left in the mod folder ('/'), for the build's own bookkeeping (KilnBake's list).</summary>
    internal static IEnumerable<string> Outputs(BakeResult result) => result.Written.Concat(result.Unchanged).Order(StringComparer.Ordinal);

    /// <summary>What Kiln.Quests would write for the game's journal (Native/NativeExport.cs), with the bake's comment.</summary>
    internal static JsonObject? QuestsDocument(string mod)
    {
        var doc = NativeExport.Document(mod, out _);
        if (doc is null) return null;
        doc["comment"] = Comment;
        // by id, so the same definitions give the same file whatever order Kiln.Quests holds them in (the game's build reads
        // each section by id; the run-time comparison ignores the order)
        foreach (var section in new[] { "npcs", "quests", "dialogues", "guides" })
            if (doc[section] is JsonObject o)
                doc[section] = new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
        return doc;
    }

    internal static JsonObject? SkillsDocument(string mod, BakeResult result)
    {
        var (nodes, problems) = GameTree.BakedOf(mod);
        var edits = GameTree.BakedEditsOf(mod);  // kiln#236: edits of game nodes
        result.Warnings.AddRange(problems);
        if (nodes.Count == 0 && edits.Count == 0) return null;
        var tree = new JsonObject { ["nodes"] = new JsonArray(nodes.Select(n => (JsonNode)n).ToArray()) };
        if (edits.Count > 0) tree["edits"] = new JsonArray(edits.Select(n => (JsonNode)n).ToArray());
        return new JsonObject
        {
            ["format"] = 1,
            ["comment"] = Comment,
            ["gameTree"] = tree,
        };
    }

    /// <summary>The VFX and materials the code handed the builder, less those of the mod's blocks/*.json: kiln.vfx reads those
    /// at boot itself (Kiln.Blocks hands a data file's blocks to the builder too, to learn their status).</summary>
    internal static JsonObject? VfxDocument(string mod, string folder)
    {
        var data = DataBlockNames(folder);
        var doc = new JsonObject { ["format"] = 1, ["comment"] = Comment };
        foreach (var (section, blocks) in VfxNative.BakedOf(mod).OrderBy(kv => kv.Key == "vfx" ? 0 : 1))
        {
            var o = new JsonObject();
            foreach (var (name, block) in blocks.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                if (!data.Contains($"{section}/{name}")) o[name] = block;
            if (o.Count > 0) doc[section] = o;
        }
        return doc.Count > 2 ? doc : null;
    }

    /// <summary>"vfx/&lt;name&gt;" and "materials/&lt;name&gt;" of every blocks/*.json in the folder, whatever the case of
    /// ".json" (as Kiln.Blocks' reader takes them, on Windows and Linux alike).</summary>
    internal static HashSet<string> DataBlockNames(string folder)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var dir = Path.Combine(folder, "blocks");
        if (!Directory.Exists(dir)) return names;
        foreach (var file in Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            // A repeated member reads as its last value, as kiln.vfx takes it at boot (a JsonObject throws on one).
            JsonDocument doc;
            try { doc = JsonDocument.Parse(File.ReadAllText(file), Relaxed); }
            catch (JsonException) { continue; }
            using (doc)
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var section in new[] { "vfx", "materials" })
                        if (doc.RootElement.TryGetProperty(section, out var blocks) && blocks.ValueKind == JsonValueKind.Object)
                            foreach (var block in blocks.EnumerateObject()) names.Add($"{section}/{block.Name}");
        }
        return names;
    }

    internal static JsonObject? TablesDocument(string mod)
    {
        var doc=WorldTablesNative.BakedDocument(mod);
        if(doc is not null) doc["comment"]=Comment;
        return doc;
    }

    private static void Write(string folder, string mod, JsonObject? quests, JsonObject? skills, JsonObject? vfx, BakeResult result, BakeOptions options)
    {
        Put(folder, QuestsFile(mod), quests, "quests (quests/generated)", result, options);
        Put(folder, SkillsFile(mod), skills, "game-tree nodes (skills)", result, options);
        Put(folder, VfxFile(mod), vfx, "VFX and materials (blocks/generated)", result, options);
    }

    /// <summary>Writes one file, removes a stale one the bake wrote, and leaves a file of the author's alone. A file over
    /// what readers of baked files take (BakedFiles.MaxBytes) is not written: they would refuse it, and the next bake would
    /// take it for the author's and leave it stale; an earlier bake's goes then, and the build warns.</summary>
    internal static void Put(string folder, string relative, JsonObject? doc, string what, BakeResult result, BakeOptions options)
    {
        var file = Path.Combine(folder, relative);
        var shown = relative.Replace('\\', '/');
        var exists = File.Exists(file);
        var ours = exists && IsBaked(folder, relative);
        if (exists && !ours)
        {
            if (doc is not null) result.Notes.Add($"{shown} is the mod's own file: left as it is, so its {what} are not baked");
            return;
        }
        if (doc is null)
        {
            if (!ours) return;
            if (!options.DryRun) File.Delete(file);
            result.Removed.Add(shown);
            return;
        }
        var text = doc.ToJsonString(Pretty) + "\n";
        if (System.Text.Encoding.UTF8.GetByteCount(text) > BakedFiles.MaxBytes)
        {
            result.Warnings.Add($"{shown}: its {what} make {System.Text.Encoding.UTF8.GetByteCount(text) >> 20} MiB, more than the {BakedFiles.MaxBytes >> 20} MiB a baked file may hold: not baked, " +
                                "so they are there from the next start (docs/kiln/modding/baked.md)");
            if (ours)
            {
                if (!options.DryRun) File.Delete(file);
                result.Removed.Add(shown);
            }
            return;
        }
        if (ours && BakedFiles.Read(folder, relative, followLinks: false) == text)
        {
            result.Unchanged.Add(shown);
            return;
        }
        if (!options.DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, file, true);
        }
        result.Written.Add(shown);
    }

    /// <summary>A file the bake wrote (its comment says so), read as every reader of baked files reads them (BakedFiles: at
    /// most 4 MiB, no link from the mod's folder down). A file that is not is the author's: never overwritten or removed.</summary>
    internal static bool IsBaked(string folder, string relative)
    {
        try
        {
            return BakedFiles.Read(folder, relative, followLinks: false) is { } text && JsonNode.Parse(text, documentOptions: Relaxed) is JsonObject o && (string?)o["comment"] == Comment;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)  // the last: a key given twice, which the bake never writes
        {
            return false;
        }
    }

    /// <summary>The same for one file, the file itself checked (not the folders above it).</summary>
    internal static bool IsBaked(string file) => IsBaked(Path.GetDirectoryName(Path.GetFullPath(file))!, Path.GetFileName(file));
}
