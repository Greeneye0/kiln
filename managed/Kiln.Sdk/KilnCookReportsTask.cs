// SPDX-License-Identifier: MIT
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;

namespace Kiln.Sdk;

/// <summary>
/// KilnPack's clean-up of the cook's reports in the package it stages (<c>assets/cooked/**/cook-report*.json</c> and <c>*.report.json</c>). A mod that ships its
/// cooked files ships them too, and a cook before 0.2.0-dev.33.28 wrote full folders into them: the recipe, the game's archive, the sound
/// helper, and whatever a message named, with the account's name in them. Only names and paths in the mod stay. The author's own files are
/// not touched, a report with nothing to take out is packed byte for byte, and what a cook reads back to know whether it is due (hashes,
/// the mod's own relative paths) is never changed.
/// </summary>
public sealed class KilnCookReports : Microsoft.Build.Utilities.Task
{
    /// <summary>The folder the package is staged in.</summary>
    [Required] public string Root { get; set; } = "";

    // A home folder inside a sentence: an account's name may hold spaces when a separator follows it.
    private static readonly Regex Home = new(@"(?:[A-Za-z]:[\\/]+Users|/home|/Users)[\\/]+(?:[^\\/'""\r\n]+(?=[\\/])|[^\\/'""\s]+)",
        RegexOptions.CultureInvariant);

    public override bool Execute()
    {
        var cooked = Path.Combine(Root, "assets", "cooked");
        if (!Directory.Exists(cooked)) return true;
        // a recipe's report, and the one a single step writes (modelcook.py cook)
        var reports = Directory.EnumerateFiles(cooked, "*.json", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) is var name
            && (name.StartsWith("cook-report", StringComparison.Ordinal) || name.EndsWith(".report.json", StringComparison.Ordinal)));
        foreach (var file in reports.ToList())
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject report) continue;
                var folders = Folders(report);
                var changed = Shorten(report, "recipe", 2) | Shorten(report["manifest"], "file", 2)
                    | Shorten(report["game"], "kfc", 1) | Shorten(report["native"], "path", 1);
                changed |= Scrub(report, folders);
                if (!changed) continue;
                File.SetAttributes(file, FileAttributes.Normal);  // the staged copy of a read-only file is read-only
                File.WriteAllText(file, report.ToJsonString(new JsonSerializerOptions
                    { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.LogWarning(null, "KILN046", null, file, 0, 0, 0, 0,
                    $"{Path.GetRelativePath(Root, file)} does not read ({e.Message}): it is packed as it is, and may name folders of this computer. Cook again");
            }
        }
        return true;
    }

    /// <summary>A full path in <paramref name="key"/> becomes its last <paramref name="keep"/> names.</summary>
    private static bool Shorten(JsonNode? at, string key, int keep)
    {
        if (at is not JsonObject o || o[key] is not JsonValue v || !v.TryGetValue(out string? path) || !IsFull(path)) return false;
        o[key] = string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).TakeLast(keep));
        return true;
    }

    private static bool IsFull(string path) => path.StartsWith('/') || path.StartsWith('\\') || (path.Length > 2 && path[1] == ':');

    /// <summary>The mod's folder and the game's as this report names them, on any drive or share, each with what stands for it in a text: the
    /// mod's own paths begin in the mod, the game's with "&lt;game&gt;" (as the cook writes them since 0.2.0-dev.33.28).</summary>
    private static List<(Regex Folder, string Token)> Folders(JsonObject report)
    {
        var found = new List<(string Folder, string Token)>();
        void Add(JsonNode? at, string key, int names, string token)
        {
            if (at is not JsonObject o || o[key] is not JsonValue v || !v.TryGetValue(out string? path) || !IsFull(path)) return;
            var end = path.Length;
            for (var i = 0; i < names && end > 0; i++) end = path.LastIndexOfAny(['/', '\\'], end - 1);
            if (end > 1 && path[end - 1] != ':') found.Add((path[..end], token));  // no root
        }
        Add(report, "recipe", 2, "");
        Add(report["game"], "kfc", 1, "<game>/");
        return found.OrderByDescending(f => f.Folder.Length).Select(f => (Matcher(f.Folder), f.Token)).ToList();
    }

    /// <summary>A folder with the separator behind it, however its separators are written (an error message doubles a Windows path's).</summary>
    private static Regex Matcher(string folder)
    {
        const string separator = @"[\\/]+";
        var names = folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
        return new Regex(@"(?<![\w-])" + (folder[0] is '/' or '\\' ? separator : "") + string.Join(separator, names) + separator,
            RegexOptions.CultureInvariant | (folder[0] == '/' ? RegexOptions.None : RegexOptions.IgnoreCase));
    }

    /// <summary>The mod's and the game's folder leave any text, and home folders become "~". Keys stay: a report's sources are read back by them.</summary>
    private static bool Scrub(JsonNode node, List<(Regex Folder, string Token)> folders)
    {
        var changed = false;
        var children = node switch
        {
            JsonObject o => o.Select(p => (Value: p.Value, Set: (Action<string>)(s => o[p.Key] = s))).ToList(),
            JsonArray a => a.Select((value, i) => (Value: value, Set: (Action<string>)(s => a[i] = s))).ToList(),
            _ => [],
        };
        foreach (var (value, set) in children)
        {
            if (value is JsonValue v && v.TryGetValue(out string? text))
            {
                var clean = Home.Replace(folders.Aggregate(text, (t, f) => f.Folder.Replace(t, f.Token)), "~");
                if (clean == text) continue;
                set(clean);
                changed = true;
            }
            else if (value is not null) changed |= Scrub(value, folders);
        }
        return changed;
    }
}
