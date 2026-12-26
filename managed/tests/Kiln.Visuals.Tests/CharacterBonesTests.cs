// SPDX-License-Identifier: MIT
// CharacterBones (0.2.0-dev.33.34) against sinks of the test's own: every set has its get, the events come once, the lists
// reach the sinks whole and in the design's order, two mods on one bone, unknown names.
using System.Numerics;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CharacterBonesTests : IDisposable
{
    private readonly FakeBoneHost _host = new();
    private readonly RecordingSink _own = new(), _player = new();
    private static readonly EntityId P = new(10);
    private string _mod = "m";

    public CharacterBonesTests()
    {
        BoneCatalog.Reset();
        BoneRuntime.Reset(_host);
        (BoneSinks.Own, BoneSinks.Player) = (_own, _player);
        CharacterBones.CallerOverride = () => _mod;
    }

    public void Dispose()
    {
        CharacterBones.CallerOverride = null;
        (BoneSinks.Own, BoneSinks.Player) = (null, null);
        BoneCatalog.Reset();
        BoneRuntime.Reset();
    }

    private BoneSetEntry Frill(bool cooked = true) => BoneEntries.Set("m", "frill", ["frill.1", "frill.2", "tassel.1"], ["tassel.1"], cooked);

    [Fact]
    public void Sets_and_clips_are_listed_and_handed_to_both_sinks()
    {
        var set = Frill();
        BoneEntries.Set("m", "bare", ["x"], cooked: false);
        var clip = BoneEntries.Clip("m", "open", player: false, own: set, seconds: 1.5f, loop: false);
        Assert.Equal(["m:bare", "m:frill"], CharacterBones.Sets.Select(s => s.Name));
        var listed = CharacterBones.Sets[1];
        Assert.Equal(("m", "Set frill", "Set frill"), (listed.Mod, listed.DisplayName, listed.ToString()));
        Assert.Equal(["frill.1", "frill.2", "tassel.1"], listed.Bones);
        var info = Assert.Single(CharacterBones.Clips);
        Assert.Equal(("m:open", "m:frill", 1.5f, false, "Clip open"), (info.Name, info.Set, info.Seconds, info.Loop, info.DisplayName));

        BoneRuntime.ClientTick();
        foreach (var sink in new[] { _own, _player })
        {
            Assert.Equal(new BoneSetFile(set.Number, set.Cooked), Assert.Single(sink.SetFiles));     // only cooked ones
            Assert.Equal(new BoneClipFile(clip.Number, set.Number, clip.Cooked), Assert.Single(sink.ClipFiles));
        }
    }

    [Fact]
    public void Play_has_Playing_and_the_rows_go_to_the_side_the_clip_moves()
    {
        var set = Frill();
        var late = BoneEntries.Clip("m", "both", own: set, order: 5);
        var early = BoneEntries.Clip("m", "walk", order: 1);
        var own = BoneEntries.Clip("m", "open", player: false, own: set, order: 3);
        Assert.True(CharacterBones.Play(P, "m:both", new BonePlayOptions { Weight = 0.5f, Speed = 2, Fade = 1 }));
        Assert.True(CharacterBones.Play(P, "walk"));         // the calling mod's
        Assert.True(CharacterBones.Play(P, "open"));

        Assert.Equal(["m:walk", "m:open", "m:both"], CharacterBones.Playing(P).Select(c => c.Clip));
        var mine = CharacterBones.Playing(P)[2];
        Assert.Equal((0.5f, 2f, (float?)null, 500L, "Clip both"), (mine.Weight, mine.Speed, mine.Place, mine.StartedMs, mine.DisplayName));

        Assert.Equal([early.Number, late.Number], _player.Clip[10].Select(r => r.Clip));
        Assert.Equal([own.Number, late.Number], _own.Clip[10].Select(r => r.Clip));
        Assert.Equal([0, 1], _player.Clip[10].Select(r => r.Order));
        var row = _player.Clip[10][1];
        Assert.Equal((0.5f, 2f, 1f, 1f, 1000L, 0L), (row.Weight, row.Speed, row.FadeIn, row.FadeOut, row.StartMs, row.EndMs));
        Assert.True(float.IsNaN(row.Place));
    }

    [Fact]
    public void Events_come_once_and_a_stopped_clip_leaves_after_its_fade()
    {
        BoneEntries.Clip("m", "walk", fade: 0.5f);
        Assert.True(CharacterBones.Play(P, "m:walk"));
        BoneRuntime.ServerTick();
        var frames = _host.Broadcasts.Count;
        Assert.True(CharacterBones.Play(P, "m:walk"));       // nothing new: no event, no frame
        BoneRuntime.ServerTick();
        Assert.Equal(frames, _host.Broadcasts.Count);
        Assert.True(CharacterBones.Stop(P, "m:walk"));
        Assert.False(CharacterBones.Stop(P, "m:walk"));
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Equal(1000, Assert.Single(_player.Clip[10]).EndMs);

        _host.NowMs += 499;
        BoneRuntime.ServerTick();
        Assert.Single(_player.Clip[10]);
        _host.NowMs += 1;
        BoneRuntime.ServerTick();
        Assert.Empty(_player.Clip[10]);
        Assert.Equal(BoneWire.MsgClear, _host.Broadcasts.Last().Message);
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());
    }

    [Fact]
    public void A_clip_without_a_loop_ends_at_its_end()
    {
        BoneEntries.Clip("m", "wave", seconds: 2, loop: false);
        Assert.True(CharacterBones.Play(P, "wave", new BonePlayOptions { Speed = 2 }));
        _host.NowMs += 999;
        BoneRuntime.ServerTick();
        Assert.Single(CharacterBones.Playing(P));
        _host.NowMs += 1;
        BoneRuntime.ServerTick();
        BoneRuntime.ServerTick();
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Equal(["started m:wave", "ended m:wave"], _host.Events());
    }

    [Fact]
    public void SetPlace_holds_a_clip_and_Play_goes_on_from_there()
    {
        BoneEntries.Clip("m", "open", seconds: 4, loop: false);
        Assert.True(CharacterBones.SetPlace(P, "open", 0.25f));
        Assert.Equal(0.25f, Assert.Single(CharacterBones.Playing(P)).Place);
        _host.NowMs += 60_000;
        BoneRuntime.ServerTick();                            // a held clip doesn't end
        Assert.True(CharacterBones.SetPlace(P, "open", 0.75f));
        Assert.Equal(0.75f, Assert.Single(_player.Clip[10]).Place);
        Assert.True(CharacterBones.Play(P, "open"));
        var row = Assert.Single(_player.Clip[10]);
        Assert.True(float.IsNaN(row.Place));
        Assert.Equal(_host.NowMs - 3000, row.StartMs);
        Assert.Equal(["started m:open"], _host.Events());
    }

    // kbc::fade_of (bone_clip_core.h) while a clip plays, and where it is
    private float Faded(BoneClipRow r) => r.FadeIn > 0 ? Math.Clamp((_host.NowMs - r.StartMs) / 1000f / r.FadeIn, 0, 1) : 1;
    private float At(BoneClipRow r) => float.IsNaN(r.Place) ? (_host.NowMs - r.StartMs) / 1000f * r.Speed : r.Place * 4;

    [Theory]
    [InlineData("let go at the start")]
    [InlineData("let go in the middle")]
    [InlineData("much faster")]
    [InlineData("over again")]
    public void A_clip_that_is_all_there_does_not_fade_in_again(string how)
    {
        BoneEntries.Clip("m", "open", seconds: 4, loop: how == "much faster", fade: 0.5f);
        if (how.StartsWith("let go")) Assert.True(CharacterBones.SetPlace(P, "open", how.EndsWith("start") ? 0 : 0.5f));
        else Assert.True(CharacterBones.Play(P, "open"));
        _host.NowMs += 2000;
        var before = Assert.Single(_player.Clip[10]);
        Assert.Equal(1, Faded(before));
        var at = At(before);
        Assert.True(CharacterBones.Play(P, "open", how == "much faster" ? new BonePlayOptions { Speed = 20 } : null));
        var after = Assert.Single(_player.Clip[10]);
        Assert.Equal(1, Faded(after));
        Assert.Equal(how == "over again" ? 0 : at, At(after), 0.05f);
    }

    [Fact]
    public void A_clip_let_go_while_it_fades_in_goes_on_fading()
    {
        BoneEntries.Clip("m", "open", seconds: 4, fade: 1);
        Assert.True(CharacterBones.SetPlace(P, "open", 0.75f));
        _host.NowMs += 400;
        Assert.True(CharacterBones.Play(P, "open"));
        var row = Assert.Single(_player.Clip[10]);
        Assert.Equal(0.4f, Faded(row), 0.01f);
        Assert.Equal(3, At(row), 0.01f);
    }

    [Fact]
    public void The_next_player_with_the_same_entity_starts_with_nothing()
    {
        BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        BoneRuntime.ServerTick();
        BoneRuntime.Gone(P);                                 // left, and another one is in the slot in the same second
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Empty(_player.Clip[10]);
        BoneRuntime.ServerTick();
        Assert.Equal(BoneWire.MsgClear, _host.Broadcasts.Last().Message);
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());
        BoneRuntime.Gone(P);
        BoneRuntime.ServerTick();
        Assert.Equal(2, _host.Broadcasts.Count);
    }

    [Fact]
    public void The_next_player_with_the_same_entity_has_none_of_the_last_ones_turns()
    {
        // a turn this PC set on a player who left stayed on the id: the next player in the slot had their head turned
        Assert.True(CharacterBones.Set(P, "j17_Head", BoneTurn.Euler(0, 90, 0)));
        Assert.Single(CharacterBones.Of(P, "j17_Head"));
        BoneRuntime.Gone(P);
        Assert.Empty(CharacterBones.Of(P, "j17_Head"));
    }

    [Fact]
    public void Turns_have_Of_and_Clear_and_apply_in_the_order_of_the_mod_ids()
    {
        Frill();
        _mod = "zed";
        Assert.True(CharacterBones.Set(P, "j17", BoneTurn.Euler(0, 90, 0)));
        _mod = "abc";
        var to = BoneTurn.To(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1)) with { Weight = 0.5f };
        Assert.True(CharacterBones.Set(P, "j17_Head", to));
        var bigger = new BoneTurn { Offset = new Vector3(0, 0.1f, 0), Scale = new Vector3(2) };
        Assert.True(CharacterBones.Set(P, "m:frill/frill.2", bigger));

        Assert.Equal([("abc", to), ("zed", BoneTurn.Euler(0, 90, 0))], CharacterBones.Of(P, "j17"));
        Assert.Equal(2, CharacterBones.Of(P, "Head").Count);
        Assert.Equal([("abc", bigger)], CharacterBones.Of(P, "m:frill/frill.2"));

        var head = _player.Turn[10];
        Assert.Equal([(0, (ushort)17, (ushort)(1 | 8), 0.5f), (1, (ushort)17, (ushort)1, 1f)],
            head.Select(r => (r.Order, r.Joint, r.Flags, r.Weight)));
        var own = Assert.Single(_own.Turn[10]);
        Assert.Equal((BoneCatalog.Number("m:frill"), (ushort)103, (ushort)(2 | 4)), (own.Set, own.Joint, own.Flags));
        Assert.Equal((Quaternion.Identity, new Vector3(0, 0.1f, 0), new Vector3(2)), (own.Turn, own.Offset, own.Scale));
        Assert.Single(_host.Logs, l => l.Contains("two mods turn the same bone"));

        Assert.True(CharacterBones.Clear(P, "j17"));
        Assert.False(CharacterBones.Clear(P, "j17"));
        Assert.Equal("zed", Assert.Single(CharacterBones.Of(P, "j17")).Mod);
        CharacterBones.ClearAll(P);
        _mod = "zed";
        CharacterBones.ClearAll(P);
        Assert.Empty(CharacterBones.Of(P, "Body"));
        Assert.Empty(_player.Turn[10]);
        Assert.Empty(_own.Turn[10]);
    }

    [Fact]
    public void A_group_turns_each_of_its_bones()
    {
        Assert.True(CharacterBones.Set(P, "Legs", BoneTurn.Euler(10, 0, 0)));
        Assert.Equal([(ushort)2, 3, 4, 6, 7, 8], _player.Turn[10].Select(r => r.Joint));
        Assert.Equal([("m", BoneTurn.Euler(10, 0, 0))], CharacterBones.Of(P, "Legs"));
    }

    [Fact]
    public void A_swinging_bone_takes_no_turn_and_a_set_that_is_not_cooked_takes_none()
    {
        Frill();
        BoneEntries.Set("m", "bare", ["x"], cooked: false);
        Assert.False(CharacterBones.Set(P, "frill/tassel.1", BoneTurn.Euler(1, 0, 0)));
        Assert.False(CharacterBones.Set(P, "frill/tassel.1", BoneTurn.Euler(2, 0, 0)));
        Assert.False(CharacterBones.Set(P, "bare/x", BoneTurn.Euler(1, 0, 0)));
        Assert.Single(_host.Logs, l => l.Contains("swings by itself"));
        Assert.Single(_host.Logs, l => l.Contains("not cooked"));
        Assert.Equal(0, _own.Turn.Count);
    }

    [Fact]
    public void Unknown_names_and_characters_are_false()
    {
        Frill();
        BoneEntries.Clip("m", "walk");
        Assert.False(CharacterBones.Play(P, "m:nothing"));
        Assert.False(CharacterBones.Play(P, ""));
        Assert.False(CharacterBones.Stop(P, "nothing"));
        Assert.False(CharacterBones.SetPlace(P, "other:walk", 0));
        Assert.False(CharacterBones.Play(new EntityId(99), "walk"));
        Assert.False(CharacterBones.Play(EntityId.None, "walk"));
        foreach (var bone in new[] { "j102", "j17_Chest", "Tail", "m:frill/none", "m:none/frill.1", "" })
        {
            Assert.False(CharacterBones.Set(P, bone, BoneTurn.Euler(1, 0, 0)));
            Assert.False(CharacterBones.Clear(P, bone));
            Assert.Empty(CharacterBones.Of(P, bone));
            Assert.Null(CharacterBones.Drawn(P, bone));
        }
        Assert.Empty(CharacterBones.Playing(new EntityId(99)));
    }

    [Fact]
    public void Bad_numbers_and_the_wrong_side_throw()
    {
        BoneEntries.Clip("m", "walk");
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterBones.Play(P, "walk", new BonePlayOptions { Weight = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterBones.Play(P, "walk", new BonePlayOptions { Speed = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterBones.SetPlace(P, "walk", float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterBones.Stop(P, "walk", -1));
        Assert.Throws<ArgumentException>(() => CharacterBones.Set(P, "j1", new BoneTurn()));
        Assert.Throws<ArgumentException>(() => CharacterBones.Set(P, "j1", new BoneTurn { Rotation = default(Quaternion) }));
        Assert.Throws<ArgumentException>(() => CharacterBones.Set(P, "j1", new BoneTurn { Offset = new Vector3(float.NaN) }));
        // native would refuse the whole list for them, other mods' turns with it
        Assert.Throws<ArgumentException>(() => CharacterBones.Set(P, "j1", new BoneTurn { Offset = new Vector3(0, 1001, 0) }));
        Assert.Throws<ArgumentException>(() => CharacterBones.Set(P, "j1", new BoneTurn { Scale = new Vector3(1, 1, -1001) }));
        _host.IsServer = false;
        Assert.Throws<InvalidOperationException>(() => CharacterBones.Play(P, "walk"));
        Assert.Throws<InvalidOperationException>(() => CharacterBones.Stop(P, "walk"));
        Assert.Throws<InvalidOperationException>(() => CharacterBones.SetPlace(P, "walk", 0));
        (_host.IsServer, _host.IsClient) = (true, false);
        Assert.Throws<InvalidOperationException>(() => CharacterBones.Set(P, "j1", BoneTurn.Euler(1, 0, 0)));
        Assert.Throws<InvalidOperationException>(() => CharacterBones.Clear(P, "j1"));
        Assert.Throws<InvalidOperationException>(() => CharacterBones.ClearAll(P));
        Assert.Empty(CharacterBones.Of(P, "j1"));
        Assert.Null(CharacterBones.Drawn(P, "j1"));
    }

    [Fact]
    public void Drawn_reads_the_sink_of_the_bones_own_side()
    {
        Frill();
        var row = new BoneDrawnRow(new WorldPosition(1, 2, 3), Quaternion.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One);
        Assert.Null(CharacterBones.Drawn(P, "j17"));
        _player.Bone = row;
        Assert.Equal(row.Position, CharacterBones.Drawn(P, "j17")!.Value.Position);
        Assert.Null(CharacterBones.Drawn(P, "m:frill/frill.1"));       // the own bones are the other sink's
        _own.Bone = row;
        Assert.Equal(Vector3.UnitY, CharacterBones.Drawn(P, "m:frill/frill.1")!.Value.LocalPosition);
        Assert.Null(CharacterBones.Drawn(P, "Legs"));                  // one bone at a time
    }

    [Fact]
    public void Two_mods_with_one_clip_name_and_one_set_name_keep_apart()
    {
        Frill();                                              // m:frill
        BoneEntries.Set("n", "frill", ["frill.1"]);
        BoneEntries.Clip("m", "walk");
        BoneEntries.Clip("n", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));          // the short name is the calling mod's
        Assert.Equal(["m:walk"], CharacterBones.Playing(P).Select(c => c.Clip));
        Assert.True(CharacterBones.Play(P, "n:walk"));
        Assert.True(CharacterBones.Set(P, "frill/frill.1", BoneTurn.Euler(1, 0, 0)));
        Assert.Empty(CharacterBones.Of(P, "n:frill/frill.1"));
        Assert.Equal(2, _player.Clip[10].Select(r => r.Clip).Distinct().Count());

        BoneCatalog.Forget("n");
        Assert.Equal(["m:walk"], CharacterBones.Playing(P).Select(c => c.Clip));
        Assert.Single(CharacterBones.Of(P, "m:frill/frill.1"));
        Assert.Equal(["m:frill"], CharacterBones.Sets.Select(s => s.Name));
    }

    [Fact]
    public void A_mod_that_goes_takes_its_turns_and_its_clips()
    {
        Frill();
        BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        _mod = "other";
        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(1, 0, 0)));
        _mod = "m";
        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(2, 0, 0)));
        BoneRuntime.OnModUnloaded("other");
        Assert.Equal("m", Assert.Single(CharacterBones.Of(P, "j1")).Mod);
        Assert.True(CharacterBones.Set(P, "frill/frill.1", BoneTurn.Euler(3, 0, 0)));

        BoneCatalog.Forget("m");
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Empty(CharacterBones.Clips);
        Assert.Empty(CharacterBones.Sets);
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());
        Assert.Empty(_player.Clip[10]);
        Assert.Empty(_own.Turn[10]);                       // its set is gone, its turns on the player's bones stay
        Assert.Single(_player.Turn[10]);
        Assert.Empty(_player.ClipFiles);
    }

    [Fact]
    public void A_respawn_with_a_new_id_clears_only_the_old_characters_turns()
    {
        var client = new VisualsRuntimeTests.MockVisualsHost { IsClient = true, LocalPlayer = P };
        VisualsRuntime.Reset(client);
        BoneRuntime.Reset(_host);
        try
        {
            Frill();
            var other = new EntityId(11);
            Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(1, 0, 0)));
            Assert.True(CharacterBones.Set(P, "frill/frill.1", BoneTurn.Euler(1, 0, 0)));
            Assert.True(CharacterBones.Set(other, "j1", BoneTurn.Euler(2, 0, 0)));
            VisualsRuntime.ClientPump();
            client.LocalPlayer = new EntityId(12);
            VisualsRuntime.ClientPump();
            Assert.Empty(CharacterBones.Of(P, "j1"));
            Assert.Empty(_player.Turn[P.Value]);
            Assert.Empty(_own.Turn[P.Value]);
            Assert.Single(_player.Turn[other.Value]);
        }
        finally { VisualsRuntime.Reset(); }
    }

    [Fact]
    public void A_reused_creature_id_loses_every_mods_turns_without_stopping_clips()
    {
        BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(1, 0, 0)));
        _mod = "n";
        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(2, 0, 0)));
        VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Ok, 11));
        VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Unreadable, 0));
        Assert.Equal(2, _player.Turn[P.Value].Count);
        VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Ok, 12));
        Assert.Empty(CharacterBones.Of(P, "j1"));
        Assert.Empty(_player.Turn[P.Value]);
        Assert.Single(_player.Clip[P.Value]);

        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(3, 0, 0)));
        VisualsRuntime.MarkVisualBoundary(1, P.Value);
        VisualsRuntime.PumpLocalVisuals();
        Assert.Empty(_player.Turn[P.Value]);
        Assert.Single(_player.Clip[P.Value]);
    }

    [Fact]
    public void A_new_world_takes_every_list()
    {
        BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        Assert.True(CharacterBones.Set(P, "j1", BoneTurn.Euler(1, 0, 0)));
        BoneRuntime.ServerTick();
        BoneRuntime.ClientTick();
        var epoch = BoneRuntime.Epoch;
        (_host.ServerWorldSession, _host.ClientWorldSession) = (2, 2);
        BoneRuntime.ServerTick();
        BoneRuntime.ClientTick();
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Empty(CharacterBones.Of(P, "j1"));
        Assert.Empty(_player.Clip[10]);
        Assert.Empty(_player.Turn[10]);
        Assert.NotEqual(epoch, BoneRuntime.Epoch);
    }

    [Fact]
    public void A_character_that_is_gone_loses_its_list()
    {
        BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        _host.Characters.Remove(10);
        _host.NowMs += 1000;
        BoneRuntime.ServerTick();
        Assert.Single(CharacterBones.Playing(P));          // seen gone once: still there
        _host.NowMs += 1000;
        BoneRuntime.ServerTick();
        Assert.Empty(CharacterBones.Playing(P));
        Assert.Empty(_player.Clip[10]);
        Assert.Equal(["started m:walk", "ended m:walk"], _host.Events());
    }

    [Fact]
    public void A_sink_that_appears_later_is_told_everything()
    {
        BoneSinks.Player = null;
        var walk = BoneEntries.Clip("m", "walk");
        Assert.True(CharacterBones.Play(P, "walk"));
        Assert.Single(_host.Logs, l => l.Contains("no bone layer"));
        var later = new RecordingSink();
        BoneSinks.Player = later;
        BoneRuntime.ClientTick();
        Assert.Equal(walk.Number, Assert.Single(later.ClipFiles).Clip);
        Assert.Equal(walk.Number, Assert.Single(later.Clip[10]).Clip);
    }

    [Fact]
    public void The_events_name_the_character()
    {
        BoneEntries.Clip("m", "walk");
        CharacterBones.Play(P, "walk");
        var started = Assert.IsType<BoneClipStartedEvent>(Assert.Single(_host.Raised));
        Assert.Equal((P, "m:walk", "Clip walk"), (started.Character, started.Clip, started.DisplayName));
        Assert.True(started.Involves(P));
        Assert.False(started.Involves(new EntityId(11)));
    }
}
