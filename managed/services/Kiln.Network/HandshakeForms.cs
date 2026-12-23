// SPDX-License-Identifier: MIT
// A handshake's properties in both forms, made from one read of each value (HandshakeParts): the whole, with nothing cut, which a side that
// takes parts gets, and the framed one, with each list within its own budget, which goes in one frame and is all a Kiln 33.x side gets.
namespace Kiln;

internal sealed class HandshakeForms
{
    public readonly Dictionary<string, string> Whole = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Framed = new(StringComparer.Ordinal);
    /// <summary>What the log says if the framed form is what goes (<see cref="HandshakeNotes"/>).</summary>
    public readonly List<Action> Notes = [];

    /// <summary>A value that is the same in both.</summary>
    public string this[string key]
    {
        set => Whole[key] = Framed[key] = value;
    }

    /// <summary>A value the framed form cuts (<paramref name="framed"/>) or has no room for at all (null).</summary>
    public void Set(string key, string whole, string? framed)
    {
        Whole[key] = whole;
        if (framed is null) Framed.Remove(key);
        else Framed[key] = framed;
    }
}

/// <summary>What the log says about a handshake that left something out. While a handshake is being made it is not yet known which form
/// the other side gets, so the lines are held (<see cref="Hold"/>) and said only if it gets the shortened one.</summary>
internal static class HandshakeNotes
{
    [ThreadStatic] private static List<Action>? _held;

    /// <summary>Runs <paramref name="say"/> now, or keeps it while the caller's <see cref="Hold"/> runs.</summary>
    public static void Say(Action say)
    {
        if (_held is { } held) held.Add(say);
        else say();
    }

    /// <summary>Runs <paramref name="make"/> with what it says kept in <paramref name="into"/>.</summary>
    public static T Hold<T>(List<Action> into, Func<T> make)
    {
        var outer = _held;
        _held = into;
        try { return make(); }
        finally { _held = outer; }
    }

    /// <summary>Says the kept lines, or keeps them on for the caller's own <see cref="Hold"/>.</summary>
    public static void Run(List<Action> notes)
    {
        foreach (var say in notes) Say(say);
        notes.Clear();
    }
}
