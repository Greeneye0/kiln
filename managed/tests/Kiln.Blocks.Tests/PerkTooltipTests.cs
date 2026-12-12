// SPDX-License-Identifier: MIT
// Drive the real instance sync receiver with two physical copies of one item type.
// Only the game UI hook and the loaded perk registry are replaced by test doubles.
using System.Text.Json;
using Xunit;

namespace Kiln;

public sealed class PerkTooltipTests
{
    private const uint Type = 731;
    private readonly InstanceSyncClient _sync = new();
    private readonly InstanceKey<PerkKeptData> _key = new(new InstanceKeyInfo(
        TestMods.Create(GearKeepRuntime.DataMod), PerkKeepRuntime.DataKey, typeof(PerkKeptData), Persist.World, null)
        { Sync = InstanceSync.Nearby });
    private readonly PerkTooltipClient _tooltip;
    private int _lookups;
    private uint _seq;
    private string? _modName = "Bright Step";

    public PerkTooltipTests()
    {
        _tooltip = new PerkTooltipClient(_key, _sync.Find, name =>
        {
            ++_lookups;
            return name switch { "game:health" => "More Health", "sample:step" => _modName, _ => null };
        });
    }

    private void Receive(uint entity, string? json, uint item = Type, int slot = 0)
    {
        var update = new SyncUpdate { Reset = _seq == 0, Prev = _seq, Seq = ++_seq };
        var row = new SyncItemUpdate { Entity = entity, Item = item, Holder = 10, Slot = slot };
        row.Values.Add((_key.Mod, _key.Name, json));
        update.Items.Add(row);
        foreach (var e in _sync.Apply(update)) _tooltip.Changed(e);
    }

    private static string Data(params string?[] slots) =>
        JsonSerializer.Serialize(new PerkKeptData { Item = Type, Slots = slots });

    private static UiItemView View(uint entity, uint type = Type, uint flags = 2) =>
        new(flags, new EntityId(10), new EntityId(55), new EntityId(entity), new ItemId(type), new EntityId(60),
            0, 0, 0, 1, 0, 0, 1, 1, ItemRarity.Rare, GameScreen.None);

    private static string[] Text(UiTooltipLines lines) => lines.Lines.Select(l => l.Text.For("en")).ToArray();

    [Fact]
    public void Only_the_proven_copy_gets_its_own_replacements_and_removals()
    {
        Receive(101, Data("game:health", null, "sample:step", "none", null));
        Receive(102, Data(null, null, null, null, "game:health"), slot: 4);
        _tooltip.Refresh(_sync.All());
        Assert.Equal(3, _lookups);
        var view = View(101);
        var lines = _tooltip.Provide(default, view);
        Assert.Equal(["This item · Perk 1 replaced by More Health", "This item · Perk 3 replaced by Bright Step",
            "This item · Perk 4 removed"], Text(lines));
        Assert.Equal(TooltipColor.Muted, lines.Lines[2].Color);
        Assert.Same(lines, _tooltip.Provide(default, view));
        Assert.Equal(["This item · Perk 5 replaced by More Health"], Text(_tooltip.Provide(default, View(102))));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(103)));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101, Type + 1)));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101, flags: 0)));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(0)));
        Assert.Equal(3, _lookups); // rendering never reads the live registry
    }

    [Fact]
    public void A_new_snapshot_or_disconnect_immediately_hides_old_lines_even_before_the_next_host_tick()
    {
        Receive(101, Data("game:health", null, null, null, null));
        _tooltip.Refresh(_sync.All());
        var view = View(101);
        Assert.Single(_tooltip.Provide(default, view).Lines);
        Receive(101, Data(null, "sample:step", null, null, null), slot: 1);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, view));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 2 replaced by Bright Step"], Text(_tooltip.Provide(default, view)));
        Receive(101, null);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, view));
        Receive(101, Data("game:health", null, null, null, null));
        _tooltip.Refresh(_sync.All());
        _sync.Clear();
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, view));
    }

    [Fact]
    public void Unresolved_names_are_not_interned_and_can_resolve_on_a_later_content_refresh()
    {
        _modName = null;
        Receive(101, Data(null, "sample:step", null, null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 2 replaced by Unknown perk"], Text(_tooltip.Provide(default, View(101))));
        _modName = "Step Again";
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 2 replaced by Step Again"], Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void A_bad_or_inherited_record_does_not_install_a_hook_or_hide_a_valid_neighbor()
    {
        Receive(101, "{");
        Receive(102, Data("none", null));
        Receive(103, Data(null, null, null, null, null));
        Receive(104, Data(null, null, "none", null, null), item: Type + 1);
        Receive(105, Data("  ", "none", null, null, null));
        _tooltip.Refresh(_sync.All());
        int attempts = 0;
        UiTooltipLinesProvider? provider = null;
        UiValueRegistration Install(UiTooltipLinesProvider fn, TooltipPlace place)
        {
            Assert.Equal(TooltipPlace.AfterStats, place);
            attempts++;
            if (attempts == 1) return new UiValueRegistration(false, "unavailable", 0, null);
            provider = fn;
            return new UiValueRegistration(true, null, 10, null);
        }
        _tooltip.Register(Install);
        Assert.Equal(0, attempts);
        Receive(106, Data(null, "none", null, null, null));
        _tooltip.Refresh(_sync.All());
        _tooltip.Register(Install);
        Assert.Null(provider);
        _tooltip.Register(Install);
        _tooltip.Register(Install);
        Assert.Equal(2, attempts);
        Assert.NotNull(provider);
        Assert.Equal(["This item · Perk 2 removed"], Text(provider(default, View(106))));
        Assert.Same(UiTooltipLines.None, provider(default, View(104, Type + 1)));
    }
}
