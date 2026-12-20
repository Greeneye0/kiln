// SPDX-License-Identifier: MIT
// Players.LanguageOf (since 0.2.0-dev.33.23): the game language a player's Kiln game reported, on the server. The client puts the language of its
// game's texts (Game.Language, "de-de") in its HELLO as the handshake property "kiln.language", and sends its HELLO again when that language changes
// (the ready-peer path refreshes the peer's properties, as NetEngine.RefreshHandshake). The server reads it from the player's peer. A game without
// Kiln, a Kiln older than 0.2.0-dev.33.23 (its HELLO has no such property), a lab bot's game, the server's own console and a player before its
// HELLO give null. Older servers never read the property: a property they do not know is kept and ignored (Wire.Hello's properties).
namespace Kiln;

internal static class PlayerLanguage
{
    /// <summary>The handshake property: the language of the client's game texts, a lower-case key such as <c>"de-de"</c>.</summary>
    internal const string Key = "kiln.language";

    /// <summary>Tests: the client's language instead of <see cref="Game.Language"/>.</summary>
    internal static Func<string?>? ClientOverride;

    private static int _started;

    /// <summary>Fills Kiln.Players' seam (Players.LanguageOf).</summary>
    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        Players.LanguageSource = Of;
    }

    /// <summary>What a client's HELLO says: its game's text language (<see cref="Game.Language"/>: "en-us" until its UI drew a frame), or null when
    /// it is no language key.</summary>
    internal static string? Client()
    {
        try
        {
            return Normalize(ClientOverride is { } o ? o() : Game.Language);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The language a player's peer reported (server side): null without a peer, without the property, or with a value that is no
    /// language key (a peer's properties are its own word: only a key is passed on). Any thread.</summary>
    internal static string? Of(EntityId player) =>
        NetEngine.PeerOfPlayer(player) is { } peer && peer.Properties.TryGetValue(Key, out var value) ? Normalize(value) : null;

    /// <summary>A game language key as Kiln writes them (<see cref="Game.Language"/>): lower case, '-' between its parts; 2 to 12 letters, digits and
    /// '-', starting with a letter. Anything else: null.</summary>
    internal static string? Normalize(string? value)
    {
        if (value is null) return null;
        var k = value.Trim().Replace('_', '-').ToLowerInvariant();
        if (k.Length is < 2 or > 12 || !char.IsAsciiLetterLower(k[0])) return null;
        foreach (var c in k)
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-') return null;
        return k;
    }
}
