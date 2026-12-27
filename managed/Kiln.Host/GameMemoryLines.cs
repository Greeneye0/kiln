// SPDX-License-Identifier: MIT
namespace Kiln.Host;

/// <summary>What the game's own log lines say about its memory: the graphics memory it holds, and models and textures it had
/// no room for. A line comes on the log's thread, where <see cref="Line"/> only reads and keeps it; <see cref="Drain"/>, with
/// the memory line and never on a game thread, says what came of it (a model's mod is looked up there). Kiln Doctor reads
/// the room warning (crates/kiln-manage, doctor/model_room.rs; the words are pinned in
/// Kiln.Host.Tests/model_room_warnings.txt). <paramref name="roomRanOut"/> is called once, at the first model without room, on
/// the log's thread: a look soon after, so that the warning is in kiln.log if the game does not last the minute.</summary>
internal sealed class GameMemoryLines(Action<string> warn, Func<string, string?> modOf, Func<long> clock, Action? roomRanOut = null)
{
    private const int NamesMax = 1000;
    private const int LookupsMax = 50;  // names looked up in one Drain; the rest wait for the next
    internal const long ModelLineMs = 2000;  // the model's line follows its room line at once
    private readonly object _gate = new();
    private readonly HashSet<int> _onCard = [];           // the memory types that are the card's own
    private readonly Dictionary<int, long> _totals = [];  // what the game holds, by memory type
    private readonly HashSet<string> _noRoom = new(StringComparer.Ordinal);
    private readonly HashSet<string> _textures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);  // failed without a room line
    private readonly List<string> _unchecked = [];  // of those, the ones whose mod is not looked up yet
    private int _pending, _unnamed;
    private long _pendingAt;
    private string? _first;
    private bool _saidRoom, _saidFailed, _ranOut;

    public int ModelsMissed
    {
        get { lock (_gate) return _noRoom.Count + _unnamed; }
    }

    public int TexturesMissed
    {
        get { lock (_gate) return _textures.Count; }
    }

    /// <summary>Null until the game has said which of its memory types are the card's, and held some of one.</summary>
    public long? GameVideo
    {
        get
        {
            lock (_gate)
            {
                long sum = 0;
                var any = false;
                foreach (var type in _onCard)
                    if (_totals.TryGetValue(type, out var total))
                    {
                        sum += total;
                        any = true;
                    }
                return any ? sum : null;
            }
        }
    }

    /// <summary>One line of the game's log, on any thread.</summary>
    public void Line(string text)
    {
        if (text.Contains("device memory '", StringComparison.Ordinal)) Total(text);
        else if (text.Contains("[graphics] Vulkan Memory Type #", StringComparison.Ordinal)) Type(text);
        else if (text.Contains("[render] could not allocate ", StringComparison.Ordinal) &&
                 text.Contains(" bytes of mesh data (free:", StringComparison.Ordinal))  // "voxel mesh data" is the terrain's
        {
            bool first;
            lock (_gate)
            {
                _pending++;
                _pendingAt = clock();
                first = !_ranOut;
                _ranOut = true;
            }
            if (first) roomRanOut?.Invoke();
        }
        else if (Between(text, "[model_loader] Model '", "' could not be loaded!") is { } model) Failed(model);
        else if ((Between(text, "[graphics] Could not create texture '", "'") ??
                  Between(text, "[texture_loader] Failed to create texture id '", "', out of ")) is { } texture)
        {
            lock (_gate)
                if (_textures.Count < NamesMax) _textures.Add(texture);
        }
    }

    private void Failed(string model)
    {
        lock (_gate)
        {
            if (_pending > 0)
            {
                _pending--;
                if (_noRoom.Count < NamesMax) _noRoom.Add(model);
                _first ??= model;
            }
            else if (!_noRoom.Contains(model) && _failed.Count < NamesMax && _failed.Add(model)) _unchecked.Add(model);
        }
    }

    /// <summary>Writes what is due: one warning for models without room (the rest are counted in the memory line), and one
    /// for a mod's model that failed with no room line. One call at a time.</summary>
    public void Drain()
    {
        var sayRoom = false;
        string? first = null;
        string[] unchecked_;
        lock (_gate)
        {
            if (_pending > 0 && clock() - _pendingAt >= ModelLineMs)
            {
                _unnamed += _pending;
                _pending = 0;
            }
            if (!_saidRoom && (_first is not null || _unnamed > 0))
            {
                _saidRoom = sayRoom = true;
                first = _first;
            }
            if (_saidFailed) _unchecked.Clear();  // said once: no more names to look up
            unchecked_ = [.. _unchecked.Take(LookupsMax)];
            _unchecked.RemoveRange(0, unchecked_.Length);
        }
        if (sayRoom)
            warn(first is null ? "model memory: no room for a model: the game's model memory is full, so something is missing in the game"
                : modOf(first) is { } mod ? $"model memory: no room for '{first}' (a model of {mod}): the game's model memory is full, so it is missing in the game"
                : $"model memory: no room for '{first}': the game's model memory is full, so it is missing in the game");
        foreach (var name in unchecked_)
        {
            if (_saidFailed) break;
            if (modOf(name) is not { } mod) continue;
            _saidFailed = true;
            warn($"model memory: the game could not load the model '{name}' (a model of {mod}) and gave no reason");
        }
    }

    private void Type(string text)
    {
        var at = text.IndexOf('#', StringComparison.Ordinal) + 1;
        if (Number(text, at) is not { } type) return;
        lock (_gate)
        {
            if (text.Contains("deviceLocal: true", StringComparison.Ordinal)) _onCard.Add((int)type);
            else _onCard.Remove((int)type);
        }
    }

    private void Total(string text)
    {
        const string key = "total(type:";
        var at = text.LastIndexOf(key, StringComparison.Ordinal);
        if (at < 0 || Number(text, at + key.Length) is not { } type) return;
        var close = text.IndexOf("):", at, StringComparison.Ordinal);
        if (close < 0 || Number(text, close + 2) is not { } total) return;
        // the total ends the line: digits parted in another way than the game's commas would be read as a small number
        if (text.AsSpan(close + 2).Trim().ContainsAnyExcept("0123456789,")) return;
        lock (_gate) _totals[(int)type] = total;
    }

    // The digits at `at`, the game's thousands commas among them; null where there is none.
    private static long? Number(string text, int at)
    {
        long n = 0;
        var digits = 0;
        for (var i = at; i < text.Length && (char.IsAsciiDigit(text[i]) || (text[i] == ',' && digits > 0)) && digits < 18; i++)
            if (text[i] != ',')
            {
                n = n * 10 + (text[i] - '0');
                digits++;
            }
        return digits > 0 ? n : null;
    }

    private static string? Between(string line, string before, string after)
    {
        var from = line.IndexOf(before, StringComparison.Ordinal);
        if (from < 0) return null;
        from += before.Length;
        var to = line.LastIndexOf(after, StringComparison.Ordinal);
        return to > from ? line[from..to] : null;
    }
}
