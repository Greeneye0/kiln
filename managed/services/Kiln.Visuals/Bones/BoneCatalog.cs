// SPDX-License-Identifier: MIT
// The bone sets and bone clips of the loaded mods (blocks boneSets and boneClips, Kiln.Blocks fills this). Numbers are
// FNV-1a 32 of "mod:set" or "mod:clip" in UTF-8, so every game with the mod agrees on them; 0 is no number.
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Kiln;

/// <summary>A line of own bones the game swings (<see cref="BoneSetInfo.Lines"/>). Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
/// <param name="RootBone">The first bone that swings, as the glTF file has it.</param>
/// <param name="TipBone">The last bone of the line.</param>
/// <param name="Wind">How much of the breeze moves it: 0 for none, 1 as the game's cloth is meant to look beside it.</param>
public sealed record SwingingLine(string RootBone, string TipBone, double Wind);

/// <summary>A bone set of a loaded mod: the bones it adds to the player's skeleton (<see cref="CharacterBones.Sets"/>).
/// Since 0.2.0-dev.33.34, not yet seen in a real game.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BoneSetInfo
{
    internal BoneSetInfo(string name, string mod, IReadOnlyList<string> bones, IReadOnlyList<SwingingLine> lines, string displayName)
    {
        Name = name;
        Mod = mod;
        Bones = bones;
        Lines = lines;
        DisplayName = displayName;
    }

    /// <summary>The set's full name, <c>mod:set</c>.</summary>
    public string Name { get; }
    /// <summary>The mod that made it.</summary>
    public string Mod { get; }
    /// <summary>The names of its own bones, as the glTF file has them. A bone of the set is <c>mod:set/bone</c>.</summary>
    public IReadOnlyList<string> Bones { get; }
    /// <summary>The lines of its bones the game swings by itself, each with its wind (<see cref="Visuals.LineWindCapability"/> says whether
    /// this game can show it). Since 0.2.0-dev.33.42 (mod API 0.2.82).</summary>
    public IReadOnlyList<SwingingLine> Lines { get; }
    /// <summary>The set's name as players read it, never empty.</summary>
    public string DisplayName { get; }
    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A bone clip of a loaded mod (<see cref="CharacterBones.Clips"/>). Since 0.2.0-dev.33.34, not yet seen in a real
/// game.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BoneClipInfo
{
    internal BoneClipInfo(string name, string mod, string set, IReadOnlyList<string> bones, float seconds, bool loop, string displayName)
    {
        Name = name;
        Mod = mod;
        Set = set;
        Bones = bones;
        Seconds = seconds;
        Loop = loop;
        DisplayName = displayName;
    }

    /// <summary>The clip's full name, <c>mod:clip</c>: what <see cref="CharacterBones.Play"/> takes.</summary>
    public string Name { get; }
    /// <summary>The mod that made it.</summary>
    public string Mod { get; }
    /// <summary>The full name of the bone set it moves, <c>mod:set</c>; "" when it moves the player's bones only.</summary>
    public string Set { get; }
    /// <summary>The names of the bones it moves (the player's by <c>j17</c> names, a set's own as the glTF file has them).</summary>
    public IReadOnlyList<string> Bones { get; }
    /// <summary>The clip's length in seconds, at speed 1.</summary>
    public float Seconds { get; }
    /// <summary>True when it starts over at its end.</summary>
    public bool Loop { get; }
    /// <summary>The clip's name as players read it, never empty.</summary>
    public string DisplayName { get; }
    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A registered bone set.</summary>
/// <param name="Joints">The joint number of each own bone in the set's skeleton (from the cooked file: empty without it).</param>
/// <param name="Bones">The own bones' names.</param>
/// <param name="Swinging">The own bones the game swings by itself: no clip and no turn moves them.</param>
/// <param name="Cooked">The cooked <c>.kbones</c> file, "" where there is none (a dedicated server, an uncooked mod).</param>
/// <param name="Lines">The swinging lines as the block gives them.</param>
internal sealed record BoneSetEntry(string Mod, string Name, uint Number, string DisplayName, IReadOnlyList<string> Bones,
    IReadOnlyDictionary<string, int> Joints, IReadOnlySet<string> Swinging, string Cooked, string? Was = null,
    IReadOnlyList<SwingingLine>? Lines = null)
{
    public string Full => $"{Mod}:{Name}";
}

/// <summary>A registered bone clip.</summary>
/// <param name="Set">The number of its bone set, 0 for the player's bones only.</param>
/// <param name="MovesPlayer">It has a track on a player bone.</param>
/// <param name="MovesOwn">It has a track on a bone of its set.</param>
/// <param name="Cooked">The cooked <c>.kbclip</c> file, "" where there is none.</param>
internal sealed record BoneClipEntry(string Mod, string Name, uint Number, string DisplayName, uint Set, string SetName,
    IReadOnlyList<string> Bones, float Seconds, bool Loop, float Speed, float Weight, float Fade, int Order,
    bool MovesPlayer, bool MovesOwn, string Cooked, string? Was = null)
{
    public string Full => $"{Mod}:{Name}";
}

internal static class BoneCatalog
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, BoneSetEntry> SetsByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BoneClipEntry> ClipsByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<uint, string> SetNumbers = new(), ClipNumbers = new();
    private static int _version;

    /// <summary>Changes with every registration and removal.</summary>
    internal static int Version => Volatile.Read(ref _version);

    /// <summary>FNV-1a 32 of the UTF-8 bytes of <paramref name="full"/> ("mod:name"). 0 is no number.</summary>
    internal static uint Number(string full)
    {
        var h = 0x811c9dc5u;
        foreach (var b in Encoding.UTF8.GetBytes(full)) h = unchecked((h ^ b) * 0x01000193u);
        return h;
    }

    /// <summary>Takes the number of <paramref name="full"/> for it. Returns the other name that has it (a clash), else null.
    /// A set and a clip have their own numbers.</summary>
    internal static string? Claim(bool clip, uint number, string full)
    {
        lock (Gate)
        {
            var table = clip ? ClipNumbers : SetNumbers;
            if (table.TryGetValue(number, out var other) && other != full) return other;
            table[number] = full;
            return null;
        }
    }

    internal static void Register(BoneSetEntry e)
    {
        lock (Gate)
        {
            SetsByName[e.Full] = e;
            SetNumbers[e.Number] = e.Full;
            _version++;
        }
    }

    internal static void Register(BoneClipEntry e)
    {
        lock (Gate)
        {
            ClipsByName[e.Full] = e;
            ClipNumbers[e.Number] = e.Full;
            _version++;
        }
    }

    /// <summary>A mod's blocks are gone (unloaded, or about to be made again): its sets and clips go, and every playing clip of
    /// theirs with them.</summary>
    internal static void Forget(string mod)
    {
        List<BoneSetEntry> sets;
        List<BoneClipEntry> clips;
        lock (Gate)
        {
            sets = SetsByName.Values.Where(s => s.Mod == mod).ToList();
            clips = ClipsByName.Values.Where(c => c.Mod == mod).ToList();
            foreach (var s in sets) SetsByName.Remove(s.Full);
            foreach (var c in clips) ClipsByName.Remove(c.Full);
            var prefix = mod + ":";
            foreach (var table in new[] { SetNumbers, ClipNumbers })
                foreach (var k in table.Where(p => p.Value.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Key).ToList())
                    table.Remove(k);
            if (sets.Count != 0 || clips.Count != 0) _version++;
        }
        BoneRuntime.OnForgot(clips, [.. sets.Select(s => s.Number)]);
    }

    /// <summary>Tests: forgets everything.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            SetsByName.Clear();
            ClipsByName.Clear();
            SetNumbers.Clear();
            ClipNumbers.Clear();
            _version++;
        }
    }

    /// <summary>A set by its full name, or by the name it had before (<c>was</c>).</summary>
    internal static BoneSetEntry? FindSet(string full)
    {
        lock (Gate)
            return SetsByName.TryGetValue(full, out var s) ? s
                : SetsByName.Values.FirstOrDefault(x => x.Was is { } w && $"{x.Mod}:{w}" == full);
    }

    internal static BoneSetEntry? FindSet(uint number)
    {
        lock (Gate) return SetNumbers.TryGetValue(number, out var n) && SetsByName.TryGetValue(n, out var s) ? s : null;
    }

    internal static BoneClipEntry? FindClip(string full)
    {
        lock (Gate)
            return ClipsByName.TryGetValue(full, out var c) ? c
                : ClipsByName.Values.FirstOrDefault(x => x.Was is { } w && $"{x.Mod}:{w}" == full);
    }

    internal static BoneClipEntry? FindClip(uint number)
    {
        lock (Gate) return ClipNumbers.TryGetValue(number, out var n) && ClipsByName.TryGetValue(n, out var c) ? c : null;
    }

    internal static IReadOnlyList<BoneSetEntry> Sets
    {
        get { lock (Gate) return [.. SetsByName.Values.OrderBy(s => s.Full, StringComparer.Ordinal)]; }
    }

    internal static IReadOnlyList<BoneClipEntry> Clips
    {
        get { lock (Gate) return [.. ClipsByName.Values.OrderBy(c => c.Full, StringComparer.Ordinal)]; }
    }
}
