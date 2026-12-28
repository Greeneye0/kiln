// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>
/// Writes every new-content definition (items and recipes of every mod, data pack and server sync, placeholders) to
/// <c>kiln/state/content-definitions.json</c> whenever the list changes, so tools outside the game (the Kiln
/// Launcher's save editor) can name and draw items defined in C# code. Format:
/// <c>{"format": 1, "written": "&lt;RFC 3339 UTC&gt;", "definitions": [ … ]}</c>, the array being exactly
/// <see cref="NewContent.DefinitionsJson"/> (kind, guid, id, name, base, mod, state, displayName, iconFile,
/// placeholder, definition: the normalized data-pack form). Replaced atomically (tmp + rename). Checked every 25 ticks
/// from the content service tick: the list is read only once <see cref="NewContent.DefinitionsMoved"/> says so, and every
/// <see cref="FullCompareEverySteps"/> steps for what that revision leaves out (warnings, errors, icon states).
/// What it read also says which items are stand-ins now (<see cref="StandInItems"/>).
/// </summary>
internal static class DefinitionsExport
{
    internal const ulong FullCompareEverySteps = 1500;
    private static volatile string? _last;  // null: nothing written yet, or the last write failed
    private static ulong? _seen;
    private static ulong _readAt;
    private static int _warned;

    public static string FilePath => Path.Combine(KilnPaths.State, "content-definitions.json");

    public static void Tick(ulong step)
    {
        if (!NewContent.Available) return;
        try
        {
            var moved = NewContent.DefinitionsMoved(_seen, out var now);
            if (!moved && _last != null && step - _readAt < FullCompareEverySteps) return;
            var json = NewContent.DefinitionsJson();
            (_seen, _readAt) = (now, step);
            StandInItems.Set(StandInsOf(json));  // also when the list is the last one: one was made and taken back between two looks
            if (json == _last) return;
            var file = FilePath;
            var text = new StringBuilder(json.Length + 96)
                .Append("{\"format\": 1, \"written\": \"").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
                .Append("\", \"definitions\": ").Append(json).Append("}\n").ToString();
            // written off the tick (HTR, 2026-12-10: a write on the server tick waits for the disk); a write that fails is
            // tried again at a later check, off the tick too
            _last = json;
            OffTickWriter.Write(file, text, e =>
            {
                _last = null;
                Warn(e);
            });
        }
        catch (Exception e)
        {
            Warn(e);
        }
    }

    /// <summary>The ids of the stand-ins in the list. An orphaned entry is of nobody.</summary>
    private static HashSet<uint> StandInsOf(string json)
    {
        var ids = new HashSet<uint>();
        if (!json.Contains("\"placeholder\"", StringComparison.Ordinal)) return ids;  // the usual list: not taken apart
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.TryGetProperty("placeholder", out var p) && p.ValueKind == JsonValueKind.True &&
                e.GetProperty("kind").GetString() == "item" && e.GetProperty("state").GetString() != "orphaned")
                ids.Add(NewContent.ParseId(e.GetProperty("id").GetString()));
        return ids;
    }

    internal static void ResetForTests()
    {
        _last = null;
        _seen = null;
        _readAt = 0;
        _warned = 0;
    }

    private static void Warn(Exception e)
    {
        if (Interlocked.Exchange(ref _warned, 1) != 0) return;
        try { Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Content: could not write {FilePath}: {e.Message}"); } catch { }
    }
}
