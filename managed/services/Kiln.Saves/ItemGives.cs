// SPDX-License-Identifier: MIT
// The numbers of ItemCosts.Give that travel with a character (0.2.0-dev.33.28). They are carried data under Kiln's own name,
// so they go into the character's file at a world save with everything else, and the bag and they come back together, older
// or newer than the world. At a join the character's own copy is the one that counts (CharacterSync.Decide calls Offered).
using System.Text.Json;

namespace Kiln;

internal sealed class ItemGives : ItemCosts.Gives.ICharacters
{
    internal const string Mod = "kiln-gives", Key = "given";

    /// <summary>The newest numbers a character keeps.</summary>
    internal const int Kept = 256;

    public ItemCosts.Gives.Holder? Of(EntityId player)
    {
        if (!SavesRuntime.Ensure()) return null;
        var key = CharacterStore.KeyOf(player);
        if (key.IsNone || key.IsAccountOnly) return null;  // no character id: nothing can travel
        CharacterSync.EnsureStarted();
        return new ItemCosts.Gives.Holder(key.Account, key.Id, !SavesRuntime.WorldDataReady || CharacterSync.Awaited(player));
    }

    public int? Read(ItemCosts.Gives.Holder holder, Guid request)
    {
        var want = $"{request:N}:";
        foreach (var entry in Parse(CharacterStore.CarriedJson(new CharacterKey(holder.Account, holder.Character), Mod, Key)))
            if (entry.StartsWith(want, StringComparison.Ordinal) && int.TryParse(entry.AsSpan(want.Length), out var n)) return n;
        return null;
    }

    public void Write(ItemCosts.Gives.Holder holder, Guid request, int taken)
    {
        var key = new CharacterKey(holder.Account, holder.Character);
        var want = $"{request:N}:";
        var numbers = Parse(CharacterStore.CarriedJson(key, Mod, Key));
        numbers.RemoveAll(e => e.StartsWith(want, StringComparison.Ordinal));
        numbers.Add($"{want}{taken}");
        Put(key, numbers);
    }

    /// <summary>A join: what the character offers replaces what the world knows of its numbers. Nothing is written where
    /// neither side has any.</summary>
    internal static void Offered(CharacterKey key, Dictionary<string, Dictionary<string, string>> offered)
    {
        var theirs = offered.GetValueOrDefault(Mod)?.GetValueOrDefault(Key);
        if (theirs is null && CharacterStore.CarriedJson(key, Mod, Key) is null) return;
        Put(key, Parse(theirs));
    }

    /// <summary>A join whose offer came too late to restore from: gives were made in between, so the two lists are joined,
    /// never replaced. A number both have keeps ours; ours stay the newest, so the limit drops the character's oldest.</summary>
    internal static void OfferedLate(CharacterKey key, Dictionary<string, Dictionary<string, string>> offered)
    {
        var theirs = Parse(offered.GetValueOrDefault(Mod)?.GetValueOrDefault(Key));
        if (theirs.Count == 0) return;
        var ours = Parse(CharacterStore.CarriedJson(key, Mod, Key));
        var known = ours.Select(Request).ToHashSet(StringComparer.Ordinal);
        theirs.RemoveAll(e => known.Contains(Request(e)));
        theirs.AddRange(ours);
        Put(key, theirs);
    }

    private static string Request(string entry) => entry.Split(':')[0];

    // "<request, 32 hex>:<how many>", oldest first. An entry that is not a string (damaged, or a later Kiln's) is skipped, not
    // the list: the character's other numbers stay known, so their gives are not made twice. Text that is no list reads as none.
    private static List<string> Parse(string? json)
    {
        if (json is null) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var numbers = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { } entry) numbers.Add(entry);
            return numbers;
        }
        catch (JsonException) { return []; }
    }

    private static void Put(CharacterKey key, List<string> numbers)
    {
        if (numbers.Count > Kept) numbers.RemoveRange(0, numbers.Count - Kept);
        CharacterStore.Merge(key, new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            [Mod] = new(StringComparer.Ordinal) { [Key] = JsonSerializer.Serialize(numbers) },
        });
    }
}
