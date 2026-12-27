// SPDX-License-Identifier: MIT
// kiln:bones (0.2.0-dev.33.34): the frames round trip, a bad one changes nothing, a late joiner is in step, and without
// kiln.net nothing is sent.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class BoneSyncTests : IDisposable
{
    private readonly FakeBoneHost _host = new();
    private readonly RecordingSink _own = new(), _player = new();
    private static readonly EntityId P = new(10);

    public BoneSyncTests()
    {
        BoneCatalog.Reset();
        BoneRuntime.Reset(_host);
        (BoneSinks.Own, BoneSinks.Player) = (_own, _player);
    }

    public void Dispose()
    {
        (BoneSinks.Own, BoneSinks.Player) = (null, null);
        BoneCatalog.Reset();
        BoneRuntime.Reset();
        BoneSync.Reset();
    }

    private static readonly BoneWireEntity[] Two =
    [
        new(10, [new BoneWireClip(7, 1500, 0, 0.5f, 1, float.NaN, 0.2f), new BoneWireClip(8, 20, 5, 1, 0, 0.25f, 0)]),
        new(11, [new BoneWireClip(7, 0, 0, 1, 2, float.NaN, 1)]),
    ];

    // kiln.net hands a frame over in whole words
    private static byte[] Padded(byte[] b) => [.. b, .. new byte[(4 - b.Length % 4) % 4]];

    [Fact]
    public void Snapshot_set_and_clear_round_trip()
    {
        foreach (var (frames, snapshot) in new[]
                 {
                     (BoneWire.EncodeSnapshot(Two, BoneWire.MaxMessageBytes), true),
                     (BoneWire.EncodeSet(Two, BoneWire.MaxMessageBytes), false),
                 })
        {
            var frame = Assert.Single(frames);
            Assert.Equal(BoneWire.HeaderBytes + 2 * BoneWire.EntityBytes + 3 * BoneWire.ClipBytes, frame.Length);
            Assert.True(BoneWire.TryDecodeLists(Padded(frame), snapshot, out var reset, out var entities));
            Assert.Equal(snapshot, reset);
            Assert.Equal(Two.Select(e => e.Entity), entities.Select(e => e.Entity));
            Assert.Equal(Two.SelectMany(e => e.Clips), entities.SelectMany(e => e.Clips));
        }
        var clear = Assert.Single(BoneWire.EncodeClear([10, 11], BoneWire.MaxMessageBytes));
        Assert.True(BoneWire.TryDecodeClear(Padded(clear), out var gone));
        Assert.Equal([10u, 11u], gone);
    }

    [Fact]
    public void A_character_is_never_split_over_two_frames()
    {
        var one = BoneWire.HeaderBytes + BoneWire.EntityBytes + 2 * BoneWire.ClipBytes;
        var frames = BoneWire.EncodeSnapshot(Two, one);
        Assert.Equal(2, frames.Count);
        Assert.True(BoneWire.TryDecodeLists(frames[0], true, out var first, out var a));
        Assert.True(BoneWire.TryDecodeLists(frames[1], true, out var second, out var b));
        Assert.True(first);
        Assert.False(second);                       // only the first frame of a snapshot drops what the client held
        Assert.Equal(2, Assert.Single(a).Clips.Count);
        Assert.Single(Assert.Single(b).Clips);
    }

    private byte[] ServerFrame()
    {
        var walk = BoneEntries.Clip("m", "walk");
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        BoneRuntime.ServerTick();
        return _host.Broadcasts.Last(x => x.Message == BoneWire.MsgSet).Body;
    }

    private void Join()
    {
        (_host.IsServer, _host.ServerWorldSession) = (false, 0);
        BoneRuntime.Reset(_host);
        _player.Clip.Clear();
        _host.Raised.Clear();                       // what the server raised is not the joined PC's
    }

    [Fact]
    public void Bad_frames_change_nothing()
    {
        var good = ServerFrame();
        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        var held = Assert.Single(_player.Clip[10]);
        var calls = _player.Calls;

        byte[] Changed(int at, byte value)
        {
            var b = (byte[])good.Clone();
            b[at] = value;
            return b;
        }
        byte[] Number(int at, float value)
        {
            var b = (byte[])good.Clone();
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at), value);
            return b;
        }
        const int clip = BoneWire.HeaderBytes + BoneWire.EntityBytes;
        var bad = new List<byte[]>
        {
            good[..^4], (byte[])[.. good, 0, 0, 0, 0],   // cut off, and more than the padding
            Changed(0, 2),                           // another format
            Changed(BoneWire.HeaderBytes, 0),        // character 0
            Number(clip + 12, float.NaN),            // weight
            Number(clip + 16, -1),                   // speed
            Number(clip + 20, 2),                    // place
            Number(clip + 24, -1),                   // fade
        };
        foreach (var frame in bad) Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgSet, frame));
        Assert.False(BoneRuntime.OnFrame(true, 9, good));
        Assert.False(BoneRuntime.OnFrame(false, BoneWire.MsgSet, good));     // never from a client
        Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgClear, good));

        Assert.Equal(calls, _player.Calls);
        Assert.Equal(held, Assert.Single(_player.Clip[10]));
        Assert.Equal("m:walk", Assert.Single(CharacterBones.Playing(P)).Clip);
    }

    [Fact]
    public void A_host_takes_no_frame()
    {
        var good = ServerFrame();
        var calls = _player.Calls;
        Assert.False(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        Assert.Equal(calls, _player.Calls);
    }

    [Fact]
    public void A_late_joiner_is_in_step()
    {
        var walk = BoneEntries.Clip("m", "walk");
        var wave = BoneEntries.Clip("m", "wave", order: 1);
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        _host.NowMs += 3000;
        Assert.True(BoneRuntime.StartClip(P, wave, new BonePlayOptions { Place = 0.5f }));
        _host.NowMs += 1000;
        Assert.True(BoneRuntime.StopClip(P, wave, 2));
        _host.NowMs += 500;
        var peer = new object();
        BoneRuntime.SendSnapshot(peer);
        var frame = Assert.Single(_host.Sent);
        Assert.Same(peer, frame.Peer);
        Assert.Equal(BoneWire.MsgSnapshot, frame.Message);

        Join();
        _host.NowMs = 900_000;                      // the joined PC's own clock
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSnapshot, frame.Body));
        var rows = _player.Clip[10];
        Assert.Equal(2, rows.Count);
        Assert.Equal((walk.Number, 900_000L - 4500, 0L), (rows[0].Clip, rows[0].StartMs, rows[0].EndMs));
        Assert.Equal((wave.Number, 900_000L - 1500, 900_000L - 500), (rows[1].Clip, rows[1].StartMs, rows[1].EndMs));
        Assert.Equal((0.5f, 2f), (rows[1].Place, rows[1].FadeOut));
        Assert.Equal("m:walk", Assert.Single(CharacterBones.Playing(P)).Clip);   // an ending clip isn't listed

        // the same list again a moment later, a little off by the trip: the clip doesn't jump
        _host.NowMs += 100;
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, BoneWire.EncodeSet(
            [new BoneWireEntity(10, [new BoneWireClip(walk.Number, 4650, 0, 1, 1, float.NaN, 0.2f)])], BoneWire.MaxMessageBytes)[0]));
        Assert.Equal(900_000L - 4500, Assert.Single(_player.Clip[10]).StartMs);
        BoneRuntime.ClientTick();
        Assert.Equal(["started m:walk"], _host.Events());
    }

    [Fact]
    public void A_clear_and_a_disconnect_empty_the_sinks()
    {
        var good = ServerFrame();
        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgClear, BoneWire.EncodeClear([10], BoneWire.MaxMessageBytes)[0]));
        Assert.Empty(_player.Clip[10]);
        BoneRuntime.ClientTick();
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());

        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        BoneRuntime.Disconnected();
        Assert.Empty(_player.Clip[10]);
        Assert.Empty(CharacterBones.Playing(P));
    }

    [Fact]
    public void A_character_that_missed_one_check_and_stopped_carries_no_miss_to_the_next_one_with_its_id()
    {
        // a character missed one look (not there: the first of two misses), then its clips ended another way: its miss stayed
        // for the next character given the id, which went at its first miss, its clips ended for nothing
        var walk = BoneEntries.Clip("m", "walk");
        _host.Characters.Add(P.Value);
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        _host.NowMs += 2000;
        BoneRuntime.ServerTick();
        _host.Characters.Remove(P.Value);   // one miss
        _host.NowMs += 2000;
        BoneRuntime.ServerTick();
        Assert.True(BoneRuntime.StopClip(P, walk, 0));
        _host.NowMs += 2000;
        BoneRuntime.ServerTick();            // its list went: no more looks at it
        Assert.Equal(0, BoneRuntime.MissCount);
    }

    [Fact]
    public void Lines_said_once_per_character_do_not_pile_up_for_the_life_of_the_game()
    {
        for (var i = 0; i < 3 * BoneRuntime.ToldLimit; i++) BoneRuntime.Once($"own:refused:{i}", LogLevel.Info, "x");
        Assert.True(BoneRuntime.ToldCount <= BoneRuntime.ToldLimit, $"{BoneRuntime.ToldCount} kept");
    }

    [Fact]
    public void A_dedicated_server_sends_lists_and_draws_nothing()
    {
        _host.IsClient = false;
        ServerFrame();
        Assert.Equal(0, _own.Calls + _player.Calls);
    }

    [Fact]
    public void With_nobody_using_it_nothing_is_sent_and_no_sink_hears_anything()
    {
        for (var i = 0; i < 3; i++, _host.NowMs += 2000)
        {
            BoneRuntime.ServerTick();
            BoneRuntime.ClientTick();
        }
        BoneRuntime.SendSnapshot(new object());                  // a Kiln client joins
        Assert.Empty(_host.Broadcasts);
        Assert.Empty(_host.Sent);
        Assert.Equal(0, _own.Calls + _player.Calls);

        // and after the last user is gone it is quiet again
        ServerFrame();
        BoneCatalog.Forget("m");
        BoneRuntime.ServerTick();
        Assert.Empty(_player.ClipFiles);
        var (calls, frames) = (_player.Calls, _host.Broadcasts.Count);
        BoneRuntime.ServerTick();
        BoneRuntime.ClientTick();
        BoneRuntime.SendSnapshot(new object());
        Assert.Equal((calls, frames, 0), (_player.Calls, _host.Broadcasts.Count, _host.Sent.Count));
    }

    [Fact]
    public void However_often_a_step_changes_the_lists_each_goes_out_once()
    {
        var open = BoneEntries.Clip("m", "open");
        var walk = BoneEntries.Clip("m", "walk");
        for (var i = 0; i <= 10; i++) Assert.True(BoneRuntime.Hold(P, open, i / 10f));
        Assert.True(BoneRuntime.StartClip(new EntityId(11), walk, null));
        Assert.Empty(_host.Broadcasts);
        Assert.Equal(1f, Assert.Single(_player.Clip[10]).Place);         // this PC draws it at once
        BoneRuntime.ServerTick();
        var (message, body) = Assert.Single(_host.Broadcasts);           // both characters in one frame
        Assert.Equal(BoneWire.MsgSet, message);
        Assert.True(BoneWire.TryDecodeLists(body, false, out _, out var lists));
        Assert.Equal([(10u, open.Number, 1f), (11u, walk.Number, float.NaN)],
            lists.Select(e => (e.Entity, Assert.Single(e.Clips).Clip, e.Clips[0].Place)));
        for (var i = 0; i < 50; i++, _host.NowMs += 40) BoneRuntime.ServerTick();
        Assert.Single(_host.Broadcasts);                                 // a clip in motion sends nothing
    }

    [Fact]
    public void A_joined_clients_mod_that_makes_its_blocks_again_gets_the_servers_clips_back()
    {
        var good = ServerFrame();
        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, good));
        var row = Assert.Single(_player.Clip[10]);
        BoneRuntime.ClientTick();
        BoneCatalog.Forget("m");                    // kiln reload on this PC only: the server says nothing new
        BoneRuntime.ClientTick();
        Assert.Empty(_player.Clip[10]);
        Assert.Empty(CharacterBones.Playing(P));
        BoneEntries.Clip("m", "walk");
        BoneRuntime.ClientTick();
        Assert.Equal(row, Assert.Single(_player.Clip[10]));
        Assert.Equal("m:walk", Assert.Single(CharacterBones.Playing(P)).Clip);
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgClear, BoneWire.EncodeClear([10], BoneWire.MaxMessageBytes)[0]));
        BoneRuntime.ClientTick();
        Assert.Equal(["started m:walk", "ended m:walk", "started m:walk", "ended m:walk"], _host.Events());
    }

    [Fact]
    public void A_new_speed_goes_on_from_the_same_place_on_a_joined_client()
    {
        var walk = BoneEntries.Clip("m", "walk", seconds: 10);
        Assert.True(BoneRuntime.StartClip(P, walk, null));
        BoneRuntime.ServerTick();
        var first = _host.Broadcasts[^1].Body;
        _host.NowMs += 2000;
        Assert.True(BoneRuntime.StartClip(P, walk, new BonePlayOptions { Speed = 1.1f }));
        BoneRuntime.ServerTick();
        var second = _host.Broadcasts[^1].Body;

        Join();
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, first));
        _host.NowMs += 2000;
        var before = Assert.Single(_player.Clip[10]);
        Assert.True(BoneRuntime.OnFrame(true, BoneWire.MsgSet, second));
        var after = Assert.Single(_player.Clip[10]);
        Assert.Equal((_host.NowMs - before.StartMs) * before.Speed, (_host.NowMs - after.StartMs) * after.Speed, 2.0);
    }

    [Fact]
    public void Without_kiln_net_the_live_channel_sends_nothing_and_throws_nothing()
    {
        BoneRuntime.Reset();                        // the live game: here with no service at all
        BoneSync.EnsureStarted();
        BoneSync.LiveHost.Instance.Broadcast(BoneWire.MsgSet, [1, 0, 0, 0]);
        BoneSync.LiveHost.Instance.Send(new object(), BoneWire.MsgSet, [1, 0, 0, 0]);
    }
}
