// SPDX-License-Identifier: MIT
namespace Kiln;

// The values travel on the same stamped item as AnyLevel and the gear scales. No entity id,
// catalog index or pointer survives a save. The item type is a cross-check, never a lookup key.
internal sealed class PerkKeptData
{
    public uint Item { get; set; }
    public string?[] Slots { get; set; } = [];
}

internal static partial class PerkKeepRuntime
{
    internal const string DataKey = "perk-overrides";
    internal static InstanceKey<PerkKeptData> Key => GearKeepRuntime.Declare<PerkKeptData>(DataKey);
    private static readonly Dictionary<ItemInstanceRef, (int Hash, ulong Step)> Confirmed = new();

    internal static void Invalidate(ItemInstanceRef item) => Confirmed.Remove(item);
    internal static void ResetConfirmed() => Confirmed.Clear();

    internal static void Start()
    {
        Items.RegisterPerkKeeper(new Keeper());
        if (Client.IsClient) StartTooltip();
    }

    static partial void StartTooltip();

    internal sealed class Keeper : IPerkKeeper
    {
        public bool Available => InstanceCapabilities.Now()?.State == CapabilityState.Available;

        public string?[]? Of(ItemInstanceRef item) =>
            item.TryGetReadOnly(Key, out var data) && Matches(item, data) ? (string?[])data.Slots.Clone() : null;

        public bool Store(ItemInstanceRef item, string?[]? overrides)
        {
            if (item.Item.IsNone || (overrides is not null && !Valid(overrides))) return false;
            try
            {
                var key = Key;
                if (!GearKeepRuntime.Current(item, key)) return false;
                if (overrides is null || Array.TrueForAll(overrides, s => s is null))
                {
                    item.Remove(key);
                    Invalidate(item);
                }
                else
                {
                    item.SetOwned(key, new PerkKeptData { Item = item.Item.Value, Slots = (string?[])overrides.Clone() });
                    Invalidate(item);
                    GearKeepRuntime.MarkUsed();
                }
                return true;
            }
            catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static bool Valid(string?[]? slots) =>
        slots is { Length: Items.MaxEnhancements } && Array.TrueForAll(slots, s => s is null || !string.IsNullOrWhiteSpace(s));

    internal static bool Matches(ItemInstanceRef item, PerkKeptData data) =>
        !item.Item.IsNone && data.Item == item.Item.Value && Valid(data.Slots);

    // Unresolved and ambiguous records remain parked in Kiln.Saves. Missing catalogs and
    // temporarily unavailable tables retry next pass.
    internal static void Restore()
    {
        PerkValues.RestorePass? pass = null;
        Restore((item, slots) => Items.ReapplyPerks(item, slots, (pass ??= new PerkValues.RestorePass()).Prepare));
    }

    internal static void Restore(Func<ItemInstanceRef, string?[], bool> apply)
    {
        IReadOnlyList<(ItemInstanceRef Item, PerkKeptData Data)> rows;
        try { rows = GearKeepRuntime.Readable(Key); }
        catch (KilnUnavailableException) { return; }
        if (rows.Count == 0) return;
        foreach (var (item, data) in rows)
        {
            if (!Matches(item, data)) continue;
            try { apply(item, data.Slots); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidDataException)
            {
                // One item can lose its table or catalog during the pass.
            }
        }
    }

    // Periodic tick pass: applies newly restored/changed items immediately on the next pass, skips redundant native
    // reapplies for confirmed unchanged items between conservative safety sweeps (SafetySweepSteps).
    internal static void TickRestore(ulong step)
    {
        PerkValues.RestorePass? pass = null;
        TickRestore(step, (item, slots) => Items.ReapplyPerks(item, slots, (pass ??= new PerkValues.RestorePass()).Prepare));
    }

    internal static void TickRestore(ulong step, Func<ItemInstanceRef, string?[], bool> apply)
    {
        IReadOnlyList<(ItemInstanceRef Item, PerkKeptData Data)> rows;
        try { rows = GearKeepRuntime.Readable(Key); }
        catch (KilnUnavailableException) { return; }
        if (rows.Count == 0)
        {
            if (Confirmed.Count > 0) Confirmed.Clear();
            return;
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var (item, data) = rows[i];
            if (!Matches(item, data)) continue;
            var hash = HashOf(data);
            if (Confirmed.TryGetValue(item, out var seen) && seen.Hash == hash &&
                step >= seen.Step && step - seen.Step < GearKeepRuntime.SafetySweepSteps)
                continue;
            try
            {
                if (apply(item, data.Slots)) Confirmed[item] = (hash, step);
                else Confirmed.Remove(item);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidDataException)
            {
                Confirmed.Remove(item);
            }
        }
        if (Confirmed.Count > rows.Count + 64)
            foreach (var k in Confirmed.Keys.ToArray())
                if (step < Confirmed[k].Step || step - Confirmed[k].Step >= GearKeepRuntime.SafetySweepSteps)
                    Confirmed.Remove(k);
    }

    private static int HashOf(PerkKeptData data)
    {
        var h = new HashCode();
        h.Add(data.Item);
        for (var i = 0; i < data.Slots.Length; i++) h.Add(data.Slots[i], StringComparer.Ordinal);
        return h.ToHashCode();
    }
}
