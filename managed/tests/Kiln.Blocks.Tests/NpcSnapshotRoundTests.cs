// SPDX-License-Identifier: MIT
// Kiln.Npcs' join snapshot as a confirmed round (0.2.0-dev.33.4, kiln#284's pattern for the server windows' list): a lost
// snapshot is sent again until the game confirms it, with a per-connection record, a backoff and no storm, and a game that
// does not confirm gets exactly what it got before. A game is simulated by feeding what reached it to the client's
// handlers; the host's own state stays where it is (the client's Remote layer is dropped after each feed).
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class NpcDialogTests
{
    private static SpeechPeer NewGame(uint id = 9, object? connection = null) =>
        new(id, P1, Dialog: true, Net: connection ?? new object(), Confirms: true);

    private static void Populate()
    {
        Npcs.Speech(Ramone).Replace("No food, no work.", "My stomach...");
        Npcs.Farewells(Ramone).Replace("Bring bread next time.");
        NpcSpeechEngine.SetTopics(Ramone, "mod", [new NpcTopic("how", "How are you?")]);
        Npcs.Say(Hannah, "Come in, friend!", TimeSpan.FromSeconds(30));
    }

    private static int Rounds(uint peer) => ToPeers.Count(x => x.Peer == peer && x.Msg is SnapshotEndMsg);

    // the messages of the peer's last whole round: its Reset to its End
    private static object[] LastRound(uint peer)
    {
        var all = ToPeers.Where(x => x.Peer == peer).Select(x => x.Msg).ToList();
        var end = all.FindLastIndex(m => m is SnapshotEndMsg);
        var start = all.FindLastIndex(end, m => m is SpeechResetMsg);
        return all.GetRange(start, end - start + 1).ToArray();
    }

    /// <summary>A joined game takes what reached it, in order. Returns the confirm it sent (null: none).</summary>
    private static SnapshotAckMsg? Arrive(IEnumerable<object> messages)
    {
        _host = false;
        Wire.Clear();
        try
        {
            foreach (var m in messages)
                switch (m)
                {
                    case SpeechResetMsg: NpcSpeechEngine.ReceivedReset(); break;
                    case SpeechMsg s: NpcSpeechEngine.Received(s); break;
                    case SayMsg s: NpcSpeechEngine.Received(s); break;
                    case DialogResetMsg: NpcSpeechEngine.ReceivedDialogReset(); break;
                    case LinesMsg s: NpcSpeechEngine.Received(s); break;
                    case TopicsMsg s: NpcSpeechEngine.Received(s); break;
                    case NextMsg s: NpcSpeechEngine.Received(s); break;
                    case SnapshotEndMsg s: NpcSpeechEngine.Received(s); break;
                }
            return Wire.OfType<SnapshotAckMsg>().SingleOrDefault();
        }
        finally
        {
            _host = true;
            NpcSpeechEngine.Book.DropLayer(SpeechLayer.Remote);
            Wire.Clear();
        }
    }

    private static void Sweep(long ms)
    {
        _now += ms;
        NpcSpeechEngine.ResendSweep();
    }

    [Fact]
    public void A_lost_join_snapshot_is_sent_again_and_stops_when_the_game_confirms()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);                               // Ready: the first round
        Assert.Equal(1, Rounds(9));
        Assert.Null(Arrive([]));                                          // lost on the way: the game says nothing

        Sweep(1_999);
        Assert.Equal(1, Rounds(9));                                       // not before 2 s
        Sweep(1);
        Assert.Equal(2, Rounds(9));                                       // again, built from the state of now
        var round = LastRound(9);
        Assert.IsType<SpeechResetMsg>(round[0]);
        Assert.Contains(round, m => m is SpeechMsg { Mode: SpeechMode.Replace });
        Assert.Contains(round, m => m is SayMsg { Text.Length: > 0 });
        Assert.Contains(round, m => m is LinesMsg { Kind: NpcLineKind.Farewell });
        Assert.Contains(round, m => m is TopicsMsg);

        var ack = Arrive(round);                                          // this one arrived whole
        Assert.NotNull(ack);
        Assert.Equal(((SnapshotEndMsg)round[^1]).Seq, ack!.Seq);
        NpcSpeechEngine.Received(ack, game);

        ToPeers.Clear();
        for (var i = 0; i < 1_200; i++) Sweep(1_000);                     // twenty minutes
        Assert.Empty(ToPeers);                                            // confirmed: nothing more, ever
    }

    [Fact]
    public void An_unconfirmed_round_goes_again_after_2_s_doubling_to_every_30_s()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var at = new List<long> { _now };
        for (var rounds = 1; at.Count < 9; )
        {
            Assert.True(_now - at[0] < 600_000, "no round came in ten minutes");   // a broken resend fails, it does not hang
            Sweep(100);
            var now = Rounds(9);
            if (now == rounds) continue;
            Assert.Equal(rounds + 1, now);
            rounds = now;
            at.Add(_now);
        }
        var gaps = at.Zip(at.Skip(1), (a, b) => (b - a) / 1_000.0).ToArray();
        Assert.Equal(new[] { 2.0, 4.0, 8.0, 16.0, 30.0, 30.0, 30.0, 30.0 }, gaps);
    }

    [Fact]
    public void A_round_that_lost_any_one_message_is_not_confirmed()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var round = LastRound(9);
        Assert.True(round.Length >= 8, round.Length.ToString());          // both Resets, the greeting, a Say, a farewell, a page, the End
        Assert.NotNull(Arrive(round));                                    // whole: confirmed
        for (var lost = 0; lost < round.Length; lost++)
            Assert.True(Arrive(round.Where((_, i) => i != lost)) is null, $"message {lost} ({round[lost].GetType().Name}) was lost and the round was confirmed");
    }

    [Fact]
    public void A_round_counts_each_channels_messages_and_leaves_out_the_hosts_picks()
    {
        var speech = Npcs.Speech(Ramone);
        speech.Pick = SpeechPick.By(ctx => 0);
        speech.Replace("first", "second");
        Npcs.Say(Hannah, "Hello!", TimeSpan.FromSeconds(30));
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var round = LastRound(9);
        var end = (SnapshotEndMsg)round[^1];
        Assert.Equal((uint)round.Count(m => m is SpeechResetMsg or SpeechMsg or SayMsg), end.Speech);
        Assert.Equal((uint)round.Count(m => m is DialogResetMsg or LinesMsg or TopicsMsg), end.Dialog);
        NpcSpeechEngine.Tick();                                           // the pick for this player, after the End
        Assert.Contains(ToPeers, x => x.Msg is NextMsg);
        Assert.NotNull(Arrive(round));
    }

    [Fact]
    public void A_round_whose_reset_was_lost_is_not_confirmed_even_when_a_live_change_filled_its_place()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var round = LastRound(9);
        var live = new SpeechMsg(Hannah.Value, SpeechMode.Suppress, []);
        Assert.Null(Arrive(new object[] { live }.Concat(round.Where(m => m is not SpeechResetMsg))));
    }

    [Fact]
    public void A_confirm_counts_only_for_the_latest_round_of_its_own_connection()
    {
        Populate();
        var connection = new object();
        var game = NewGame(connection: connection);
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var first = (SnapshotEndMsg)LastRound(9)[^1];
        Sweep(2_000);
        var second = (SnapshotEndMsg)LastRound(9)[^1];
        Assert.NotEqual(first.Seq, second.Seq);

        NpcSpeechEngine.Received(new SnapshotAckMsg(first.Seq), game);   // an older round's confirm: not this one's
        NpcSpeechEngine.Received(new SnapshotAckMsg(0), game);
        NpcSpeechEngine.Received(new SnapshotAckMsg(second.Seq), game with { Net = new object() });   // another connection of that id
        NpcSpeechEngine.Received(new SnapshotAckMsg(second.Seq), game with { Id = 10 });               // another peer
        ToPeers.Clear();
        Sweep(4_000);
        Assert.Equal(1, Rounds(9));                                       // still unconfirmed: it went again

        NpcSpeechEngine.Received(new SnapshotAckMsg(((SnapshotEndMsg)LastRound(9)[^1]).Seq), game);
        ToPeers.Clear();
        Sweep(120_000);
        Assert.Empty(ToPeers);
    }

    [Fact]
    public void A_state_that_changed_meanwhile_is_in_the_next_round_and_went_out_live_too()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        Assert.Null(Arrive([]));                                          // lost
        Npcs.Speech(Ramone).Replace("A new line.");                       // the state changes: a live message goes out as before
        Assert.Contains(Wire.OfType<LinesMsg>(), m => m.Kind == NpcLineKind.Greeting);
        Sweep(2_000);
        var round = LastRound(9);
        var greeting = round.OfType<LinesMsg>().Single(m => m.Kind == NpcLineKind.Greeting && m.Npc == Ramone.Value);
        Assert.Equal([SpeechText.Json(new UiText("A new line."))], greeting.Lines);   // the round holds the state of its time
        Assert.NotNull(Arrive(round));
    }

    [Fact]
    public void A_message_the_channel_refuses_keeps_the_round_from_ending_and_it_goes_again_at_the_next_check()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        SendToRefuses = (_, m) => m is TopicsMsg;                         // a full queue, on one message of it
        NpcSpeechEngine.JoinSnapshot(game);
        Assert.Equal(0, Rounds(9));                                       // no End: the game cannot confirm half a round
        Assert.Null(Arrive(ToPeers.Select(x => x.Msg)));

        Sweep(1_999);
        Assert.Equal(0, Rounds(9));
        SendToRefuses = null;
        Sweep(1);                                                         // the next check (2 s)
        Assert.Equal(1, Rounds(9));
        Assert.NotNull(Arrive(LastRound(9)));
    }

    [Fact]
    public void A_queue_that_stays_full_is_asked_less_and_less_often_not_every_2_s()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        SendToRefuses = (_, m) => m is TopicsMsg;                         // a full queue that does not clear
        NpcSpeechEngine.JoinSnapshot(game);
        var tries = new List<long>();
        long at = 0;
        var resets = ToPeers.Count(x => x.Msg is DialogResetMsg);
        tries.Add(at);
        while (at < 120_000)
        {
            Sweep(500);
            at += 500;
            var now = ToPeers.Count(x => x.Msg is DialogResetMsg);
            if (now > resets) tries.Add(at);
            resets = now;
        }
        Assert.Equal(0, Rounds(9));                                       // none ended: nothing for the game to confirm
        var gaps = tries.Zip(tries.Skip(1), (a, b) => b - a).ToArray();
        Assert.Equal(new long[] { 2_000, 4_000, 8_000, 16_000, 30_000, 30_000 }, gaps.Take(6).ToArray());
        Assert.True(tries.Count <= 9, $"{tries.Count} tries in 2 minutes");
        SendToRefuses = null;
        Sweep(30_000);
        Assert.Equal(1, Rounds(9));                                       // the queue cleared: the next try ends the round
        Assert.NotNull(Arrive(LastRound(9)));
    }

    [Fact]
    public void A_confirm_that_comes_late_for_a_round_that_was_followed_by_a_failed_one_is_not_taken()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        var first = (SnapshotEndMsg)LastRound(9)[^1];
        SendToRefuses = (_, m) => m is SnapshotEndMsg;                    // the next round's End cannot go
        Sweep(2_000);
        Assert.Equal(1, Rounds(9));
        NpcSpeechEngine.Received(new SnapshotAckMsg(first.Seq), game);    // the game's Reset of the failed round already cleared it
        SendToRefuses = null;
        Sweep(4_000);                                                     // the backoff goes on: 4 s after the failed round
        Assert.Equal(2, Rounds(9));                                       // so a round goes
    }

    [Fact]
    public void Many_games_that_never_confirm_get_a_bounded_number_of_rounds_and_a_flood_of_confirms_sends_nothing()
    {
        Populate();
        var games = Enumerable.Range(0, 30).Select(i => NewGame((uint)(100 + i))).ToArray();
        Peers.AddRange(games);
        foreach (var g in games) NpcSpeechEngine.JoinSnapshot(g);
        for (var i = 0; i < 600; i++) Sweep(1_000);                       // ten minutes, none confirms
        // 0, 2, 6, 14, 30, 60 s, then every 30 s: 6 + 18 rounds each
        foreach (var g in games) Assert.InRange(Rounds(g.Id), 23, 25);
        var sent = ToPeers.Count;
        for (var i = 0; i < 100_000; i++) NpcSpeechEngine.Received(new SnapshotAckMsg((uint)i), games[i % games.Length]);
        Assert.Equal(sent, ToPeers.Count);                                // a confirm sends nothing
    }

    [Fact]
    public void A_game_that_does_not_confirm_gets_what_it_got_before_and_no_rounds()
    {
        Populate();
        Peers.Add(new SpeechPeer(11, P1, Dialog: false, Net: new object()));          // 31.16-31.21: kiln:npcspeech only
        Peers.Add(new SpeechPeer(12, P2, Dialog: true, Net: new object()));           // dev.32-33.3: both channels, no confirm
        foreach (var p in Peers.ToArray()) NpcSpeechEngine.JoinSnapshot(p);
        var old = ToPeers.Where(x => x.Peer == 11).Select(x => x.Msg).ToArray();
        Assert.IsType<SpeechResetMsg>(old[0]);
        Assert.DoesNotContain(old, m => m is DialogResetMsg or LinesMsg or TopicsMsg or SnapshotEndMsg);
        var beta = ToPeers.Where(x => x.Peer == 12).Select(x => x.Msg).ToArray();
        Assert.Single(beta.OfType<SpeechResetMsg>());
        Assert.Single(beta.OfType<DialogResetMsg>());

        ToPeers.Clear();
        Sweep(1_000);                                                     // the one more once they have a player
        Assert.Single(ToPeers.Where(x => x.Peer == 11).Select(x => x.Msg).OfType<SpeechResetMsg>());
        Assert.Single(ToPeers.Where(x => x.Peer == 12).Select(x => x.Msg).OfType<DialogResetMsg>());
        ToPeers.Clear();
        for (var i = 0; i < 1_200; i++) Sweep(1_000);
        Assert.Empty(ToPeers);                                            // and then nothing, however long: no resend to old games
    }

    [Fact]
    public void Games_that_confirm_and_games_that_do_not_share_a_server_without_trouble()
    {
        Populate();
        var confirming = NewGame(9);
        Peers.Add(confirming);
        Peers.Add(new SpeechPeer(12, P2, Dialog: true, Net: new object()));
        foreach (var p in Peers.ToArray()) NpcSpeechEngine.JoinSnapshot(p);
        NpcSpeechEngine.Received(new SnapshotAckMsg(((SnapshotEndMsg)LastRound(9)[^1]).Seq), confirming);
        ToPeers.Clear();
        Sweep(1_000);
        Assert.DoesNotContain(ToPeers, x => x.Peer == 9);                 // confirmed: its round is done
        Assert.Contains(ToPeers, x => x.Peer == 12 && x.Msg is DialogResetMsg);
        ToPeers.Clear();
        for (var i = 0; i < 600; i++) Sweep(1_000);
        Assert.Empty(ToPeers);
    }

    [Fact]
    public void A_game_that_connects_again_under_the_same_id_has_its_own_record()
    {
        Populate();
        var first = NewGame(9, new object());
        Peers.Add(first);
        NpcSpeechEngine.JoinSnapshot(first);
        NpcSpeechEngine.Received(new SnapshotAckMsg(((SnapshotEndMsg)LastRound(9)[^1]).Seq), first);   // confirmed

        Peers.Clear();
        var again = NewGame(9, new object());                             // the same peer id, a new connection
        Peers.Add(again);
        ToPeers.Clear();
        Sweep(100);                                                       // the sweep gets there before any Ready event
        Assert.Equal(1, Rounds(9));
        var seq = ((SnapshotEndMsg)LastRound(9)[^1]).Seq;
        NpcSpeechEngine.Received(new SnapshotAckMsg(seq), first);          // the old connection's confirm: not this one's
        Sweep(2_000);
        Assert.Equal(2, Rounds(9));
        NpcSpeechEngine.Received(new SnapshotAckMsg(((SnapshotEndMsg)LastRound(9)[^1]).Seq), again);
        ToPeers.Clear();
        Sweep(60_000);
        Assert.Empty(ToPeers);

        Peers.Clear();                                                    // gone: forgotten, a new join starts over
        Sweep(1_000);
        Peers.Add(again);
        ToPeers.Clear();
        Sweep(100);
        Assert.Equal(1, Rounds(9));
    }

    [Fact]
    public void A_game_never_confirms_when_it_is_the_host_or_when_no_round_came()
    {
        Populate();
        NpcSpeechEngine.Received(new SnapshotEndMsg(1, 3, 3));            // the host: it does not take a client's messages
        Assert.Empty(Wire.OfType<SnapshotAckMsg>());
        _host = false;
        Wire.Clear();                                                     // a client on an older server: no End ever comes
        NpcSpeechEngine.ReceivedReset();
        NpcSpeechEngine.ReceivedDialogReset();
        Assert.Empty(Wire);
        NpcSpeechEngine.Received(new SnapshotEndMsg(1, 2, 2));            // a count it does not hold
        Assert.Empty(Wire.OfType<SnapshotAckMsg>());
        NpcSpeechEngine.ReceivedReset();
        NpcSpeechEngine.ReceivedDialogReset();
        NpcSpeechEngine.Received(new SnapshotEndMsg(1, 1, 1));            // both channels: only their Resets
        Assert.Equal(1u, Assert.Single(Wire.OfType<SnapshotAckMsg>()).Seq);
        _host = true;
    }

    [Fact]
    public void A_world_that_ends_makes_every_game_take_a_new_round()
    {
        Populate();
        var game = NewGame();
        Peers.Add(game);
        NpcSpeechEngine.JoinSnapshot(game);
        NpcSpeechEngine.Received(new SnapshotAckMsg(((SnapshotEndMsg)LastRound(9)[^1]).Seq), game);
        NpcSpeechEngine.WorldEnded();                                     // the records go with the world
        ToPeers.Clear();
        Sweep(100);
        Assert.Equal(1, Rounds(9));
        var round = LastRound(9);
        Assert.DoesNotContain(round, m => m is SpeechMsg or SayMsg or LinesMsg or TopicsMsg);   // the new world holds nothing
        Assert.NotNull(Arrive(round));
    }

    [Fact]
    public void The_two_new_messages_travel_as_four_and_twelve_bytes_and_the_confirm_flag_reads_from_the_handshake()
    {
        var w = new NetWriter();
        NpcSpeechEngine.EncodeEnd(new SnapshotEndMsg(7, 12, 34), w);
        Assert.Equal(12, w.ToArray().Length);
        var r = new NetReader(w.ToArray());
        Assert.Equal(new SnapshotEndMsg(7, 12, 34), NpcSpeechEngine.DecodeEnd(ref r));
        w = new NetWriter();
        NpcSpeechEngine.EncodeAck(new SnapshotAckMsg(7), w);
        Assert.Equal(4, w.ToArray().Length);
        r = new NetReader(w.ToArray());
        Assert.Equal(new SnapshotAckMsg(7), NpcSpeechEngine.DecodeAck(ref r));
        Assert.Throws<NetFormatException>(() => { var bad = new NetReader(new byte[3]); NpcSpeechEngine.DecodeAck(ref bad); });
        Assert.Equal("kiln.npc.snapshot_ack", NpcSpeechEngine.SnapshotAckProperty);
        Assert.Equal((ushort)8, NpcSpeechEngine.MsgSnapshotEnd);
        Assert.Equal((ushort)9, NpcSpeechEngine.MsgSnapshotAck);
        Assert.Equal("1", NpcSpeechEngine.DialogVersion);                 // the channel's version stays 1
        Assert.Equal("1", NpcSpeechEngine.ChannelVersion);
    }
}
