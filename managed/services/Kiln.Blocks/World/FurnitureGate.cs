// SPDX-License-Identifier: MIT
// A door with a model and an animation of a mod's own is solid on the server, which moves its leaf with that animation: a player's game with another one would
// show a door where none blocks. The rule is the one for authored NPC bodies (NpcBodyGate): HELLO and WELCOME carry "kiln.furniture", a hash of this side's
// working doors as sorted lines "mod:block:fingerprint", their number and the lines that fit (with one line per mod first, "mod:*:hash of its lines", when
// not all of them do: so a big pack that is equal is known to be); the server refuses a game whose doors differ, naming the first,
// and modSync "off" lets it in with a warning (NetHandshakeChecks). Two things are its own. A door counts only from the server's side: what a player's game has
// beyond the server's doors is never placed there, and a door whose pair the server did not take is the game's own there, so neither refuses anybody. And where
// a player's game is let in all the same, it shows the game's own door for each one that is not the server's: both fields of it, or none.
// Nothing of this runs, and no property is sent, until a mod has such a door. A chest's lid is only seen, and is not compared.
using System.Globalization;

namespace Kiln;

internal static class FurnitureGate
{
    internal const string KeyHash = "kiln.furniture", KeyCount = "kiln.furniture.count", KeyList = HandshakeFit.DoorList;

    /// <summary>What the list may take: a HELLO is one frame with every other service's properties, and one too big never arrives.</summary>
    internal const int MaxListBytes = 1024;
    private const string All = "*";   // no block is called that

    /// <summary>A side's working doors: name ("mod:block", and "mod:*" for all of a mod's) to fingerprint. Complete: a mod the list does not
    /// name has no such door there.</summary>
    internal sealed record Doors(string Hash, IReadOnlyDictionary<string, string> Named, bool Complete);

    /// <summary>What another side has of a door of this one. Untold: its list ends before it.</summary>
    private enum Theirs { Same, Other, None, Untold }

    private static int _started;

    /// <summary>The comparison and what a player's game does with the server's state, from the first door on.</summary>
    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        NetHandshakeChecks.Register(new NetHandshakeChecks.Check("door animation", () => Properties(FurnitureMotion.Doors()), client => Difference(FurnitureMotion.Doors(), client))
        {
            Forms = forms => Add(forms, FurnitureMotion.Doors()),
        });
        ContentSync.OnServerState(() => PutBack(FurnitureMotion.Doors(), NetEngine.ServerLink?.Properties));
    }

    /// <summary>This game plays in another server's world.</summary>
    internal static bool InServersWorld() => NetEngine.ServerLink != null;

    private static string Name(FurnitureMotion m) => $"{m.Mod}:{m.Block}";

    private static List<string> Lines(IEnumerable<FurnitureMotion> doors) => [.. doors.Where(m => m.Working).Select(m => $"{Name(m)}:{m.Fingerprint}").Order(StringComparer.Ordinal)];

    private static string AllOf(string mod, IEnumerable<FurnitureMotion> doors) => NpcBodyGate.Hash(Lines(doors.Where(m => m.Mod == mod)))[..16];

    private static Theirs Has(Doors theirs, FurnitureMotion door, IReadOnlyList<FurnitureMotion> mine)
    {
        if (theirs.Named.TryGetValue(Name(door), out var fingerprint)) return fingerprint == door.Fingerprint ? Theirs.Same : Theirs.Other;
        if (theirs.Named.TryGetValue($"{door.Mod}:{All}", out var all)) return all == AllOf(door.Mod, mine) ? Theirs.Same : Theirs.Other;
        return theirs.Complete ? Theirs.None : Theirs.Untold;
    }

    /// <summary>What goes in a HELLO or WELCOME of one frame.</summary>
    internal static IReadOnlyDictionary<string, string> Properties(IReadOnlyList<FurnitureMotion> doors)
    {
        var forms = new HandshakeForms();
        Add(forms, doors);
        return forms.Framed;
    }

    /// <summary><see cref="Properties"/> in both forms: the whole one names every door.</summary>
    internal static void Add(HandshakeForms forms, IReadOnlyList<FurnitureMotion> doors)
    {
        var lines = Lines(doors);
        if (lines.Count == 0) return;
        forms[KeyHash] = NpcBodyGate.Hash(lines);
        forms[KeyCount] = lines.Count.ToString(CultureInfo.InvariantCulture);
        var list = NpcBodyGate.Within(lines, MaxListBytes);
        if (PlayerGraphGate.Split(list).Count < lines.Count)
            list = NpcBodyGate.Within([.. doors.Where(m => m.Working).Select(m => m.Mod).Distinct().Order(StringComparer.Ordinal).Select(mod => $"{mod}:{All}:{AllOf(mod, doors)}"), .. lines], MaxListBytes);
        forms.Set(KeyList, PlayerGraphGate.Join(lines, int.MaxValue, int.MaxValue), list);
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
        // the mods' lines go first: a door's after them says that all of them fitted
        var mods = named.Keys.Count(n => n.EndsWith($":{All}", StringComparison.Ordinal));
        return new(hash, named, mods > 0 ? mods < named.Count
            : int.TryParse(properties!.GetValueOrDefault(KeyCount), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n == lines.Count);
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
            switch (Has(theirs, m, mine))
            {
                case Theirs.Other:
                    return Say(m, $"your game has it from another version of {m.Owner}, or from other files", $"Install the version of {m.Owner} this server has and start your game again with the Kiln launcher, which cooks it (or run kiln cook).");
                case Theirs.None:
                    return Say(m, "your game does not have it", $"Install {m.Owner} and start your game again with the Kiln launcher, which cooks it (or run kiln cook); if you have it, update Kiln to 1.0 or newer, and your game's kiln.log says why it did not take this door.");
                case Theirs.Untold:
                    unknown ??= m;
                    break;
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
            // a door the server's list does not tell about is not known to differ: a server that compares would not have let this game in
            if (m.Working && Has(theirs, m, doors) is Theirs.Same or Theirs.Untold) continue;
            back.Add(("templates", m.Guid, m.Template, FurnitureMotion.ModelField));
            back.Add(("templates", m.Guid, m.Template, FurnitureMotion.GraphField));
        }
        return back;
    }
}
