// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;
using StatRow = Kiln.UiValuesNative.StatRow;

namespace Kiln;

// Build local labels and formats on the tick thread. The sync carries only the choices, never
// offsets, game pointers, or the text and format to send to the client's row builder.
internal sealed class ConfigTooltip(InstanceKey<ConfigKeptData> key, Func<EntityId, SyncedItem?> find,
    Func<uint, IReadOnlyDictionary<uint, ConfigTooltip.Binding?>> read, Func<uint, int, bool> shown)
{
    internal static void Start()
    {
        var client = new ConfigTooltip(ConfigKeeper.Key, InstanceData.Synced, Read, UiTooltipNative.StatShown);
        Events.On<InstanceDataSyncedEvent>(client.Changed);
        Events.On<ContentReadyEvent>(_ => client.Invalidate());
        Events.On<ContentChangedEvent>(e => { if (e.Kind is null or ContentKind.Items) client.Invalidate(); });
        Ui.Screens.Changed += (_, _) => client.Invalidate();
        ServiceTickAccess.Add("kiln item config tooltips",
            _ => client.Tick(InstanceData.Synced, Ui.Tooltip.AddInstanceLines, UiTooltipNative.RegisterStats));
    }

    // The item's own tag takes priority. A buff can use the same config as equipment under
    // a different label. A present but ambiguous mapping explicitly disables that row.
    internal sealed record Binding(TooltipValue Row, string? Type)
    {
        internal uint LocaId => Row.LocaId;
    }

    internal static IReadOnlyDictionary<uint, Binding?> Match(JsonArray simple, IReadOnlyList<TooltipValue> rows)
    {
        var result = new Dictionary<uint, Binding?>();
        var labels = new Dictionary<uint, uint>();
        var ids = new HashSet<uint>();
        foreach (var node in simple)
        {
            if (node is not JsonObject config || config["configId"] is not JsonValue idValue ||
                !idValue.TryGetValue<uint>(out var id) || id == 0) continue;
            if (!ids.Add(id)) result[id] = null;
            if (!Guid.TryParse((string?)config["locaTag"], out var tag) || tag == Guid.Empty) continue;
            var label = BlockIds.Fnv(tag);
            // Check every source, including configs this particular copy did not override.
            if (!labels.TryAdd(label, id))
            {
                result[labels[label]] = result[id] = null;
                continue;
            }
            var same = rows.Where(row => row.LocaId == label).ToArray();
            var type = (string?)config["$type"];
            result.TryAdd(id, same is [{ IsScaled: false } row] &&
                type is ("Sint32ImpactConfig" or "Uint32ImpactConfig" or "FloatImpactConfig" or "TimeImpactConfig" or "BoolImpactConfig") &&
                (string?)config["valueFormat"] == row.Format.ToString() ? new(row, type) : null);
        }
        // An untagged equipment config cannot borrow another config's local label.
        foreach (var bonus in EquipBonus.Values)
            if (bonus.Row != 0 && labels.TryGetValue(bonus.Row, out var owner) && owner != bonus.ConfigId)
                result.TryAdd(bonus.ConfigId, null);
        return result;
    }

    private static IReadOnlyDictionary<uint, Binding?> Read(uint type)
    {
        try
        {
            if (Content.ItemData.Get(type) is { } entry && entry.GetJson("impactValues.simple")?["value"] is JsonArray simple)
                return Match(simple, entry.TooltipValues());
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException
            or InvalidDataException or KeyNotFoundException or FormatException or System.Text.Json.JsonException) { }
        return new Dictionary<uint, Binding?>();
    }

    private sealed record Choice(StatRow Row, string Text);

    // Match the native NUMBER conversion before converting to display units. A signed
    // number on a UI row says nothing about the underlying variable's signedness.
    private static double Applied(double value, string? type, EquipBonus? bonus)
    {
        if (type == null && bonus != null)
            type = !bonus.Whole ? "FloatImpactConfig" : ItemConfigs.Unsigned(bonus) ? "Uint32ImpactConfig" : "Sint32ImpactConfig";
        return type switch
        {
            "Uint32ImpactConfig" => Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, uint.MaxValue),
            "Sint32ImpactConfig" => Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue),
            "BoolImpactConfig" => value == 0 ? 0 : 1,
            "FloatImpactConfig" => (float)value,
            _ => value,
        };
    }

    private static Choice Describe(uint id, double value, IReadOnlyDictionary<uint, Binding?> local)
    {
        var bonus = EquipBonus.Values.FirstOrDefault(b => b.ConfigId == id);
        var mapped = local.TryGetValue(id, out var binding);
        var amount = Applied(value, binding?.Type, bonus) / (bonus?.Scale ?? 1);
        var name = bonus?.DisplayName;
        if (bonus == EquipBonus.ParryBase) name = "Base parry power";
        if (bonus == EquipBonus.Block) name = "Block bonus";
        var label = bonus?.Row ?? 0;
        var signed = bonus?.Signed ?? false;
        // RestedMinDuration has no game row. Its catalog unit is seconds even though
        // the unused row format defaults to Percentage.
        var format = bonus == EquipBonus.RestedMinDuration ? "Duration" : bonus?.Format;
        var append = label != 0;
        if (id == ConfigNative.BuffDuration)
        {
            name = "Buff duration";
            label = mapped && (binding?.LocaId != 0x86a75e07 || binding.Row.Format != TooltipValueFormat.Duration)
                ? 0u : 0x86a75e07u;
            format = "Duration";
        }
        else if (mapped)
        {
            var row = binding?.Row;
            name ??= row?.Label;
            label = row?.LocaId ?? 0;
            // The item builder diverts the timer and omits the level and special
            // item labels at 0xd73079..0xd7308f. They are never ordinary stat rows.
            if (label is 0x86a75e07 or 0x88fbd16d or 0xac2ed761) label = 0;
            format = row?.Format.ToString() ?? format;
            signed = row?.IsSigned ?? false;
            append = false;
        }
        else if (id == Compiler.ConfigOvercharge)
        {
            name = "Overcharge";
            label = Compiler.RowOvercharge;
            format = "Percentage";
        }
        var scale = format switch { "Percentage" or "Float" => 100, "Duration" => 1000, _ => 1 };
        StatRow stat = default;
        if (label != 0 && Enum.TryParse<TooltipValueFormat>(format, out var kind) &&
            kind <= TooltipValueFormat.Float && amount * scale is >= int.MinValue and <= int.MaxValue)
        {
            stat = new StatRow { Label = label, Value = Compiler.RowValue(format!, amount), Format = (uint)kind,
                Flags = (signed ? 1u : 0u) | (append ? 2u : 0u) };
        }
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl)) name = $"Config 0x{id:x8}";
        var unit = format switch { "Percentage" => "%", "Duration" => "s", "DurationMilliseconds" => "ms", _ => "" };
        var number = format == "Percentage" ? amount * 100 : amount;
        var display = number == Math.Truncate(number) ? number.ToString("G", System.Globalization.CultureInfo.InvariantCulture)
            : number.ToString("G7", System.Globalization.CultureInfo.InvariantCulture);
        return new(stat, $"{name} {display}{unit}");
    }

    // Kiln's line writer drops a provider's entire reply if it runs out of room. Keep
    // ordinary rows separate and group larger patches inside the space left by other mods.
    internal static UiTooltipLines Fit(string[] text, int capacity)
    {
        if (capacity <= 0 || text.Length == 0) return UiTooltipLines.None;
        var lines = new List<TooltipLine>();
        for (int i = 0; i < text.Length;)
        {
            var room = capacity - lines.Count;
            var count = (text.Length - i + room - 1) / room;
            var line = new StringBuilder("This item");
            var bytes = line.Length;
            for (int j = 0; j < count; j++)
            {
                var next = Encoding.UTF8.GetByteCount(text[i]) + 4; // " · "
                if (bytes + next > 4096 - 32)
                {
                    if (room == 1)
                    {
                        line.Append($" · +{text.Length - i} more");
                        i = text.Length;
                    }
                    break;
                }
                line.Append(" · ").Append(text[i++]);
                bytes += next;
            }
            lines.Add(new TooltipLine(line.ToString()));
        }
        return new(true, null, lines.ToArray());
    }

    private sealed class Entry(SyncedItem snapshot, Choice[] choices)
    {
        internal SyncedItem Snapshot => snapshot;
        internal Choice[] Choices => choices;
        private (UInt128 Mask, int Capacity, UiTooltipLines Lines)? _last;

        internal UiTooltipLines Lines(Func<uint, int, bool> check)
        {
            UInt128 mask = 0;
            for (var i = 0; i < Choices.Length; ++i)
            {
                var row = Choices[i].Row;
                if (row.Label == 0 || !check(row.Label, row.Value)) mask |= UInt128.One << i;
            }
            if (mask == 0) return UiTooltipLines.None;
            var capacity = UiTooltipNative.LineCapacity;
            if (_last is { } last && last.Mask == mask && last.Capacity == capacity) return last.Lines;
            var lines = Fit(Choices.Where((_, i) => (mask & (UInt128.One << i)) != 0)
                .Select(c => c.Text).ToArray(), capacity);
            _last = (mask, capacity, lines);
            return lines;
        }
    }

    private volatile Dictionary<EntityId, Entry> _entries = [];
    private UiValueRegistration? _stats, _lines;
    private int _dirty = 1;
    private int _retry, _delay = 25;
    private void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    internal void Changed(InstanceDataSyncedEvent e)
    {
        if (e.Mod == key.Mod && e.Key == key.Name || _entries.ContainsKey(e.Item.Entity)) Invalidate();
    }

    internal void Tick(Func<IReadOnlyList<SyncedItem>> items,
        Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> lines,
        Func<UiTooltipStatsProvider, UiValueRegistration> stats)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0)
        {
            if (_retry > 0 && --_retry == 0) Register(lines, stats);
            return;
        }
        var next = new Dictionary<EntityId, Entry>();
        var types = new Dictionary<uint, IReadOnlyDictionary<uint, Binding?>>();
        try
        {
            foreach (var item in items())
            {
                if (item.Entity.IsNone) continue;
                ConfigKeptData? data;
                try { if (!item.TryGet(key, out data)) continue; }
                catch (InvalidDataException) { continue; }
                if (!ConfigKeeper.Matches(item.Item, data)) continue;
                if (!types.TryGetValue(data.Item, out var local)) types[data.Item] = local = read(data.Item);
                var choices = data.Values.Select(p => Describe(p.Key, p.Value, local)).ToArray();
                // Two different configs can share a display label. Neither may win by dictionary order.
                var conflicts = choices.GroupBy(c => c.Row.Label).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
                for (var i = 0; i < choices.Length; ++i)
                    if (conflicts.Contains(choices[i].Row.Label)) choices[i] = choices[i] with { Row = default };
                next[item.Entity] = new(item, choices);
            }
        }
        catch (KilnUnavailableException) { next.Clear(); }
        _entries = next;
        if (next.Count == 0)
        {
            _retry = 0;
            _delay = 25;
            _stats?.Dispose();
            _lines?.Dispose();
            _stats = _lines = null;
            return;
        }
        Register(lines, stats);
    }

    private void Register(Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> lines,
        Func<UiTooltipStatsProvider, UiValueRegistration> stats)
    {
        try { if (_lines == null && lines(Provide, TooltipPlace.AfterStats) is { Ok: true } l) _lines = l; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        try { if (_stats == null && stats(ProvideStats) is { Ok: true } s) _stats = s; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        // A sync may arrive before the UI is ready. Retry just the missing provider
        // without rebuilding any snapshots. Back off on permanently shorter tables.
        _retry = _stats == null || _lines == null ? _delay : 0;
        _delay = _retry == 0 ? 25 : Math.Min(1500, 2 * _delay);
    }

    private Entry? Proven(in UiItemView item)
    {
        if ((item.Flags & UiValuesNative.ViewServerEntity) == 0 || item.ServerEntity.IsNone ||
            !_entries.TryGetValue(item.ServerEntity, out var entry) || entry.Snapshot.Item != item.Item) return null;
        try
        {
            if (ReferenceEquals(find(item.ServerEntity), entry.Snapshot)) return entry;
            Invalidate();
        }
        catch (KilnUnavailableException) { }
        return null;
    }

    internal UiTooltipLines Provide(in UiValueContext context, in UiItemView item) =>
        Proven(in item)?.Lines(shown) ?? UiTooltipLines.None;

    internal int ProvideStats(in UiItemView item, Span<StatRow> rows)
    {
        if (Proven(in item) is not { } entry) return 0;
        var count = 0;
        foreach (var choice in entry.Choices)
            if (choice.Row.Label != 0 && count < rows.Length) rows[count++] = choice.Row;
        return count;
    }
}
