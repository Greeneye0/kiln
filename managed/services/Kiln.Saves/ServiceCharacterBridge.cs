// SPDX-License-Identifier: MIT
// Kiln.Saves' side of Kiln.Api's ServiceCharacterData: bridges Kiln services that do not reference Kiln.Saves
// (Kiln.Players' per-slot gear visibility) onto ServiceCharacters ("service/<service>/character/<key>"). Tick thread.
namespace Kiln;

internal sealed class ServiceCharacterBridge : ServiceCharacterData.IStore
{
    // A hosted process can change worlds. Without its load event the store cannot be bound to a session.
    internal static bool CanPersist(uint features) =>
        (features & SavesNative.CanWrite) != 0 &&
        ((features & SavesNative.ClientHosted) == 0 || (features & SavesNative.CanLoad) != 0);

    public bool Ready
    {
        get
        {
            if (!SavesRuntime.Ensure() || !SavesRuntime.WorldDataReady) return false;
            if (SavesNative.ReadStatus() is { } status && !CanPersist(status.Features)) return false;
            var store = SavesRuntime.Store;
            store.EnsureOpen();
            // Opening may defer the load. A brand-new world has a provisional key until its first save.
            return !store.LoadDeferred && (store.Root is not null || store.ProvisionalWorld != Guid.Empty);
        }
    }

    public string? Get(string service, ulong account, Guid characterId)
    {
        if (account == 0 || characterId == Guid.Empty || !Ready) return null;
        return ServiceCharacters.Get(service, new CharacterKey(account, characterId));
    }

    public bool Set(string service, ulong account, Guid characterId, string json)
    {
        if (account == 0 || characterId == Guid.Empty || !Ready) return false;
        return ServiceCharacters.Set(service, new CharacterKey(account, characterId), json);
    }

    public bool Remove(string service, ulong account, Guid characterId)
    {
        if (account == 0 || characterId == Guid.Empty || !Ready) return false;
        return ServiceCharacters.Remove(service, new CharacterKey(account, characterId));
    }
}
