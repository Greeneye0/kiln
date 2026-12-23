// SPDX-License-Identifier: MIT
// The Gate's keys of a player (0.2.0-dev.32 round 3, lane G8; DESIGN 2.2; in Kiln.Gate, so Kiln.Players needs no Gate): playerState is keyed by the character (Kiln.Saves'
// CharacterKey: the Gate saves a held value with the world and finds the character again when it plays), inventoryState by
// the holder entity. The character key's two words are the CharacterId GUID's two little-endian halves (lane G1b).
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>The Gate's keys of a player: the character a <c>playerState</c> value belongs to, and the player's inventories
/// for <c>inventoryState</c>.</summary>
public static class PlayerKeys
{
    /// <summary>The <c>playerState</c> key of a character (<c>playerState[c:..]</c>): its values follow the character, also
    /// after a restart, and are refused <c>gate:no_key</c> while it does not play.</summary>
    /// <exception cref="ArgumentException">An empty character id.</exception>
    public static GateKey Character(Guid characterId)
    {
        if (characterId == Guid.Empty) throw new ArgumentException("a character id", nameof(characterId));
        return GateKey.Character(0, characterId);  // the words are the id's (the account is not part of the key)
    }

    /// <summary>The <c>playerState</c> key of a player's character.</summary>
    /// <exception cref="ArgumentException">The player has no character id (an account-only build).</exception>
    public static GateKey Of(PlayerRef player) => Character(player.CharacterId);

    /// <summary>The <c>inventoryState</c> key of a holder: a player, a chest, a villager.</summary>
    public static GateKey Inventory(EntityId holder) => GateKey.Holder(holder);
}
