// SPDX-License-Identifier: MIT
// What a HELLO, WELCOME or REJECT may carry. Its reader (Wire) refuses a property over a limit and kiln.net refuses a frame over its
// max, and either way the whole handshake is lost: the client takes the server for a vanilla one and no channel of any mod works for
// that player (the 4,450-byte list of War Horse's player states did it). Each service bounds its own lists; this is the guard behind
// them, for every value, those of mods and of other services (NetHandshakeChecks) too. Nothing here lets a peer pass a check: a
// property left out reads as one the peer never sent, and what goes for the frame only names things in a text.
using System.Text;

namespace Kiln;

internal static class HandshakeFit
{
    /// <summary>The lists that only name what a refusal's words are about; their readers manage without (the hash, and for two the
    /// count, decide). The client reads none of them.</summary>
    private static readonly string[] NameLists = [PlayerGraphGate.KeyStates, NpcBodyGate.KeyList, WorldTablesGate.KeyPools, WorldTablesGate.KeyIds];

    /// <summary>Kiln.Blocks' list of a side's doors with an animation of their own (its FurnitureGate). Not a name list: with another hash, a
    /// server lets a player in whose doors it finds in it, so without it that player is refused. It goes last of all, and only because a
    /// frame over the limit costs the whole handshake; equal hashes still agree without it.</summary>
    internal const string DoorList = "kiln.furniture.list";

    private static readonly HashSet<string> Said = new(StringComparer.Ordinal);

    /// <summary>One warning per process and <paramref name="subject"/>: a HELLO goes out again with every channel change, a WELCOME to
    /// every player.</summary>
    public static void Warn(string subject, string text) => HandshakeNotes.Say(() =>
    {
        lock (Said)
            if (!Said.Add(subject)) return;
        NetEngine.Log(LogLevel.Warn, text);
    });

    /// <summary>Takes out of <paramref name="properties"/> every one the other side's reader refuses, with one warning each.</summary>
    public static Dictionary<string, string> Sendable(Dictionary<string, string> properties)
    {
        foreach (var (key, value) in properties.ToArray())
        {
            int keyBytes = Encoding.UTF8.GetByteCount(key), valueBytes = Encoding.UTF8.GetByteCount(value);
            if (keyBytes <= Wire.MaxPropertyKeyBytes && valueBytes <= Wire.MaxPropertyValueBytes) continue;
            properties.Remove(key);
            var (what, bytes, max) = keyBytes > Wire.MaxPropertyKeyBytes
                ? ("name", keyBytes, Wire.MaxPropertyKeyBytes)
                : ("value", valueBytes, Wire.MaxPropertyValueBytes);
            Warn("property " + key, $"handshake property \"{Wire.Loggable(key, 64)}\" is not sent: its {what} is {bytes} bytes, over the {max}-byte limit " +
                                    "(the other side would refuse the whole handshake)");
        }
        return properties;
    }

    /// <summary>At most <see cref="Wire.MaxProperties"/> properties, the reader's limit: mods' own go, from the end of the ordinal order.
    /// Never one of Kiln's, whatever its name: the world size check's (voxelStoreDynamic) decides a join and has no "kiln." before it.</summary>
    public static IReadOnlyDictionary<string, string> WithinCount(IReadOnlyDictionary<string, string> properties)
    {
        var over = properties.Count - Wire.MaxProperties;
        if (over <= 0) return properties;
        var lean = new Dictionary<string, string>(properties, StringComparer.Ordinal);
        foreach (var key in properties.Keys.Where(NetEngine.IsModProperty).OrderDescending(StringComparer.Ordinal).Take(over))
            lean.Remove(key);
        Warn("property count", $"handshake: {properties.Count} properties, over the {Wire.MaxProperties}-property limit: {properties.Count - lean.Count} " +
                               "of mods' own are not sent");
        return lean;
    }

    /// <summary>The properties without their largest name list, for a frame that is too big; null when there is none left. The
    /// material ids go last and stay as a cut list with nothing in it (<see cref="WorldTablesGate.CutPart"/>): without the property the
    /// server would read a game with no materials, as a server before 0.2.0-dev.33.28 still words it. The others' readers know from the
    /// count, or take an absent list as saying nothing, in every version.</summary>
    public static IReadOnlyDictionary<string, string>? WithoutNameList(IReadOnlyDictionary<string, string> properties)
    {
        var key = NameLists.Where(k => properties.GetValueOrDefault(k) is { Length: > 0 } v && v != WorldTablesGate.CutPart)
            .MaxBy(k => k == WorldTablesGate.KeyIds ? 0 : Encoding.UTF8.GetByteCount(properties[k]));
        if (key is null) return null;
        var lean = new Dictionary<string, string>(properties, StringComparer.Ordinal);
        if (key == WorldTablesGate.KeyIds) lean[key] = WorldTablesGate.CutPart;
        else lean.Remove(key);
        Warn("list " + key, $"handshake: over the transport's frame, so the list {key} is not sent: a refusal names less, and what is compared stays the same");
        return lean;
    }

    /// <summary>The properties without <see cref="DoorList"/>, for a frame nothing else brought under its limit; null when there is none.</summary>
    public static IReadOnlyDictionary<string, string>? WithoutDoorList(IReadOnlyDictionary<string, string> properties)
    {
        if (!properties.ContainsKey(DoorList)) return null;
        var lean = new Dictionary<string, string>(properties, StringComparer.Ordinal);
        lean.Remove(DoorList);
        Warn("list " + DoorList, $"handshake: over the transport's frame, so the list {DoorList} is not sent: two games with the same doors still agree, " +
                                 "and one with other doors cannot be told whether it has the server's");
        return lean;
    }

    /// <summary>The WELCOME without name lists while it is over <paramref name="max"/> bytes.</summary>
    private static Wire.Welcome WithoutNameLists(Wire.Welcome welcome, int max)
    {
        while (Wire.EncodeWelcome(welcome).Length > max && WithoutNameList(welcome.Properties) is { } lean)
            welcome = welcome with { Properties = lean };
        return welcome;
    }

    /// <summary>A WELCOME the client reads and kiln.net sends: the reader's limits, then, while it is over
    /// <paramref name="max"/> bytes, without name lists, with fewer warnings and last without
    /// <see cref="DoorList"/>.</summary>
    public static Wire.Welcome Fit(Wire.Welcome welcome, int max)
    {
        welcome = WithoutNameLists(welcome with { Warnings = Lines(welcome.Warnings), Properties = WithinCount(welcome.Properties) }, max);
        var all = welcome.Warnings;
        for (var keep = all.Count / 2; keep > 0 && Wire.EncodeWelcome(welcome).Length > max; keep /= 2)
        {
            welcome = welcome with { Warnings = Lines(all, keep) };
            Warn("welcome warnings", $"handshake: the welcome is over the transport's frame: it carries fewer of its {all.Count} warnings");
        }
        if (Wire.EncodeWelcome(welcome).Length > max && WithoutDoorList(welcome.Properties) is { } lean) welcome = welcome with { Properties = lean };
        return welcome;
    }

    /// <summary>A REJECT the client reads (reason and lines within their limits) and kiln.net sends.</summary>
    public static Wire.Reject Fit(Wire.Reject reject, int max)
    {
        var all = reject.Details;
        var fitted = reject with { Reason = Wire.Cut(reject.Reason, Wire.MaxTextBytes), Details = Lines(all) };
        for (var keep = fitted.Details.Count / 2; keep > 0 && Wire.EncodeReject(fitted).Length > max; keep /= 2)
            fitted = fitted with { Details = Lines(all, keep) };
        // and the reason itself, in a frame smaller than it: a refusal always arrives
        for (var bytes = Encoding.UTF8.GetByteCount(fitted.Reason) / 2; bytes >= 64 && Wire.EncodeReject(fitted).Length > max; bytes /= 2)
            fitted = fitted with { Reason = Wire.Cut(reject.Reason, bytes) };
        return fitted;
    }

    /// <summary>The first <paramref name="keep"/> lines at most, each within the reader's text limit; with more, the last one says
    /// how many are not listed.</summary>
    internal static IReadOnlyList<string> Lines(IReadOnlyList<string> lines, int keep = Wire.MaxTextLines)
    {
        var listed = lines.Count <= keep ? lines.Count : keep - 1;
        var result = lines.Take(listed).Select(l => Wire.Cut(l, Wire.MaxTextBytes)).ToList();
        if (listed < lines.Count) result.Add($"and {lines.Count - listed} more");
        return result;
    }
}
