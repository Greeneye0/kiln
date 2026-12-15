// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln.BlocksTests;

[Collection("instance data")]
public sealed class ConfigKeepTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    public ConfigKeepTests() => GearKeepRuntime.Used = true;
    public void Dispose()
    {
        _h.Dispose();
        GearKeepRuntime.ResetForTests();
    }

    [Fact]
    public void TwinCopiesKeepSeparateBonusesAndBuffsThroughAMoveAndSave()
    {
        var keeper = new ConfigKeeper();
        var w = _h.World;
        var chest = w.Chest(ChestTemplate, A);
        var copy = Rec.Of(Rec.Sword, level: 7, perksAvailable: 5, perksUnlocked: 3);
        var first = w.Give(chest, 0, copy);
        var other = w.Give(chest, 1, copy);
        var stamina = EquipBonus.Stamina.ConfigId;
        var data = new Dictionary<uint, double> { [stamina] = 55, [ConfigNative.BuffDuration] = 1.25 };
        Assert.True(keeper.Store(first, data));
        data[stamina] = 45;
        Assert.True(keeper.Store(other, data));
        w.Move(first, chest, 2);
        _h.Save(1);
        _h.Restart(1, FakeInstanceWorld.Load(w.SaveGame()));
        w = _h.World;
        chest = w.HolderAt(ChestTemplate, A);
        var a = w.At(chest, 2);
        var b = w.At(chest, 1);
        Assert.Null(keeper.Of(first));
        Assert.Equal(1.25, keeper.Of(a)![ConfigNative.BuffDuration]);
        Assert.Equal(55, keeper.Of(a)![stamina]);
        Assert.Equal(45, keeper.Of(b)![stamina]);
        Assert.False(keeper.Store(first, data));
        Assert.True(keeper.Store(a, new Dictionary<uint, double>()));
        Assert.Null(keeper.Of(a));
        Assert.Equal(45, keeper.Of(b)![stamina]);
    }
}

public sealed class ConfigTooltipTests
{
    private const uint Type = 731;
    private readonly InstanceSyncClient _sync = new();
    private readonly InstanceKey<ConfigKeptData> _key = new(new InstanceKeyInfo(
        TestMods.Create(GearKeepRuntime.DataMod), ConfigKeeper.DataKey, typeof(ConfigKeptData), Persist.World, null)
        { Sync = InstanceSync.Nearby });
    private uint _seq;
    private static UiItemView View(uint entity, uint type = Type, uint flags = 2) =>
        new(flags, new EntityId(10), new EntityId(55), new EntityId(entity), new ItemId(type), new EntityId(60),
            0, 0, 0, 1, 0, 0, 1, 1, ItemRarity.Rare, GameScreen.None);

    private void Receive(ConfigTooltip client, uint entity, Dictionary<uint, double>? values, uint type = Type)
    {
        var update = new SyncUpdate { Reset = _seq == 0, Prev = _seq, Seq = ++_seq };
        var row = new SyncItemUpdate { Entity = entity, Item = Type, Holder = 10, Slot = (int)entity - 101 };
        row.Values.Add((_key.Mod, _key.Name, values == null ? null : JsonSerializer.Serialize(new ConfigKeptData { Item = type, Values = values })));
        update.Items.Add(row);
        foreach (var e in _sync.Apply(update)) client.Changed(e);
    }

    [Fact]
    public void ProofAndExactReportedValuesControlTheRowsAndTheirFallbacks()
    {
        var shown = new Dictionary<uint, int>();
        var client = new ConfigTooltip(_key, _sync.Find, _ => new Dictionary<uint, ConfigTooltip.Binding?>(),
            (label, raw) => shown.TryGetValue(label, out var actual) && actual == raw);
        var disposed = 0;
        void Tick() => client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => ++disposed),
            _ => new(true, null, 2, _ => ++disposed));
        var sprint = EquipBonus.SprintSpeed;
        var amount = ItemConfigs.ToConfig(sprint, .25);
        Assert.Equal(2, amount);
        Receive(client, 101, new() { [sprint.ConfigId] = amount!.Value, [ConfigNative.BuffDuration] = 1.25 });
        Receive(client, 102, new() { [sprint.ConfigId] = .4 });
        Tick();
        var rows = new UiValuesNative.StatRow[128];
        Assert.Equal(0, client.ProvideStats(View(101, flags: 0), rows));
        Assert.Equal(0, client.ProvideStats(View(101, 99), rows));
        Assert.Equal(2, client.ProvideStats(View(101), rows));
        Assert.Equal(sprint.Row, rows[0].Label);
        Assert.Equal(25, rows[0].Value);
        Assert.Equal(3u, rows[0].Flags);
        Assert.Equal(1250, rows[1].Value);
        Assert.Equal((uint)TooltipValueFormat.Duration, rows[1].Format);
        Assert.Equal(2, client.Provide(default, View(101)).Lines.Count);
        shown[sprint.Row] = 25;
        Assert.Contains("1.25s", Assert.Single(client.Provide(default, View(101)).Lines).Text.For("en"));
        shown[rows[1].Label] = 1250;
        Assert.Empty(client.Provide(default, View(101)).Lines);
        Assert.Equal(1, client.ProvideStats(View(102), rows));
        Assert.Equal(5, rows[0].Value);
        Assert.Single(client.Provide(default, View(102)).Lines);
        Receive(client, 101, null);
        Assert.Equal(0, client.ProvideStats(View(101), rows)); // immediate even before refresh
        Receive(client, 102, new() { [sprint.ConfigId] = 8 }, 99);
        Tick();
        Assert.Equal(0, client.ProvideStats(View(102), rows));
        Assert.Equal(2, disposed);
    }

    [Fact]
    public void BuffTagsWinOverEquipmentAndAmbiguousLabelsKeepTheLine()
    {
        var bonus = EquipBonus.Stamina;
        var tag = Guid.NewGuid();
        var label = BlockIds.Fnv(tag);
        JsonArray simple = [new JsonObject { ["$type"] = "Sint32ImpactConfig", ["configId"] = bonus.ConfigId, ["locaTag"] = tag.ToString(), ["valueFormat"] = "Normal" }];
        var row = new TooltipValue(label, "Stamina", 5, 5, "+5", TooltipValueFormat.Normal, true, false);
        var local = ConfigTooltip.Match(simple, [row]);
        var client = new ConfigTooltip(_key, _sync.Find, _ => local, (_, _) => false);
        void Tick() => client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => { }),
            _ => throw new KilnUnavailableException("ui.tooltip.stats", "short core"));
        Receive(client, 101, new() { [bonus.ConfigId] = 10 });
        Tick();
        var rows = new UiValuesNative.StatRow[128];
        Assert.Equal(1, client.ProvideStats(View(101), rows));
        Assert.Equal(label, rows[0].Label);
        Assert.Equal(10, rows[0].Value);
        Assert.Equal(1u, rows[0].Flags);
        local = ConfigTooltip.Match(simple, [row, row]);
        Receive(client, 101, new() { [bonus.ConfigId] = 12 });
        Tick();
        Assert.Equal(0, client.ProvideStats(View(101), rows));
        Assert.Contains("12", Assert.Single(client.Provide(default, View(101)).Lines).Text.For("en"));
    }

    [Fact]
    public void UnsignedBonusesRespectTheEquipmentVariableRange()
    {
        foreach (var bonus in new[] { EquipBonus.FrostResist, EquipBonus.MagicalArmor, EquipBonus.PhysicalArmor })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ItemConfigs.ToConfig(bonus, -1));
            Assert.Equal((double)uint.MaxValue, ItemConfigs.ToConfig(bonus, uint.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => ItemConfigs.ToConfig(bonus, 4294967296d));
        }
        Assert.Equal(-5, ItemConfigs.ToConfig(EquipBonus.Health, -5));
    }

    [Fact]
    public void IntegerRowsAndFallbacksUseTheBoundAmounts()
    {
        var client = new ConfigTooltip(_key, _sync.Find, _ => new Dictionary<uint, ConfigTooltip.Binding?>(), (_, _) => false);
        Receive(client, 101, new()
        {
            [EquipBonus.MagicalArmor.ConfigId] = -10,
            [EquipBonus.ShroudTime.ConfigId] = 2.5,
            [EquipBonus.Health.ConfigId] = 123456789,
        });
        client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => { }), _ => new(true, null, 2, _ => { }));
        var rows = new UiValuesNative.StatRow[128];
        Assert.Equal(3, client.ProvideStats(View(101), rows));
        Assert.Equal(0, rows[0].Value);
        Assert.Equal(3000, rows[1].Value);
        var lines = client.Provide(default, View(101)).Lines;
        Assert.Contains("Armor Points 0", lines[0].Text.For("en"));
        Assert.Contains("3s", lines[1].Text.For("en"));
        Assert.Contains("123456789", lines[2].Text.For("en"));
    }

    [Fact]
    public void AmbiguousSourceTagsCannotClaimAnotherConfigsRow()
    {
        var tag = Guid.NewGuid();
        var label = BlockIds.Fnv(tag);
        JsonArray simple = [new JsonObject { ["$type"] = "Sint32ImpactConfig", ["configId"] = 1u, ["locaTag"] = tag.ToString(), ["valueFormat"] = "Normal" },
            new JsonObject { ["$type"] = "Sint32ImpactConfig", ["configId"] = 2u, ["locaTag"] = tag.ToString(), ["valueFormat"] = "Normal" }];
        var map = ConfigTooltip.Match(simple, [new TooltipValue(label, "Life", 5, 5, "+5", TooltipValueFormat.Normal, true, false)]);
        Assert.Null(map[1]);
        Assert.Null(map[2]);
    }

    [Fact]
    public void AFullPatchFitsTheSharedWriterAndDisconnectDisposesBothProviders()
    {
        var client = new ConfigTooltip(_key, _sync.Find, _ => new Dictionary<uint, ConfigTooltip.Binding?>(), (_, _) => false);
        Receive(client, 101, Enumerable.Range(1, 128).ToDictionary(i => (uint)i, i => (double)i));
        var disposed = 0;
        void Tick() => client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => ++disposed),
            _ => new(true, null, 2, _ => ++disposed));
        Tick();
        var lines = client.Provide(default, View(101)).Lines;
        Assert.InRange(lines.Count, 1, 16);
        Assert.All(lines, l => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(l.Text.For("en")), 1, 4096));
        var text = string.Join(" ", lines.Select(l => l.Text.For("en")));
        for (int i = 1; i <= 128; ++i) Assert.Contains($"0x{i:x8} {i}", text);
        foreach (var e in _sync.Clear()) client.Changed(e);
        Assert.Empty(client.Provide(default, View(101)).Lines);
        Tick();
        Assert.Equal(2, disposed);
    }

    [Fact]
    public void EarlySyncRetriesOnlyTheUnavailableProviderAndDisconnectCancelsRetries()
    {
        var client = new ConfigTooltip(_key, _sync.Find, _ => new Dictionary<uint, ConfigTooltip.Binding?>(), (_, _) => false);
        Receive(client, 101, new() { [EquipBonus.Health.ConfigId] = 7 });
        int lines = 0, stats = 0, reads = 0, removed = 0;
        void Tick() => client.Tick(() => { ++reads; return _sync.All(); },
            (_, _) => ++lines == 1 ? throw new InvalidOperationException("UI starting") : new(true, null, 1, _ => ++removed),
            _ => ++stats == 1 ? new(true, null, 2, _ => ++removed) : throw new InvalidOperationException("duplicate"));
        Tick();
        Assert.Equal((1, 1, 1), (lines, stats, reads));
        for (var i = 0; i < 25; ++i) Tick();
        Assert.Equal((2, 1, 1), (lines, stats, reads));
        foreach (var e in _sync.Clear()) client.Changed(e);
        for (var i = 0; i < 100; ++i) Tick();
        Assert.Equal((2, 1, 2, 2), (lines, stats, reads, removed));
    }

    [Fact]
    public void GroupedLinesFitEvenWithOneSlotAndLongMultibyteLabels()
    {
        var text = Enumerable.Repeat(new string('日', 256), 128).ToArray();
        var line = Assert.Single(ConfigTooltip.Fit(text, 1).Lines).Text.For("en");
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(line), 1, 4096);
        Assert.EndsWith("+123 more", line);
        Assert.Empty(ConfigTooltip.Fit(text, 0).Lines);
        var grouped = ConfigTooltip.Fit(["A 100", "B 2", "C 9"], 2).Lines;
        Assert.Equal(2, grouped.Count);
        Assert.Contains("A 100 · B 2", grouped[0].Text.For("en"));
        Assert.Contains("C 9", grouped[1].Text.For("en"));
    }

    [Fact]
    public void OnlyNumericLocalConfigsCanReplaceRowsAndOnlyBuffDurationCanSetTheTimer()
    {
        var tag = Guid.NewGuid();
        var label = BlockIds.Fnv(tag);
        var config = new JsonObject { ["$type"] = "Uint32ImpactConfig", ["configId"] = 7u,
            ["locaTag"] = tag.ToString(), ["valueFormat"] = "Normal" };
        JsonArray simple = [config];
        var row = new TooltipValue(label, "Health", 5, 5, "+5", TooltipValueFormat.Normal, true, false);
        var local = ConfigTooltip.Match(simple, [row]);
        var client = new ConfigTooltip(_key, _sync.Find, _ => local, (_, _) => false);
        var rows = new UiValuesNative.StatRow[128];
        int Render(double number)
        {
            Receive(client, 101, new() { [7] = number });
            client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => { }), _ => new(true, null, 2, _ => { }));
            return client.ProvideStats(View(101), rows);
        }
        Assert.Equal(1, Render(-1));
        Assert.Equal(0, rows[0].Value);
        config["$type"] = "BuffImpactConfig";
        local = ConfigTooltip.Match(simple, [row]);
        Assert.Equal(0, Render(1));
        foreach (var reserved in new[] { 0x86a75e07u, 0x88fbd16du, 0xac2ed761u })
        {
            local = new Dictionary<uint, ConfigTooltip.Binding?> { [7] = new(row with
                { LocaId = reserved, Format = TooltipValueFormat.Duration }, "TimeImpactConfig") };
            Assert.Equal(0, Render(3));
        }
    }

    [Fact]
    public void RestedHasNoGameRowAndItsFallbackUsesSeconds()
    {
        var client = new ConfigTooltip(_key, _sync.Find, _ => new Dictionary<uint, ConfigTooltip.Binding?>(), (_, _) => false);
        Receive(client, 101, new() { [EquipBonus.RestedMinDuration.ConfigId] = 15.5 });
        client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => { }), _ => new(true, null, 2, _ => { }));
        Assert.Equal(0, client.ProvideStats(View(101), new UiValuesNative.StatRow[128]));
        Assert.Contains("15.5s", Assert.Single(client.Provide(default, View(101)).Lines).Text.For("en"));
    }

    [Fact]
    public void BonusUsesGameUnitsAndOnlyCanonicalConfigIds()
    {
        Assert.Equal(117, EquipBonus.Values.Select(b => b.ConfigId).Distinct().Count());
        foreach (var bonus in EquipBonus.Values) Assert.Same(bonus, ItemConfigs.GameBonus(bonus));
        Assert.Null(ItemConfigs.ToConfig(EquipBonus.Stamina, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => ItemConfigs.ToConfig(EquipBonus.Stamina, 1.2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ItemConfigs.ToConfig(EquipBonus.SprintSpeed, double.NaN));
        Assert.Throws<ArgumentException>(() => ItemConfigs.GameBonus(EquipBonus.Stamina with { Config = "0x42" }));
    }
}
