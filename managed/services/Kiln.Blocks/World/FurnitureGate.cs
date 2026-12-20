// SPDX-License-Identifier: MIT
// A door with a model and an animation of a mod's own is solid on the server, which moves its leaf with that animation: a player's game with another one would
// show a door where none blocks. The rule is the one for authored NPC bodies (NpcBodyGate): HELLO and WELCOME carry "kiln.furniture", a hash of this side's
// working doors as sorted lines "mod:block:fingerprint", their number and the lines that fit; the server refuses a game whose doors differ, naming the first,
// and modSync "off" lets it in with a warning (NetHandshakeChecks). Two things are its own. A door counts only from the server's side: what a player's game has
// beyond the server's doors is never placed there, and a door whose pair the server did not take is the game's own there, so neither refuses anybody. And where
// a player's game is let in all the same, it shows the game's own door for each one that is not the server's: both fields of it, or none.
// Nothing of this runs, and no property is sent, until a mod has such a door. A chest's lid is only seen, and is not compared.
using System.Globalization;

namespace Kiln;

internal static class FurnitureGate
{
    internal const string KeyHash = "kiln.furniture", KeyCount = "kiln.furniture.count", KeyList = "kiln.furniture.list";

    /// <summary>A side's working doors: name ("mod:block") to fingerprint, and whether the list is whole.</summary>
    internal sealed record Doors(string Hash, IReadOnlyDictionary<string, string> Named, bool Complete);

    private static int _started;

    /// <summary>The comparison and what a player's game does with the server's state, from the first door on.</summary>
    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        NetHandshakeChecks.Register(new NetHandshakeChecks.Check("door animation", () => Properties(FurnitureMotion.Doors()), client => Difference(FurnitureMotion.Doors(), client)));
        ContentSync.OnServerState(() => PutBack(FurnitureMotion.Doors(), NetEngine.ServerLink?.Properties));
    }

    /// <summary>This game plays in another server's world.</summary>
    internal static bool InServersWorld() => NetEngine.ServerLink != null;

    private static string Name(FurnitureMotion m) => $"{m.Mod}:{m.Block}";

    private static List<string> Lines(IEnumerable<FurnitureMotion> doors) => [.. doors.Where(m => m.Working).Select(m => $"{Name(m)}:{m.Fingerprint}").Order(StringComparer.Ordinal)];

    /// <summary>What goes in HELLO and WELCOME.</summary>
    internal static IReadOnlyDictionary<string, string> Properties(IReadOnlyList<FurnitureMotion> doors)
    {
        var lines = Lines(doors);
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lines.Count == 0) return d;
        d[KeyHash] = NpcBodyGate.Hash(lines);
        d[KeyCount] = lines.Count.ToString(CultureInfo.InvariantCulture);
        d[KeyList] = NpcBodyGate.Within(lines);
        return d;
    }

    /// <summary>The other side's doors, from its handshake properties. No property (an older Kiln, no such door): none.</summary>
    internal static Doors Of(IReadOnlyDictionary<string, string>? properties)
    {
        var hash = NpcBodyGate.Normal(properties?.GetValueOrDefault(KeyHash));
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hash.Length == 0) return new("", named, true);
        var lines = PlayerGraphGate.Split(properties!.GetValueOrDefault(KeyList, ""));
        foreach (var line in lines)
            if (line.LastIndexOf(':') is > 0 and var at) named[line[..at]] = line[(at + 1)..];
        return new(hash, named, int.TryParse(properties!.GetValueOrDefault(KeyCount), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n == lines.Count);
    }

    /// <summary>On the server: null when a client with these properties has every working door of this server's; else what the player reads.</summary>
    internal static string? Difference(IReadOnlyList<FurnitureMotion> server, IReadOnlyDictionary<string, string> client)
    {
        var mine = server.Where(m => m.Working).ToList();
        if (mine.Count == 0) return null;
        var theirs = Of(client);
        if (theirs.Hash == NpcBodyGate.Hash(Lines(mine))) return null;
        FurnitureMotion? unknown = null;
        foreach (var m in mine)
        {
            if (theirs.Named.TryGetValue(Name(m), out var fingerprint))
            {
                if (fingerprint == m.Fingerprint) continue;
                return Say(m, $"your game has it from another version of {m.Owner}, or from other files", $"Install the version of {m.Owner} this server has and start your game again with the Kiln launcher, which cooks it (or run kiln cook).");
            }
            if (theirs.Complete)
                return Say(m, "your game does not have it", $"Install {m.Owner} and start your game again with the Kiln launcher, which cooks it (or run kiln cook); if you have it, your game's kiln.log says why it did not take this door.");
            unknown ??= m;  // beyond the list the client sent
        }
        return unknown == null ? null : Say(unknown, "your game has too many doors of its own to tell whether it has this one", "Join with the server's mods only.");
    }

    private static string Say(FurnitureMotion m, string what, string then) =>
        $"This server's door \"{m.Block}\" of the mod {m.Mod} opens with an animation of its own, and {what}: the door you see would not be where it blocks. {then} " +
        "(For the server's owner: modSync \"off\" lets such players in, and they see the game's own door there.)";

    /// <summary>On a client: the fields of its doors that are not the server's, to go back to the game's own. Both of a door, or none.</summary>
    internal static IReadOnlyList<(string Section, Guid Entry, string Name, string Field)> PutBack(IReadOnlyList<FurnitureMotion> doors, IReadOnlyDictionary<string, string>? server)
    {
        var theirs = Of(server);
        var back = new List<(string, Guid, string, string)>();
        if (theirs.Hash.Length > 0 && theirs.Hash == NpcBodyGate.Hash(Lines(doors))) return back;
        foreach (var m in doors)
        {
            var named = theirs.Named.TryGetValue(Name(m), out var fingerprint);
            // a door past the end of the server's list is not known to differ: a server that compares would not have let this game in
            if (m.Working && (named ? fingerprint == m.Fingerprint : !theirs.Complete)) continue;
            back.Add(("templates", m.Guid, m.Template, FurnitureMotion.ModelField));
            back.Add(("templates", m.Guid, m.Template, FurnitureMotion.GraphField));
        }
        return back;
    }
}
