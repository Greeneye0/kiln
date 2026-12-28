// SPDX-License-Identifier: MIT
// kiln:body-parts (0.2.0-dev.33.34): the parts in mods' places on the wire and on their way into native's table, without a
// game: a fake host stands for the network and native.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class BodyPartSyncTests : IDisposable
{
    private sealed class Host : IBodyPartHost
    {
        public bool IsServer { get; set; }
        public bool IsClient { get; set; }
        public uint ClientWorldSession { get; set; }
        public int MaxMessageBytes { get; set; } = BodyPartWire.MaxMessageBytes;
        public readonly List<(ushort Message, byte[] Body)> Sent = [];
        public readonly List<(object Peer, ushort Message, byte[] Body)> ToPeer = [];
        public readonly Dictionary<uint, PlacedDraw> Table = [];
        public int Writes;
        public string? NativeFailure;
        public readonly List<string> Lines = [];

        public void Broadcast(ushort message, byte[] body) => Sent.Add((message, body));
        public void Send(object peer, ushort message, byte[] body) => ToPeer.Add((peer, message, body));

        public bool Native(uint entity, PlacedDraw? draw) => Native(entity, draw, out _);

        public bool Native(uint entity, PlacedDraw? draw, out string? failure)
        {
            Writes++;
            if (NativeFailure is not null && draw is not null)
            {
                failure = NativeFailure;
                return false;
            }
            failure = null;
            if (draw is null) Table.Remove(entity);
            else Table[entity] = draw;
            return true;
        }

        public PlacedPartState State(uint entity, uint place) => PlacedPartState.NoPose;
        public void Log(LogLevel level, string text) => Lines.Add(text);
    }

    private static readonly Guid Shape = new("24aca0cc-f510-5602-e5d1-54bff63ffaf5");
    private static readonly EntityId A = new(7), B = new(9);

    public BodyPartSyncTests() => BodyPartSync.Reset();
    public void Dispose()
    {
        StandInItems.Set([]);
        BodyPartSync.Reset();
        BodyPlacesClient.Reset();
    }

    private static PlacedDraw Draw(params uint[] items) =>
        new([.. items.Select(i => new PlacedRow(100 + i, i, 0, 0, 0, 0))], []);

    private static Host Server()
    {
        var h = new Host { IsServer = true };
        BodyPartSync.Reset(h);
        return h;
    }

    private static Host Joined()
    {
        var h = new Host { IsClient = true, ClientWorldSession = 1 };
        BodyPartSync.Reset(h);
        BodyPlacesClient.Reset();
        return h;
    }

    private static bool Same(PlacedDraw a, PlacedDraw b) => PlacedDraws.Same(a, b);

    private static bool Frame(ushort message, byte[] body) => BodyPartSync.OnFrame(true, message, body);

    private static byte[] One(uint entity, PlacedDraw draw) =>
        Assert.Single(BodyPartWire.EncodeSet([new BodyPartEntry(entity, draw)], BodyPartWire.MaxMessageBytes));

    [Fact]
    public void Entries_round_trip_and_are_never_split_over_frames()
    {
        var full = new PlacedDraw([new PlacedRow(1, 2, 5, 0x112233, 0, 0x445566), new PlacedRow(3, 4, 0, 0, 0, 0)], [Shape]);
        var entries = new List<BodyPartEntry> { new(7, full), new(8, Draw()), new(9, new PlacedDraw([], [Shape])) };
        entries[1] = new BodyPartEntry(8, Draw(1, 2, 3));
        // room for one entry at a time: three frames, the first one resets
        var frames = BodyPartWire.EncodeSnapshot(entries, 80);
        Assert.Equal(3, frames.Count);
        var back = new List<BodyPartEntry>();
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.True(BodyPartWire.TryDecodeEntries(frames[i], snapshot: true, out var reset, out var some));
            Assert.Equal(i == 0, reset);
            back.AddRange(some);
        }
        Assert.Equal([7u, 8u, 9u], back.Select(e => e.Entity));
        Assert.All(back.Zip(entries), p => Assert.True(Same(p.First.Draw, p.Second.Draw)));
        // the region's bytes are the game's order, as Guid.ToByteArray writes them
        Assert.Equal(Shape.ToByteArray(), frames[2][^16..]);
        // everything in one frame when it fits
        Assert.Single(BodyPartWire.EncodeSet(entries, BodyPartWire.MaxMessageBytes));
        var empty = Assert.Single(BodyPartWire.EncodeSnapshot([], 80));
        Assert.True(BodyPartWire.TryDecodeEntries(empty, snapshot: true, out var emptyReset, out var none));
        Assert.True(emptyReset);
        Assert.Empty(none);
    }

    [Fact]
    public void A_bad_frame_changes_nothing()
    {
        var h = Joined();
        var good = One(7, new PlacedDraw([new PlacedRow(1, 2, 0, 0, 0, 0), new PlacedRow(3, 4, 0, 0, 0, 0)], [Shape]));
        List<byte[]> bad = [good[..^1], good[..^24], [.. good, 1, 0, 0, 0], []];
        byte[] With(int at, byte value)
        {
            var b = (byte[])good.Clone();
            b[at] = value;
            return b;
        }
        bad.Add(With(0, 2));    // format
        bad.Add(With(1, 1));    // flags on a Set
        bad.Add(With(2, 2));    // more entries than there are
        bad.Add(With(2, 0));    // none
        bad.Add(With(4, 0));    // entity 0
        bad.Add(With(8, 3));    // more parts than the frame holds
        bad.Add(With(10, 1));   // the reserved field
        bad.Add(With(12, 0));   // place 0
        bad.Add(With(16, 0));   // item 0
        bad.Add(With(20, 8));   // a flag nobody has
        bad.Add(With(36, 1));   // the second part in the first one's place
        var huge = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(huge.AsSpan(2), ushort.MaxValue);
        bad.Add(huge);
        foreach (var frame in bad) Assert.False(Frame(BodyPartWire.MsgSet, frame), Convert.ToHexString(frame));
        Assert.False(Frame(BodyPartWire.MsgClear, [1, 0, 1, 0, 0, 0, 0, 0]));
        Assert.False(Frame(9, good));
        Assert.False(BodyPartSync.OnFrame(false, BodyPartWire.MsgSet, good));   // not from the server
        Assert.Equal(0, h.Writes);
        Assert.True(Frame(BodyPartWire.MsgSet, good));
        Assert.Equal(1, h.Writes);
        h.IsServer = true;   // a host writes its own lists: frames are not for it
        Assert.False(Frame(BodyPartWire.MsgSet, good));
    }

    [Fact]
    public void A_server_sends_changes_only_and_a_late_joiner_gets_one_snapshot()
    {
        var h = Server();
        BodyPartSync.Set(B, Draw(2));
        BodyPartSync.Set(A, Draw(1));
        BodyPartSync.Set(A, Draw(1));   // the same again: nothing
        BodyPartSync.Set(A, null);
        BodyPartSync.Set(A, null);
        BodyPartSync.Set(A, new PlacedDraw([], []));   // empty is none
        BodyPartSync.Set(A, Draw(1, 3));
        Assert.Equal([BodyPartWire.MsgSet, BodyPartWire.MsgSet, BodyPartWire.MsgClear, BodyPartWire.MsgSet], h.Sent.Select(s => s.Message));
        Assert.Equal(0, h.Writes);   // a dedicated server has nothing to draw

        BodyPartSync.SendSnapshot("late");
        var (peer, message, body) = Assert.Single(h.ToPeer);
        Assert.Equal(("late", BodyPartWire.MsgSnapshot), ((string)peer, message));
        Assert.True(BodyPartWire.TryDecodeEntries(body, snapshot: true, out var reset, out var entries));
        Assert.True(reset);
        Assert.Equal([A.Value, B.Value], entries.Select(e => e.Entity));
        Assert.True(Same(Draw(1, 3), entries[0].Draw));

        h.Sent.Clear();
        BodyPartSync.ClearAll();
        var clear = Assert.Single(h.Sent);
        Assert.Equal(BodyPartWire.MsgClear, clear.Message);
        Assert.True(BodyPartWire.TryDecodeClear(clear.Body, out var gone));
        Assert.Equal([A.Value, B.Value], gone.Order());
        Assert.Empty(BodyPartSync.Held);
    }

    [Fact]
    public void With_nobody_in_a_part_a_joining_client_gets_no_message()
    {
        var h = Server();
        BodyPartSync.SendSnapshot("peer");
        BodyPartSync.Set(A, null);
        BodyPartSync.Set(A, Draw());
        Assert.Empty(h.ToPeer);
        Assert.Empty(h.Sent);
        BodyPartSync.Set(A, Draw(1));
        BodyPartSync.SendSnapshot("peer");
        Assert.Single(h.ToPeer);
    }

    [Fact]
    public void A_list_over_255_is_cut_and_said_once()
    {
        var h = Server();
        var many = Enumerable.Range(1, 300).Select(i => (uint)i).ToArray();
        BodyPartSync.Set(A, Draw(many));
        BodyPartSync.Set(B, Draw(many));
        Assert.Equal(255, BodyPartSync.Held[A.Value].Parts.Count);
        Assert.Contains("character 7 has more than 255 ", Assert.Single(h.Lines));   // and which: 45 of them, the first by number
        Assert.Contains("item 256, item 257, ", h.Lines[0]);
        Assert.EndsWith(" and 37 more", h.Lines[0]);
        Assert.True(BodyPartWire.TryDecodeEntries(h.Sent[0].Body, snapshot: false, out _, out var entries));
        Assert.Equal(255, Assert.Single(entries).Draw.Parts.Count);
    }

    [Fact]
    public void A_joined_cloak_waits_for_its_own_item_without_losing_the_other_places()
    {
        var h = Joined();
        var cloak = new PlacedRow(CloakSlots.Number, 1, 0, 0, 0, 0);
        var other = Draw(2);
        var both = new PlacedDraw([.. other.Parts.Append(cloak).OrderBy(row => row.Place)], []);
        StandInItems.Add(cloak.Item);
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, both)));
        Assert.True(Same(other, h.Table[A.Value]));
        Assert.Null(BodyPlacesClient.SentAt(A.Value, CloakSlots.Number));
        StandInItems.Set([]);
        BodyPartSync.ClientTick();
        Assert.True(Same(both, h.Table[A.Value]));
        Assert.Equal(cloak, BodyPlacesClient.SentAt(A.Value, CloakSlots.Number));
        StandInItems.Add(cloak.Item);
        BodyPartSync.ClientTick();
        Assert.True(Same(other, h.Table[A.Value]));
        Assert.Null(BodyPlacesClient.SentAt(A.Value, CloakSlots.Number));
    }

    [Fact]
    public void A_missing_cloak_preview_leaves_the_worn_cloak_but_hiding_it_still_works()
    {
        var h = Joined();
        var place = CloakSlots.Number;
        var worn = new PlacedRow(place, 1, 0, 0, 0, 0);
        var preview = new PlacedRow(place, 2, 0, 0, 0, 0);
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, new PlacedDraw([worn], []))));
        StandInItems.Add(preview.Item);
        Assert.True(BodyPlacesClient.TryOn(A.Value, place, preview));
        Assert.Equal(worn, Assert.Single(h.Table[A.Value].Parts));
        Assert.False(BodyPlacesClient.TriedAt(A.Value, place, out _));
        StandInItems.Set([]);
        BodyPartSync.ClientTick();
        Assert.Equal(preview, Assert.Single(h.Table[A.Value].Parts));
        Assert.True(BodyPlacesClient.TryOn(A.Value, place, null));
        Assert.Empty(h.Table);
        Assert.True(BodyPlacesClient.TriedAt(A.Value, place, out var empty));
        Assert.Null(empty);
    }

    [Fact]
    public void A_placed_part_waits_for_its_item_and_a_clear_cancels_the_wait()
    {
        var h = Joined();
        StandInItems.Add(1);
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, Draw(1, 2))));
        Assert.True(Same(Draw(2), h.Table[A.Value]));
        Assert.True(Frame(BodyPartWire.MsgSet, One(B.Value, Draw(1))));
        Assert.False(h.Table.ContainsKey(B.Value));
        Assert.True(Frame(BodyPartWire.MsgClear, Assert.Single(BodyPartWire.EncodeClear([B.Value], 4096))));
        StandInItems.Set([]);
        BodyPartSync.ClientTick();
        Assert.True(Same(Draw(1, 2), h.Table[A.Value]));
        Assert.False(h.Table.ContainsKey(B.Value));
        StandInItems.Add(2);
        BodyPartSync.ClientTick();
        Assert.True(Same(Draw(1), h.Table[A.Value]));
    }

    [Fact]
    public void Taking_parts_off_keeps_a_try_on_but_losing_the_entity_ends_it()
    {
        var h = Joined();
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, Draw(1))));
        Assert.True(BodyPlacesClient.TryOn(A.Value, 101, new PlacedRow(101, 9, 0, 0, 0, 0)));
        Assert.True(Frame(BodyPartWire.MsgClear, Assert.Single(BodyPartWire.EncodeClear([A.Value], 4096))));
        foreach (var status in new[] { ReadStatus.Ok, ReadStatus.Unreadable, ReadStatus.Busy, ReadStatus.Unavailable })
        {
            VisualsRuntime.PumpLocalVisuals(_ => (status, 0));
            Assert.Equal(9u, Assert.Single(h.Table[A.Value].Parts).Item);
        }
        VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Absent, 0));
        Assert.Empty(h.Table);
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, Draw(1))));
        Assert.True(Same(Draw(1), h.Table[A.Value]));
    }

    [Theory]
    [InlineData(1)] // received a new create for the same id, no observed absence
    [InlineData(2)] // destroyed
    [InlineData(3)] // left the client's replicated area
    public void A_receive_boundary_ends_even_an_empty_try_on_for_that_id_only(byte kind)
    {
        var h = Joined();
        Assert.True(BodyPlacesClient.TryOn(A.Value, 101, null));
        Assert.True(BodyPlacesClient.TryOn(B.Value, 102, new PlacedRow(102, 2, 0, 0, 0, 0)));
        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, Draw(1))));
        Assert.False(h.Table.ContainsKey(A.Value));
        VisualsRuntime.MarkVisualBoundary(kind, A.Value);
        VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Ok, 0));
        Assert.True(Same(Draw(1), h.Table[A.Value]));
        Assert.True(Same(Draw(2), h.Table[B.Value]));
        VisualsRuntime.MarkVisualBoundary(5, 0); // the receive ring lost events
        VisualsRuntime.PumpLocalVisuals();
        Assert.False(h.Table.ContainsKey(B.Value));
        Assert.True(Same(Draw(1), h.Table[A.Value]));
    }

    [Fact]
    public void A_host_writes_its_own_lists_at_its_client_tick_under_a_try_on()
    {
        var h = new Host { IsServer = true, IsClient = true, ClientWorldSession = 4 };
        BodyPartSync.Reset(h);
        BodyPlacesClient.Reset();
        BodyPartSync.Set(A, Draw(1));
        Assert.Empty(h.Table);
        BodyPartSync.ClientTick();
        Assert.True(Same(Draw(1), h.Table[A.Value]));
        Assert.Single(h.Sent);   // and the clients still get it

        Assert.True(BodyPlacesClient.TryOn(A.Value, 102, new PlacedRow(102, 2, 0, 0, 0, 0)));
        Assert.True(Same(Draw(1, 2), h.Table[A.Value]));
        BodyPartSync.Set(A, Draw(3));
        BodyPartSync.ClientTick();
        Assert.True(Same(Draw(2, 3), h.Table[A.Value]));
        Assert.Equal(PlacedPartState.NoPose, BodyPlacesClient.StateOf(A.Value, 102));

        // a new client world under the same server: what the server holds is written again, the try-on is gone
        h.ClientWorldSession = 5;
        BodyPartSync.ClientTick();
        Assert.True(Same(Draw(3), h.Table[A.Value]));

        BodyPartSync.ClearAll();
        Assert.Empty(h.Table);
    }

    [Fact]
    public void A_joined_client_keeps_a_snapshot_that_came_before_its_world_and_drops_all_with_the_world()
    {
        var h = Joined();
        h.ClientWorldSession = 0;   // still loading
        var snapshot = Assert.Single(BodyPartWire.EncodeSnapshot([new(A.Value, Draw(1)), new(B.Value, Draw(2))], 4096));
        Assert.True(Frame(BodyPartWire.MsgSnapshot, snapshot));
        Assert.Equal(2, h.Table.Count);
        BodyPartSync.ClientTick();
        h.ClientWorldSession = 3;
        BodyPartSync.ClientTick();
        Assert.Equal(2, h.Table.Count);
        h.ClientWorldSession = 0;   // a loading screen inside the world: the server sends a list only once
        BodyPartSync.ClientTick();
        Assert.Equal(2, h.Table.Count);
        h.ClientWorldSession = 3;

        Assert.True(Frame(BodyPartWire.MsgClear, Assert.Single(BodyPartWire.EncodeClear([B.Value], 4096))));
        Assert.Equal([A.Value], h.Table.Keys);
        // a resync: what the new snapshot hasn't goes
        Assert.True(Frame(BodyPartWire.MsgSnapshot, Assert.Single(BodyPartWire.EncodeSnapshot([new(B.Value, Draw(2))], 4096))));
        Assert.Equal([B.Value], h.Table.Keys);

        h.ClientWorldSession = 8;
        BodyPartSync.ClientTick();
        Assert.Empty(h.Table);

        Assert.True(Frame(BodyPartWire.MsgSet, One(A.Value, Draw(1))));
        BodyPartSync.Disconnected();
        Assert.Empty(h.Table);
    }

    [Fact]
    public void Native_gets_the_set_colours_in_the_games_order()
    {
        var row = BodyPartNative.Row(new PlacedRow(1, 2, 0b101, 0x112233, 0x778899, 0x445566));
        Assert.Equal((1u, 2u, 0b101u), (row.Place, row.Item, row.Flags));
        Assert.Equal((0xFF332211u, 0u, 0xFF665544u), (row.Color0, row.Color1, row.Color2));
        Assert.Equal(VisualsNative.ColorsData.Keen(new Color(0x11, 0x22, 0x33)), row.Color0);
    }

    [Fact]
    public void The_rows_and_the_table_have_the_headers_sizes()
    {
        Assert.Equal((24, 56, 24, 32), (sizeof(VisualsNative.PlacedModelData), sizeof(VisualsNative.PlacedPartDefData),
            sizeof(VisualsNative.PlacedPartData), sizeof(VisualsNative.PlacedStateData)));
        Assert.Equal((160, 184), (sizeof(VisualsNative.TableCreatures), sizeof(VisualsNative.TablePlaced)));
        Assert.Equal((76, 36, 192, 56), (sizeof(VisualsNative.RigidPartData), sizeof(VisualsNative.WingData),
            sizeof(VisualsNative.TableWings), sizeof(PlayerModelRow)));
    }

    [Fact]
    public void The_rows_fields_stand_where_the_header_has_them()   // the same numbers: body_places_stage_test.cpp, of the header
    {
        VisualsNative.PlacedModelData m;
        Assert.Equal([0, 4, 20], new[] { At(&m, &m.Fits), At(&m, &m.Model), At(&m, &m.BoneSet) });
        VisualsNative.PlacedPartDefData d;
        Assert.Equal([0, 4, 8, 12, 16, 20, 24, 28, 32, 40, 44, 48], new[]
        {
            At(&d, &d.Item), At(&d, &d.Place), At(&d, &d.HiddenWith), At(&d, &d.HiddenBy), At(&d, &d.HiddenFor), At(&d, &d.Flags),
            At(&d, &d.Hides), At(&d, &d.AddsFits), At(&d, &d.Models), At(&d, &d.ModelCount), At(&d, &d.RegionCount), At(&d, &d.Regions),
        });
        VisualsNative.PlacedPartData p;
        Assert.Equal([0, 4, 8, 12, 16, 20], new[]
            { At(&p, &p.Place), At(&p, &p.Item), At(&p, &p.Flags), At(&p, &p.Color0), At(&p, &p.Color1), At(&p, &p.Color2) });
        VisualsNative.PlacedStateData s;
        VisualsNative.RigidPartData x;
        Assert.Equal([0, 24, 40, 44, 56, 72], new[]
            { At(&x, &x.Part), At(&x, &x.Model), At(&x, &x.Joint), At(&x, &x.Offset), At(&x, &x.Rotation), At(&x, &x.Scale) });
        Assert.Equal([0, 4, 8, 12, 16], new[]
            { At(&s, &s.Place), At(&s, &s.Item), At(&s, &s.State), At(&s, &s.BoneSet), At(&s, &s.Model) });

        static int At(void* row, void* field) => (int)((byte*)field - (byte*)row);
    }

    [Fact]
    public void Native_refusal_messages_explain_result_3_and_limits_in_plain_words()
    {
        var unavailWithWhy = BodyPartNative.DescribeFailure(VisualsNative.ErrUnavailable, "this game build's instance calls aren't verified", forDefs: true);
        Assert.Contains("visuals.body_places is off", unavailWithWhy);
        Assert.Contains("instance calls aren't verified", unavailWithWhy);
        Assert.Contains("kiln/state/capabilities.json", unavailWithWhy);
        Assert.DoesNotContain("result 3", unavailWithWhy);

        var unavailNoWhy = BodyPartNative.DescribeFailure(VisualsNative.ErrUnavailable, null, forDefs: false);
        Assert.Contains("visuals.body_places is unavailable", unavailNoWhy);
        Assert.Contains("kiln/state/capabilities.json", unavailNoWhy);

        var full = BodyPartNative.DescribeFailure(VisualsNative.ErrBufferTooSmall, null, forDefs: false);
        Assert.Contains("too many characters", full);
        Assert.Contains("1024", full);

        var older = BodyPartNative.DescribeFailure(BodyPartNative.NoTable, null, forDefs: false);
        Assert.Contains("older core", older);

        var h = Joined();
        h.NativeFailure = unavailWithWhy;
        BodyPartSync.Write(A.Value, Draw(1));
        var logged = Assert.Single(h.Lines);
        Assert.Equal(unavailWithWhy, logged);
        Assert.DoesNotContain("older core", logged);
    }
}
