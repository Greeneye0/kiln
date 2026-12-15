// SPDX-License-Identifier: MIT
// A mod's own page (the Mods page's detail, kiln#298): which of its manifest's links it is, and what its line is called. The
// rules are the launcher's (launcher/src/pages/mods/details.ts: readHomepage, deriveNexusReleasesUrl; statusFeed.ts:
// isSafeHttpsUrl), so the game and the launcher offer the same page, and Client.OpenUrl's (UrlRules), so the line is never one
// that does nothing. Pure: the manifests' worker (ModAboutCache) calls Of, the render thread Words.
using System.Globalization;
using System.Text.Json;

namespace Kiln;

/// <summary>A mod's own page, from its manifest.</summary>
internal static class ModHomepage
{
    /// <summary>The manifest keys that name the page, in the order they are tried: the first that is a link is it.</summary>
    private static readonly string[] Keys = ["url", "homepage", "website", "website_url"];

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".internal", ".lan", ".home", ".localdomain"];

    // Enshrouded's number on Nexus Mods (the site's game id)
    private const int NexusGame = 5811;

    /// <summary>The page the manifest <paramref name="root"/> (an object) names: its own link, else the Nexus Mods page its
    /// "updates" names ("provider": "nexus" with a "modId", for Enshrouded or no game named). "" for none. It reads a link
    /// and nothing more: no update is looked for, and a GitHub repository is where the releases are, not the mod's page.</summary>
    public static string Of(JsonElement root)
    {
        foreach (var key in Keys)
            if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && Link(v.GetString() ?? "") is { Length: > 0 } url)
                return url;
        if (!root.TryGetProperty("updates", out var updates) || updates.ValueKind != JsonValueKind.Object) return "";
        if (!updates.TryGetProperty("provider", out var p) || p.ValueKind != JsonValueKind.String ||
            !string.Equals(p.GetString()?.Trim(), "nexus", StringComparison.OrdinalIgnoreCase)) return "";
        if (updates.TryGetProperty("gameId", out var game) && game.ValueKind != JsonValueKind.Null && Number(game) != NexusGame) return "";
        return updates.TryGetProperty("modId", out var mod) && Number(mod) is > 0 and var id
            ? "https://www.nexusmods.com/enshrouded/mods/" + id.ToString(CultureInfo.InvariantCulture) : "";
    }

    // A whole number of one to nine digits, as a number or a text ("updates" has been written both ways); 0 for anything else.
    private static int Number(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Number)
            return v.TryGetDouble(out var d) && d is >= 1 and <= 999_999_999 && d == Math.Floor(d) ? (int)d : 0;
        return v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 and <= 9 } s && s[0] != '0' && s.All(char.IsAsciiDigit)
            ? int.Parse(s, CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>A manifest's link as the page offers it, trimmed: an https link to a public host by its name, in printable
    /// ASCII, with no user name and no port of its own, at most <see cref="UrlRules.MaxLength"/> characters, that Client.OpenUrl
    /// takes; "" for anything else (the page shows no line for it).</summary>
    public static string Link(string s)
    {
        foreach (var c in s)
            if (c < ' ' || c == '\x7f') return "";
        s = s.Trim();
        if (s.Length > UrlRules.MaxLength || !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "";
        foreach (var c in s)
            if (c is < '!' or > '~' or '\\') return "";
        s = "https://" + s[8..];
        if (UrlRules.Canonical(s) is null) return "";  // (a user name, no host, a quote or a brace the browser never gets)
        var uri = new Uri(s, UriKind.Absolute);
        if (!uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return "";
        var host = uri.IdnHost;
        var top = host[(host.LastIndexOf('.') + 1)..];
        if (host.StartsWith('.') || top.Length == 0 || top.Length == host.Length) return "";  // ("localhost", "nas": no name of a site)
        if (top.All(char.IsAsciiDigit) || top.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return "";
        return LocalSuffixes.Any(x => host.EndsWith(x, StringComparison.OrdinalIgnoreCase)) ? "" : s;
    }

    /// <summary>The words of the line that opens <paramref name="url"/>: "View on Nexus Mods" for a mod's page there, else the
    /// site by its host, as the link's dialog names it ("Open github.com").</summary>
    public static string Words(string url) =>
        IsNexusListing(url) ? KilnText.T("modspage.detail.homepage_nexus")
        : KilnText.T("modspage.detail.homepage", ("host", UrlRules.Canonical(url) is null ? "" : UrlRules.HostOf(url)));

    // a mod's page on Nexus Mods: "/<game>/mods/<number>" or "/games/<game>/mods/<number>" on the site itself
    private static bool IsNexusListing(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.IdnHost is not ("nexusmods.com" or "www.nexusmods.com")) return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length == 4 && parts[0].Equals("games", StringComparison.OrdinalIgnoreCase)) parts = parts[1..];
        return parts.Length == 3 && parts[0].Length > 0 && parts[1].Equals("mods", StringComparison.OrdinalIgnoreCase) &&
               parts[2] is { Length: > 0 and <= 9 } id && id[0] != '0' && id.All(char.IsAsciiDigit);
    }
}
