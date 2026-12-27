// SPDX-License-Identifier: MIT
// The Keys page's sentence about keys that actions share (nothing selected: the side panel's "Shared bindings") says where a key
// is changed at its end: it shows whole in every language Kiln ships, in the four lines the panel gives it.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.Tests;

public sealed class KeysPageSharedTextTests
{
    private static string Locales([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "runtime", "locales"));

    // the game's fonts, a letter's mean width in ems (measured with the font files): Harmonique Display's Latin, Noto Serif's
    // Cyrillic, and the square letters of Japanese, Chinese and Korean
    private static float Ems(char c) => c switch
    {
        ' ' => 0.19f,
        >= '\u2E80' => 1f,
        >= '\u0400' and < '\u0530' => 0.6f,
        _ => 0.5f,
    };

    [Theory]
    [InlineData(1f)]
    [InlineData(1.2f)]  // the player's text size, a step up
    public void The_sentence_shows_whole_in_every_language(float textScale)
    {
        // InfoBody: 24 units, at most four lines, 35 units free at each side of the panel
        var layout = ShellLayout.Compute(1920, 1080, 1, UiGameLook.Tokens);
        var width = SystemSplit.Of(layout.Content, layout.Scale).Info.Width - 2 * 35;
        var cut = new List<string>();
        var files = Directory.GetFiles(Locales(), "*.json").Order(StringComparer.Ordinal).ToList();
        Assert.True(files.Count >= 11, $"{files.Count} languages in {Locales()}");
        foreach (var file in files)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var text = Find(doc.RootElement, "shared_text");
            Assert.False(string.IsNullOrEmpty(text), Path.GetFileName(file));
            var lines = TextFit.Wrap(text!, width, t => t.Sum(Ems) * 24 * textScale);
            if (lines.Length > 4 || lines.Any(l => l.Contains('…'))) cut.Add($"{Path.GetFileName(file)}: {string.Join(" | ", lines)}");
        }
        Assert.True(cut.Count == 0, string.Join('\n', cut));
    }

    private static string? Find(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (e.TryGetProperty(name, out var v)) return v.GetString();
        foreach (var p in e.EnumerateObject())
            if (Find(p.Value, name) is { } found) return found;
        return null;
    }
}
