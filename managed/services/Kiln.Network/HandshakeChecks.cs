// SPDX-License-Identifier: MIT
// Other Kiln services' own client/server comparisons in the handshake, as WorldTablesGate and PlayerGraphGate are Kiln.Network's:
// each adds its properties to HELLO and WELCOME, and the server refuses a Kiln client whose properties differ from its own
// (modSync off is the operator's call: the log says what it let in). Kiln.Skills' skill-tree layout is the first (kiln#236: a
// node hidden or added on one side only puts every unlock after it on another node of the other side's tree).
namespace Kiln;

internal static class NetHandshakeChecks
{
    /// <summary>One service's comparison. <paramref name="Properties"/>: what this side sends (any side, any thread the
    /// handshake runs on). <paramref name="Difference"/>: on the server, null when a client with these handshake properties
    /// matches, else what the player reads.</summary>
    internal sealed record Check(string Name, Func<IReadOnlyDictionary<string, string>> Properties,
        Func<IReadOnlyDictionary<string, string>, string?> Difference)
    {
        /// <summary>For a check that cuts a value to fit one frame: adds its properties in both forms, and
        /// <see cref="Properties"/> is then not asked. Without it the same values go in both.</summary>
        public Action<HandshakeForms>? Forms { get; init; }
    }

    private static readonly object Lock = new();
    private static readonly List<Check> Checks = new();

    /// <summary>Adds a comparison; disposing the result takes it away.</summary>
    internal static IDisposable Register(Check check)
    {
        ArgumentNullException.ThrowIfNull(check);
        lock (Lock) Checks.Add(check);
        return new Unregister(check);
    }

    private static Check[] Snapshot()
    {
        lock (Lock) return Checks.ToArray();
    }

    /// <summary>Every check's properties for HELLO / WELCOME. A check that throws adds none (logged).</summary>
    internal static void Add(HandshakeForms forms)
    {
        foreach (var c in Snapshot())
        {
            try
            {
                if (c.Forms is { } both) both(forms);
                else
                    foreach (var (key, value) in c.Properties().ToArray()) forms[key] = value;
            }
            catch (Exception e)
            {
                NetEngine.Log(LogLevel.Warn, $"handshake check {c.Name}: its properties threw: {e.Message}");
            }
        }
    }

    /// <summary>Every check's properties as one frame carries them.</summary>
    internal static Dictionary<string, string> Properties()
    {
        var forms = new HandshakeForms();
        Add(forms);
        return forms.Framed;
    }

    /// <summary>The checks a client with these handshake properties does not pass: (name, what the player reads). A check that
    /// throws is passed (logged): it can't tell.</summary>
    internal static List<(string Name, string Difference)> Differences(IReadOnlyDictionary<string, string> client)
    {
        var list = new List<(string, string)>();
        foreach (var c in Snapshot())
        {
            try
            {
                if (c.Difference(client) is { Length: > 0 } d) list.Add((c.Name, d));
            }
            catch (Exception e)
            {
                NetEngine.Log(LogLevel.Warn, $"handshake check {c.Name} threw: {e.Message}");
            }
        }
        return list;
    }

    private sealed class Unregister(Check check) : IDisposable
    {
        public void Dispose()
        {
            lock (Lock) Checks.Remove(check);
        }
    }
}
