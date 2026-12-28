// SPDX-License-Identifier: MIT
// Recipes at the game's Gem Forges (1.0): the workshop they share, and whether any is there. The game has no recipe at a Gem
// Forge; Kiln owns one workshop for all of them. kiln.content writes the station "gem-forge" of a definition as that workshop
// (native/services/content/gem_forge_station.h, the same constants); Kiln.Blocks' GemForgeStation gives it to the forges.
using System.Text.Json;

namespace Kiln;

internal static class GemForgeRecipes
{
    /// <summary>The station's name in a recipe.</summary>
    internal const string Station = "gem-forge";
    // kiln-game-value: not a game value: Kiln's own workshop
    internal const string WorkshopGuid = "b4846321-52b5-5aa7-b92c-f8874d9f0f55";
    /// <summary>What kiln.content keeps as such a recipe's station.</summary>
    internal const string Workshop = "workshop:" + WorkshopGuid;
    /// <summary>The Workbench's workshop: the forge's menu copies its tabs, and the game's own forges name it.</summary>
    internal const string Menu = "0x4da88f73";
    /// <summary>The game's Gem Forge item: its name titles the menu.</summary>
    internal const string Item = "_Prop_T7_Player_GemForge";

    /// <summary>The shared workshop's <c>keen::WorkshopId</c>.</summary>
    internal static readonly uint WorkshopId = NewContent.IdOf(Guid.Parse(WorkshopGuid));

    private static volatile int _count;

    /// <summary>The recipes at the Gem Forge this process has, of every mod (and a joined server's). Any thread.</summary>
    internal static int Count => _count;

    /// <summary><see cref="Count"/> changed: on the content service's tick.</summary>
    internal static event Action? Changed;

    internal static bool Is(string? station) => string.Equals(station, Station, StringComparison.OrdinalIgnoreCase);

    /// <summary>From the content service's own look at the definitions, only when it reads the list anyway (they moved): a
    /// game without such a recipe pays one text search then, and nothing at other times.</summary>
    internal static void Read(string definitions)
    {
        var n = definitions.Contains(WorkshopGuid, StringComparison.Ordinal) ? CountIn(definitions) : 0;
        if (n == _count) return;
        _count = n;
        Changed?.Invoke();
    }

    // A recipe counts while its mod is there and the game took it: an "orphaned" one is of a mod that is gone.
    private static int CountIn(string definitions)
    {
        using var doc = JsonDocument.Parse(definitions);
        var n = 0;
        foreach (var e in doc.RootElement.EnumerateArray())
            if (Text(e, "kind") == "recipe" && Text(e, "state") is not ("orphaned" or "error") &&
                e.TryGetProperty("definition", out var d) && d.ValueKind == JsonValueKind.Object &&
                string.Equals(Text(d, "station"), Workshop, StringComparison.OrdinalIgnoreCase)) n++;
        return n;

        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    internal static void ResetForTests()
    {
        _count = 0;
        Changed = null;
    }
}
