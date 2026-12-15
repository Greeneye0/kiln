// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

// The equip follower is keyed by perk ID. Rewriting a live config would affect every
// item using it and would not restart that follower. Give each distinct roll one ID
// on both peers. Only the stamped item's existing slot choice travels in item data.
internal static class PerkValues
{
    private const string Prefix = GearKeepRuntime.DataMod + ":pv1-";

    internal readonly record struct Roll(Guid Source, uint Target, float Value)
    {
        internal string Name => $"{Prefix}{Source:N}-{Target:x8}-{BitConverter.SingleToUInt32Bits(Value):x8}";
        internal string GameName => Name.Replace(':', '.');
        internal Guid Id => BlockIds.Derive(GearKeepRuntime.DataMod, "perk", Name[(GearKeepRuntime.DataMod.Length + 1)..]);
    }

    internal static Roll? Parse(string? name)
    {
        if (name == null || name.Length != Prefix.Length + 50 || !name.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var body = name.AsSpan(Prefix.Length);
        if (!Guid.TryParseExact(body[..32], "N", out var guid) || guid == Guid.Empty ||
            !uint.TryParse(body.Slice(33, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var target) ||
            !uint.TryParse(body[42..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits)) return null;
        var value = BitConverter.UInt32BitsToSingle(bits);
        var roll = new Roll(guid, target, value == 0 ? 0 : value);
        return float.IsFinite(value) && Math.Abs(value) <= 100_000 && name == roll.Name ? roll : null;
    }

    internal readonly record struct Field(string Path, TooltipValueFormat? Format, uint Label)
    {
        // Include the particular config/share and units. A changed game template must
        // never reinterpret an old save's mana amount as a different stat or unit.
        internal uint Tag => BlockIds.Fnv($"{Path}/{Format}/{Label:x8}");

        internal bool Accepts(double value) => double.IsFinite(value) && Math.Abs(value) <= 100_000 &&
            (value == 0 || (float)value != 0) && Format switch
            {
                null => value is >= 0 and <= 10,
                TooltipValueFormat.Percentage => true,
                _ => Math.Truncate(value) == value,
            };

        internal bool Matches(Roll roll, double effective, IReadOnlyList<TooltipValue> rows)
        {
            if (roll.Target != Tag || effective != roll.Value) return false;
            if (Format == null) return rows.Count == 0;
            var raw = Format == TooltipValueFormat.Percentage
                ? Math.Round(roll.Value * 100.0, MidpointRounding.AwayFromZero) : roll.Value;
            return rows is [{ IsScaled: false } row] && row.Format == Format && row.LocaId == Label && row.Raw == raw;
        }

        internal JsonObject Definition(Roll roll) => new()
        {
            ["guid"] = roll.Id.ToString(),
            ["name"] = roll.GameName,
            ["base"] = roll.Source.ToString(),
            ["fields"] = new JsonObject { [Path] = (double)roll.Value },
        };
    }

    // GetJson of the two raw lists retains the variant, config ID, units and locaTag.
    // Reading just the friendly alias map would hide duplicate IDs.
    internal static Field? Select(JsonArray simple, JsonArray scaled, IReadOnlyList<TooltipValue> rows,
        JsonObject damage, JsonObject armor)
    {
        if (scaled.Count != 0) return null;
        var dmg = (bool?)damage["isSet"];
        var arm = (bool?)armor["isSet"];
        if (dmg == null || arm == null) return null;
        if (dmg.Value || arm.Value)
        {
            if (dmg == arm || simple.Count != 0 || rows.Count != 0 ||
                (dmg.Value ? damage : armor)["distribution"] is not JsonObject distribution) return null;
            string? stat = null;
            foreach (var (name, node) in distribution)
            {
                if (node is not JsonValue number || !number.TryGetValue<double>(out var share) || !double.IsFinite(share)) return null;
                if (share == 0) continue;
                if (stat != null || share < 0 || !Share(dmg.Value, name)) return null;
                stat = name;
            }
            if (stat == null) return null;
            var group = dmg.Value ? "damageModifier" : "perkArmorSetup";
            return new Field($"{group}.distribution.{stat}", null, 0);
        }
        if (rows is not [{ IsScaled: false, LocaId: not 0 } row]) return null;
        var ids = new HashSet<uint>();
        Field? result = null;
        foreach (var node in simple)
        {
            if (node is not JsonObject config || config["configId"] is not JsonValue idValue ||
                !idValue.TryGetValue<uint>(out var id) || id == 0 || !ids.Add(id)) return null;
            var kind = (string?)config["$type"];
            if (kind is not ("Sint32ImpactConfig" or "FloatImpactConfig")) continue;
            if (result != null || !Guid.TryParse((string?)config["locaTag"], out var tag) || tag == Guid.Empty ||
                BlockIds.Fnv(tag) != row.LocaId || (string?)config["valueFormat"] != row.Format.ToString()) return null;
            if (kind == "Sint32ImpactConfig" ? row.Format is not (TooltipValueFormat.Normal or TooltipValueFormat.DurationMilliseconds)
                : row.Format != TooltipValueFormat.Percentage) return null;
            result = new Field($"impactValues.0x{id:x8}", row.Format, row.LocaId);
        }
        return result;
    }

    private static bool Share(bool damage, string name) => damage
        ? name is "physicalCutDamage" or "physicalPierceDamage" or "physicalBluntDamage" or "magicalFireDamage" or "magicalIceDamage"
            or "magicalFogDamage" or "magicalLightningDamage" or "poisonDamage" or "healing"
        : name is "physical" or "blunt" or "pierce" or "cut" or "magical" or "fire" or "ice" or "fog" or "lightning";

    private static Field? Read(GameDataEntry entry) =>
        entry.GetJson("impactValues.simple")?["value"] is JsonArray simple &&
        entry.GetJson("impactValues.scaled")?["value"] is JsonArray scaled &&
        entry.GetJson("damageModifier")?["value"] is JsonObject damage &&
        entry.GetJson("perkArmorSetup")?["value"] is JsonObject armor
            ? Select(simple, scaled, entry.TooltipValues(), damage, armor) : null;

    private static bool Unavailable(Exception e) => e is KilnUnavailableException or ArgumentException or InvalidOperationException
        or InvalidDataException or KeyNotFoundException or FormatException or System.Text.Json.JsonException or NotSupportedException;

    internal static string? Prepare(PerkRef perk, double value, out string? name)
    {
        name = null;
        try
        {
            if (perk.Value is not { Length: > 0 } key || !PerkNames.TryResolve(key, out var id, out _) || id == 0 ||
                Content.Perks.Get(id) is not { IsClone: false } entry || entry.Guid == Guid.Empty || entry.Id != id)
                return "Choose a game perk by name or GUID.";
            if (Read(entry) is not { } field) return "This perk has no single supported value and matching game row.";
            if (!field.Accepts(value)) return "Use a finite value within ±100000, whole for integer rows, or 0 to 10 for damage and armour shares.";
            var roll = new Roll(entry.Guid, field.Tag, value == 0 ? 0 : (float)value);
            if (Ensure(roll, field) is { } reason) return reason;
            name = roll.Name;
            return null;
        }
        catch (Exception e) when (Unavailable(e)) { return $"Cannot prepare this perk value. {e.Message}"; }
    }

    internal sealed class RestorePass
    {
        private readonly Dictionary<string, bool> _ready = new(StringComparer.Ordinal);
        private Dictionary<Guid, GameDataDefinition>? _placeholders;

        // On first load, listing every saved definition for each distinct roll would
        // cost quadratic time. Build the index only if we actually see a placeholder.
        internal GameDataDefinition? Placeholder(Guid id)
        {
            _placeholders ??= Content.GameDataDefinitions()
                .Where(d => d.IsPlaceholder && d.Section == GameDataSection.Perks).ToDictionary(d => d.Guid);
            return _placeholders.GetValueOrDefault(id);
        }

        internal bool Prepare(string?[] names)
        {
            foreach (var name in names)
            {
                if (name == null || !name.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                if (!_ready.TryGetValue(name, out var ok))
                {
                    try
                    {
                        ok = Parse(name) is { } roll && Content.Perks.Get(roll.Source) is { IsClone: false } entry &&
                            entry.Guid == roll.Source && Read(entry) is { } field && field.Tag == roll.Target &&
                            field.Accepts(roll.Value) && Ensure(roll, field, this) == null;
                    }
                    catch (Exception e) when (Unavailable(e)) { ok = false; }
                    _ready[name] = ok;
                }
                if (!ok) return false;
            }
            return true;
        }
    }

    // A nearby item update may arrive a few ticks before its definition. Keep a
    // useful, localised fallback and steer no game row until the peer caught up.
    internal static (uint? Id, string? Title) Tooltip(Roll roll)
    {
        try
        {
            if (Content.Perks.Get(roll.Source) is not { IsClone: false } source || source.Guid != roll.Source ||
                Read(source) is not { } field || field.Tag != roll.Target || !field.Accepts(roll.Value)) return default;
            var amount = field.Format switch
            {
                null or TooltipValueFormat.Percentage => $"{roll.Value * 100:0.##}%",
                TooltipValueFormat.DurationMilliseconds => $"{roll.Value} ms",
                _ => roll.Value.ToString(CultureInfo.CurrentCulture),
            };
            var title = $"{source.DisplayName} ({amount})";
            var id = BlockIds.Fnv(roll.Id);
            return (id != 0 && Content.Perks.Get(id) is { } entry && Confirmed(entry, roll, field) ? id : null, title);
        }
        catch (Exception e) when (Unavailable(e)) { return default; }
    }

    private static bool Confirmed(GameDataEntry entry, Roll roll, Field field)
    {
        if (!entry.IsClone || entry.Id != BlockIds.Fnv(roll.Id) || entry.Guid != roll.Id || entry.Name != roll.GameName) return false;
        if (field.Format == null && entry.Get(field.Path.Split('.')[0] + ".isSet").Integer == 0) return false;
        var rows = entry.TooltipValues();
        if (field.Format != null && rows.Count == 0) return false; // an inert placeholder has no configs to read
        return field.Matches(roll, entry.GetNumber(field.Path), rows);
    }

    private static string? Ensure(Roll roll, Field field, RestorePass? pass = null)
    {
        var id = BlockIds.Fnv(roll.Id);
        if (id == 0 || Content.Perks.Get(id) is { } taken && taken.Guid != roll.Id) return "This perk ID is already in use.";
        if (Content.Perks.Get(roll.Id) is { } found)
        {
            if (Confirmed(found, roll, field)) return null;
            // On a new process the missing-content keeper can already hold a
            // deliberately inert placeholder. Only take that exact record back.
            if ((pass ?? new RestorePass()).Placeholder(roll.Id) is not { } placeholder ||
                placeholder.Name != roll.GameName || placeholder.Base != roll.Source.ToString())
                return "The registered perk does not match this value.";
        }
        var definition = Content.Perks.Define(field.Definition(roll), 0);
        // A successfully grown perk map warns about clients that cannot grow theirs.
        // Registration plus readback is authoritative, even with that advisory.
        if (definition.State != "registered" || definition.IsPlaceholder)
            return definition.Error ?? definition.Warnings.FirstOrDefault() ?? "This perk is waiting for registration. Retry on a later tick.";
        return Content.Perks.Get(id) is { } registered && Confirmed(registered, roll, field)
            ? null : definition.Warnings.FirstOrDefault() ?? "The game did not confirm both the perk effect and its row.";
    }
}
