// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class GameMusicTests : FakeTableTest
{
    [Fact]
    public void Client_holds_end_on_fault_unload_or_world_exit()
    {
        using var audio = new FakeAudio();
        using var a = Audio.HoldGameMusic(.4f, reason: "fight", throughMenu: true);
        using var b = Audio.HoldGameMusic(timeout: TimeSpan.FromSeconds(30));
        Assert.Equal(0, Audio.GameMusic.Volume);
        Assert.Equal(2, Audio.GameMusic.Holders.Count);
        audio.LeaveWorld();
        var holder = Assert.Single(Audio.GameMusic.Holders);
        Assert.Equal("writer", holder.ModId);
        Assert.Equal("fight", holder.Reason);
        Assert.Equal(.4f, Audio.GameMusic.Volume);
        Mod.NotifyCallbackFault();
        Assert.False(Audio.GameMusic.Held);
        using var c = Audio.HoldGameMusic();
        Assert.True(Audio.GameMusic.Held);
        Mod.Retire();
        Assert.Equal(1, Audio.GameMusic.Volume);
    }

    [Fact]
    public void Group_handles_follow_input_order_and_report_a_refused_voice()
    {
        using var audio = new FakeAudio();
        SoundId a = new(Guid.NewGuid()), b = new(Guid.NewGuid()), c = new(Guid.NewGuid());
        SoundLayer[] layers = [new(a, .4f, SoundScene.Music), new(b, At: new WorldPosition(1, 2, 3)), new(c, Entity: new EntityId(3))];
        using var group = Audio.PlayGroup(layers);
        Assert.Equal(new[] { a, b, c }, audio.LastGroup);
        Assert.Equal(TimeSpan.FromSeconds(2), audio.LastWait);
        Assert.Null(group.Failure);
        Assert.Equal(SoundScene.Music, Sound.Info(group.Layers[0])!.Scene);
        Sound.SetVolume(group.Layers[1], .25f);
        Assert.Equal(.25f, Sound.VolumeOf(group.Layers[1]));
        Assert.Equal(.4f, Sound.VolumeOf(group.Layers[0]));
        group.Stop();
        Assert.All(group.Layers, h => Assert.Equal(SoundState.Stopped, Sound.State(h)));
        audio.Refused = b;
        using var rejected = Audio.PlayGroup(layers, TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, audio.LastWait);
        Assert.Equal(rejected.Layers[1], rejected.Failure!.Handle);
        Assert.Equal(SoundEndReason.Refused, rejected.Failure.Reason);
        Assert.All(rejected.Layers, h => Assert.False(Sound.IsPlaying(h)));
        audio.Missing = c;
        using var missing = Audio.Preload(c);
        using var loaded = Audio.Preload(a);
        Assert.Equal(SoundLoadState.Missing, missing.State);
        Assert.Equal(SoundLoadState.Loaded, loaded.State);
        loaded.Dispose();
        Assert.Equal(SoundLoadState.Missing, loaded.State);
    }

    [Fact]
    public void A_group_layer_is_treated_as_the_same_cue_played_alone()
    {
        using var audio = new FakeAudio();
        Guid tune = Guid.NewGuid(), sting = Guid.NewGuid();
        var dir = Directory.CreateTempSubdirectory("kiln-group-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "assets", "cooked"));
        File.WriteAllText(Path.Combine(dir, "assets", "cooked", "audio.json"), $$"""
            {"format": 1, "cues": {
               "tune": {"guid": "{{tune}}", "playScene": "Music", "loop": true, "durationMs": 9000},
               "sting": {"guid": "{{sting}}", "playScene": "Game", "loop": false, "durationMs": 600000} } }
            """);
        try
        {
            CookIndex.For("group", dir);
            using var group = Audio.PlayGroup([new(new(tune)), new(new(sting)), new(new(sting), At: new WorldPosition(1, 2, 3)),
                new(new(tune), Scene: SoundScene.Ui)]);
            // the scene the cook wrote, a place for Game, and the caller's word over both
            Assert.Equal([SoundScene.Music, SoundScene.Ui, SoundScene.Game, SoundScene.Ui],
                group.Layers.Select(h => Sound.Info(h)!.Scene));
            // the game can keep a streamed take's instance until the world ends, so Kiln ends a one-shot at its length
            var watched = (System.Collections.IDictionary)typeof(Lengths).GetField("Live",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            lock (watched)
                Assert.Equal([false, true, true, false], group.Layers.Select(h => watched.Contains(h.Value)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_group_reads_as_one_sound_and_fades_out_as_one()
    {
        using var audio = new FakeAudio();
        SoundId a = new(Guid.NewGuid()), b = new(Guid.NewGuid());
        var group = Audio.PlayGroup([new(a), new(b)]);
        Assert.Equal(SoundState.Playing, group.State);
        Sound.Stop(group.Layers[0]);
        Assert.Equal(SoundState.Playing, group.State);  // the other one still plays
        group.Stop(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), audio.LastStopFade);
        Assert.Equal(SoundState.Stopped, group.State);
        audio.Refused = b;
        Assert.Equal(SoundState.Failed, Audio.PlayGroup([new(a), new(b)]).State);
    }

    // CookedLengthTests ends handles 11 and 14 unheard, and Kiln remembers that for two minutes. A group that got such a
    // number read Failed after its stop, depending on the order of the tests.
    [Fact]
    public void A_fake_does_not_take_over_how_another_tables_sounds_ended()
    {
        var unheard = (Dictionary<uint, long>)typeof(Lengths)
            .GetField("Unheard", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        for (uint id = 1; id <= 5000; id++) unheard[id] = Environment.TickCount64;
        using var audio = new FakeAudio();
        using var group = Audio.PlayGroup([new(new(Guid.NewGuid())), new(new(Guid.NewGuid()))]);
        Assert.True(group.Layers[0].Value <= 5000);
        group.Stop();
        Assert.Equal(SoundState.Stopped, group.State);
    }

    [Fact]
    public void A_mod_that_has_unloaded_gets_a_group_that_plays_nothing()
    {
        using var audio = new FakeAudio();
        Mod.Retire();
        using var group = Audio.PlayGroup([new(new(Guid.NewGuid())), new(new(Guid.NewGuid()))]);
        Assert.Equal([SoundHandle.None, SoundHandle.None], group.Layers);
        Assert.Equal(SoundState.None, group.State);
        Assert.Null(group.Failure);
        Assert.Empty(audio.LastGroup);
    }

    [Fact]
    public void Relay_codec_and_duplicate_delivery_do_not_leave_a_hold()
    {
        using var audio = new FakeAudio();
        var msg = new AudioRelay.MusicMsg(77, .1f, 2000, 3000, 0, "theme", "boss");
        var writer = new NetWriter();
        AudioRelay.EncodeMusic(msg, writer);
        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(msg, AudioRelay.DecodeMusic(ref reader));
        AudioRelay.ReceiveMusic(msg);
        AudioRelay.ReceiveMusic(msg);
        Assert.Equal("server/theme", Assert.Single(Audio.GameMusic.Holders).ModId);
        Assert.Equal(.1f, Audio.GameMusic.Volume);
        AudioRelay.ReceiveMusic(msg with { Timeout = -1 });
        Assert.False(Audio.GameMusic.Held);
    }

    [Fact]
    public void Off_tick_retirement_sends_one_release_for_the_player_on_the_next_tick()
    {
        var channel = AudioRelay.Register(new NetChannel(AudioRelay.ChannelName, AudioRelay.ChannelVersion, false, null, 65536));
        Swap(typeof(AudioRelay), "_channel", channel);
        Backend.TickThread = true;
        AudioRelay.Flush();
        var hold = Audio.HoldGameMusicFor(new EntityId(7), .25f, reason: "fight");
        Backend.TickThread = false;
        Mod.Retire();
        hold.Dispose();
        Assert.Equal(1, AudioRelay.Queued);
        Backend.TickThread = true;
        AudioRelay.Flush();
        Assert.Equal(0, AudioRelay.Queued);
    }

    [Fact]
    public unsafe void A_33_client_or_server_without_the_slots_gets_a_clear_answer()
    {
        var old = new AudioNative.Table { Header = new() { Size = 160, Version = 1 } };
        AudioNative.SetForTests(&old);
        try
        {
            Assert.Throws<KilnUnavailableException>(() => Audio.GameMusic);
            Assert.Throws<KilnUnavailableException>(() => Audio.HoldGameMusic());
            Assert.Throws<KilnUnavailableException>(() => Audio.Preload(new SoundId(Guid.NewGuid())));
            Assert.Throws<KilnUnavailableException>(() => Audio.PlayGroup([new(new SoundId(Guid.NewGuid()))]));
        }
        finally { AudioNative.SetForTests(null); }
    }
}
