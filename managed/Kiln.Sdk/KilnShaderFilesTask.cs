// SPDX-License-Identifier: MIT
using System.Text.Json;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>
/// Warns (KILN045) when a block file of the built mod folder names a shader that does not ship: <c>"shader": "x.spv"</c> or
/// <c>{"file": "x.spv"}</c> in blocks/*.json or blocks/generated/*.json. Kiln only says so when the game starts ("not a regular
/// module file"); the build copies <c>shaders/**/*.spv</c> and <c>surfaces/**/*.spv</c> by itself, but not a module elsewhere, nor any for a mod
/// whose own KilnModFolders leaves the folder out. Looks in <see cref="ModFolder"/>, not the project: that is what is deployed and packed.
/// Letter case is no reason to warn: the game finds the file under Windows and under Wine whatever its case.
/// A block of the "materials" section names a surface hook, which another command builds.
/// A warning, never a stop: Kiln draws its own particle instead, and a transparent material keeps the game's grid pattern.
/// </summary>
public sealed class KilnShaderFiles : Microsoft.Build.Utilities.Task
{
    [Required] public string ModFolder { get; set; } = "";
    /// <summary>The project's folder: the warning points at its copy of the block file, and says when it has the shader the mod folder lacks.</summary>
    [Required] public string ProjectDirectory { get; set; } = "";

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public override bool Execute()
    {
        foreach (var sub in new[] { "blocks", "blocks/generated" })
        {
            try
            {
                var folder = Path.Combine(ModFolder, sub);
                if (!Directory.Exists(folder)) continue;
                // the loader takes ".json" in any case, so not a "*.json" pattern (case matters to it on Linux)
                foreach (var file in Directory.GetFiles(folder).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal))
                    Check(file, sub + "/" + Path.GetFileName(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a folder that cannot be listed: nothing to say, and no reason to fail the build
            }
        }
        return true;
    }

    private void Check(string file, string name)
    {
        var shaders = new List<(string Path, bool Surface)>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), Options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var section in doc.RootElement.EnumerateObject())
                if (section.Name != "comment") Shaders(section.Value, section.Name == "materials", shaders);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return;  // the loader says what is wrong with the file
        }
        var source = Path.Combine(ProjectDirectory, name);
        if (!File.Exists(source)) source = file;
        foreach (var (shader, surface) in shaders.Distinct())
            if (Problem(shader, surface) is { } why)
                Log.LogWarning(null, "KILN045", null, source, 0, 0, 0, 0, $"{name} names the shader \"{shader}\", {why}");
    }

    // every "shader" that names a compiled module, wherever a block has one ("comment" is nobody's)
    private static void Shaders(JsonElement e, bool surface, List<(string Path, bool Surface)> into)
    {
        if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) Shaders(x, surface, into);
        if (e.ValueKind != JsonValueKind.Object) return;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Name == "comment") continue;
            if (p.Name == "shader")
            {
                var value = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("file", out var f) ? f : p.Value;
                if (value.ValueKind == JsonValueKind.String && value.GetString() is { } path && path.EndsWith(".spv", StringComparison.OrdinalIgnoreCase))
                    into.Add((path, surface));
            }
            Shaders(p.Value, surface, into);
        }
    }

    private string? Problem(string shader, bool surface)
    {
        // an effect: as Kiln.Blocks' VfxCompiler refuses it; a material: the cook never reads such a file, and serves the material without it
        if (shader.StartsWith('/') || shader.StartsWith('\\') || shader.Contains("..", StringComparison.Ordinal) || shader.Contains(':'))
            return $"which is not a path inside the mod folder: {(surface ? Grid : "Kiln refuses the effect")}. Put the module in the mod's folder and name it relative to that folder, without \"..\".";
        if (Find(ModFolder, shader) is not null) return null;
        return $"which is not in the mod folder ({Path.Combine(ModFolder, shader)}): {(surface ? Grid : "Kiln draws its own particle instead")}. " +
            (Find(ProjectDirectory, shader) is { } own
                ? $"The project has it, but the build does not copy it: add <None Update=\"{own}\" CopyToOutputDirectory=\"PreserveNewest\" /> to the project file."
                : $"Build it with `kiln-vfxcook {(surface ? "surface" : "shader")} build --mod <project folder>`, then build the mod again (docs/kiln/modding/{(surface ? "materials" : "shaders")}.md).");
    }

    private const string Grid = "the material shows the game's grid pattern in its tint instead";

    private static string[] Parts(string path) => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();

    // The file a relative path names under root, spelled as on disk; an exact name wins over one in another case. Listed
    // rather than asked with File.Exists, which minds the case on Linux; the game, a Windows program, does not.
    internal static string? Find(string root, string path)
    {
        var parts = Parts(path);
        var at = Path.GetFullPath(root);
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Directory.Exists(at)) return null;
            var names = Directory.EnumerateFileSystemEntries(at).Select(e => Path.GetFileName(e)!).ToList();
            var name = names.FirstOrDefault(n => n == parts[i]) ??
                names.Order(StringComparer.Ordinal).FirstOrDefault(n => n.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (name is null) return null;
            parts[i] = name;
            at = Path.Combine(at, name);
        }
        return parts.Length > 0 && File.Exists(at) ? string.Join('/', parts) : null;
    }
}
