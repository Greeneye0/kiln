// SPDX-License-Identifier: MIT
// Players.LanguageOf (since 0.2.0-dev.33.23): the game language a player's game reported to the server. Kiln.Network fills the seam (its
// PlayerLanguage reads the handshake property "kiln.language" of the player's connection, and a hosted world's own game for its host's player);
// without Kiln.Network nothing reports one.
namespace Kiln;

public static partial class Players
{
    /// <summary>Kiln.Network's reader (PlayerLanguage.Of); null while Kiln.Network has not started.</summary>
    internal static Func<EntityId, string?>? LanguageSource;

    /// <summary>The language a player's game shows its texts in, as that player's Kiln reported it to the server: a lower-case game language key
    /// such as <c>"de-de"</c>, <c>"fr-fr"</c>, <c>"pt-br"</c> or <c>"en-us"</c>, the keys <see cref="Game.Language"/> gives on a client. Answer a
    /// player in it: <c>TextIn(Players.LanguageOf(player) ?? "en-us", "spells.hint")</c> (<see cref="Mod"/>'s, or <c>Context.Locale.GetIn</c>) reads a
    /// mod's text in it, and a block's texts (<c>texts</c>) are shown in it. It follows the player's game: when they change its language, the next
    /// value comes within seconds.
    /// <para>In a world a player's game hosts (single player, a co-op host), the server runs in that game: the host's own player
    /// (<see cref="Game.IsHostPlayer"/>, from when its character is in the world) reads that game's <see cref="Game.Language"/>, current at once
    /// after a change; the players who joined read what their games reported.</para>
    /// <para>Null when no game said: a player whose game has no Kiln, or a Kiln older than 0.2.0-dev.33.23, a lab bot's game, an entity that is no
    /// connected player (the server's own console has none), a player whose Kiln has not finished its handshake yet, and a process where
    /// Kiln.Network is not running. Fall back to English then.</para>
    /// <para>The player's game says it; a modified game could say another language. Use it to choose texts, never to decide what a player may do.
    /// Any thread. Since 0.2.0-dev.33.23.</para></summary>
    /// <param name="player">The player's entity (<see cref="Player.Entity"/>, <c>CommandContext.Source.Player</c>).</param>
    [AnyThread]
    public static string? LanguageOf(EntityId player) => player.IsNone ? null : LanguageSource?.Invoke(player);
}
