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
    private int _typeReads;
    // The item type's five perk ids as the game's own rows show them (0 = empty). Null = the type cannot be read,
    // which is how every test that does not set it keeps today's "a line for every override".
    private uint?[]? _typeSlots;
    private const uint Health = 101, Step = 202;

    public PerkTooltipTests()
    {
        _tooltip = new PerkTooltipClient(_key, _sync.Find, name =>
        {
            ++_lookups;
            return name switch { "game:health" => "More Health", "sample:step" => _modName, _ => null };
        }, name => name switch { "game:health" => Health, "sample:step" => Step, _ => null },
        type =>
        {
            ++_typeReads;
            return type == Type ? _typeSlots : null;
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

    [Fact]
    public void Review_last_override_releases_the_provider_and_rejoining_can_reuse_an_entity()
    {
        int installs = 0, removals = 0;
        UiValueRegistration Install(UiTooltipLinesProvider fn, TooltipPlace place) =>
            new(true, null, (ulong)++installs, _ => ++removals);

        void Refresh() => _tooltip.Tick(_sync.All, Install);

        Receive(101, Data(null, "sample:step", null, null, null));
        Receive(102, Data("game:health", null, null, null, null), slot: 2);
        Refresh();
        Receive(101, Data(null, null, null, null, null));
        Refresh();
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Assert.Equal(["This item · Perk 1 replaced by More Health"], Text(_tooltip.Provide(default, View(102))));
        Assert.Equal((1, 0), (installs, removals));
        Receive(102, null, slot: 2);
        Refresh();
        Assert.Equal((1, 1), (installs, removals));

        Receive(101, Data("none", null, null, null, null));
        Refresh();
        foreach (var change in _sync.Clear()) _tooltip.Changed(change);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Refresh();
        Assert.Equal((2, 2), (installs, removals));

        _seq = 0;
        Receive(101, Data(null, null, "game:health", null, null));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Refresh();
        Assert.Equal((3, 2), (installs, removals));
        Assert.Equal(["This item · Perk 3 replaced by More Health"], Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void Review_suppression_matches_the_catalog_and_control_characters_cannot_add_lines()
    {
        _modName = "Bright Step\nOther line";
        Receive(101, Data("NONE", "sample:step", null, null, null));
        Receive(102, Data("game:health\0suffix", null, null, null, null), slot: 2);
        _tooltip.Refresh(_sync.All());
        var lines = _tooltip.Provide(default, View(101));
        Assert.Equal(["This item · Perk 1 removed", "This item · Perk 2 replaced by Unknown perk"], Text(lines));
        Assert.Equal(TooltipColor.Muted, lines.Lines[0].Color);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(102)));
        Assert.Equal(1, _lookups);
    }

    [Fact]
    public void Review_changes_to_another_key_rebind_the_proven_snapshot_before_the_next_draw()
    {
        int reads = 0, installs = 0, removals = 0;
        UiValueRegistration Install(UiTooltipLinesProvider fn, TooltipPlace place) =>
            new(true, null, (ulong)++installs, _ => ++removals);
        IReadOnlyList<SyncedItem> Read() { ++reads; return _sync.All(); }
        void ChangeOtherKey(uint entity)
        {
            var update = new SyncUpdate { Prev = _seq, Seq = ++_seq };
            var row = new SyncItemUpdate { Entity = entity, Item = Type, Holder = 10, Slot = 0 };
            row.Values.Add((_key.Mod, "values", "{}"));
            update.Items.Add(row);
            foreach (var e in _sync.Apply(update)) _tooltip.Changed(e);
        }

        Receive(101, Data(null, "sample:step", null, null, null));
        _tooltip.Tick(Read, Install);
        ChangeOtherKey(102);
        _tooltip.Tick(Read, Install);
        Assert.Equal(1, reads); // unrelated copies cost nothing
        ChangeOtherKey(101);
        ChangeOtherKey(101);
        _tooltip.Tick(Read, Install);
        Assert.Equal((2, 1, 0), (reads, installs, removals));
        Assert.Equal(["This item · Perk 2 replaced by Bright Step"], Text(_tooltip.Provide(default, View(101))));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(102)));

        _tooltip.Invalidate();
        _tooltip.Tick(() => throw new KilnUnavailableException("saves.instance_data.sync", "offline"), Install);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Assert.Equal(1, removals);
        _tooltip.Invalidate();
        _tooltip.Tick(Read, Install);
        Assert.Equal(2, installs);
    }

    [Fact]
    public void An_override_naming_the_perk_the_type_already_has_adds_no_line()
    {
        _typeSlots = [Health, null, Step, 0, 0];
        Receive(101, Data("game:health", null, "sample:step", null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Assert.Equal(0, _lookups); // a skipped slot never asks for a title
    }

    [Fact]
    public void An_override_naming_another_perk_than_the_types_keeps_its_line()
    {
        _typeSlots = [Step, 0, Health, 0, 0];
        Receive(101, Data("game:health", "sample:step", "sample:step", null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 1 replaced by More Health", "This item · Perk 2 replaced by Bright Step",
            "This item · Perk 3 replaced by Bright Step"], Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void Equal_slots_drop_out_of_a_mixed_record_and_the_rest_keep_their_own_numbers()
    {
        _typeSlots = [Health, 0, Step, Health, 0];
        Receive(101, Data("game:health", "none", "game:health", "none", "sample:step"));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 3 replaced by More Health", "This item · Perk 4 removed",
            "This item · Perk 5 replaced by Bright Step"], Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void None_on_a_slot_the_type_leaves_empty_adds_no_line()
    {
        _typeSlots = [0, Health, 0, 0, 0];
        Receive(101, Data("none", null, "NONE", null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
    }

    [Fact]
    public void None_on_a_filled_type_slot_still_says_removed()
    {
        _typeSlots = [0, Health, 0, 0, 0];
        Receive(101, Data(null, "none", null, null, null));
        _tooltip.Refresh(_sync.All());
        var lines = _tooltip.Provide(default, View(101));
        Assert.Equal(["This item · Perk 2 removed"], Text(lines));
        Assert.Equal(TooltipColor.Muted, lines.Lines[0].Color);
    }

    [Fact]
    public void Anything_unreadable_keeps_the_line_instead_of_dropping_it()
    {
        // The whole type cannot be read (kiln.gamedata not ready, another type).
        _typeSlots = null;
        Receive(101, Data("game:health", "none", null, null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 1 replaced by More Health", "This item · Perk 2 removed"],
            Text(_tooltip.Provide(default, View(101))));

        // One slot the build cannot read, and an override the catalog cannot resolve yet.
        _typeSlots = [null, null, 0, 0, 0];
        Receive(102, Data("game:health", "none", "game:unknown", null, null));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(["This item · Perk 1 replaced by More Health", "This item · Perk 2 removed",
            "This item · Perk 3 replaced by Unknown perk"], Text(_tooltip.Provide(default, View(102))));
    }

    [Fact]
    public void A_type_is_read_once_per_refresh_however_many_copies_there_are()
    {
        _typeSlots = [Health, 0, 0, 0, 0];
        Receive(101, Data("game:health", null, null, null, null));
        Receive(102, Data("sample:step", null, null, null, null), slot: 1);
        Receive(103, Data("game:health", "none", null, null, null), slot: 2);
        _tooltip.Refresh(_sync.All());
        Assert.Equal(1, _typeReads);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Assert.Equal(["This item · Perk 1 replaced by Bright Step"], Text(_tooltip.Provide(default, View(102))));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(103)));
        _tooltip.Refresh(_sync.All());
        Assert.Equal(2, _typeReads);
    }

    [Fact]
    public void When_every_slot_equals_the_type_there_is_no_entry_and_no_registration()
    {
        int installs = 0, removals = 0;
        UiValueRegistration Install(UiTooltipLinesProvider fn, TooltipPlace place) =>
            new(true, null, (ulong)++installs, _ => ++removals);

        _typeSlots = [Health, 0, Step, 0, 0];
        Receive(101, Data("game:health", "none", "sample:step", null, null));
        _tooltip.Tick(_sync.All, Install);
        Assert.Equal((0, 0), (installs, removals));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));

        // A real override registers the provider, and a later edit back to the type's own perk releases it again.
        Receive(101, Data("sample:step", "none", "sample:step", null, null));
        _tooltip.Tick(_sync.All, Install);
        Assert.Equal((1, 0), (installs, removals));
        Assert.Equal(["This item · Perk 1 replaced by Bright Step"], Text(_tooltip.Provide(default, View(101))));
        Receive(101, Data("game:health", "none", "sample:step", null, null));
        _tooltip.Tick(_sync.All, Install);
        Assert.Equal((1, 1), (installs, removals));
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
    }
}
