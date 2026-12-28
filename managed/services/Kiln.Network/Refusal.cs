// SPDX-License-Identifier: MIT
// Client side of a refusal: which mods the server refused this client for (from the REJECT's details), and the text
// Kiln.Ui shows for it. The game's own login error that follows ("An update of the game is available") names no mod.
using System.Text;
using System.Text.RegularExpressions;

namespace Kiln;

internal static partial class NetRefusal
{
    // The server writes one detail per missing mod as "<id> <version> (missing)" or "<id> <version> (client has <v>)"
    // (NetEngine.HandleHello), or "<id> (missing)" when a version is unavailable. Channels ("channel <name> v<n> (...)"),
    // the protocol and other reasons don't match: their second word is no version, or their first is no mod id
    // (kiln.mod.json's id rule).
    [GeneratedRegex(@"^(?<id>[a-z0-9][a-z0-9._-]{0,63})(?: (?<ver>v?[0-9][0-9A-Za-z.+-]*))? \((?<state>missing|client has [^)]*)\)$")]
    private static partial Regex ModDetail();

    /// <summary>The mods a REJECT's details name, in the server's order, without duplicates.</summary>
    public static List<(string Id, string Version, string? ClientHas)> NamedMods(IReadOnlyList<string> details)
    {
        var list = new List<(string, string, string?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in details)
        {
            if (d is null || ModDetail().Match(d) is not { Success: true } m) continue;
            var state = m.Groups["state"].Value;
            var ver = m.Groups["ver"].Value;
            if (ver.Length == 0 && state != "missing") continue;
            if (!seen.Add(m.Groups["id"].Value)) continue;
            list.Add((m.Groups["id"].Value, ver, state == "missing" ? null : state["client has ".Length..]));
        }
        return list;
    }

    /// <summary>The named mods as this PC has them. A server calls each mod the HELLO does not carry missing, and the HELLO
    /// carries running ones only. <c>Off</c>: it is here in the server's version, off since the fault policy switched it off
    /// in this process (a restart brings it back). Off in another version: <c>ClientHas</c> says which. A mod the player
    /// switched off, or one that failed to load, stays one to get, as before.</summary>
    internal readonly record struct LocalMod(string Id, string Version, string? ClientHas, bool Off, bool DisabledHere);

    internal static List<LocalMod> NamedHere(IReadOnlyList<string> details, IReadOnlyList<ModEntry> snapshot)
    {
        var list = new List<LocalMod>();
        foreach (var (id, version, clientHas) in NamedMods(details))
        {
            // A disabled record can outlive its files or a change to the player's .disabled switch.
            var here = clientHas is null && snapshot.FirstOrDefault(m => m.Id == id) is
                { Side: ModSide.Both, State: ModState.Disabled } m && NetAdvertise.Counts(m.State, m.Error, m.Directory) &&
                (Directory.Exists(m.Directory) || File.Exists(m.Directory)) ? Wire.WireField(m.Version) : null;
            var off = here is not null && (version.Length == 0 || version == here);
            list.Add(new(id, version, off ? null : clientHas ?? here, off, here is not null));
        }
        return list;
    }

    /// <summary>last-server.json's <c>missing</c> for a refusal: the mods the server refused this client for. Under the
    /// default policy those are only mods that state <c>clients: "mod"</c>, under <c>refuse</c> every shared mod the
    /// client lacks; a required mod the server didn't name (say one whose <c>clients</c> only defaults from
    /// <c>side</c>) is not why it was refused. A REJECT without details (a client refused before its handshake was
    /// read, or one that didn't decode) names nothing: then every required id this client lacks. Without the mods that are
    /// here but off after errors (<c>switchedOff</c>): the launcher has nothing to add for those.</summary>
    public static IReadOnlyList<string> Missing(IReadOnlyList<string> details, IReadOnlyList<string> lacking,
        List<LocalMod>? named = null) =>
        details.Count == 0 ? lacking : (named ?? NamedHere(details, Mods.All)).Where(m => !m.Off).Select(m => m.Id).ToList();

    /// <summary>The notice Kiln.Ui shows (a few short lines): who refused, the mods it named (else its reason), and
    /// where to get them; for those that are only off after errors, that a restart brings them back.</summary>
    public static string Notice(string? serverName, string reason, IReadOnlyList<string> details, bool modpack)
    {
        var header = string.IsNullOrWhiteSpace(serverName) ? KilnText.T("refusal.server") : KilnText.T("refusal.named", ("server", Clip(serverName.Trim(), 64)));
        return header + "\n" + Body(reason, NamedHere(details, Mods.All), modpack);
    }

    internal static string Body(string? reason, List<LocalMod> named, bool modpack)
    {
        var sb = new StringBuilder();
        var mods = named.Where(m => !m.Off).ToList();
        var off = named.Where(m => m.Off).ToList();
        if (mods.Count > 0)
        {
            sb.Append('\n').Append(mods.Count == 1 ? KilnText.T("refusal.needs_one") : KilnText.T("refusal.needs_many"));
            List(mods);
            sb.Append('\n').Append(modpack ? KilnText.T("refusal.modpack") : KilnText.T("refusal.add"));
        }
        if (off.Count > 0)
        {
            sb.Append('\n').Append(off.Count == 1 ? KilnText.T("refusal.off_one") : KilnText.T("refusal.off_many"));
            List(off);
            sb.Append('\n').Append(KilnText.T("refusal.off_restart"));
        }
        if (named.Count == 0)
        {
            var trimmed = reason?.Trim() ?? "";
            var emptyModList = string.Equals(trimmed, NetEngine.MissingModsPrefix.TrimEnd(), StringComparison.Ordinal);
            var fallback = trimmed.Length == 0
                || emptyModList
                || string.Equals(trimmed, NetEngine.DefaultRefusalReason, StringComparison.Ordinal);
            foreach (var line in Wrap(fallback ? KilnText.T("refusal.no_reason") : trimmed, 80)) sb.Append('\n').Append(line);
            if (emptyModList && modpack) sb.Append('\n').Append(KilnText.T("refusal.modpack"));
        }
        return sb.ToString().TrimStart('\n');

        void List(List<LocalMod> list)
        {
            var shown = list.Take(8).Select(m =>
                m.ClientHas is { } has ? KilnText.T("refusal.you_have", ("mod", m.Id), ("version", m.Version), ("have", has))
                : m.Version.Length > 0 ? $"{m.Id} {m.Version}" : m.Id).ToList();
            if (list.Count > shown.Count) shown.Add(KilnText.T("refusal.more", ("count", list.Count - shown.Count)));
            foreach (var line in Lines(shown, 80)) sb.Append("\n  ").Append(line);
        }
    }

    /// <summary>Items joined with ", ", a new line before one would pass <paramref name="width"/>.</summary>
    private static IEnumerable<string> Lines(IReadOnlyList<string> items, int width) =>
        Fill(items.Select((s, i) => i < items.Count - 1 ? s + "," : s).ToList(), width);

    /// <summary>Plain text in lines of at most <paramref name="width"/> (a longer word stays whole), at most 6 lines.</summary>
    private static IEnumerable<string> Wrap(string text, int width) => Fill(text.Split(' ', StringSplitOptions.RemoveEmptyEntries), width).Take(6);

    private static IEnumerable<string> Fill(IReadOnlyList<string> words, int width)
    {
        var cur = new StringBuilder();
        foreach (var w in words)
        {
            if (cur.Length > 0 && cur.Length + 1 + w.Length > width)
            {
                yield return cur.ToString();
                cur.Clear();
            }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(w);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
}
