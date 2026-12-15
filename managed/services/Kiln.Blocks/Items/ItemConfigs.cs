// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Equipment bonuses in the same units as an item block, on a single stamped copy.</summary>
public static class ItemConfigs
{
    internal static EquipBonus GameBonus(EquipBonus bonus)
    {
        ArgumentNullException.ThrowIfNull(bonus);
        if (EquipBonus.Find(bonus.Key) is not { } known || known != bonus)
            throw new ArgumentException("Choose a game equipment bonus. A mod attribute has no game impact config.", nameof(bonus));
        return known;
    }

    // The three Uint32 bindings in tools/typegen/equip-bonus.json. Signed controls the UI plus sign only.
    internal static bool Unsigned(EquipBonus bonus) =>
        bonus == EquipBonus.FrostResist || bonus == EquipBonus.MagicalArmor || bonus == EquipBonus.PhysicalArmor;

    internal static double? ToConfig(EquipBonus bonus, double? value)
    {
        if (value is not double amount) return null;
        if (!double.IsFinite(amount) || Math.Abs(amount * bonus.Scale) > float.MaxValue ||
            bonus.Whole && (amount != Math.Truncate(amount) || (Unsigned(bonus)
                ? amount is < 0 or > uint.MaxValue : amount is < int.MinValue or > int.MaxValue)))
            throw new ArgumentOutOfRangeException(nameof(value), $"Invalid amount for {bonus.DisplayName}.");
        return amount * bonus.Scale;
    }

    extension(Items)
    {
        /// <summary>Set an absolute equipment bonus on a single copy. Use whole points or a share as on an
        /// item block. Null removes the override. The game applies the value when the item's program binds it.</summary>
        [ServerOnly, TickThreadOnly]
        public static Task<GearResult> SetBonus(ItemInstanceRef item, EquipBonus bonus, double? value)
        {
            var known = GameBonus(bonus);
            return Items.SetItemConfig(item, known.ConfigId, ToConfig(known, value));
        }

        /// <summary>Patch several game bonuses in one confirmed write. Null restores that bonus to its default.
        /// Other overrides, the item's perk choices and the values of other copies stay unchanged.</summary>
        [ServerOnly, TickThreadOnly]
        public static Task<GearResult> SetBonuses(ItemInstanceRef item, IReadOnlyDictionary<EquipBonus, double?> changes)
        {
            ArgumentNullException.ThrowIfNull(changes);
            var patch = new Dictionary<uint, double?>();
            foreach (var (bonus, value) in changes)
            {
                var known = GameBonus(bonus);
                patch.Add(known.ConfigId, ToConfig(known, value));
            }
            return Items.SetItemConfigs(item, patch);
        }
    }

    extension(GearState state)
    {
        /// <summary>The explicit choice in the bonus's units, or null for an inherited or unread value.</summary>
        public double? BonusOverride(EquipBonus bonus)
        {
            var known = GameBonus(bonus);
            return state.ConfigOverrides != null && state.ConfigOverrides.TryGetValue(known.ConfigId, out var value)
                ? value / known.Scale : null;
        }
    }
}

// Item data owns the durable identity and nearby sync. No entity id, stamp or screen state is persisted.
internal sealed class ConfigKeptData
{
    public uint Item { get; set; }
    public Dictionary<uint, double> Values { get; set; } = [];
}

internal sealed class ConfigKeeper : IConfigKeeper
{
    internal const string DataKey = "config-overrides";
    internal static InstanceKey<ConfigKeptData> Key => GearKeepRuntime.Declare<ConfigKeptData>(DataKey);
    public bool Available => InstanceCapabilities.Now()?.State == CapabilityState.Available;

    internal static bool Matches(ItemId item, ConfigKeptData data) => !item.IsNone && data.Item == item.Value &&
        data.Values is { Count: > 0 } && ConfigNative.Valid(data.Values);

    public IReadOnlyDictionary<uint, double>? Of(ItemInstanceRef item)
    {
        if (!item.TryGet(Key, out var data)) return null;
        if (!Matches(item.Item, data)) throw new InvalidDataException("The saved config overrides do not match this item.");
        return new Dictionary<uint, double>(data.Values);
    }

    public bool Store(ItemInstanceRef item, IReadOnlyDictionary<uint, double> values)
    {
        var key = Key;
        if (!ConfigNative.Valid(values) || item.Item.IsNone || !GearKeepRuntime.Current(item, key)) return false;
        if (values.Count == 0) item.Remove(key);
        else
        {
            item.Set(key, new ConfigKeptData { Item = item.Item.Value, Values = new(values) });
            GearKeepRuntime.MarkUsed();
        }
        return true;
    }

    internal static void Restore()
    {
        IReadOnlyList<(ItemInstanceRef Item, ConfigKeptData Data)> rows;
        try { rows = GearKeepRuntime.Readable(Key); }
        catch (KilnUnavailableException) { return; }
        foreach (var (item, data) in rows)
        {
            if (!Matches(item.Item, data)) continue;
            try { Items.RestoreConfigs(item, data.Values); }
            catch (KilnUnavailableException) { } // retry the next pass
        }
    }
}
