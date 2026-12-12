// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

// Resetting a part replaces its items, even when a new item has exactly the same type, slot and
// fingerprint. The upload and world snapshot are separate atomic saves, so compare their origins
// on every join. The all-zero pair is the default for old character headers.
internal readonly record struct ItemOrigins(Guid Inventory, Guid Equipment);

internal sealed partial class InstanceStore
{
    private const string ServerPrefix = CharacterPrefix + "server/";
    private readonly Dictionary<CharacterKey, ItemOrigins> _origins = [];
    private readonly Dictionary<string, byte[]> _inactiveCharacters = new(StringComparer.Ordinal);

    private static string CharacterScope(CharacterKey actual, string mod) =>
        ServerCharacters.Enabled ? $"{ServerPrefix}{ServerCharacters.DataKey(actual).Text}/{mod}" : $"{CharacterPrefix}{actual.Text}/{mod}";

    // Keep inactive bundles opaque. A server can turn the feature back off, or change from
    // per-character to per-account and back. None of those switches should delete another set.
    private bool ActiveCharacterScope(string scope, JsonObject doc, out CharacterKey key, out string mod)
    {
        key = default;
        mod = "";
        var server = scope.StartsWith(ServerPrefix, StringComparison.Ordinal);
        var rest = scope[(server ? ServerPrefix : CharacterPrefix).Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || !CharacterKey.TryParse(rest[..slash], out key)) return false;
        mod = rest[(slash + 1)..];
        if (server != ServerCharacters.Enabled || (server && key.IsAccountOnly != ServerCharacters.ByAccount))
        {
            _inactiveCharacters[scope] = Encoding.UTF8.GetBytes(doc.ToJsonString());
            return false;
        }
        if (!server) return true;
        if (!Guid.TryParse(doc["inventory"]?.ToString(), out var bag) || !Guid.TryParse(doc["equipment"]?.ToString(), out var worn))
            return false;
        var origins = new ItemOrigins(bag, worn);
        return _origins.TryAdd(key, origins) || _origins[key] == origins;
    }

    // Called while the account has no other visit, before the game creates the new inventory.
    // The live matcher continues to see real CharacterIds. Only the durable key is account-only.
    internal void EnterServerCharacter(CharacterKey actual, ItemOrigins? next)
    {
        if (!ServerCharacters.Enabled) return;
        var key = ServerCharacters.DataKey(actual);
        var previous = _origins.GetValueOrDefault(key);
        bool inventory = next?.Inventory != previous.Inventory;
        bool equipment = next?.Equipment != previous.Equipment;
        if (next is { } current) _origins[key] = current;
        else _origins.Remove(key);

        bool Same(CharacterKey c) => ServerCharacters.DataKey(c) == key;
        bool Replaced(int slot) => slot is >= LoadOrder.UnsavedSlotBase and < PlayerStorageStore.BandBase ? equipment : inventory;

        // The player's last items can still be waiting for the old visit's teardown decision.
        // They must never park under a second character id after an account changes characters.
        foreach (var pending in _pending.Where(p => Same(p.Character)).ToArray())
        {
            _pending.Remove(pending);
            if (pending.InventoryAlive || Replaced(pending.Item.Place.FlatSlot)) Forgotten(pending.Item.RecordId);
            else ParkLeft(pending);
        }
        foreach (var item in _live.Values.Where(v => v.Holder.Kind == HolderKind.Player && Same(v.Holder.Character)).ToArray())
        {
            if (!Replaced(item.Place.FlatSlot))
            {
                item.Holder = item.Holder with { Character = actual };
                continue;
            }
            _live.Remove(item.Ref.Entity.Id.Value);
            Unfollow(item);
            Forgotten(item.RecordId);
        }
        foreach (var h in _holders.Where(h => h.Key.Kind == HolderKind.Player && Same(h.Key.Character)).ToArray())
        {
            if (h.Key.Character == actual && !inventory && !equipment) continue;
            Unbind(h);
            h.States.Clear();
            h.Key = HolderKey.OfCharacter(actual);
            foreach (var record in h.Records.Where(r => Replaced(r.Slot)).ToArray())
            {
                Forgotten(record.Id);
                h.Records.Remove(record);
            }
            if (inventory && equipment) _holders.Remove(h);
        }
    }
}
