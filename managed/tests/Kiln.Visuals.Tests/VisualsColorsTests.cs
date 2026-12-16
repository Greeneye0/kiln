// SPDX-License-Identifier: MIT
// Colours (kiln.visuals v2, since 0.2.0-dev.32.35): per-slot colours on VisualOverride, Recolor's KEEP entries, the base
// layer under every mod override, per-item colours applied to whoever wears the item, local try-on with colours, and the
// format 2 frames on kiln:visuals2 with their format 1 downgrade for older Kiln clients.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class VisualsColorsTests : IDisposable
{
    /// <summary>The game and store behind per-item colours: which item each player's slot draws, and the items' colours.</summary>
    private sealed class FakeItemColorHost : IItemColorHost
    {
        public bool Available { get; set; } = true;
        public readonly List<EntityId> Online = [];
        public readonly Dictionary<(uint Player, VisualSlot Slot), ItemInstanceRef> Worn = new();
        public readonly Dictionary<ItemInstanceRef, VisualColors> Store = new();
        public readonly List<string> Logs = [];
        public bool ParkedColors;
        public long Version;
        public int AnyColoredCalls;
        public int AnyParkedCalls;
        public int PlayersCalls;

        public IReadOnlyList<EntityId> Players { get { PlayersCalls++; return Online; } }
        public ItemInstanceRef Rendered(EntityId player, VisualSlot slot) =>
            Worn.TryGetValue((player.Value, slot), out var r) ? r : ItemInstanceRef.None;
        public bool AnyColored() { AnyColoredCalls++; return Store.Count > 0; }
        public bool AnyParkedColored() { AnyParkedCalls++; return ParkedColors; }
        public long DataVersion => Version;
        // As InstanceData: a none ref is refused (ArgumentException), never read as "no colours".
        public bool TryGet(ItemInstanceRef item, out VisualColors colors) =>
            item.IsNone ? throw new ArgumentException("no item", nameof(item)) : Store.TryGetValue(item, out colors);
        public void Set(ItemInstanceRef item, VisualColors colors) => Store[item] = colors;
        public bool Remove(ItemInstanceRef item) => Store.Remove(item);
        public ulong CreateOwner() => 7000;
        public void Log(LogLevel level, string text) => Logs.Add(text);
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _host = new();
    private readonly FakeItemColorHost _items = new();
    private ulong _currentOwner = 100;

    private static readonly VisualColors Teal = new(new Color(0x10, 0x80, 0x90), new Color(0x20, 0x30, 0x40), new Color(0xff, 0xee, 0xdd, 0x80));
    private static readonly VisualColors Gold = VisualColors.All(new Color(0xd4, 0xaf, 0x37));

    public VisualsColorsTests()
    {
        VisualsRuntime.Reset(_host);
        VisualsItemColors.Reset(_items);
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => _currentOwner;
    }

    public void Dispose() => VisualsRuntime.Reset();

    private static ItemInstanceRef Item(uint entity, uint item) => new(new EntityRef(new EntityId(entity), 1), new ItemId(item));

    // ---- per-slot colours ----

    [Fact]
    public void Colors_are_packed_as_the_games_keen_color_red_in_the_low_byte()
    {
        var c = VisualsNative.ColorsData.From(Teal);
        Assert.Equal(0xff908010u, c.Color0);
        Assert.Equal(0xff403020u, c.Color1);
        Assert.Equal(0x80ddeeffu, c.Color2);
        Assert.Equal(0u, c.Reserved);
        Assert.Equal(Teal, c.ToPublic());
    }

    [Fact]
    public void Recolor_keeps_the_worn_piece_and_carries_the_colours_to_native_and_back()
    {
        var player = new EntityId(10);
        Visuals.Set(player, VisualOverride.Recolor(VisualSlot.UpperBody, Teal, priority: 3));

        var raw = _host.EntryOf(100, player.Value, VisualSlot.UpperBody)!.Value;
        Assert.Equal(VisualsNative.ModeKeep, raw.Mode);
        Assert.Equal(0u, raw.ItemId);
        Assert.Equal(VisualsNative.FlagColors, raw.Flags);
        Assert.Equal(VisualsNative.ColorsData.From(Teal), _host.ColorsOf(100, player.Value, VisualSlot.UpperBody));
        Assert.Equal(1, _host.ExCalls);

        var eff = Visuals.Effective(player, VisualSlot.UpperBody)!.Value;
        Assert.Null(eff.Item);
        Assert.False(eff.Hidden);
        Assert.Equal(Teal, eff.Colors);
        Assert.Equal(3, eff.Priority);

        // Show with colours: the swapped item, coloured.
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, new ItemId(77), new ItemId(900)) with { Colors = Gold });
        var head = _host.EntryOf(100, player.Value, VisualSlot.Head)!.Value;
        Assert.Equal(VisualsNative.ModeItem, head.Mode);
        Assert.Equal(VisualsNative.FlagColors | VisualsNative.FlagOverrideDye, head.Flags);
        Assert.Equal(900u, head.DyeItemId);
        var headEff = Visuals.Effective(player, VisualSlot.Head)!.Value;
        Assert.Equal(new ItemId(77), headEff.Item);
        Assert.Equal(Gold, headEff.Colors);

        // The same colours again change nothing; other colours are a change.
        var events = 0;
        Action<EntityId, VisualSlot> sub = (_, _) => events++;
        Visuals.EffectiveChanged += sub;
        try
        {
            Visuals.Set(player, VisualOverride.Recolor(VisualSlot.UpperBody, Teal, priority: 3));
            Assert.Equal(0, events);
            Visuals.Set(player, VisualOverride.Recolor(VisualSlot.UpperBody, Gold, priority: 3));
            Assert.Equal(1, events);
        }
        finally
        {
            Visuals.EffectiveChanged -= sub;
        }

        // An entry without colours stays on the v1 calls; Clear removes the colour entry.
        var exBefore = _host.ExCalls;
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Feet, new ItemId(5)));
        Assert.Equal(exBefore, _host.ExCalls);
        Visuals.Set(player, VisualOverride.Clear(VisualSlot.UpperBody));
        Assert.Null(Visuals.Effective(player, VisualSlot.UpperBody));
    }

    [Fact]
    public void Colours_are_refused_on_hidden_and_glider_entries_and_need_the_colours_capability()
    {
        var player = new EntityId(10);
        Assert.Throws<ArgumentException>(() => Visuals.Set(player, VisualOverride.Hide(VisualSlot.Head) with { Colors = Teal }));
        Assert.Throws<ArgumentException>(() => Visuals.Set(player, VisualOverride.Recolor(VisualSlot.Glider, Teal)));
        Assert.Throws<ArgumentException>(() => Visuals.Set(player, VisualOverride.Show(VisualSlot.Glider, new ItemId(3)) with { Colors = Teal }));

        _host.ColorsAvailable = false;
        Assert.False(Visuals.ColorsAvailable);
        var e = Assert.Throws<KilnUnavailableException>(() => Visuals.Set(player, VisualOverride.Recolor(VisualSlot.Head, Teal)));
        Assert.Equal(Visuals.ColorsCapability, e.Capability);
        Assert.Throws<KilnUnavailableException>(() => Visuals.Set(player, [VisualOverride.Show(VisualSlot.Arms, new ItemId(4)), VisualOverride.Recolor(VisualSlot.Head, Teal)]));
        Assert.Equal(0, _host.EntryCount);
        // Overrides without colours do not need it.
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, new ItemId(4)));
        Assert.Equal(1, _host.EntryCount);
    }

    [Fact]
    public void Batch_with_colours_goes_to_set_batch_ex_with_parallel_colours()
    {
        var player = new EntityId(20);
        Visuals.Set(player, [
            VisualOverride.Recolor(VisualSlot.Head, Teal),
            VisualOverride.Show(VisualSlot.Shield, new ItemId(40)),
            VisualOverride.Show(VisualSlot.MainHand, new ItemId(50)) with { Colors = Gold },
        ]);
        Assert.Equal(Teal, Visuals.Effective(player, VisualSlot.Head)!.Value.Colors);
        Assert.Null(Visuals.Effective(player, VisualSlot.Shield)!.Value.Colors);
        Assert.Equal(Gold, Visuals.Effective(player, VisualSlot.MainHand)!.Value.Colors);
        Assert.Null(_host.ColorsOf(100, player.Value, VisualSlot.Shield));
    }

    // ---- replication ----

    [Fact]
    public void Kiln_visuals2_peers_get_format_2_frames_with_colours_and_kiln_visuals_peers_get_format_1_without_them()
    {
        var player = new EntityId(10);
        Visuals.Set(player, VisualOverride.Recolor(VisualSlot.UpperBody, Teal));
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, new ItemId(11)) with { Colors = Gold });

        // Format 2: KEEP + colours, ITEM + colours.
        Assert.Equal(2, _host.BroadcastMessagesV2.Count);
        Assert.All(_host.BroadcastMessagesV2, m => Assert.Equal(VisualsWire.FormatVersionV2, m.Body[0]));
        Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessagesV2[0].Body, VisualsWire.MaxMessageBytes, out var keep, out var keepColors));
        Assert.Equal(VisualsNative.ModeKeep, Assert.Single(keep!).Mode);
        Assert.Equal(VisualsNative.ColorsData.From(Teal), Assert.Single(keepColors!));
        Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessagesV2[1].Body, VisualsWire.MaxMessageBytes, out var item, out var itemColors));
        Assert.Equal(11u, Assert.Single(item!).ItemId);
        Assert.Equal(VisualsNative.ColorsData.From(Gold), Assert.Single(itemColors!));

        // Format 1: what an older Kiln can read: the KEEP entry is none, the item stays without colours.
        Assert.Equal(2, _host.BroadcastMessages.Count);
        Assert.All(_host.BroadcastMessages, m => Assert.Equal(VisualsWire.FormatVersion, m.Body[0]));
        Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessages[0].Body, VisualsWire.MaxMessageBytes, out var v1Keep, out var v1KeepColors));
        Assert.Equal(VisualsNative.ModeNone, Assert.Single(v1Keep!).Mode);
        Assert.Null(v1KeepColors);
        Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessages[1].Body, VisualsWire.MaxMessageBytes, out var v1Item, out var v1ItemColors));
        Assert.Equal(VisualsNative.ModeItem, Assert.Single(v1Item!).Mode);
        Assert.Equal(0u, v1Item![0].Flags & VisualsNative.FlagColors);
        Assert.Null(v1ItemColors);
        // Byte for byte what a format 1 writer makes of the plain item.
        Assert.Equal(VisualsWire.EncodeDeltaChunks([new VisualsWireChange(player.Value, (byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, 0, 11, 0)])[0],
            _host.BroadcastMessages[1].Body);

        // No peer of a version: no frame of it is made.
        _host.BroadcastMessages.Clear();
        _host.BroadcastMessagesV2.Clear();
        _host.V1Peers = false;
        Visuals.Set(player, VisualOverride.Recolor(VisualSlot.Arms, Teal));
        Assert.Empty(_host.BroadcastMessages);
        Assert.Single(_host.BroadcastMessagesV2);
    }

    [Fact]
    public void Join_snapshot_follows_the_peers_version()
    {
        var p1 = new EntityId(10);
        var p2 = new EntityId(20);
        Visuals.Set(p1, VisualOverride.Recolor(VisualSlot.UpperBody, Teal));
        Visuals.Set(p2, [VisualOverride.Recolor(VisualSlot.Head, Gold), VisualOverride.Show(VisualSlot.Feet, new ItemId(9))]);

        var oldPeer = new object();
        var newPeer = new object();
        _host.PeerVersions[newPeer] = VisualsWire.FormatVersionV2;

        VisualsRuntime.SendSnapshotToPeer(newPeer);
        var v2 = Assert.Single(_host.PeerMessages);
        Assert.Equal(VisualsWire.FormatVersionV2, Assert.Single(_host.PeerMessageVersions));
        Assert.True(VisualsWire.TryDecodeSnapshot(v2.Body, VisualsWire.MaxMessageBytes, out var reset, out var entries, out var colors));
        Assert.True(reset);
        Assert.Equal(3, entries!.Count);
        Assert.Equal(3, colors!.Count);

        _host.PeerMessages.Clear();
        _host.PeerMessageVersions.Clear();
        VisualsRuntime.SendSnapshotToPeer(oldPeer);
        var v1 = Assert.Single(_host.PeerMessages);
        Assert.Equal(VisualsWire.FormatVersion, Assert.Single(_host.PeerMessageVersions));
        Assert.Equal(VisualsWire.FormatVersion, v1.Body[0]);
        Assert.True(VisualsWire.TryDecodeSnapshot(v1.Body, VisualsWire.MaxMessageBytes, out _, out var oldEntries, out var oldColors));
        var only = Assert.Single(oldEntries!);   // p1 had only a KEEP entry: left out; p2 keeps its plain item
        Assert.Equal(p2.Value, only.EntityId);
        Assert.Equal(VisualsNative.ModeItem, only.Mode);
        Assert.Null(oldColors);
    }

    private static NetPeer Peer(uint id) =>
        (NetPeer)Activator.CreateInstance(typeof(NetPeer), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null, [id], null)!;

    [Fact]
    public void A_kiln_visuals2_peer_gets_its_join_snapshot_from_that_channel_only()
    {
        Visuals.Set(new EntityId(10), VisualOverride.Recolor(VisualSlot.UpperBody, Teal));
        var newPeer = Peer(5);
        var oldPeer = Peer(6);
        _host.PeerVersions[newPeer] = VisualsWire.FormatVersionV2;

        // A new client's handshake readies both channels, in either order. Only kiln:visuals2's Ready sends: a format 1 reset
        // snapshot arriving after the format 2 one would take the colours away again until the next change.
        VisualsRuntime.OnChannelReady(newPeer);
        Assert.Empty(_host.PeerMessages);
        VisualsRuntime.OnChannelReadyV2(newPeer);
        Assert.Equal(VisualsWire.FormatVersionV2, Assert.Single(_host.PeerMessageVersions));

        // An older Kiln client has only kiln:visuals: its Ready sends the format 1 snapshot.
        _host.PeerMessages.Clear();
        _host.PeerMessageVersions.Clear();
        VisualsRuntime.OnChannelReady(oldPeer);
        Assert.Equal(VisualsWire.FormatVersion, Assert.Single(_host.PeerMessageVersions));
    }

    [Fact]
    public void A_client_applies_format_2_frames_with_colours_and_drops_them_on_an_older_native_core()
    {
        _host.IsClient = true;
        _host.IsHosting = false;
        var p = new EntityId(30);
        var snap = Assert.Single(VisualsWire.EncodeSnapshotChunks([
            new VisualsWireEntity(p.Value, (1 << (int)VisualSlot.Head) | (1 << (int)VisualSlot.UpperBody),
            [
                new VisualsWireSlot((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagColors, 12, 0, VisualsNative.ColorsData.From(Gold)),
                new VisualsWireSlot((byte)VisualSlot.UpperBody, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors, 0, 0, VisualsNative.ColorsData.From(Teal)),
            ]),
        ], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV2));

        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, snap));
        Assert.Equal(Gold, Visuals.Effective(p, VisualSlot.Head)!.Value.Colors);
        Assert.Equal(Teal, Visuals.Effective(p, VisualSlot.UpperBody)!.Value.Colors);

        // A native core without v2 beside this managed side: the item stays without colours, the KEEP entry goes.
        _host.NativeColors = false;
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, snap));
        var head = Visuals.Effective(p, VisualSlot.Head)!.Value;
        Assert.Equal(new ItemId(12), head.Item);
        Assert.Null(head.Colors);
        Assert.Null(Visuals.Effective(p, VisualSlot.UpperBody));
    }

    [Fact]
    public void Format_1_rules_still_refuse_keep_entries_and_colour_flags()
    {
        // kiln:visuals keeps format 1: a frame claiming version 1 with format 2 content is malformed.
        byte[] keepV1 = [1, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Head, (byte)VisualsNative.ModeKeep, 0];
        Assert.False(VisualsWire.TryDecodeDelta(keepV1, VisualsWire.MaxMessageBytes, out _));
        byte[] colorsV1 = [1, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagColors, 5, 0, 0, 0,
            1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(colorsV1, VisualsWire.MaxMessageBytes, out _));
        // Format 2: KEEP and colours are fine, but never on the glider, and the colour bytes must be there.
        byte[] keepV2 = [2, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Head, (byte)VisualsNative.ModeKeep, (byte)VisualsNative.FlagColors,
            1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0];
        Assert.True(VisualsWire.TryDecodeDelta(keepV2, VisualsWire.MaxMessageBytes, out var ok, out var okColors));
        Assert.Equal(new VisualsNative.ColorsData(1, 2, 3), Assert.Single(okColors!));
        Assert.Equal(VisualsNative.ModeKeep, Assert.Single(ok!).Mode);
        var glider = (byte[])keepV2.Clone();
        glider[8] = (byte)VisualSlot.Glider;
        Assert.False(VisualsWire.TryDecodeDelta(glider, VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeDelta(keepV2.AsSpan(0, keepV2.Length - 4), VisualsWire.MaxMessageBytes, out _));
        byte[] hideColors = [2, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Head, (byte)VisualsNative.ModeHide, (byte)VisualsNative.FlagColors];
        Assert.False(VisualsWire.TryDecodeDelta(hideColors, VisualsWire.MaxMessageBytes, out _));
        byte[] version3 = [3, 0, 1, 0, 10, 0, 0, 0, (byte)VisualSlot.Head, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeDelta(version3, VisualsWire.MaxMessageBytes, out _));
    }

    // ---- try-on ----

    [Fact]
    public void Local_try_on_with_colours_wins_on_this_client_and_needs_the_capability()
    {
        _host.IsClient = true;
        _host.IsHosting = false;
        var local = _host.LocalPlayer;
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.UpperBody, Teal));
        var raw = _host.EntryOf(100, local.Value, VisualSlot.UpperBody, localPreview: true)!.Value;
        Assert.Equal(VisualsNative.ModeKeep, raw.Mode);
        Assert.Equal(VisualsNative.FlagColors | VisualsNative.FlagLocalPreview, raw.Flags);
        Assert.Equal(Teal, Visuals.Effective(local, VisualSlot.UpperBody)!.Value.Colors);

        Visuals.SetLocalPreview([VisualOverride.Recolor(VisualSlot.Head, Gold), VisualOverride.Clear(VisualSlot.UpperBody)]);
        Assert.Equal(Gold, Visuals.Effective(local, VisualSlot.Head)!.Value.Colors);
        Assert.Null(Visuals.Effective(local, VisualSlot.UpperBody));

        Visuals.ClearAllLocalPreview();
        Assert.Null(Visuals.Effective(local, VisualSlot.Head));

        Assert.Throws<ArgumentException>(() => Visuals.SetLocalPreview(VisualOverride.Hide(VisualSlot.Head) with { Colors = Teal }));
        _host.ColorsAvailable = false;
        Assert.Throws<KilnUnavailableException>(() => Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Head, Gold)));
    }

    [Fact]
    public void A_try_on_queued_before_the_player_spawns_keeps_its_colours()
    {
        _host.IsClient = true;
        _host.IsHosting = false;
        var local = _host.LocalPlayer;
        _host.LocalPlayer = EntityId.None;
        Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.Arms, Teal));
        Assert.Equal(0, _host.EntryCount);

        _host.LocalPlayer = local;
        VisualsRuntime.ClientPump();
        Assert.Equal(Teal, Visuals.Effective(local, VisualSlot.Arms)!.Value.Colors);
    }

    // ---- per-item colours ----

    [Fact]
    public void Item_colours_follow_the_item_to_whoever_wears_it()
    {
        var a = new EntityId(10);
        var b = new EntityId(20);
        _items.Online.AddRange([a, b]);
        var cloak = Item(501, 0xc10a);
        _items.Worn[(a.Value, VisualSlot.UpperBody)] = cloak;

        Visuals.SetItemColors(cloak, Teal);
        Assert.Equal(Teal, Visuals.ItemColors(cloak));
        Assert.Null(Visuals.Effective(a, VisualSlot.UpperBody));          // applied on the next server step
        VisualsItemColors.Pump(1);

        var eff = Visuals.Effective(a, VisualSlot.UpperBody)!.Value;
        Assert.Equal(Teal, eff.Colors);
        Assert.Null(eff.Item);
        var raw = _host.EntryOf(VisualsItemColors.Owner, a.Value, VisualSlot.UpperBody)!.Value;
        Assert.Equal(VisualsNative.ModeKeep, raw.Mode);
        Assert.Equal(VisualsNative.FlagColors | VisualsNative.FlagBaseLayer, raw.Flags);

        // Another player picks it up and wears it as a vanity piece: the colours go with it, within a sweep.
        _items.Worn.Remove((a.Value, VisualSlot.UpperBody));
        _items.Worn[(b.Value, VisualSlot.UpperBody)] = cloak;
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.UpperBody));
        Assert.Equal(Teal, Visuals.Effective(b, VisualSlot.UpperBody)!.Value.Colors);

        // New colours, then cleared.
        Visuals.SetItemColors(cloak, Gold);
        VisualsItemColors.Pump(1);
        Assert.Equal(Gold, Visuals.Effective(b, VisualSlot.UpperBody)!.Value.Colors);
        Assert.True(Visuals.ClearItemColors(cloak));
        Assert.False(Visuals.ClearItemColors(cloak));
        Assert.Null(Visuals.ItemColors(cloak));
        VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(b, VisualSlot.UpperBody));
    }

    [Fact]
    public void A_destroyed_item_takes_its_colours_away_from_its_wearer()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);
        var sword = Item(601, 0x5a0d);
        _items.Worn[(a.Value, VisualSlot.MainHand)] = sword;
        Visuals.SetItemColors(sword, Gold);
        VisualsItemColors.Pump(1);
        Assert.Equal(Gold, Visuals.Effective(a, VisualSlot.MainHand)!.Value.Colors);

        // Destroyed: kiln.saves drops the item's values with it, and the hand is empty.
        _items.Store.Remove(sword);
        _items.Worn.Remove((a.Value, VisualSlot.MainHand));
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.MainHand));
        Assert.Equal(0, _host.EntryCount);
    }

    [Fact]
    public void Any_mod_override_wins_over_item_colours_and_item_colours_come_back_after_it()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);
        var helm = Item(701, 0x4e1);
        _items.Worn[(a.Value, VisualSlot.Head)] = helm;
        Visuals.SetItemColors(helm, Teal);
        VisualsItemColors.Pump(1);

        // A mod's override, even at a very low priority (and a lower owner id), wins.
        _currentOwner = 3;
        Visuals.Set(a, VisualOverride.Show(VisualSlot.Head, new ItemId(88), priority: int.MinValue));
        var eff = Visuals.Effective(a, VisualSlot.Head)!.Value;
        Assert.Equal(new ItemId(88), eff.Item);
        Assert.Null(eff.Colors);
        // So does a mod's recolour.
        Visuals.Set(a, VisualOverride.Recolor(VisualSlot.Head, Gold, priority: -5));
        Assert.Equal(Gold, Visuals.Effective(a, VisualSlot.Head)!.Value.Colors);
        // The format 2 frame of the slot carries the mod's colours, not the item's.
        Assert.True(VisualsWire.TryDecodeDelta(_host.BroadcastMessagesV2[^1].Body, VisualsWire.MaxMessageBytes, out _, out var last));
        Assert.Equal(VisualsNative.ColorsData.From(Gold), Assert.Single(last!));

        Visuals.Clear(a, VisualSlot.Head);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.Head)!.Value.Colors);

        // A sweep does not undo or repeat anything while it holds.
        var before = _host.BroadcastMessagesV2.Count;
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Equal(before, _host.BroadcastMessagesV2.Count);
    }

    [Fact]
    public void Item_colours_come_back_after_a_world_reset_and_after_the_player_leaves_and_returns()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);
        var boots = Item(801, 0xb007);
        _items.Worn[(a.Value, VisualSlot.Feet)] = boots;
        Visuals.SetItemColors(boots, Teal);
        VisualsRuntime.ServerPump();      // the service tick: the runtime's pump, then the item colours'
        VisualsItemColors.Pump(1);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.Feet)!.Value.Colors);

        // The player leaves: every entry on the entity goes, Kiln's included.
        VisualsRuntime.PurgeEntity(a);
        _items.Online.Clear();
        VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.Feet));
        // ... and joins again wearing the boots.
        _items.Online.Add(a);
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.Feet)!.Value.Colors);

        // Another server world: the runtime purges everything with the old session; the colours are set again.
        _host.ServerWorldSession = 2;
        VisualsRuntime.ServerPump();
        Assert.Null(Visuals.Effective(a, VisualSlot.Feet));
        VisualsItemColors.Pump(2);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.Feet)!.Value.Colors);
    }

    [Fact]
    public void Item_colours_need_an_item_and_the_colours_capability_and_stay_off_without_instance_data()
    {
        Assert.Throws<ArgumentException>(() => Visuals.SetItemColors(ItemInstanceRef.None, Teal));
        Assert.Throws<ArgumentException>(() => Visuals.ItemColors(ItemInstanceRef.None));
        _host.ColorsAvailable = false;
        Assert.Throws<KilnUnavailableException>(() => Visuals.SetItemColors(Item(1, 2), Teal));
        _host.ColorsAvailable = true;

        var a = new EntityId(10);
        _items.Online.Add(a);
        var ring = Item(901, 0x41a9);
        _items.Worn[(a.Value, VisualSlot.Shield)] = ring;
        Visuals.SetItemColors(ring, Gold);
        _items.Available = false;
        VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.Shield));
        _items.Available = true;
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Equal(Gold, Visuals.Effective(a, VisualSlot.Shield)!.Value.Colors);

        // A joined client never sets item colours.
        _host.IsClient = true;
        _host.IsHosting = false;
        Assert.Throws<InvalidOperationException>(() => Visuals.SetItemColors(ring, Teal));
    }

    [Fact]
    public void Empty_session_probes_once_and_skips_any_colored_scans_in_steady_state()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);

        // Initial session pump runs a single probe and discovers 0 live / 0 parked colored items.
        VisualsItemColors.Pump(1);
        Assert.Equal(1, _items.AnyColoredCalls);
        Assert.Equal(1, _items.AnyParkedCalls);
        Assert.Equal(0, _items.PlayersCalls);

        // Steady-state ticks with 0 colored items must never scan AnyColored() or Players again.
        for (var i = 0; i < VisualsItemColors.SweepSteps * 10; i++)
            VisualsItemColors.Pump(1);
        Assert.Equal(1, _items.AnyColoredCalls);
        Assert.Equal(1, _items.AnyParkedCalls);
        Assert.Equal(0, _items.PlayersCalls);
    }

    [Fact]
    public void Item_colours_activate_sweeps_on_set_and_return_to_zero_scans_when_cleared_or_destroyed()
    {
        var a = new EntityId(10);
        var b = new EntityId(20);
        _items.Online.AddRange([a, b]);
        var cloak = Item(951, 0xc10a);
        _items.Worn[(a.Value, VisualSlot.UpperBody)] = cloak;

        // Settle in idle state first.
        VisualsItemColors.Pump(1);
        Assert.Equal(1, _items.AnyColoredCalls);

        // Adding a colored item activates reconciliation and sweeps.
        Visuals.SetItemColors(cloak, Teal);
        VisualsItemColors.Pump(1);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.UpperBody)!.Value.Colors);
        var callsWhileActive = _items.AnyColoredCalls;
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.True(_items.AnyColoredCalls > callsWhileActive);

        // Clearing the last colored item returns to zero-scan idle state.
        Assert.True(Visuals.ClearItemColors(cloak));
        VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.UpperBody));
        var callsAfterClear = _items.AnyColoredCalls;
        for (var i = 0; i < VisualsItemColors.SweepSteps * 5; i++) VisualsItemColors.Pump(1);
        Assert.Equal(callsAfterClear, _items.AnyColoredCalls);

        // Destroying the last colored item (removed directly from store) also settles back to zero scans.
        Visuals.SetItemColors(cloak, Gold);
        VisualsItemColors.Pump(1);
        Assert.Equal(Gold, Visuals.Effective(a, VisualSlot.UpperBody)!.Value.Colors);
        _items.Store.Remove(cloak);
        _items.Worn.Remove((a.Value, VisualSlot.UpperBody));
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Null(Visuals.Effective(a, VisualSlot.UpperBody));
        var callsAfterDestroy = _items.AnyColoredCalls;
        for (var i = 0; i < VisualsItemColors.SweepSteps * 5; i++) VisualsItemColors.Pump(1);
        Assert.Equal(callsAfterDestroy, _items.AnyColoredCalls);
    }

    [Fact]
    public void Player_join_rearms_probe_for_saved_character_colours_and_settles_when_none_exist()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);
        VisualsItemColors.Pump(1);
        Assert.Equal(1, _items.AnyColoredCalls);

        // A player joins with no colored items: probes for JoinProbeSweeps sweeps then returns to zero scans.
        VisualsItemColors.NotifyPlayerJoined();
        for (var i = 0; i < VisualsItemColors.SweepSteps * (VisualsItemColors.JoinProbeSweeps + 5); i++)
            VisualsItemColors.Pump(1);
        Assert.Equal(1 + VisualsItemColors.JoinProbeSweeps, _items.AnyColoredCalls);
        var settledCalls = _items.AnyColoredCalls;
        for (var i = 0; i < VisualsItemColors.SweepSteps * 5; i++) VisualsItemColors.Pump(1);
        Assert.Equal(settledCalls, _items.AnyColoredCalls);

        // Another player joins carrying a restored colored item in their character save: probe picks it up.
        var b = new EntityId(20);
        var helm = Item(961, 0x4e1);
        _items.Online.Add(b);
        _items.Worn[(b.Value, VisualSlot.Head)] = helm;
        _items.Store[helm] = Teal;
        VisualsItemColors.NotifyPlayerJoined();
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Equal(Teal, Visuals.Effective(b, VisualSlot.Head)!.Value.Colors);
    }

    [Fact]
    public void Parked_item_colours_keep_sweeps_active_until_restored_or_gone()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);
        _items.ParkedColors = true;

        VisualsItemColors.Pump(1);
        Assert.Equal(1, _items.AnyColoredCalls);
        Assert.Equal(1, _items.AnyParkedCalls);

        // Late-bound chest item becomes live and worn: active sweep picks it up automatically.
        var boots = Item(971, 0xb007);
        _items.ParkedColors = false;
        _items.Store[boots] = Gold;
        _items.Worn[(a.Value, VisualSlot.Feet)] = boots;
        for (var i = 0; i < VisualsItemColors.SweepSteps; i++) VisualsItemColors.Pump(1);
        Assert.Equal(Gold, Visuals.Effective(a, VisualSlot.Feet)!.Value.Colors);
    }

    [Fact]
    public void Data_version_bump_wakes_idle_pump_for_journal_restore_or_late_attach()
    {
        var a = new EntityId(10);
        _items.Online.Add(a);

        // Settle into zero-scan idle state (even after a player join probe window expires).
        VisualsItemColors.Pump(1);
        VisualsItemColors.NotifyPlayerJoined();
        for (var i = 0; i < VisualsItemColors.SweepSteps * (VisualsItemColors.JoinProbeSweeps + 2); i++)
            VisualsItemColors.Pump(1);
        var settledCalls = _items.AnyColoredCalls;
        for (var i = 0; i < VisualsItemColors.SweepSteps * 5; i++) VisualsItemColors.Pump(1);
        Assert.Equal(settledCalls, _items.AnyColoredCalls);

        // A colored item arrives via Build journal undo or late character/storage attach after idle:
        // InstanceStore bumps DataVersion and the very next Pump wakes and reconciles immediately.
        var cloak = Item(981, 0xbeef);
        _items.Store[cloak] = Teal;
        _items.Worn[(a.Value, VisualSlot.UpperBody)] = cloak;
        _items.Version++;

        VisualsItemColors.Pump(1);
        Assert.Equal(Teal, Visuals.Effective(a, VisualSlot.UpperBody)!.Value.Colors);
    }
}
