// SPDX-License-Identifier: MIT
using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Kiln.Sdk;

/// <summary>
/// Copies into the built mod folder the pictures, models and sounds its JSON files name, whatever folder of the project they
/// lie in (the build copies only the folders of KilnModFolders by itself). Reads the mod folder's files, so also what the bake
/// wrote of C# definitions (blocks/generated). A material's picture that is nowhere is warning KILN049 (the game refuses the
/// material), an effect's is warning KILN050; the other fields' are the linter's (KL501). One line names the project's folders
/// with such files that nothing refers to and that do not ship.
/// </summary>
public sealed class KilnNamedFiles : Microsoft.Build.Utilities.Task
{
    [Required] public string ModFolder { get; set; } = "";
    [Required] public string ProjectDirectory { get; set; } = "";
    /// <summary>KilnModFolders. Empty: the project copies its files itself, and no folder is named as left out.</summary>
    public string PackedFolders { get; set; } = "";
    /// <summary>What the build has put into the mod folder so far (FileWrites): never copied over.</summary>
    public ITaskItem[] Written { get; set; } = [];
    /// <summary>Copies only: no warning about a missing picture, no line about folders. For the turn before the bake.</summary>
    public bool Quiet { get; set; }
    /// <summary>The codes the project makes errors (WarningsAsErrors, MSBuildWarningsAsErrors). MSBuild 18.0 (SDK 10.0.1xx) turns
    /// such a warning into an error but takes this task for a success and packs the mod all the same; an error logged here stops it.</summary>
    public string AsErrors { get; set; } = "";
    /// <summary>The files copied here, for FileWrites: a later build that no longer names one removes it.</summary>
    [Output] public ITaskItem[] Files { get; set; } = [];

    private static readonly string[] Extensions = [".png", ".glb", ".gltf", ".wav", ".flac", ".ogg", ".mp3"];
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };

    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _named = new(StringComparer.Ordinal);  // relative to the mod folder, '/'
    private string _out = "", _project = "";

    public override bool Execute()
    {
        _project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProjectDirectory));
        _out = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(_project, ModFolder)));
        if (_out == _project || !Directory.Exists(_out)) return true;
        foreach (var w in Written) _written.Add(Path.GetFullPath(Path.Combine(_project, w.ItemSpec)));

        foreach (var file in Directory.EnumerateFiles(_out, "*", Deep).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToList())
        {
            var name = Path.GetRelativePath(_out, file).Replace('\\', '/');
            if (Cooked(name) || name.EndsWith(".deps.json", StringComparison.Ordinal) || name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(File.ReadAllBytes(file), Options); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { continue; }  // its reader says what is wrong with it
            using (doc)
            {
                // a path starts at the mod's folder; in assets/ it may start at the file's own (assets.json, cook.json)
                var own = name.Contains('/') ? name[..name.LastIndexOf('/')] : "";
                try
                {
                    Named(doc.RootElement, path => { if (!Take("", path) && own.StartsWith("assets", StringComparison.OrdinalIgnoreCase)) Take(own, path); });
                    if (!Quiet && name.StartsWith("blocks/", StringComparison.OrdinalIgnoreCase)) Missing(doc.RootElement, name);
                }
                catch (InvalidOperationException) { }  // half of a Unicode pair ("\uD800") in a text: no reader takes the file, and it ships as it is
            }
        }

        var copied = new List<ITaskItem>();
        foreach (var name in _named)
        {
            var (from, to) = (Path.Combine(_project, name), Path.Combine(_out, name));
            if (_written.Contains(Path.GetFullPath(to))) continue;
            try
            {
                var (a, b) = (new FileInfo(from), new FileInfo(to));
                if (!b.Exists || a.Length != b.Length || a.LastWriteTimeUtc != b.LastWriteTimeUtc)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, true);
                }
                copied.Add(new TaskItem(to));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.LogError($"cannot copy {name}, which the mod names, into the mod folder: {e.Message}");
            }
        }
        Files = [.. copied];
        if (!Quiet) LeftOut();
        return !Log.HasLoggedErrors;
    }

    // Every text that is a path to a picture, a model or a sound, whatever the field ("comment" is nobody's).
    private static void Named(JsonElement e, Action<string> found)
    {
        if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) Named(x, found);
        else if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject().Where(p => p.Name != "comment")) Named(p.Value, found);
        else if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s && Extensions.Any(x => s.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
            found(s);
    }

    /// <summary>The project's file <paramref name="path"/> (from the folder <paramref name="from"/>) ships. False: the project has none.</summary>
    private bool Take(string from, string path)
    {
        if (Inside(from, path) is not { } name || Cooked(name) || KilnShaderFiles.Find(_project, name) is not { } file) return false;
        // A file whose case differs on disk keeps that spelling: the game finds it either way.
        if (!_named.Add(file)) return true;
        foreach (var part in Parts(Path.Combine(_project, file)))
            Take(file.Contains('/') ? file[..file.LastIndexOf('/')] : "", part);
        return true;
    }

    // The buffers and pictures a glTF keeps beside it.
    private static IEnumerable<string> Parts(string file)
    {
        var binary = file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);
        if (!binary && !file.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)) return [];
        var parts = new List<string>();
        try
        {
            byte[] json;
            if (binary)
            {
                using var f = new BinaryReader(File.OpenRead(file));
                var head = f.ReadBytes(20);  // magic, version, length; the first chunk's length and type: the JSON
                if (head.Length < 20 || !head.AsSpan(0, 4).SequenceEqual("glTF"u8)) return [];
                var length = BitConverter.ToUInt32(head, 12);
                if (length > f.BaseStream.Length - 20) return [];
                json = f.ReadBytes((int)length);
            }
            else json = File.ReadAllBytes(file);
            using var doc = JsonDocument.Parse(json);
            foreach (var list in new[] { "buffers", "images" })
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(list, out var all) && all.ValueKind == JsonValueKind.Array)
                    foreach (var x in all.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.Object && x.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String &&
                            uri.GetString() is { } s && !s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                            parts.Add(Uri.UnescapeDataString(s));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }  // the cook says what is wrong with it
        return parts;
    }

    private void Missing(JsonElement root, string file)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        foreach (var (section, what) in new[] { ("materials", "material"), ("vfx", "effect") })
            if (root.TryGetProperty(section, out var blocks) && blocks.ValueKind == JsonValueKind.Object)
                foreach (var block in blocks.EnumerateObject())
                    Pictures(block.Value, "", (field, path) =>
                    {
                        if (Problem(path) is not { } why) return;
                        var source = Path.Combine(_project, file);
                        if (!File.Exists(source)) source = Path.Combine(_out, file);  // the bake's: made of the mod's code
                        var text = $"{what} \"{block.Name}\", {field}: \"{path}\" {why}";
                        if (section == "materials")
                        {
                            text += " The game will refuse this one material; the rest of the mod works.";
                            if (AsErrors.Split([';', ',', ' ', '\n', '\r', '\t']).Contains("KILN049", StringComparer.OrdinalIgnoreCase)) Log.LogError(null, "KILN049", null, source, 0, 0, 0, 0, text);
                            else Log.LogWarning(null, "KILN049", null, source, 0, 0, 0, 0, text);
                        }
                        else Log.LogWarning(null, "KILN050", null, source, 0, 0, 0, 0, text);
                    });
    }

    private static void Pictures(JsonElement e, string at, Action<string, string> found)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var x in e.EnumerateArray()) Pictures(x, $"{at}[{i++}]", found);
        }
        else if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject().Where(p => p.Name != "comment")) Pictures(p.Value, at.Length == 0 ? p.Name : $"{at}.{p.Name}", found);
        else if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s && s.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            found(at, s);
    }

    private string? Problem(string path)
    {
        if (path.Contains("..", StringComparison.Ordinal) || Inside("", path) is not { } name)
            return "is not a path inside the mod's folder. Put the picture in the project folder and name it relative to that folder, without \"..\".";
        if (Cooked(name) || KilnShaderFiles.Find(_project, name) is not null || KilnShaderFiles.Find(_out, name) is not null) return null;
        var like = Near(name);
        return $"is not there ({Path.Combine(_project, name)}). Paths start at the project folder: put the picture there or correct the name." + (like is null ? "" : $" Did you mean \"{like}\"?");
    }

    // The project's picture with the most similar path, when it is similar at all.
    private string? Near(string name) => Directory.EnumerateDirectories(_project).Where(d => !Build(d)).SelectMany(d => Directory.EnumerateFiles(d, "*.png", Deep))
        .Select(f => Path.GetRelativePath(_project, f).Replace('\\', '/'))
        .Select(f => (File: f, Off: Math.Min(Distance(f, name), Path.GetFileName(f).Equals(Path.GetFileName(name), StringComparison.OrdinalIgnoreCase) ? 1 : int.MaxValue)))
        .Where(x => x.Off <= 3).OrderBy(x => x.Off).ThenBy(x => x.File, StringComparer.Ordinal).Select(x => x.File).FirstOrDefault();

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var change = corner + (char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1);
                corner = row[j];
                row[j] = Math.Min(change, Math.Min(row[j], row[j - 1]) + 1);
            }
        }
        return row[b.Length];
    }

    private void LeftOut()
    {
        if (PackedFolders.Trim().Length == 0) return;
        var packed = PackedFolders.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = new List<string>();
        foreach (var folder in Directory.EnumerateDirectories(_project).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            var inMod = Path.Combine(_out, name) + Path.DirectorySeparatorChar;
            if (packed.Contains(name) || Build(folder) || _named.Any(n => n.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)) ||
                _written.Any(w => w.StartsWith(inMod, StringComparison.OrdinalIgnoreCase))) continue;
            var count = Directory.EnumerateFiles(folder, "*", Deep).Count(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
            if (count > 0) left.Add($"{name}/ ({count} file{(count == 1 ? "" : "s")})");
        }
        if (left.Count > 0)
            Log.LogMessage(MessageImportance.High, $"{Path.GetFileName(_project)}: not packed: {string.Join(", ", left)}: pictures, models or sounds that no JSON file of the mod names. " +
                "If the mod's code opens them, add <None Update=\"<folder>/**\" CopyToOutputDirectory=\"PreserveNewest\" /> to the project file.");
    }

    // A folder of the build's or of a tool's, not of the mod's: bin, obj, .git, the output, another project.
    private bool Build(string folder) => Path.GetFileName(folder) is var name && (name.StartsWith('.') || name.ToLowerInvariant() is "bin" or "obj" or "node_modules") ||
        (_out + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Directory.EnumerateFiles(folder, "*.csproj").Any();

    // Made of the player's own game on each player's machine, and never shipped.
    private static bool Cooked(string name) => name.Split('/').Contains("cooked", StringComparer.OrdinalIgnoreCase);

    /// <summary><paramref name="path"/>, written from the folder <paramref name="from"/>, relative to the mod's folder. Null: not inside it.</summary>
    private static string? Inside(string from, string path)
    {
        path = path.Replace('\\', '/');
        if (path.StartsWith('/') || path.Contains(':') || path.Contains('\0')) return null;
        var parts = new List<string>(from.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var p in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".") continue;
            if (p != "..") parts.Add(p);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }
        return parts.Count == 0 ? null : string.Join('/', parts);
    }
}
