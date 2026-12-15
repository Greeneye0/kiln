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
    // Kiln.Ui's PerksShown inside the lines provider: the slots whose rows the game read from the shown copy (0 = the
    // type's rows: an unqualified build, an older core, a copy the rows were not steered for).
    private uint _shown;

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
        }, () => _shown);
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

    // What the game's rows are given for one detail occurrence: the perks provider over the slots before it.
    private (bool Ok, uint Mask, uint[] Perks) Rows(UiItemView view, uint mask = 0, params uint[] before)
    {
        var perks = new uint[Items.MaxEnhancements];
        before.CopyTo(perks, 0);
        var ok = _tooltip.ProvidePerks(view, ref mask, perks);
        return (ok, mask, perks);
    }

    private void AssertRows(UiItemView view, uint mask, uint[] perks, uint maskBefore = 0, params uint[] before)
    {
        var got = Rows(view, maskBefore, before);
        Assert.True(got.Ok);  // never a refusal: a view that is not this copy's keeps the slots it was given
        Assert.Equal(mask, got.Mask);
        Assert.Equal(perks, got.Perks);
    }

    [Fact]
    public void ValueRollsWaitForTheSyncedDefinitionThenUseOnlyTheMatchingCopiesRows()
    {
        var roll = new PerkValues.Roll(Guid.NewGuid(), 42, 150);
        var lookups = 0;
        var client = new PerkTooltipClient(_key, _sync.Find, _ => "wrong", readValue: _ =>
            (++lookups == 1 ? null : Step, "Mana Recharge (150)"));
        Receive(101, Data(roll.Name, null, null, null, null));
        Receive(102, Data(roll.Name, null, null, null, null), slot: 2);
        void Tick() => client.Tick(_sync.All, (_, _) => new(true, null, 1, _ => { }));
        Tick();
        Assert.Equal(1, lookups);
        Assert.Equal(["This item · Perk 1 replaced by Mana Recharge (150)"], Text(client.Provide(default, View(101))));
        Span<uint> perks = stackalloc uint[5];
        uint mask = 0;
        Assert.True(client.ProvidePerks(View(101), ref mask, perks));
        Assert.Equal(0u, mask);
        for (int i = 0; i < 50; ++i) Tick();
        Assert.Equal(2, lookups);
        Assert.True(client.ProvidePerks(View(103), ref mask, perks));
        Assert.Equal(0u, mask);
        Assert.True(client.ProvidePerks(View(102), ref mask, perks));
        Assert.Equal(1u, mask);
        Assert.Equal(Step, perks[0]);
    }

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

    // ---- the game's own rows (ui.tooltip.perks): Pawz's report, 12-14 ----

    [Fact]
    public void The_rows_of_the_proven_copy_take_every_override_that_resolves_and_nothing_else()
    {
        Receive(101, Data("game:health", null, "sample:step", "none", "game:unknown"));
        Receive(102, Data(null, "game:health", null, null, null), slot: 1);
        _tooltip.Refresh(_sync.All());
        // the stat perk and the mod's perk in their slots, no row for "none"; the unresolved fifth stays the type's
        AssertRows(View(101), 0b01101, [Health, 0, Step, 0, 0]);
        AssertRows(View(102), 0b00010, [0, Health, 0, 0, 0]);
        // the slots an earlier provider set stay where this copy has none
        AssertRows(View(101), 0b11111, [Health, 7, Step, 0, 7], 0b10010, 7, 7, 7, 7, 7);
        // another copy, another type, an unproven view, no entity: the type's rows
        AssertRows(View(103), 0, [0, 0, 0, 0, 0]);
        AssertRows(View(101, Type + 1), 0, [0, 0, 0, 0, 0]);
        AssertRows(View(101, flags: 0), 0, [0, 0, 0, 0, 0]);
        AssertRows(View(0), 0, [0, 0, 0, 0, 0]);
        // a new snapshot (before the next tick) gives the rows nothing of the old one
        Receive(101, Data(null, "sample:step", null, null, null), slot: 1);
        Assert.Equal(0u, Rows(View(101)).Mask);
        _tooltip.Refresh(_sync.All());
        AssertRows(View(101), 0b00010, [0, Step, 0, 0, 0]);
    }

    [Fact]
    public void A_slot_equal_to_the_types_leaves_the_row_alone()
    {
        _typeSlots = [Health, 0, Step, 0, 0];
        Receive(101, Data("game:health", "sample:step", "sample:step", "none", null));
        _tooltip.Refresh(_sync.All());
        AssertRows(View(101), 0b00010, [0, Step, 0, 0, 0]);
    }

    [Fact]
    public void The_lines_of_the_slots_the_rows_showed_go_and_every_other_line_stays()
    {
        Receive(101, Data("game:health", null, "sample:step", "none", "game:unknown"));
        _tooltip.Refresh(_sync.All());
        string[] all = ["This item · Perk 1 replaced by More Health", "This item · Perk 3 replaced by Bright Step",
            "This item · Perk 4 removed", "This item · Perk 5 replaced by Unknown perk"];
        // the fallback: the rows read the type's (an unqualified build, an older core, a view the rows were not steered for)
        _shown = 0;
        Assert.Equal(all, Text(_tooltip.Provide(default, View(101))));
        // the rows showed every slot that resolves: only the unresolved one keeps its line
        _shown = 0b01101;
        var rest = _tooltip.Provide(default, View(101));
        Assert.Equal(["This item · Perk 5 replaced by Unknown perk"], Text(rest));
        Assert.Same(rest, _tooltip.Provide(default, View(101)));  // made once per mask
        // the record's available count reached the first slot only: the others keep their lines
        _shown = 0b00001;
        Assert.Equal(all[1..], Text(_tooltip.Provide(default, View(101))));
        // a shown bit for a slot this copy did not give the rows (the unresolved fifth) takes no line
        _shown = 0b10000;
        Assert.Equal(all, Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void When_the_rows_show_every_override_no_line_is_left()
    {
        Receive(101, Data("game:health", null, null, "none", null));
        _tooltip.Refresh(_sync.All());
        _shown = 0b01001;
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        _shown = 0b00001;
        Assert.Equal(["This item · Perk 4 removed"], Text(_tooltip.Provide(default, View(101))));
    }

    [Fact]
    public void Without_the_perks_row_the_lines_stay_and_both_providers_go_with_the_last_override()
    {
        int lineInstalls = 0, lineRemovals = 0, perkAttempts = 0, perkRemovals = 0;
        UiTooltipPerksProvider? rows = null;
        UiValueRegistration Lines(UiTooltipLinesProvider fn, TooltipPlace place) => new(true, null, (ulong)++lineInstalls, _ => ++lineRemovals);
        UiValueRegistration Unqualified(UiTooltipPerksProvider fn)
        {
            ++perkAttempts;
            throw new KilnUnavailableException("ui.tooltip.perks", "the item detail's perk walks are not measured on this client build");
        }
        UiValueRegistration Qualified(UiTooltipPerksProvider fn)
        {
            ++perkAttempts;
            rows = fn;
            return new(true, null, 50, _ => ++perkRemovals);
        }

        // an unqualified build: the perks registration refuses, the lines provider is in and says what differs
        Receive(101, Data("game:health", null, null, null, null));
        _tooltip.Tick(_sync.All, Lines, Unqualified);
        Assert.Equal((1, 1), (lineInstalls, perkAttempts));
        Assert.Equal(["This item · Perk 1 replaced by More Health"], Text(_tooltip.Provide(default, View(101))));

        // the next change asks again; once in, the perks provider is not registered twice
        _tooltip.Invalidate();
        _tooltip.Tick(_sync.All, Lines, Qualified);
        Assert.Equal((1, 2), (lineInstalls, perkAttempts));
        Assert.NotNull(rows);
        uint mask = 0;
        var perks = new uint[Items.MaxEnhancements];
        Assert.True(rows(View(101), ref mask, perks));
        Assert.Equal((0b1u, Health), (mask, perks[0]));
        _tooltip.Invalidate();
        _tooltip.Tick(_sync.All, Lines, Qualified);
        Assert.Equal((1, 2), (lineInstalls, perkAttempts));

        // the last override goes: both providers are released
        Receive(101, null);
        _tooltip.Tick(_sync.All, Lines, Qualified);
        Assert.Equal((1, 1), (lineRemovals, perkRemovals));
    }

    [Fact]
    public void Without_the_lines_the_rows_still_show_the_copy_and_without_both_the_snapshots_go()
    {
        int lineAttempts = 0, perkAttempts = 0, perkRemovals = 0, lineInstalls = 0;
        UiTooltipPerksProvider? rows = null;
        UiValueRegistration LinesOff(UiTooltipLinesProvider fn, TooltipPlace place)
        {
            ++lineAttempts;
            throw new KilnUnavailableException("ui.values.tooltip_lines", "no Kiln window yet");
        }
        UiValueRegistration Lines(UiTooltipLinesProvider fn, TooltipPlace place) => new(true, null, (ulong)++lineInstalls, _ => { });
        UiValueRegistration Unqualified(UiTooltipPerksProvider fn)
        {
            ++perkAttempts;
            throw new KilnUnavailableException("ui.tooltip.perks", "the item detail's perk walks are not measured on this client build");
        }
        UiValueRegistration Qualified(UiTooltipPerksProvider fn)
        {
            ++perkAttempts;
            rows = fn;
            return new(true, null, 50, _ => ++perkRemovals);
        }

        // neither can be bound: the snapshots go (nothing is shown, as before the rows existed)
        Receive(101, Data("game:health", null, null, null, null));
        _tooltip.Tick(_sync.All, LinesOff, Unqualified);
        Assert.Equal((1, 1), (lineAttempts, perkAttempts));
        Assert.Equal(0u, Rows(View(101)).Mask);
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));

        // no lines, but the rows: they show the copy's perk
        _tooltip.Invalidate();
        _tooltip.Tick(_sync.All, LinesOff, Qualified);
        Assert.Equal((2, 2), (lineAttempts, perkAttempts));
        Assert.NotNull(rows);
        uint mask = 0;
        var perks = new uint[Items.MaxEnhancements];
        Assert.True(rows(View(101), ref mask, perks));
        Assert.Equal((0b1u, Health), (mask, perks[0]));

        // a later change asks for the lines again and keeps the rows' registration
        _tooltip.Invalidate();
        _tooltip.Tick(_sync.All, Lines, Qualified);
        Assert.Equal((2, 1, 2), (lineAttempts, lineInstalls, perkAttempts));
        _shown = 0b1;
        Assert.Same(UiTooltipLines.None, _tooltip.Provide(default, View(101)));
        Assert.Equal(0, perkRemovals);
    }
}
