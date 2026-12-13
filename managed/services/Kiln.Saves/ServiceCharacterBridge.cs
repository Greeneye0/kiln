// SPDX-License-Identifier: MIT
// Kiln.Saves' side of Kiln.Api's ServiceCharacterData: bridges Kiln services that do not reference Kiln.Saves
// (Kiln.Players' per-slot gear visibility) onto ServiceCharacters ("service/<service>/character/<key>"). Tick thread.
namespace Kiln;

internal sealed class ServiceCharacterBridge : ServiceCharacterData.IStore
{
    public string? Get(string service, ulong account, Guid characterId)
    {
        if (characterId == Guid.Empty) return null;
        return ServiceCharacters.Get(service, new CharacterKey(account, characterId));
    }

    public bool Set(string service, ulong account, Guid characterId, string json)
    {
        if (characterId == Guid.Empty) return false;
        return ServiceCharacters.Set(service, new CharacterKey(account, characterId), json);
    }

    public bool Remove(string service, ulong account, Guid characterId)
    {
        if (characterId == Guid.Empty) return false;
        return ServiceCharacters.Remove(service, new CharacterKey(account, characterId));
    }
}
