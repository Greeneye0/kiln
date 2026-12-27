// SPDX-License-Identifier: MIT
// The effects each player switched on or off in creative mode (/creative effect <name> on|off, /creative flight, the
// creative menu's switches), kept across sessions and restarts (since 0.2.0-dev.32.37). Creative mode applies them every
// time it is turned on for that player again. Kept by the player's stable identity (their character, else their Steam
// id: the same key as NoClip's return book) in <configDir>/rules/creative-choices.json, beside the server's creative
// preset. Only what the player chose is kept: an effect they never touched follows the preset.
//
// With Creative Mode (the Flame mod "creative") in the same game the player decides which mod does what: an effect they
// switch off in Kiln is left to Creative Mode, and the choice is kept like any other. The one default Kiln picks for them
// is character flight (and NoClip, the same flight): both mods would fly the character, so Kiln's flight starts off while
// Creative Mode runs unless the player turned it on themselves (Creative.FlameDefaults).
using System.Text.Json;

namespace Kiln;

/// <summary>One player's kept choices.</summary>
internal sealed class CreativeChoice
{
    /// <summary>The name the player had when they last chose (for the file's reader).</summary>
    public string Name { get; set; } = "";

    /// <summary>Effect name (<see cref="CreativeEffects"/>) to on or off.</summary>
    public Dictionary<string, bool> Effects { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The character flight mode last picked (/creative flight, the menu's chips); null: the preset's.</summary>
    public CharacterFlightMode? Flight { get; set; }

    /// <summary>When the player last chose (UTC).</summary>
    public DateTime At { get; set; }
}

/// <summary>The file: player key to choices.</summary>
internal sealed class CreativeChoiceBook
{
    public Dictionary<string, CreativeChoice> Players { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>The book's rules (pure but for the file; unit-tested with a file the test owns). Tick thread; the file is
/// read once (the first look) and written off the tick: <paramref name="write"/> (path, text, failed), by default
/// OffTickWriter (one pool worker, through a .tmp and a rename, the newest text wins).</summary>
internal sealed class CreativeChoices(Func<string> path, Action<string, string, Action<Exception>>? write = null,
    int maxPlayers = CreativeChoices.MaxPlayers)
{
    /// <summary>The file's name in the rules folder.</summary>
    public const string FileName = "creative-choices.json";

    /// <summary>At most this many players are kept (the oldest choices go first; tests pass a smaller limit).</summary>
    public const int MaxPlayers = 4096;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private CreativeChoiceBook? _book;
    private string? _loadedFrom;
    private bool _readFailed;

    private volatile string? _problem;

    /// <summary>Why the file could not be read or written last (null: fine). A write that fails off the tick sets it, and
    /// <see cref="Failed"/> hears it.</summary>
    public string? Problem
    {
        get => _problem;
        private set => _problem = value;
    }

    /// <summary>A write that failed off the tick (any thread): the file and why. The choice still holds for the session.</summary>
    public Action<string>? Failed { get; set; }

    /// <summary>The player's kept choices, or null.</summary>
    public CreativeChoice? Get(string? key) => key is not null && Book().Players.TryGetValue(key, out var c) ? c : null;

    /// <summary>The player chose <paramref name="effect"/> on or off (and, for character flight on, <paramref name="flight"/>).
    /// Written off the tick. False when there is no key (the player cannot be told apart from the next one) or the file could
    /// not be read (<see cref="Problem"/>: locked or no access; the choice still holds for the session, and the file is not
    /// written over).</summary>
    public bool Put(string? key, string name, string effect, bool on, CharacterFlightMode? flight = null, DateTime? now = null)
    {
        if (key is null) return false;
        var book = Book();
        if (!book.Players.TryGetValue(key, out var c)) book.Players[key] = c = new CreativeChoice();
        c.Name = name;
        c.Effects[effect] = on;
        if (effect.Equals("character-flight", StringComparison.OrdinalIgnoreCase)) c.Flight = on ? flight ?? c.Flight : null;
        c.At = now ?? DateTime.UtcNow;
        if (book.Players.Count > maxPlayers)
            foreach (var old in book.Players.OrderBy(kv => kv.Value.At).Take(book.Players.Count - maxPlayers).Select(kv => kv.Key).ToList())
                book.Players.Remove(old);
        return Save(book);
    }

    private CreativeChoiceBook Book()
    {
        var file = path();
        if (_book is not null && _loadedFrom == file) return _book;
        _loadedFrom = file;
        try
        {
            _book = File.Exists(file) ? JsonSerializer.Deserialize<CreativeChoiceBook>(File.ReadAllText(file), Json) ?? new() : new();
            // the file is the owner's to edit: "players": null is no players (a throw here left every later choice failing)
            _book.Players = new Dictionary<string, CreativeChoice>((_book.Players ?? []).Where(kv => kv.Value is not null), StringComparer.Ordinal);
            foreach (var c in _book.Players.Values)
            {
                // As with a repeated JSON key, the last setting wins, including a change of letter case.
                var effects = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var (effect, on) in c.Effects ?? []) effects[effect] = on;
                c.Effects = effects;
            }
            Problem = null;
            _readFailed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Problem = $"{file}: {e.Message}";
            _book = new();
            // a file that cannot be read now (locked, no access) is never written over with this session's book; one that
            // is not a book at all (broken JSON) is replaced by the next choice, as any other file Kiln writes
            _readFailed = e is IOException or UnauthorizedAccessException;
        }
        return _book;
    }

    private bool Save(CreativeChoiceBook book)
    {
        if (_readFailed) return false;  // the file is there but could not be read: never replace it with this session's book
        var file = path();
        string text;
        try
        {
            text = JsonSerializer.Serialize(book, Json);  // on the tick: the book is the tick's (a small file, one per choice)
        }
        catch (Exception e) when (e is NotSupportedException or JsonException)
        {
            Problem = $"{file}: {e.Message}";
            return false;
        }
        (write ?? OffTickWriter.Write)(file, text, e =>
        {
            Problem = $"{file}: {e.Message}";
            try { Failed?.Invoke(Problem); }
            catch (Exception) { /* a listener that throws never stops the writer */ }
        });
        return true;
    }
}
