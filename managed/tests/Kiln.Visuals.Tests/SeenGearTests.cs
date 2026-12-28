// SPDX-License-Identifier: MIT
// What a player is seen in (SeenGear, SeenGearWatch): which item and entity a slot answers, and when a change is told.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class SeenGearTests : IDisposable
{
    private static readonly EntityId Me = new(3), Other = new(4), Sword = new(5000), Wing = new(6000);

    private sealed class Host : ISeenGearHost
    {
        public ulong Session { get; set; } = 1;
        public readonly List<EntityId> Here = [];
        public readonly HashSet<EntityId> Unreadable = [];
        public readonly Dictionary<EntityId, Action<SeenFacts>> Gear = [];
        public readonly Dictionary<(EntityId, VisualSlot), VisualOverride> Looks = [];
        public int Reads;

        public void Players(List<EntityId> into) => into.AddRange(Here);

        public bool Read(EntityId player, bool gear, bool wing, SeenFacts into)
        {
            Reads++;
            if (Unreadable.Contains(player) || !Here.Contains(player)) return false;
            into.WingKnown = true;
            if (Gear.TryGetValue(player, out var fill)) fill(into);
            return true;
        }

        public VisualOverride? Effective(EntityId player, VisualSlot slot) =>
            Looks.TryGetValue((player, slot), out var look) ? look : null;
    }

    private readonly Host _host = new();

    public SeenGearTests() => SeenGearWatch.Reset(_host);

    public void Dispose() => SeenGearWatch.Reset();

    private static SeenFacts Facts(Action<SeenFacts> fill)
    {
        var f = new SeenFacts();
        f.Clear();
        fill(f);
        return f;
    }

    [Fact]
    public void Armour_is_on_the_body_and_a_weapon_is_its_own_entity_with_the_hand_to_play_on()
    {
        var chest = SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(f => f.Worn[1] = 71), null);
        Assert.Equal(new SeenGear(VisualSlot.UpperBody, SeenGearState.OnBody, new ItemId(71), Me, Me, Slot.Chest), chest);
        Assert.True(chest.IsShown);

        var sword = SeenGearWatch.Choose(VisualSlot.MainHand, Me, Facts(f => f.Rows[6] = new(80, Sword, null)), null);
        Assert.Equal(new SeenGear(VisualSlot.MainHand, SeenGearState.OwnEntity, new ItemId(80), Sword, Me, Slot.HandR), sword);
        // put away it hangs somewhere else
        Assert.Equal(Slot.Generic03,
            SeenGearWatch.Choose(VisualSlot.MainHand, Me, Facts(f => f.Rows[6] = new(80, Sword, Slot.Generic03)), null).AttachSlot);
        Assert.Equal(Slot.ArmL, SeenGearWatch.Choose(VisualSlot.Shield, Me, Facts(f => f.Rows[5] = new(81, Sword, null)), null).AttachSlot);
        // a rigid headpiece: its own entity, worn as armour
        Assert.Equal(SeenGearState.OwnEntity, SeenGearWatch.Choose(VisualSlot.Head, Me, Facts(f =>
        {
            f.Worn[0] = 90;
            f.Rows[0] = new(90, new EntityId(7000), Slot.Head);
        }), null).State);
    }

    [Fact]
    public void A_cloak_is_what_kiln_shows_on_the_back_and_its_change_is_told()
    {
        var wool = new ItemId(300);
        var shown = VisualOverride.Show(VisualSlot.Cloak, wool);
        Assert.Equal(new SeenGear(VisualSlot.Cloak, SeenGearState.OnBody, wool, Me, Me, Slot.Chest),
            SeenGearWatch.Choose(VisualSlot.Cloak, Me, Facts(_ => { }), shown));
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.Cloak, Me, Facts(_ => { }), null).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.Cloak, Me, Facts(f => f.Invisible = true), shown).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.Cloak, Me, Facts(_ => { }), VisualOverride.Hide(VisualSlot.Cloak)).State);

        _host.Here.Add(Me);
        Assert.Empty(SeenGearWatch.Look());
        _host.Looks[(Me, VisualSlot.Cloak)] = shown;
        var on = Assert.Single(SeenGearWatch.Look());
        Assert.Equal((VisualSlot.Cloak, SeenGearState.Empty, wool), (on.Slot, on.Before.State, on.Now.Item));
        Assert.Equal(on.Now, SeenGearWatch.Read(Me, VisualSlot.Cloak));
        _host.Looks.Clear();
        Assert.Equal(SeenGearState.Empty, Assert.Single(SeenGearWatch.Look()).Now.State);
        // a body slot is still no gear
        Assert.Equal(SeenGearState.Unknown, SeenGearWatch.Read(Me, VisualSlot.BodyHead).State);
    }

    [Fact]
    public void An_open_wing_is_the_entity_to_play_on_and_a_closed_one_is_empty_not_unknown()
    {
        var open = SeenGearWatch.Choose(VisualSlot.Glider, Me, Facts(f =>
        {
            f.WingKnown = true;
            f.Wing = new(60, Wing, null);
        }), null);
        Assert.Equal(new SeenGear(VisualSlot.Glider, SeenGearState.OwnEntity, new ItemId(60), Wing, Wing, Slot.Root), open);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.Glider, Me, Facts(f => f.WingKnown = true), null).State);
        Assert.Equal(SeenGearState.Unknown, SeenGearWatch.Choose(VisualSlot.Glider, Me, Facts(_ => { }), null).State);
        // a wing whose item can't be told is still a wing
        var nameless = SeenGearWatch.Choose(VisualSlot.Glider, Me, Facts(f =>
        {
            f.WingKnown = true;
            f.Wing = new(0, Wing, null);
        }), null);
        Assert.True(nameless.IsShown);
        Assert.True(nameless.Item.IsNone);
    }

    [Fact]
    public void A_mods_look_wins_and_what_is_hidden_is_empty()
    {
        void Worn(SeenFacts f) => f.Worn[1] = 71;
        var look = VisualOverride.Show(VisualSlot.UpperBody, new ItemId(99));
        Assert.Equal(99u, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(Worn), look).Item.Value);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(_ => { }), look with { Flags = 0 }).State);
        Assert.Equal(99u, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(f => f.Worn[1] = 0),
            look with { Flags = VisualOverrideFlags.ApplyWhenEmpty }).Item.Value);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(Worn), VisualOverride.Hide(VisualSlot.UpperBody)).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(f => { Worn(f); f.Hidden = 1 << 1; }), null).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.UpperBody, Me, Facts(f => { Worn(f); f.Invisible = true; }), null).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.UpperBody, Me,
            Facts(f => { Worn(f); f.Shown = PlayerGearSlots.All & ~PlayerGearSlots.UpperBody; }), null).State);
    }

    [Fact]
    public void A_known_empty_slot_wins_over_the_last_drawn_row_and_an_unknown_one_takes_the_row()
    {
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Choose(VisualSlot.Feet, Me, Facts(f =>
        {
            f.Worn[4] = 0;
            f.Rows[4] = new(55, default, null);
        }), null).State);
        Assert.Equal(55u, SeenGearWatch.Choose(VisualSlot.Feet, Me, Facts(f => f.Rows[4] = new(55, default, null)), null).Item.Value);
    }

    [Fact]
    public void Can_not_be_read_and_nothing_there_are_two_answers()
    {
        Assert.Equal(SeenGearState.Unknown, SeenGearWatch.Read(Me, VisualSlot.Head).State);  // not in the world
        _host.Here.Add(Me);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Read(Me, VisualSlot.Head).State);
        Assert.Equal(SeenGearState.Empty, SeenGearWatch.Read(Me, VisualSlot.Glider).State);
#pragma warning disable KILNX037 // a body slot isn't gear
        Assert.Equal(SeenGearState.Unknown, SeenGearWatch.Read(Me, VisualSlot.Hair).State);
#pragma warning restore KILNX037
        _host.Session = 0;
        Assert.Equal(SeenGearState.Unknown, SeenGearWatch.Read(Me, VisualSlot.Head).State);
    }

    [Fact]
    public void A_change_is_told_once_and_an_empty_newcomer_says_nothing()
    {
        _host.Here.Add(Me);
        Assert.Empty(SeenGearWatch.Look());
        _host.Gear[Me] = f => f.Worn[0] = 70;
        var put = Assert.Single(SeenGearWatch.Look());
        Assert.Equal((Me, VisualSlot.Head, SeenGearState.Empty, 70u), (put.Player, put.Slot, put.Before.State, put.Now.Item.Value));
        Assert.True(put.Involves(Me) && !put.Involves(Other));
        Assert.Empty(SeenGearWatch.Look());
        _host.Looks[(Me, VisualSlot.Head)] = VisualOverride.Show(VisualSlot.Head, new ItemId(77));
        Assert.Equal((70u, 77u), Assert.Single(SeenGearWatch.Look()) is var e ? (e.Before.Item.Value, e.Now.Item.Value) : default);
        _host.Gear.Remove(Me);
        _host.Looks.Clear();
        Assert.Equal(SeenGearState.Empty, Assert.Single(SeenGearWatch.Look()).Now.State);
    }

    [Fact]
    public void A_player_who_comes_and_goes_is_told_with_unknown_on_the_other_side()
    {
        _host.Gear[Other] = f =>
        {
            f.Worn[1] = 71;
            f.Wing = new(60, Wing, null);
        };
        Assert.Empty(SeenGearWatch.Look());
        _host.Here.Add(Other);
        var came = SeenGearWatch.Look().ToArray();
        Assert.Equal([VisualSlot.UpperBody, VisualSlot.Glider], came.Select(c => c.Slot));
        Assert.All(came, c => Assert.Equal(SeenGearState.Unknown, c.Before.State));
        _host.Here.Clear();
        var left = SeenGearWatch.Look().ToArray();
        Assert.Equal(2, left.Length);
        Assert.All(left, c => Assert.Equal(SeenGearState.Unknown, c.Now.State));
        Assert.Empty(SeenGearWatch.Look());
    }

    [Fact]
    public void A_body_that_loads_for_a_moment_keeps_what_was_seen()
    {
        _host.Here.Add(Me);
        _host.Gear[Me] = f => f.Worn[0] = 70;
        Assert.Single(SeenGearWatch.Look());
        _host.Unreadable.Add(Me);
        for (var i = 0; i < SeenGearWatch.Patience; i++) Assert.Empty(SeenGearWatch.Look());
        _host.Unreadable.Clear();
        Assert.Empty(SeenGearWatch.Look());
        _host.Unreadable.Add(Me);
        for (var i = 0; i < SeenGearWatch.Patience; i++) Assert.Empty(SeenGearWatch.Look());
        Assert.Equal(SeenGearState.Unknown, Assert.Single(SeenGearWatch.Look()).Now.State);
    }

    [Fact]
    public void Another_wing_and_another_world_start_anew()
    {
        _host.Here.Add(Me);
        _host.Gear[Me] = f => f.Wing = new(60, Wing, null);
        Assert.Single(SeenGearWatch.Look());
        _host.Gear[Me] = f => f.Wing = new(60, new EntityId(6001), null);
        var next = Assert.Single(SeenGearWatch.Look());
        Assert.Equal((Wing, new EntityId(6001)), (next.Before.Entity, next.Now.AttachTo));
        _host.Session = 2;
        Assert.Equal(SeenGearState.Unknown, Assert.Single(SeenGearWatch.Look()).Before.State);
    }

    [Fact]
    public void The_rows_of_the_equipment_component_are_read_by_their_places()
    {
        var layout = new LiveSeenGearHost.Layout(4 + 24 * 24, 0, 4, 24, 8, 20);
        var bytes = new byte[layout.Size];
        void Put(int row, uint item, uint entity)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4 + row * 24 + 8), item);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4 + row * 24 + 20), entity);
        }
        Put(14, 1, 0);      // the last body part
        Put(15, 70, 0);     // head
        Put(19, 74, 0);     // feet
        Put(21, 2, 0);      // the second ring
        Put(22, 81, 5001);  // shield
        Put(23, 80, 7);     // main hand, with a player's id: never an entity of its own
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 1u << 19 | 1u << 3);
        var f = Facts(_ => { });
        layout.Fill(bytes, f);
        Assert.Equal([70u, 0u, 0u, 0u, 74u, 81u, 80u], f.Rows.Select(r => r.Item));
        Assert.Equal(new EntityId(5001), f.Rows[5].Entity);
        Assert.True(f.Rows[6].Entity.IsNone);
        Assert.Equal(1u << (int)VisualSlot.Feet, f.Hidden);
    }

    [Fact]
    public void Every_state_has_a_name()
    {
        foreach (var state in Enum.GetValues<SeenGearState>()) Assert.NotEmpty(state.DisplayName());
        Assert.Equal("State 9", ((SeenGearState)9).DisplayName());
    }
}
