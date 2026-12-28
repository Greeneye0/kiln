// SPDX-License-Identifier: MIT
// A joined client that only has a stand-in (from a world of its own) for an item the server draws on a character: the character
// keeps what it has there, and gets the item once the server's definitions brought it.
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // experimental character looks under test

[Collection("VisualsRuntime")]
public sealed class MissingPartsJoinedTests : IDisposable
{
    private const uint ModHair = 0x51a0e001, ModBeard = 0x51a0e002, FirstPart = 0x51a0e010;
    private static readonly EntityId P = new(10);

    public MissingPartsJoinedTests() => StandInItems.Set([]);

    public void Dispose()
    {
        StandInItems.Set([]);
        VisualsRuntime.Reset();
    }

    private static readonly Color Copper = new(0xb8, 0x73, 0x33);

    private VisualsRuntimeTests.MockVisualsHost JoinedClient()
    {
        var client = new VisualsRuntimeTests.MockVisualsHost { IsClient = true, IsHosting = false, ClientWorldSession = 1 };
        VisualsRuntime.Reset(client);
        return client;
    }

    private static byte[] Snapshot()
    {
        var entity = new VisualsWireEntity(P.Value,
            (1u << (int)VisualSlot.Head) | (1u << (int)VisualSlot.Hair) | (1u << (int)VisualSlot.Beard) | (1u << (int)VisualSlot.BodyHead) |
            (1u << (int)VisualSlot.BodyHands),
            [
                new((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, 0, 700, 0),
                new((byte)VisualSlot.Hair, (byte)VisualsNative.ModeItem, (byte)(VisualsNative.FlagApplyWhenEmpty | VisualsNative.FlagColors), ModHair, 0,
                    VisualsNative.ColorsData.From(VisualColors.All(Copper))),
                new((byte)VisualSlot.Beard, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagApplyWhenEmpty, ModBeard, 0),
                new((byte)VisualSlot.BodyHead, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagApplyWhenEmpty, FirstPart, 0),
                new((byte)VisualSlot.BodyHands, (byte)VisualsNative.ModeHide, 0, 0, 0),
            ]);
        return Assert.Single(VisualsWire.EncodeSnapshotChunks([entity], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
    }

    private static ItemId? Shown(VisualSlot slot) => Visuals.Effective(P, slot)?.Item;

    [Fact]
    public void A_change_elsewhere_does_not_redraw_a_present_hairstyle()
    {
        var client = JoinedClient();
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgSnapshot, Snapshot()));
        var colored = client.ExCalls;
        Assert.True(colored > 0);
        StandInItems.Add(FirstPart);
        VisualsRuntime.ClientPump();
        Assert.Null(Shown(VisualSlot.BodyHead));
        Assert.Equal(colored, client.ExCalls);
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(new ItemId(FirstPart), Shown(VisualSlot.BodyHead));
        Assert.Equal(colored, client.ExCalls);
    }

    [Fact]
    public void A_joined_glider_waits_for_its_real_item_and_follows_later_changes()
    {
        JoinedClient();
        StandInItems.Add(FirstPart);
        var delta = Assert.Single(VisualsWire.EncodeDeltaChunks([new VisualsWireChange(P.Value, (byte)VisualSlot.Glider,
            (byte)VisualsNative.ModeItem, 0, FirstPart, 0)], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgDelta, delta));
        Assert.Null(Shown(VisualSlot.Glider));
        Assert.Null(VisualsRuntime.ServerGlider(P));
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(new ItemId(FirstPart), Shown(VisualSlot.Glider));
        Assert.Equal(new ItemId(FirstPart), VisualsRuntime.ServerGlider(P));
        StandInItems.Add(FirstPart);
        VisualsRuntime.ClientPump();
        Assert.Null(Shown(VisualSlot.Glider));
    }

    [Fact]
    public void The_first_delta_alone_can_be_waiting_for_its_item()
    {
        var client = JoinedClient();
        StandInItems.Add(FirstPart);
        var delta = Assert.Single(VisualsWire.EncodeDeltaChunks([new VisualsWireChange(P.Value, (byte)VisualSlot.BodyHead,
            (byte)VisualsNative.ModeItem, 0, FirstPart, 0)], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgDelta, delta));
        Assert.Equal(0, client.EntryCount);
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(new ItemId(FirstPart), Shown(VisualSlot.BodyHead));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_world_retires_the_joined_world_even_without_a_disconnect(bool hosting)
    {
        var client = JoinedClient();
        StandInItems.Add(FirstPart);
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgSnapshot, Snapshot()));
        Assert.NotEqual(0, client.EntryCount);
        client.IsHosting = hosting;
        client.ClientWorldSession++;
        VisualsRuntime.ClientPump();
        Assert.Equal(0, client.EntryCount);
        StandInItems.Set([]);
        client.IsHosting = false;
        VisualsRuntime.ClientPump();
        Assert.Equal(0, client.EntryCount);
    }

    [Fact]
    public void A_joined_clients_own_stand_in_is_not_drawn_and_the_servers_item_is_once_it_is_there()
    {
        JoinedClient();
        StandInItems.Set([ModHair, ModBeard, FirstPart]);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, Snapshot()));
        Assert.Null(Visuals.Effective(P, VisualSlot.BodyHead));
        Assert.Null(Visuals.Effective(P, VisualSlot.Beard));
        Assert.Null(Shown(VisualSlot.Hair));
        Assert.NotNull(Visuals.Effective(P, VisualSlot.Hair)!.Value.Colors);
        Assert.Equal(new ItemId(700), Shown(VisualSlot.Head));
        Assert.True(Visuals.Effective(P, VisualSlot.BodyHands)!.Value.Hidden);

        // the server's definitions came after its looks: the items are the mod's own now
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(new ItemId(FirstPart), Shown(VisualSlot.BodyHead));
        Assert.Equal(new ItemId(ModHair), Shown(VisualSlot.Hair));
        Assert.Equal(new ItemId(ModBeard), Shown(VisualSlot.Beard));
        Assert.NotNull(Visuals.Effective(P, VisualSlot.Hair)!.Value.Colors);

        // and the other way round
        StandInItems.Add(FirstPart);
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(P, VisualSlot.BodyHead));
        Assert.Equal(new ItemId(ModHair), Shown(VisualSlot.Hair));
    }

    [Fact]
    public void What_the_server_took_back_does_not_return_with_the_item()
    {
        var client = JoinedClient();
        StandInItems.Set([ModHair, ModBeard, FirstPart]);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, Snapshot()));
        // another head from the server, then the character goes
        var other = Assert.Single(VisualsWire.EncodeSnapshotChunks([new VisualsWireEntity(P.Value, 1u << (int)VisualSlot.BodyHead,
            [new((byte)VisualSlot.BodyHead, (byte)VisualsNative.ModeItem, 0, 900, 0)])], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, other));
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(new ItemId(900), Shown(VisualSlot.BodyHead));
        Assert.Null(Shown(VisualSlot.Beard));

        // a change that empties one slot
        StandInItems.Set([ModHair, ModBeard, FirstPart]);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, Snapshot()));
        var emptied = Assert.Single(VisualsWire.EncodeDeltaChunks([new VisualsWireChange(P.Value, (byte)VisualSlot.BodyHead, (byte)VisualsNative.ModeNone, 0, 0, 0)],
            VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgDelta, emptied));
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Null(Visuals.Effective(P, VisualSlot.BodyHead));
        Assert.Equal(new ItemId(ModBeard), Shown(VisualSlot.Beard));

        StandInItems.Set([ModHair, ModBeard, FirstPart]);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, Snapshot()));
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgClearEntity, Assert.Single(VisualsWire.EncodeClearEntityChunks([P.Value]))));
        // Leave a second entity tracked so a stale entry would actually get another pump.
        var otherPlayer = Assert.Single(VisualsWire.EncodeDeltaChunks([new VisualsWireChange(20, (byte)VisualSlot.BodyHead,
            (byte)VisualsNative.ModeItem, 0, 900, 0)], VisualsWire.MaxMessageBytes, VisualsWire.FormatVersionV4));
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgDelta, otherPlayer));
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(1, client.EntryCount);
        Assert.Null(Shown(VisualSlot.BodyHead));

        StandInItems.Set([ModHair, ModBeard, FirstPart]);
        Assert.True(VisualsRuntime.OnWireMessage(toServer: false, VisualsWire.MsgSnapshot, Snapshot()));
        VisualsRuntime.OnClientDisconnected();
        Assert.True(VisualsRuntime.OnWireMessage(false, VisualsWire.MsgDelta, otherPlayer));
        StandInItems.Set([]);
        VisualsRuntime.ClientPump();
        Assert.Equal(1, client.EntryCount);
        Assert.Null(Shown(VisualSlot.BodyHead));
    }
}
