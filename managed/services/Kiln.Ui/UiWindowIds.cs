// SPDX-License-Identifier: MIT
// The ImGui id of a Kiln window (0.2.0-dev.33.4). ImGui keeps a window's saved place and size in imgui.ini under the id
// that follows "###" in its name, and skips a window's first-use Position and size (ImGuiCond_FirstUseEver) when the file
// already holds that id. Until 0.2.0-dev.33.3 the id was a process-wide creation counter ("###kiln.w5"): the same number
// meant another window after the mods loaded in another order, or one was added or removed, and the window opened where
// that other window had been. The id now comes from the window's owner and its own name, so it is the same in every
// session, and two live windows never share one.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>Makes the ImGui id of a <see cref="UiWindow"/> from its owner and its key (its
/// <see cref="UiWindowOptions.PlacementId"/>, else the title it was created with), and keeps the ids of the windows that are
/// alive so that two of them never have the same one.</summary>
internal static class UiWindowIds
{
    /// <summary>Every id starts with this (after the "###" that ImGui hashes from).</summary>
    internal const string Prefix = "###kiln.w.";

    // Readable part of the id: the mod's and the window's names cut here (the hash after them keeps long names apart).
    private const int ModChars = 40, KeyChars = 40;

    private static readonly object Lock = new();
    private static readonly HashSet<string> Live = new(StringComparer.Ordinal);

    /// <summary>The key of a window: the placement id, else the title it was created with. A title that carries its own id
    /// ("Orders###orders") is keyed by that id, not by the text before it, so a title in the player's language still gives
    /// one key.</summary>
    internal static string KeyOf(string? placementId, string title)
    {
        if (!string.IsNullOrWhiteSpace(placementId)) return placementId;
        var at = title.LastIndexOf("###", StringComparison.Ordinal);
        return at >= 0 && at + 3 < title.Length ? title[(at + 3)..] : title;
    }

    /// <summary>The id of the window of <paramref name="mod"/> ("kiln" for Kiln's own) named <paramref name="key"/>: the same
    /// text in every session, and the first one a live window does not have. A second window of the same mod and key gets
    /// "~2", a third "~3"; a name is free again when its window is released (<see cref="Release"/>).</summary>
    internal static string Acquire(string mod, string key)
    {
        var baseId = Of(mod, key);
        lock (Lock)
        {
            var id = baseId;
            for (var n = 2; !Live.Add(id); n++) id = baseId + "~" + n.ToString(CultureInfo.InvariantCulture);
            return id;
        }
    }

    /// <summary>Gives <paramref name="id"/> back (the window was removed): the next window of the same name takes it, with
    /// the place and size it saved. Releasing an id twice, or one that was never acquired, does nothing.</summary>
    internal static void Release(string id)
    {
        lock (Lock) Live.Remove(id);
    }

    /// <summary>How many ids are held (tests).</summary>
    internal static int LiveCount
    {
        get { lock (Lock) return Live.Count; }
    }

    /// <summary>Forgets every id held (tests).</summary>
    internal static void ResetForTests()
    {
        lock (Lock) Live.Clear();
    }

    /// <summary>The id before any "~n": "###kiln.w." + the mod + "." + the key, each cut to letters, digits and "-_." and
    /// ended by a hash of the exact mod and key. The name part is for whoever reads imgui.ini; the hash keeps two keys
    /// that read the same ("Orders!" and "Orders?") apart, and keeps a long or odd key (a "#", a "]", a line break, a NUL)
    /// out of the file and out of ImGui's id syntax. The same on every machine and run.</summary>
    internal static string Of(string mod, string key) =>
        Prefix + Slug(mod, ModChars) + "." + Slug(key, KeyChars) + "-" + Hash(mod, key);

    private static string Slug(string text, int most)
    {
        var s = new StringBuilder(Math.Min(text.Length, most));
        foreach (var c in text)
        {
            if (s.Length >= most) break;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.') s.Append(c);
            else if (s.Length > 0 && s[^1] != '_') s.Append('_');  // a run of anything else is one underscore
        }
        return s.Length == 0 ? "window" : s.ToString();
    }

    // FNV-1a, 64 bits, over the mod and the key as UTF-8 with a NUL between them: no .NET hash code (those change between
    // runs), so the id is the same in every session and on every platform. 12 hex digits (48 bits) of it.
    private static string Hash(string mod, string key)
    {
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;
        var h = offset;
        foreach (var b in Encoding.UTF8.GetBytes(mod + "\0" + key))
        {
            h ^= b;
            h *= prime;
        }
        return ((h ^ (h >> 48)) & 0xFFFFFFFFFFFFUL).ToString("x12", CultureInfo.InvariantCulture);
    }
}
