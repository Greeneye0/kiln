// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

/// <summary>One independently configurable part of a server character.</summary>
public enum CharacterPart
{
    /// <summary>Player journal knowledge, including step requirements, and Kiln quest records.</summary>
    Quests,
    /// <summary>Other player knowledge, such as recipes and lore.</summary>
    Knowledge,
    /// <summary>Level and experience.</summary>
    Level,
    /// <summary>Unlocked skill nodes and available skill points.</summary>
    Skills,
    /// <summary>Carried items, hotbar and ammunition.</summary>
    Inventory,
    /// <summary>Worn gear and equipped items.</summary>
    Equipment,
    /// <summary>Active effects such as food.</summary>
    Buffs,
    /// <summary>The character's appearance.</summary>
    Appearance,
    /// <summary>The character's starting point on this world.</summary>
    Spawn,
    /// <summary>Data mods store through <see cref="CharacterData.Carried"/>.</summary>
    ModData,
}

/// <summary>Where a starting value comes from.</summary>
public enum PartMode
{
    /// <summary>Take this part from the player's character on creation.</summary>
    Keep,
    /// <summary>Start this part as a new character.</summary>
    Reset,
    /// <summary>Use the profile's explicit value.</summary>
    Set,
}

/// <summary>A starting rule. See the server characters guide for each part's named JSON values.</summary>
/// <param name="Mode">Choose which value to use.</param>
/// <param name="Value">The payload of a set rule, otherwise null.</param>
public sealed record PartRule(PartMode Mode, JsonElement? Value = null);

/// <summary>Starting rules applied when a server character is created.</summary>
/// <param name="Name">Stable file name without the extension.</param>
/// <param name="DisplayName">Label for administrators.</param>
/// <param name="Revision">Positive revision recorded on creation.</param>
/// <param name="Parts">Starting rules. Omitted parts use the built-in fresh rules.</param>
public sealed record CharacterProfile(string Name, string DisplayName, int Revision, IReadOnlyDictionary<CharacterPart, PartRule> Parts);

/// <summary>How the server handled one requested part.</summary>
public enum CharacterPartStatus
{
    /// <summary>The part was applied to the candidate character.</summary>
    Applied,
    /// <summary>The server lacks the functionality to apply the part.</summary>
    Unsupported,
    /// <summary>The part could not be applied.</summary>
    Failed,
}

/// <summary>The outcome of applying one rule. A rejected candidate never replaces the character.</summary>
/// <param name="Part">Which rule was evaluated.</param>
/// <param name="Status">Whether this rule was applied.</param>
/// <param name="Reason">The reason for failure or lack of support.</param>
public sealed record CharacterPartResult(CharacterPart Part, CharacterPartStatus Status, string? Reason = null);

/// <summary>The outcome of explicitly clearing the world's shared quest progress.</summary>
/// <param name="Ok">True when the operation completed.</param>
/// <param name="Cleared">Number of records cleared.</param>
/// <param name="Reason">What stopped the reset, if anything.</param>
public sealed record WorldQuestResetResult(bool Ok, int Cleared, string? Reason = null) : IKilnResult;

// Tick-thread bridge. The codec stages all non-upload effects until every requested rule has succeeded.
// current and original are complete, uncompressed game uploads. On a selective reset, absent rules retain current.
// Commit: the journal (quests, knowledge), run before the profile's modData. LookClear: raw appearance data without names
// takes the looks and body parts out of Kiln's carried look overlay (the bytes set every field), run after the journal and
// before modData, so a profile whose modData holds the look layer (a capture) gets that layer back. LookCommit: the overlay
// the profile names (mod styles, colours, presets and body parts; or a reset clearing it; then the body shape), run after
// modData so a modData reset can't wipe the look the profile just named.
internal sealed record CharacterBuild(byte[]? Upload, IReadOnlyList<CharacterPartResult> Parts, Action? Commit = null, uint? Spawn = null,
    Action? LookCommit = null, Action? LookClear = null);

internal interface IServerCharacterCodec
{
    uint? ResolveSpawn(PartRule rule);
    CharacterBuild Build(CharacterKey key, byte[] current, byte[] original, IReadOnlyDictionary<CharacterPart, PartRule> rules);
    IReadOnlyDictionary<CharacterPart, PartRule> Capture(CharacterKey key, byte[] current, uint? scene = null);
    void Validate(CharacterPart part, PartRule rule);
    int? Level(byte[] current);
}

internal static class ServerCharacterParts
{
    internal static IServerCharacterCodec? Codec { get; set; }
    internal static Func<Task<WorldQuestResetResult>>? ResetWorld { get; set; }
}
