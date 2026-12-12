// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

// Only a creation that explicitly asks to keep some data may accept a sidecar offer. Values written by the server
// (including player storage) never go back to a client. A capture stores values, never a reference to the source key.
internal static class ServerModData
{
    internal static void Validate(PartRule rule)
    {
        if (rule.Mode != PartMode.Set) return;
        if (rule.Value is not { ValueKind: JsonValueKind.Object } payload)
            throw new InvalidDataException("modData.set must map mod names to keep, reset or a captured values object.");
        // Both v1 hellos must fit in the smaller 16 KiB channel. Valid mod names are ASCII.
        int nameBytes = 0;
        foreach (var item in payload.EnumerateObject())
        {
            if (!CharacterSync.ValidModId(item.Name)) throw new InvalidDataException($"Unknown mod name syntax '{item.Name}'.");
            if (item.Value.ValueKind == JsonValueKind.String && (item.Value.ValueEquals("keep") || item.Value.ValueEquals("reset")))
            {
                if (item.Value.ValueEquals("keep") && (nameBytes += item.Name.Length + 3) > 15 * 1024)
                    throw new InvalidDataException("The modData keep list exceeds the 15 KiB import request limit.");
                continue;
            }
            if (item.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"modData.{item.Name} expects keep, reset or captured values.");
            foreach (var entry in item.Value.EnumerateObject()) WorldStore.CheckKey(entry.Name);
        }
    }

    internal static bool NeedsOffer(PartRule rule) => rule.Mode == PartMode.Keep || (rule.Mode == PartMode.Set &&
        rule.Value!.Value.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.String && p.Value.ValueEquals("keep")));

    // Null preserves the original, unrestricted v1 offer. Empty means no offer.
    internal static string[]? OfferMods(PartRule? rule) => rule?.Mode switch
    {
        PartMode.Keep => null,
        PartMode.Set => rule.Value!.Value.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String && p.Value.ValueEquals("keep")).Select(p => p.Name).ToArray(),
        _ => [],
    };

    internal static bool Keeps(PartRule rule, string mod) => rule.Mode == PartMode.Keep || (rule.Mode == PartMode.Set &&
        rule.Value!.Value.TryGetProperty(mod, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals("keep"));

    internal static PartRule Capture(CharacterKey key)
    {
        var values = CharacterStore.CaptureServerCarried(key).ToDictionary(p => p.Key, p =>
            p.Value.ToDictionary(kv => kv.Key, kv => JsonSerializer.Deserialize<JsonElement>(kv.Value)));
        return new(PartMode.Set, JsonSerializer.SerializeToElement(values));
    }

    internal static void Apply(CharacterKey key, PartRule rule)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (rule.Mode == PartMode.Set)
            foreach (var p in rule.Value!.Value.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object)
                    map.Add(p.Name, p.Value.EnumerateObject().ToDictionary(kv => kv.Name, kv => kv.Value.GetRawText()));
        CharacterStore.ReplaceServerCarried(key, map);
    }
}
