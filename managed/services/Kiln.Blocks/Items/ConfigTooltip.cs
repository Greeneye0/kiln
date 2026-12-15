// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using StatRow = Kiln.UiValuesNative.StatRow;

namespace Kiln;

// Build local labels and formats on the tick thread. The sync carries only the choices, never
// offsets, game pointers, or the text and format to send to the client's row builder.
internal sealed class ConfigTooltip(InstanceKey<ConfigKeptData> key, Func<EntityId, SyncedItem?> find,
    Func<uint, IReadOnlyDictionary<uint, TooltipValue?>> read, Func<uint, int, bool> shown)
{
    internal static void Start()
    {
        var client = new ConfigTooltip(ConfigKeeper.Key, InstanceData.Synced, Read, UiTooltipNative.StatShown);
        Events.On<InstanceDataSyncedEvent>(client.Changed);
        Events.On<ContentReadyEvent>(_ => client.Invalidate());
        Events.On<ContentChangedEvent>(e => { if (e.Kind is null) client.Invalidate(); });
        Ui.Screens.Changed += (_, _) => client.Invalidate();
        ServiceTickAccess.Add("kiln item config tooltips",
            _ => client.Tick(InstanceData.Synced, Ui.Tooltip.AddInstanceLines, UiTooltipNative.RegisterStats));
    }

    // The item's own tag takes priority. A buff can use the same config as equipment under
    // a different label. A present but ambiguous mapping explicitly disables that row.
    internal static IReadOnlyDictionary<uint, TooltipValue?> Match(JsonArray simple, IReadOnlyList<TooltipValue> rows)
    {
        var result = new Dictionary<uint, TooltipValue?>();
        foreach (var node in simple)
        {
            if (node is not JsonObject config || config["configId"] is not JsonValue idValue ||
                !idValue.TryGetValue<uint>(out var id) || id == 0 ||
                !Guid.TryParse((string?)config["locaTag"], out var tag) || tag == Guid.Empty) continue;
            var label = BlockIds.Fnv(tag);
            var same = rows.Where(row => row.LocaId == label).ToArray();
            if (same.Length == 0) continue;
            if (!result.TryAdd(id, same is [{ IsScaled: false } row] &&
                (string?)config["valueFormat"] == row.Format.ToString() ? row : null)) result[id] = null;
        }
        return result;
    }

    private static IReadOnlyDictionary<uint, TooltipValue?> Read(uint type)
    {
        try
        {
            if (Content.ItemData.Get(type) is { } entry && entry.GetJson("impactValues.simple")?["value"] is JsonArray simple)
                return Match(simple, entry.TooltipValues());
        }
        catch (Exception e) when (e is KilnUnavailableException or ArgumentException or InvalidOperationException
            or InvalidDataException or KeyNotFoundException or FormatException or System.Text.Json.JsonException) { }
        return new Dictionary<uint, TooltipValue?>();
    }

    private sealed record Choice(StatRow Row, TooltipLine Line);

    private static Choice Describe(uint id, double value, IReadOnlyDictionary<uint, TooltipValue?> local)
    {
        var bonus = EquipBonus.Values.FirstOrDefault(b => b.ConfigId == id);
        var amount = value / (bonus?.Scale ?? 1);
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
            label = 0x86a75e07;
            format = "Duration";
        }
        else if (local.TryGetValue(id, out var row))
        {
            name ??= row?.Label;
            label = row?.LocaId ?? 0;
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
        return new(stat, new TooltipLine(FormattableString.Invariant($"This item · {name} {number:G7}{unit}")));
    }

    private sealed class Entry(SyncedItem snapshot, Choice[] choices)
    {
        internal SyncedItem Snapshot => snapshot;
        internal Choice[] Choices => choices;
        private (UInt128 Mask, UiTooltipLines Lines)? _last;

        internal UiTooltipLines Lines(Func<uint, int, bool> check)
        {
            UInt128 mask = 0;
            for (var i = 0; i < Choices.Length; ++i)
            {
                var row = Choices[i].Row;
                if (row.Label == 0 || !check(row.Label, row.Value)) mask |= UInt128.One << i;
            }
            if (mask == 0) return UiTooltipLines.None;
            if (_last is { } last && last.Mask == mask) return last.Lines;
            var lines = new UiTooltipLines(true, null, Choices.Where((_, i) => (mask & (UInt128.One << i)) != 0)
                .Select(c => c.Line).ToArray());
            _last = (mask, lines);
            return lines;
        }
    }

    private volatile Dictionary<EntityId, Entry> _entries = [];
    private UiValueRegistration? _stats, _lines;
    private int _dirty = 1;
    private void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    internal void Changed(InstanceDataSyncedEvent e)
    {
        if (e.Mod == key.Mod && e.Key == key.Name || _entries.ContainsKey(e.Item.Entity)) Invalidate();
    }

    internal void Tick(Func<IReadOnlyList<SyncedItem>> items,
        Func<UiTooltipLinesProvider, TooltipPlace, UiValueRegistration> lines,
        Func<UiTooltipStatsProvider, UiValueRegistration> stats)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0) return;
        var next = new Dictionary<EntityId, Entry>();
        var types = new Dictionary<uint, IReadOnlyDictionary<uint, TooltipValue?>>();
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
            _stats?.Dispose();
            _lines?.Dispose();
            _stats = _lines = null;
            return;
        }
        try { if (_lines == null && lines(Provide, TooltipPlace.AfterStats) is { Ok: true } l) _lines = l; }
        catch (KilnUnavailableException) { }
        try { if (_stats == null && stats(ProvideStats) is { Ok: true } s) _stats = s; }
        catch (KilnUnavailableException) { } // shorter table or unqualified client, retain the lines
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
