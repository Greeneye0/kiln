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
    private static int _standIns;

    public static string FilePath => Path.Combine(KilnPaths.State, "content-definitions.json");

    public static void Tick(ulong step)
    {
        if (!NewContent.Available) return;
        try
        {
            var moved = NewContent.DefinitionsMoved(_seen, out var now);
            var version = StandInItems.Version;
            if (!moved && version == _standIns && _last != null && step - _readAt < FullCompareEverySteps) return;
            var json = NewContent.DefinitionsJson();
            var same = json == _last;
            // The JSON can be identical after a stand-in was made and taken back between two reads.
            if (!same || version != _standIns)
            {
                if (StandInItems.Set(StandInsOf(json), version) is not { } taken)
                {
                    _seen = null; // another writer during the copy: retry at the next check
                    return;
                }
                _standIns = taken;
            }
            (_seen, _readAt) = (now, step);
            GemForgeRecipes.Read(json);  // recipes at the Gem Forge came or went
            if (same) return;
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

    /// <summary>As on world load, include a refused item even before its stand-in registers.</summary>
    private static HashSet<uint> StandInsOf(string json)
    {
        var ids = new HashSet<uint>();
        if (!json.Contains("\"placeholder\"", StringComparison.Ordinal) && !json.Contains("\"refused\"", StringComparison.Ordinal)) return ids;
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
            if (((e.TryGetProperty("placeholder", out var p) && p.ValueKind == JsonValueKind.True) ||
                 (e.TryGetProperty("refused", out var r) && r.ValueKind == JsonValueKind.True)) &&
                e.GetProperty("kind").ValueEquals("item") && !e.GetProperty("state").ValueEquals("orphaned") &&
                NewContent.ParseId(e.GetProperty("id").GetString()) is > 0 and var id)
                ids.Add(id);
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
