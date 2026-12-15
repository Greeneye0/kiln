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
            item.TryGet(Key, out var data) && Matches(item, data) ? (string?[])data.Slots.Clone() : null;

        public bool Store(ItemInstanceRef item, string?[]? overrides)
        {
            if (item.Item.IsNone || (overrides is not null && !Valid(overrides))) return false;
            try
            {
                var key = Key;
                if (!GearKeepRuntime.Current(item, key)) return false;
                if (overrides is null || Array.TrueForAll(overrides, s => s is null))
                    item.Remove(key);
                else
                {
                    item.Set(key, new PerkKeptData { Item = item.Item.Value, Slots = (string?[])overrides.Clone() });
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
        // One lookup per distinct value per pass, even if a whole chest rolled the same perk.
        var pass = new PerkValues.RestorePass();
        Restore((item, slots) => Items.ReapplyPerks(item, slots, pass.Prepare));
    }

    internal static void Restore(Func<ItemInstanceRef, string?[], bool> apply)
    {
        IReadOnlyList<(ItemInstanceRef Item, PerkKeptData Data)> rows;
        try { rows = GearKeepRuntime.Readable(Key); }
        catch (KilnUnavailableException) { return; }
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
}
