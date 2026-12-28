// SPDX-License-Identifier: MIT
// Mod look content (char-3-looks, experimental KILNX037): the colours, presets and hairstyles mods define as blocks
// (CharacterColorBlock, CharacterPresetBlock, HairBlock, BeardBlock in Kiln.Blocks). Kiln.Blocks registers each when the mod's
// blocks commit and forgets a mod's when it reloads. CharacterCatalog lists them after the game's entries, Appearance keeps
// them in the look overlay (the game's bytes take each one's vanilla Base) and draws them for Kiln clients, server character
// profiles name them by block name. Ids: a colour's and a preset's are FNV-1a-32 of the block's GUID (BlockIds.Derive of the
// mod, "character-color" or "character-preset" and the block name), a hairstyle's is its item's.
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Kiln;

/// <summary>Who may pick a mod's look content (a <c>CharacterColorBlock</c>, <c>CharacterPresetBlock</c>, <c>HairBlock</c> or
/// <c>BeardBlock</c>) in the game's own screens: the barber, and Kiln's pickers. Mods are never held back: what a mod sets
/// through <see cref="Appearance.Set"/> or <c>Barber.Wear</c> is set. A barber pick the rule refuses is put back (the
/// character keeps what it had), and a refused one a character joins with in the game's bytes (the creator's) gets its base.
/// Kiln's look layer is not checked again: on a client-side character it is carried data, the player's like the character
/// itself. Since 0.2.0-dev.33.18.</summary>
/// <example><code>
/// Unlock = LookUnlock.ModOnly,                                        // a reward the mod hands out
/// Unlock = LookUnlock.Knowledge("my-mod:horns"),                      // a knowledge name (Knowledge.Has)
/// Unlock = LookUnlock.When(c => Vips.Contains(c), "VIP"),                // the mod's own test
/// </code>
/// In <c>blocks/*.json</c>: <c>"unlock": "always"</c>, <c>"mods"</c> or <c>"knowledge:&lt;name&gt;"</c>.</example>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class LookUnlock
{
    private readonly Func<EntityId, bool>? _test;
    private readonly bool _modOnly;

    private LookUnlock(string displayName, Func<EntityId, bool>? test, bool modOnly, string? knowledge)
    {
        DisplayName = displayName;
        _test = test;
        _modOnly = modOnly;
        KnowledgeName = knowledge;
    }

    /// <summary>Kiln's knowledge test (Kiln.Quests' Knowledge.Has, set by Kiln.Blocks): Kiln.Visuals can't reach it itself.</summary>
    internal static Func<EntityId, string, bool>? KnowledgeTest;

    /// <summary>Anyone may pick it (the default).</summary>
    public static LookUnlock Always { get; } = new("Always", null, false, null);

    /// <summary>Only mods give it: Kiln's pickers don't offer it, and a barber pick of it is put back (the game's barber lists
    /// a mod hairstyle for everyone).</summary>
    public static LookUnlock ModOnly { get; } = new("Mods only", null, true, null);

    /// <summary>A character may pick it when <paramref name="test"/> says so (server tick, when the barber's change comes in;
    /// a test that throws refuses).</summary>
    /// <param name="test">True when the character may pick it.</param>
    /// <param name="displayName">What pickers say about the rule (null: "Unlockable").</param>
    /// <returns>The rule.</returns>
    public static LookUnlock When(Func<EntityId, bool> test, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(test);
        return new(string.IsNullOrWhiteSpace(displayName) ? "Unlockable" : displayName, test, false, null);
    }

    /// <summary>A character may pick it when a knowledge name holds for it (<c>Knowledge.Has</c>: a game knowledge name or
    /// a mod's, server tick). <c>blocks/*.json</c>: <c>"unlock": "knowledge:&lt;name&gt;"</c>.</summary>
    /// <param name="name">The knowledge name.</param>
    /// <returns>The rule.</returns>
    public static LookUnlock Knowledge(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var n = name.Trim();
        return new($"Knowledge: {n}", c => KnowledgeTest is { } t
            ? t(c, n)
            : throw new InvalidOperationException("Kiln's knowledge service is not loaded"), false, n);
    }

    /// <summary>The rule's name, never null or empty: "Always", "Mods only", "Knowledge: &lt;name&gt;", or the name
    /// <see cref="When"/> got ("Unlockable" without one).</summary>
    public string DisplayName { get; }

    /// <summary>Anyone, any time: no character has to be asked about.</summary>
    internal bool IsAlways => !_modOnly && _test is null;

    /// <summary>True for <see cref="ModOnly"/>.</summary>
    public bool IsModOnly => _modOnly;

    /// <summary>The knowledge name of a <see cref="Knowledge"/> rule, else null.</summary>
    public string? KnowledgeName { get; }

    /// <summary>Whether <paramref name="character"/> may pick it (a picker's question). <see cref="Always"/>: true;
    /// <see cref="ModOnly"/>: false; a <see cref="When"/> rule: its test (false when it throws).</summary>
    /// <param name="character">The character (a player's entity).</param>
    /// <returns>True when it may.</returns>
    public bool Allows(EntityId character)
    {
        if (_modOnly) return false;
        if (_test is null) return true;
        try { return _test(character); }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"looks: the unlock rule \"{DisplayName}\" failed ({e.GetBaseException().Message}): refused");
            return false;
        }
    }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A mod's colour (CharacterColorBlock).</summary>
/// <param name="Mod">The mod that defines it.</param>
/// <param name="Block">Its block name in <paramref name="Mod"/>.</param>
/// <param name="Id">Its colour id (outside the game's lists).</param>
/// <param name="Name">Its display name.</param>
/// <param name="Kind">The field it colours (skin, hair, beard, eyebrows or eyes).</param>
/// <param name="Color">The colour (hair and beard: at the root).</param>
/// <param name="Tips">Hair and beard: the tips' colour (the gradient runs from <paramref name="Color"/> at the root).</param>
/// <param name="Base">The game colour the game's bytes take; None: the game's colour of the kind closest to it.</param>
/// <param name="Unlock">Who may pick it.</param>
internal sealed record ModColor(string Mod, string Block, uint Id, string Name, CharacterColorKind Kind, Color Color, Color Tips,
    CharacterColorRef Base, LookUnlock Unlock);

// A serialized ItemRef can be either a dotted local name or a handle's game name.
// Qualified references always have exactly one key.
internal sealed record PresetPartBinding(string Key, string? GameName, Action<BodyPartInfo?, bool> Report)
{
    internal bool Matches(string key) => key == Key || (GameName is not null && key.Replace(':', '.') == GameName);
}

/// <summary>A mod's preset (CharacterPresetBlock): <paramref name="Look"/> is the look it gives (its own fields over its Base
/// preset's, no parts), <paramref name="Parts"/> its own body parts, resolved when the block compiled (a mod's part or the
/// game's; <see cref="LookItemRef.None"/> hides the slot; a slot left out is the base preset's). Never Hair or Beard.
/// <paramref name="Places"/> are the mods' places it fills: place (full name) to part (block key or short name).</summary>
internal sealed record ModPreset(string Mod, string Block, uint Id, string Name, string? Group, CharacterPresetRef Base,
    CharacterLook Look, IReadOnlyDictionary<BodyPartSlot, LookItemRef> Parts, string? Preview, JsonElement? Data, LookUnlock Unlock,
    IReadOnlyDictionary<string, string>? Places = null)
{
    // the registry's own copy, made with the entry: the catalog reads it later, whatever becomes of the dictionary given
    public IReadOnlyDictionary<BodyPartSlot, LookItemRef> Parts { get; private init; } = Snapshot(Parts);
    public IReadOnlyDictionary<string, string>? Places { get; private init; } =
        Places is null ? null : new Dictionary<string, string>(Places, StringComparer.Ordinal).AsReadOnly();
    internal IReadOnlyDictionary<BodyPartSlot, PresetPartBinding>? Bindings { get; init; }
    /// <summary>It asks for a tile in the game's own creator and barber (CharacterEditorPresets).</summary>
    internal bool InCreator { get; init; }

    internal ModPreset Bind(BodyPartSlot slot, BodyPartInfo? part)
    {
        var copy = new Dictionary<BodyPartSlot, LookItemRef>(Parts);
        if (part?.Part == slot) copy[slot] = part.Id;
        else copy.Remove(slot);
        return this with { Parts = copy.AsReadOnly() };
    }

    private static IReadOnlyDictionary<BodyPartSlot, LookItemRef> Snapshot(IReadOnlyDictionary<BodyPartSlot, LookItemRef>? parts)
    {
        var copy = new Dictionary<BodyPartSlot, LookItemRef>(parts?.Count ?? 0);
        if (parts is not null)
            foreach (var (slot, item) in parts)
                if (Enum.IsDefined(slot) && slot is not (BodyPartSlot.Hair or BodyPartSlot.Beard)) copy[slot] = item;
        return copy.AsReadOnly();
    }
}

/// <summary>A mod's hairstyle or beard (HairBlock, BeardBlock): its item, the game style it is like (the bytes' base, 0: none
/// known), the colours it is offered in (empty: any), its preview PNG and its block's <c>Name</c> (null: the item's
/// name).</summary>
internal sealed record ModStyle(string Mod, string Block, uint Item, LookItemKind Kind, uint Base, IReadOnlyList<uint> Colors,
    string? Preview, LookUnlock Unlock, string? Name = null);

/// <summary>The registry of mod look content. Any thread.</summary>
internal static class ModLooks
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, ModColor> ColorById = new();
    private static readonly Dictionary<uint, ModPreset> PresetById = new();
    private static readonly Dictionary<uint, ModStyle> StyleById = new();
    private static readonly List<uint> ColorOrder = [], PresetOrder = [], StyleOrder = [];
    /// <summary>Each mod's place among the mods, from its first registration (mod load order): a mod that reloads keeps it.</summary>
    private static readonly Dictionary<string, int> ModRank = new(StringComparer.Ordinal);
    private static int _version;

    /// <summary>Changes with every registration and removal (the catalog's lists and the drawn looks follow it).</summary>
    internal static int Version => Volatile.Read(ref _version);

    private static volatile bool _anyInCreator;
    /// <summary>A preset asks for a tile in the game's creator.</summary>
    internal static bool AnyInCreator => _anyInCreator;

    internal static void Register(ModColor c) => Put(ColorById, ColorOrder, c.Id, c, c.Mod);
    internal static void Register(ModPreset p) => Put(PresetById, PresetOrder, p.Id, p, p.Mod);
    internal static void Register(ModStyle s) => Put(StyleById, StyleOrder, s.Item, s, s.Mod);

    // Body parts may register after the preset, disappear, or come back in another slot. Replace
    // the registry snapshot only. An already applied look keeps its ids, including unavailable ones.
    internal static void PartChanged(string? key, BodyPartInfo? part)
    {
        if (key is null) return;
        List<(PresetPartBinding Binding, BodyPartInfo? Part, bool Ambiguous)>? changed = null;
        lock (Gate)
        {
            foreach (var id in PresetOrder)
            {
                var preset = PresetById[id];
                if (preset.Bindings is not { } bindings) continue;
                foreach (var (slot, binding) in bindings)
                {
                    if (!binding.Matches(key)) continue;
                    var ambiguous = false;
                    var resolved = binding.GameName is null ? part : CharacterCatalog.ResolveDottedPart(binding, out ambiguous);
                    preset = preset.Bind(slot, resolved);
                    PresetById[id] = preset;
                    (changed ??= []).Add((binding, resolved, ambiguous));
                }
            }
            if (changed is not null) Interlocked.Increment(ref _version);
        }
        if (changed is not null)
            foreach (var change in changed) change.Binding.Report(change.Part, change.Ambiguous);
    }

    private static void Put<T>(Dictionary<uint, T> map, List<uint> order, uint id, T value, string mod)
    {
        lock (Gate)
        {
            ModRank.TryAdd(mod, ModRank.Count);
            if (!map.ContainsKey(id)) order.Add(id);
            map[id] = value;
            _anyInCreator = PresetById.Values.Any(static p => p.InCreator);
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Forgets a mod's content (it reloads, or is gone).</summary>
    internal static void Forget(string mod)
    {
        lock (Gate)
        {
            var n = Drop(ColorById, ColorOrder, c => c.Mod == mod) + Drop(PresetById, PresetOrder, p => p.Mod == mod) +
                    Drop(StyleById, StyleOrder, s => s.Mod == mod);
            _anyInCreator = PresetById.Values.Any(static p => p.InCreator);
            if (n > 0) Interlocked.Increment(ref _version);
        }
    }

    private static int Drop<T>(Dictionary<uint, T> map, List<uint> order, Func<T, bool> of)
    {
        var gone = map.Where(kv => of(kv.Value)).Select(kv => kv.Key).ToList();
        foreach (var id in gone) map.Remove(id);
        order.RemoveAll(gone.Contains);
        return gone.Count;
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            ColorById.Clear();
            PresetById.Clear();
            StyleById.Clear();
            ColorOrder.Clear();
            PresetOrder.Clear();
            StyleOrder.Clear();
            ModRank.Clear();
            _anyInCreator = false;
            Interlocked.Increment(ref _version);
        }
    }

    internal static ModColor? Color(uint id)
    {
        if (id == 0) return null;
        lock (Gate) return ColorById.GetValueOrDefault(id);
    }

    internal static ModPreset? Preset(uint id)
    {
        if (id == 0) return null;
        lock (Gate) return PresetById.GetValueOrDefault(id);
    }

    internal static ModStyle? Style(uint item)
    {
        if (item == 0) return null;
        lock (Gate) return StyleById.GetValueOrDefault(item);
    }

    /// <summary>The registered content in mod load order (each mod's place from its first registration, kept when it
    /// reloads), then each mod's blocks in the order it defines them.</summary>
    internal static (ModColor[] Colors, ModPreset[] Presets, ModStyle[] Styles, int Version) Snapshot()
    {
        lock (Gate)
            return ([.. ColorOrder.Select(i => ColorById[i]).OrderBy(c => ModRank[c.Mod])],
                [.. PresetOrder.Select(i => PresetById[i]).OrderBy(p => ModRank[p.Mod])],
                [.. StyleOrder.Select(i => StyleById[i]).OrderBy(s => ModRank[s.Mod])], _version);
    }

    /// <summary>The game colour a mod colour's bytes take: its Base, else the game's colour of the kind closest to it (hair
    /// and beard: the game's hair colours with a gradient). None when the game has none of the kind.</summary>
    internal static CharacterColorRef BaseOf(ModColor c)
    {
        if (!c.Base.IsNone) return c.Base;
        var kind = c.Kind switch
        {
            CharacterColorKind.Beard => CharacterColorKind.Hair,
            _ => c.Kind,
        };
        return CharacterCatalog.Nearest(kind, c.Color)?.Id ?? CharacterColorRef.None;
    }
}
