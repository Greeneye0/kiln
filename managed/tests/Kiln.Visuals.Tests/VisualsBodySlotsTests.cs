// SPDX-License-Identifier: MIT
// Body slots (experimental, KILNX037): skin, eyebrow and eye colours, hair and beard items and colours. Native entries,
// the format 3 frames on kiln:visuals3 (16-bit slot mask) and the format 1/2 downgrades that leave the body slots out.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class VisualsBodySlotsTests : IDisposable
{
    private static readonly Color Copper = new(0xb8, 0x73, 0x33);
    private static readonly EntityId Player = new(42);

    private readonly VisualsRuntimeTests.MockVisualsHost _host = new();

    public VisualsBodySlotsTests()
    {
        VisualsRuntime.Reset(_host);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
    }

    public void Dispose() => VisualsRuntime.Reset();

    // ---- native entries ----

    [Fact]
    public void Skin_recolour_becomes_a_keep_entry_with_the_colour_in_color0()
    {
        var entry = VisualsNative.ToNative(Player, VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Copper), priority: 3),
            localPreview: false, "test", out var colors);
        Assert.Equal((uint)VisualSlot.Skin, entry.Slot);
        Assert.Equal(VisualsNative.ModeKeep, entry.Mode);
        Assert.Equal(VisualsNative.FlagColors, entry.Flags);
        Assert.Equal(3, entry.Priority);
        Assert.Equal(new VisualsNative.ColorsData(VisualsNative.ColorsData.Keen(Copper), 0, 0), colors);

        var back = VisualsNative.FromNative(in entry, in colors)!.Value;
        Assert.Equal(VisualSlot.Skin, back.Slot);
        Assert.Null(back.Item);
        Assert.Equal(VisualColors.All(Copper), back.Colors);
        Assert.True(back.GradientColor.IsNone);
    }

    [Theory]
    [InlineData(VisualSlot.Skin)]
    [InlineData(VisualSlot.EyeBrows)]
    [InlineData(VisualSlot.Eyes)]
    public void Colour_slots_take_a_colour_only(VisualSlot slot)
    {
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player, VisualOverride.Show(slot, new ItemId(7)), false, "test"));
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player, VisualOverride.Hide(slot), false, "test"));
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player,
            VisualOverride.Recolor(slot, VisualColors.All(Copper)) with { Dye = new ItemId(9) }, false, "test"));
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player,
            VisualOverride.Recolor(slot, VisualColors.All(Copper)) with { Flags = VisualOverrideFlags.ApplyWhenEmpty }, false, "test"));
        // Clearing is always fine.
        Assert.Equal(VisualsNative.ModeNone, VisualsNative.ToNative(Player, VisualOverride.Clear(slot), false, "test").Mode);
    }

    [Fact]
    public void Hair_and_beard_take_items_hiding_and_colours_but_no_dye()
    {
        var item = VisualsNative.ToNative(Player, VisualOverride.Show(VisualSlot.Hair, new ItemId(0x1234)), false, "test");
        Assert.Equal(VisualsNative.ModeItem, item.Mode);
        Assert.Equal(0x1234u, item.ItemId);
        Assert.Equal(VisualsNative.ModeHide, VisualsNative.ToNative(Player, VisualOverride.Hide(VisualSlot.Beard), false, "test").Mode);
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player,
            VisualOverride.Show(VisualSlot.Hair, new ItemId(1), dye: new ItemId(2)), false, "test"));
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player,
            VisualOverride.Show(VisualSlot.Beard, new ItemId(1), flags: VisualOverrideFlags.ClearDye), false, "test"));
        Assert.Throws<ArgumentException>(() => VisualsNative.ToNative(Player,
            VisualOverride.Show(VisualSlot.Beard, new ItemId(1), flags: VisualOverrideFlags.PreserveAnimationSets), false, "test"));
    }

    [Fact]
    public void Hair_colour_carries_the_gradient_colour_in_color1()
    {
        var hair = CharacterCatalog.HairColors.First(c => c.Gradient != Guid.Empty);
        var entry = VisualsNative.ToNative(Player, VisualOverride.HairColor(VisualSlot.Hair, hair.Id), false, "test", out var colors);
        Assert.Equal(VisualsNative.ModeKeep, entry.Mode);
        Assert.Equal(VisualsNative.ColorsData.Keen(hair.Swatch), colors.Color0);
        Assert.Equal(hair.Id.Value, colors.Color1);

        var back = VisualsNative.FromNative(in entry, in colors)!.Value;
        Assert.Equal(hair.Id, back.GradientColor);
        Assert.Equal(VisualColors.All(hair.Swatch), back.Colors);

        Assert.Throws<ArgumentOutOfRangeException>(() => VisualOverride.HairColor(VisualSlot.Head, hair.Id));
    }

    [Fact]
    public void A_free_hair_colour_takes_the_nearest_game_hair_colour_gradient()
    {
        var hair = CharacterCatalog.HairColors.Last(c => c.Gradient != Guid.Empty);
        // An exact swatch is its own nearest colour.
        Assert.Equal(hair.Id, CharacterCatalog.Nearest(CharacterColorKind.Hair, hair.Swatch)!.Id);

        var near = new Color((byte)Math.Min(255, hair.Swatch.R + 1), hair.Swatch.G, hair.Swatch.B);
        VisualsNative.ToNative(Player, VisualOverride.Recolor(VisualSlot.Beard, VisualColors.All(near)), false, "test", out var colors);
        Assert.Equal(VisualsNative.ColorsData.Keen(near), colors.Color0);
        Assert.Equal(CharacterCatalog.Nearest(CharacterColorKind.Hair, near)!.Id.Value, colors.Color1);
        Assert.NotEqual(0u, colors.Color1);

        // An explicit gradient colour wins over the nearest one.
        var other = CharacterCatalog.HairColors.First(c => c.Gradient != Guid.Empty && c.Id != hair.Id);
        VisualsNative.ToNative(Player, VisualOverride.Recolor(VisualSlot.Beard, VisualColors.All(near)) with { GradientColor = other.Id },
            false, "test", out colors);
        Assert.Equal(other.Id.Value, colors.Color1);

        // Every hair colour the nearest search picks has a gradient to draw with.
        Assert.All(CharacterCatalog.HairColors, c =>
            Assert.NotEqual(Guid.Empty, CharacterCatalog.Nearest(CharacterColorKind.Hair, c.Swatch)!.Gradient));
    }

    // ---- wire format 3 ----

    private static VisualsWireEntity BodyEntity(uint id)
    {
        var skin = VisualsNative.ColorsData.From(VisualColors.All(Copper));
        return new VisualsWireEntity(id,
            (ushort)((1 << (int)VisualSlot.Head) | (1 << (int)VisualSlot.Skin) | (1 << (int)VisualSlot.Hair) | (1 << (int)VisualSlot.Beard)),
            [
                new((byte)VisualSlot.Head, (byte)VisualsNative.ModeHide, 0, 0, 0),
                new((byte)VisualSlot.Skin, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors, 0, 0, skin with { Color1 = 0, Color2 = 0 }),
                new((byte)VisualSlot.Hair, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagColors, 0x5555, 0, new(0x11, 0x22, 0)),
                new((byte)VisualSlot.Beard, (byte)VisualsNative.ModeHide, 0, 0, 0),
            ]);
    }

    [Fact]
    public void Format_3_snapshot_round_trips_body_slots_with_a_two_byte_mask()
    {
        var frame = Assert.Single(VisualsWire.EncodeSnapshotChunks([BodyEntity(100)], VisualsWire.MaxMessageBytes,
            VisualsWire.FormatVersionV3));
        Assert.Equal(VisualsWire.FormatVersionV3, frame[0]);
        Assert.True(VisualsWire.TryDecodeSnapshot(frame, VisualsWire.MaxMessageBytes, out var reset, out var entries, out var colors));
        Assert.True(reset);
        Assert.Equal(4, entries!.Count);
        Assert.Equal(new uint[] { (uint)VisualSlot.Head, (uint)VisualSlot.Skin, (uint)VisualSlot.Hair, (uint)VisualSlot.Beard },
            entries.Select(e => e.Slot));
        Assert.Equal(VisualsNative.ModeKeep, entries[1].Mode);
        Assert.Equal(VisualsNative.ColorsData.Keen(Copper), colors![1].Color0);
        Assert.Equal(0x5555u, entries[2].ItemId);
        Assert.Equal(new VisualsNative.ColorsData(0x11, 0x22, 0), colors[2]);
        Assert.Equal(VisualsNative.ModeHide, entries[3].Mode);
    }

    [Fact]
    public void Format_1_and_2_snapshots_leave_the_body_slots_out()
    {
        var bodyOnly = new VisualsWireEntity(200, 1 << (int)VisualSlot.Eyes,
            [new((byte)VisualSlot.Eyes, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors, 0, 0, new(5, 0, 0))]);
        foreach (var version in new[] { VisualsWire.FormatVersion, VisualsWire.FormatVersionV2 })
        {
            var frame = Assert.Single(VisualsWire.EncodeSnapshotChunks([BodyEntity(100), bodyOnly], VisualsWire.MaxMessageBytes, version));
            Assert.Equal(version, frame[0]);
            Assert.True(VisualsWire.TryDecodeSnapshot(frame, VisualsWire.MaxMessageBytes, out _, out var entries));
            var head = Assert.Single(entries!);
            Assert.Equal(100u, head.EntityId);
            Assert.Equal((uint)VisualSlot.Head, head.Slot);

            // Only body slots: an empty reset snapshot.
            var empty = Assert.Single(VisualsWire.EncodeSnapshotChunks([bodyOnly], VisualsWire.MaxMessageBytes, version));
            Assert.True(VisualsWire.TryDecodeSnapshot(empty, VisualsWire.MaxMessageBytes, out var reset, out var none));
            Assert.True(reset);
            Assert.Null(none);
        }
    }

    [Fact]
    public void Format_3_deltas_carry_body_slots_and_older_formats_drop_them()
    {
        VisualsWireChange[] changes =
        [
            new(7, (byte)VisualSlot.EyeBrows, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors, 0, 0, new(0xabcdef, 0, 0)),
            new(7, (byte)VisualSlot.Feet, (byte)VisualsNative.ModeHide, 0, 0, 0),
            new(7, (byte)VisualSlot.Beard, (byte)VisualsNative.ModeNone, 0, 0, 0),
        ];
        var v3 = Assert.Single(VisualsWire.EncodeDeltaChunks(changes, VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV3));
        Assert.True(VisualsWire.TryDecodeDelta(v3, VisualsWire.MaxMessageBytes, out var entries, out var colors));
        Assert.Equal(new uint[] { (uint)VisualSlot.EyeBrows, (uint)VisualSlot.Feet, (uint)VisualSlot.Beard }, entries!.Select(e => e.Slot));
        Assert.Equal(0xabcdefu, colors![0].Color0);

        var v2 = Assert.Single(VisualsWire.EncodeDeltaChunks(changes, VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV2));
        Assert.True(VisualsWire.TryDecodeDelta(v2, VisualsWire.MaxMessageBytes, out var legacy));
        Assert.Equal((uint)VisualSlot.Feet, Assert.Single(legacy!).Slot);

        // Body-slot changes alone make no older frame at all.
        Assert.Empty(VisualsWire.EncodeDeltaChunks([changes[0]], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersion));
    }

    [Fact]
    public void Decoders_refuse_body_slots_in_older_formats_and_bad_body_entries()
    {
        // A format 2 delta naming the skin slot is malformed; the same bytes as format 3 are fine.
        byte[] skin = [2, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Skin, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors,
            1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(skin, VisualsWire.MaxMessageBytes, out _));
        skin[0] = 3;
        Assert.True(VisualsWire.TryDecodeDelta(skin, VisualsWire.MaxMessageBytes, out _));

        // Skin with an item, or KEEP without colours, is malformed.
        byte[] skinItem = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Skin, (byte)VisualsNative.ModeItem, 0, 5, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(skinItem, VisualsWire.MaxMessageBytes, out _));
        byte[] skinHide = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Eyes, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeDelta(skinHide, VisualsWire.MaxMessageBytes, out _));
        // Hair with a dye is malformed.
        byte[] hairDye = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Hair, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagOverrideDye,
            5, 0, 0, 0, 6, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(hairDye, VisualsWire.MaxMessageBytes, out _));
        // Slot 13 is past the last body slot.
        byte[] past = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualsNative.SlotCount, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeDelta(past, VisualsWire.MaxMessageBytes, out _));

        // A format 3 snapshot mask with a bit past the slots is malformed.
        var frame = Assert.Single(VisualsWire.EncodeSnapshotChunks([BodyEntity(100)], VisualsWire.MaxMessageBytes,
            VisualsWire.FormatVersionV3));
        var bad = (byte[])frame.Clone();
        bad[VisualsWire.HeaderBytes + 5] |= 0x80; // mask high byte: slot 15
        Assert.False(VisualsWire.TryDecodeSnapshot(bad, VisualsWire.MaxMessageBytes, out _, out _));
    }

    // ---- runtime ----

    [Fact]
    public void Body_slot_changes_reach_format_3_peers_only()
    {
        var p = new EntityId(10);
        _host.V3Peers = true;
        Visuals.Set(p, VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Copper)));
        Assert.Equal(VisualColors.All(Copper), Visuals.Effective(p, VisualSlot.Skin)!.Value.Colors);

        var (id, body) = Assert.Single(_host.BroadcastMessagesV3);
        Assert.Equal(VisualsWire.MsgDelta, id);
        Assert.True(VisualsWire.TryDecodeDelta(body, VisualsWire.MaxMessageBytes, out var entries, out var colors));
        Assert.Equal((uint)VisualSlot.Skin, Assert.Single(entries!).Slot);
        Assert.Equal(VisualsNative.ColorsData.Keen(Copper), colors![0].Color0);
        Assert.Empty(_host.BroadcastMessages);
        Assert.Empty(_host.BroadcastMessagesV2);

        // An equipment change still goes to everyone.
        Visuals.Set(p, VisualOverride.Hide(VisualSlot.Head));
        Assert.Single(_host.BroadcastMessages);
        Assert.Single(_host.BroadcastMessagesV2);
        Assert.Equal(2, _host.BroadcastMessagesV3.Count);
    }

    [Fact]
    public void Hair_style_and_colour_layer_apart_so_a_recolour_keeps_the_look_overlays_hairstyle()
    {
        var p = new EntityId(10);
        _host.V3Peers = true;
        const uint modHair = 0xdeadbeef;
        // Kiln's look overlay: a base-layer hairstyle (Appearance's own owner).
        VisualsRuntime.SetOwned(500, p, VisualOverride.Show(VisualSlot.Hair, new ItemId(modHair), flags: VisualOverrideFlags.ApplyWhenEmpty),
            VisualsNative.FlagBaseLayer, "test");
        Visuals.Set(p, VisualOverride.Recolor(VisualSlot.Hair, VisualColors.All(Copper)));

        VisualsNative.OverrideEntry Last(out VisualsNative.ColorsData colors)
        {
            Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessagesV3[^1].Body, VisualsWire.MaxMessageBytes, out var e, out var c));
            colors = c is null ? default : c[0];
            return Assert.Single(e!);
        }

        var sent = Last(out var colors);
        Assert.Equal(VisualsNative.ModeItem, sent.Mode);            // the overlay's hairstyle stays
        Assert.Equal(modHair, sent.ItemId);
        Assert.Equal(VisualsNative.FlagColors | VisualsNative.FlagApplyWhenEmpty, sent.Flags);
        Assert.Equal(VisualsNative.ColorsData.Keen(Copper), colors.Color0);

        // A mod's hiding wins the style and drops the colour; clearing it brings both back.
        Visuals.Set(p, VisualOverride.Hide(VisualSlot.Hair, priority: 5));
        sent = Last(out _);
        Assert.Equal(VisualsNative.ModeHide, sent.Mode);
        Visuals.Set(p, VisualOverride.Recolor(VisualSlot.Hair, VisualColors.All(Copper)));
        sent = Last(out colors);
        Assert.Equal(VisualsNative.ModeItem, sent.Mode);
        Assert.Equal(modHair, sent.ItemId);

        // Without the overlay the recolour alone is the entry, as before.
        VisualsRuntime.ClearOwned(500, p, VisualSlot.Hair, "test");
        sent = Last(out colors);
        Assert.Equal(VisualsNative.ModeKeep, sent.Mode);
        Assert.Equal(VisualsNative.FlagColors, sent.Flags);
    }

    [Fact]
    public void Join_snapshots_carry_body_slots_to_format_3_peers_only()
    {
        var p = new EntityId(10);
        Visuals.Set(p, [VisualOverride.Recolor(VisualSlot.Eyes, VisualColors.All(Copper)), VisualOverride.Hide(VisualSlot.Beard),
            VisualOverride.Show(VisualSlot.Feet, new ItemId(9))]);

        var v3Peer = new object();
        var v2Peer = new object();
        _host.PeerVersions[v3Peer] = VisualsWire.FormatVersionV3;
        _host.PeerVersions[v2Peer] = VisualsWire.FormatVersionV2;

        VisualsRuntime.SendSnapshotToPeer(v3Peer);
        Assert.Equal(VisualsWire.FormatVersionV3, Assert.Single(_host.PeerMessageVersions));
        Assert.True(VisualsWire.TryDecodeSnapshot(_host.PeerMessages[0].Body, VisualsWire.MaxMessageBytes, out _, out var all));
        Assert.Equal(new uint[] { (uint)VisualSlot.Feet, (uint)VisualSlot.Eyes, (uint)VisualSlot.Beard }, all!.Select(e => e.Slot));

        _host.PeerMessages.Clear();
        _host.PeerMessageVersions.Clear();
        VisualsRuntime.SendSnapshotToPeer(v2Peer);
        Assert.Equal(VisualsWire.FormatVersionV2, Assert.Single(_host.PeerMessageVersions));
        Assert.True(VisualsWire.TryDecodeSnapshot(_host.PeerMessages[0].Body, VisualsWire.MaxMessageBytes, out _, out var legacy));
        Assert.Equal((uint)VisualSlot.Feet, Assert.Single(legacy!).Slot);
    }

    [Fact]
    public void Hair_items_and_hiding_need_the_body_capability_and_colours_do_not()
    {
        var p = new EntityId(10);
        Assert.True(Visuals.BodyAvailable);
        _host.BodyAvailable = false;
        Assert.False(Visuals.BodyAvailable);
        var ex = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, VisualOverride.Show(VisualSlot.Hair, new ItemId(77))));
        Assert.Equal(Visuals.BodyCapability, ex.Capability);
        ex = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, [VisualOverride.Hide(VisualSlot.Beard)]));
        Assert.Equal(Visuals.BodyCapability, ex.Capability);
        Assert.Null(Visuals.Effective(p, VisualSlot.Beard));

        Visuals.Set(p, VisualOverride.Recolor(VisualSlot.Beard, VisualColors.All(Copper)));
        Visuals.Set(p, VisualOverride.Recolor(VisualSlot.EyeBrows, VisualColors.All(Copper)));
        Assert.NotNull(Visuals.Effective(p, VisualSlot.Beard));
        Assert.NotNull(Visuals.Effective(p, VisualSlot.EyeBrows));

        _host.ColorsAvailable = false;
        ex = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(p, VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(Copper))));
        Assert.Equal(Visuals.ColorsCapability, ex.Capability);
    }
}
