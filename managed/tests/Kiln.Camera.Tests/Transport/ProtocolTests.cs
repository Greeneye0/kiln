// SPDX-License-Identifier: MIT
// The camera protocol's state machines (chapter 03 §4.6) on a fake clock and a lossy fake link: the binding and its
// token, the serial rules, End's checks, the ACK deadline and retries, the heartbeat and the authority timeout, the rate
// limit, the negotiation window, the frame deadline, the caches, the client's own expiry.
using Kiln.CameraTransport;
using Xunit;

namespace Kiln.CameraTests.Transport;

public sealed class ProtocolTests
{
    private static Rig Bound(Action<Rig>? setup = null)
    {
        var rig = new Rig();
        setup?.Invoke(rig);
        rig.Bind();
        Assert.Equal(ServerBindingState.Bound, rig.Server.State);
        Assert.Equal(ClientBindingState.Bound, rig.Client.State);
        return rig;
    }

    private static TransportResult Last(Rig rig) => Assert.Single(rig.Results.TakeLast(1));

    [Fact]
    public void Hello_and_Welcome_bind_both_ends_on_one_tuple_and_a_repeated_Hello_gets_the_same_token()
    {
        var rig = new Rig();
        var welcomes = 0;
        rig.DropToClient = (id, _) => id == CameraMessage.Welcome && ++welcomes == 1;  // the first Welcome is lost
        rig.Server.PeerReady();
        rig.Client.Start();
        rig.Pump();
        Assert.Equal(ClientBindingState.Hello, rig.Client.State);
        var token = rig.Server.Binding.Token;
        rig.Advance(1000);  // the client says Hello again after a second
        Assert.Equal(2, rig.Count(CameraMessage.Hello, toClient: false));
        Assert.Equal(token, rig.Server.Binding.Token);  // idempotent: the same Welcome, not a new binding
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        Assert.Equal((0x5E4Eul, 9u, 0xC11E47ul, 3u, 42u, 77ul),
            (rig.Client.Binding.ServerNonce, rig.Client.Binding.ServerEpoch, rig.Client.Binding.ClientNonce, rig.Client.Binding.ClientEpoch,
             rig.Client.Binding.Player, rig.Client.Binding.Incarnation));
        Assert.Equal(CameraWireAbi.RemoteParts, rig.Server.ClientCaps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Hello_for_another_player_cannot_bind_or_replace_this_connection(bool bound)
    {
        var rig = new Rig();
        if (bound) rig.Bind();
        else rig.Server.PeerReady();
        var before = rig.Server.Binding;
        rig.Server.Receive(CameraMessage.Hello, CameraWire.Hello(new HelloMessage(CameraWireAbi.Protocol, 0xBAD, 3, 43,
            CameraWireAbi.RemoteParts, CameraWireAbi.MaxKeys, CameraWireAbi.MaxBody)));
        Assert.Equal(before, rig.Server.Binding);
        Assert.Equal(bound ? ServerBindingState.Bound : ServerBindingState.Waiting, rig.Server.State);
        Assert.Empty(rig.Ended);
        if (!bound) rig.Bind();  // the invalid hello did not poison a later valid one
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Welcome_for_another_player_cannot_bind_or_clear_the_local_lease(bool bound)
    {
        var rig = new Rig();
        rig.Bind();
        if (bound)
        {
            rig.Submit(TransportOp.Apply, lease: 1000);
            rig.Tick();
        }
        else
        {
            rig.Client = rig.NewClient(0xC11E47, 3);
            rig.Client.Start();
        }
        Assert.True(CameraWire.TryWelcome(rig.SentToClient.Last(m => m.Id == CameraMessage.Welcome).Body, out var welcome));
        var before = rig.Client.Binding;
        rig.Client.Receive(CameraMessage.Welcome, CameraWire.Welcome(welcome with { Player = 43, Token = welcome.Token + 1 }));
        Assert.Equal(before, rig.Client.Binding);
        Assert.Equal(bound ? ClientBindingState.Bound : ClientBindingState.Hello, rig.Client.State);
        Assert.Equal(bound ? 1000ul : 0ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
        if (!bound) rig.Client.Receive(CameraMessage.Welcome, CameraWire.Welcome(welcome));
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
    }

    [Fact]
    public void Over_the_game_transport_s_zero_padding_a_joined_client_binds_applies_and_its_end_reaches_the_server()
    {
        // kiln.net pads every game-transport frame to whole 4-byte words: Welcome (58 bytes), an Apply of a lens (110), the
        // Acks and Ended (95) arrive up to 3 bytes longer. Before 0.2.0-dev.31.12 the client refused every Welcome.
        var rig = new Rig { PadLikeGameTransport = true };
        rig.Bind();
        Assert.Equal(ServerBindingState.Bound, rig.Server.State);
        Assert.Equal(ClientBindingState.Bound, rig.Client.State);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        Assert.Contains(rig.SentToClient, m => m.Id == CameraMessage.Welcome && m.Body.Length % 4 != 0);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 2000));
        rig.Tick();
        var r = Last(rig);
        Assert.True(r.Ok);
        Assert.Equal((CameraWireAbi.CommitClientFrame, 1000ul), (r.Scope, r.Lease));
        Assert.Contains(rig.SentToServer, m => m.Id == CameraMessage.Ack && m.Body.Length % 4 != 0);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        rig.Advance(2100, 100);   // the client's own expiry: its Ended (95 bytes, 96 on the wire) reaches the server
        Assert.Equal(0ul, rig.Client.ActiveLease);
        Assert.Contains(rig.Ended, e => e.Lease == 1000 && e.EndReason == CameraEndReasons.Expired);
    }

    [Fact]
    public void A_request_round_trips_to_a_client_frame()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Path());
        Assert.Empty(rig.Results);  // never inline in Submit
        rig.Tick();
        var r = Last(rig);
        Assert.True(r.Ok);
        Assert.Equal((CameraWireAbi.CommitClientFrame, 1000ul, 1ul), (r.Scope, r.Lease, r.Revision));
        var started = Assert.Single(rig.Endpoint.Started);
        Assert.True(Requests.Path().SameAs(started.Request));
        Assert.Equal(1000ul, rig.Client.ActiveLease);
    }

    // 0.2.0-dev.33.28: an older Kiln's client refuses a whole request with a collision it does not know. The server leaves that
    // part out for it, in an Apply and in an Update, and the follow camera works there as before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_profile_that_comes_closer_reaches_an_older_client_without_that_part(bool older)
    {
        var rig = new Rig(clientCaps: older ? CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalCloser : CameraWireAbi.RemoteParts);
        rig.Bind();
        var want = older ? Requests.Profile() : Requests.Closer();
        Assert.Equal(!older, (rig.Server.ClientCaps & CameraWireAbi.CapLocalCloser) != 0);   // what Camera.GetCapabilities(Remote, player) tells the mod
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Closer());
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.True(want.SameAs(Assert.Single(rig.Endpoint.Started).Request));
        rig.Advance(1000);
        rig.Submit(TransportOp.UpdateRestart, lease: 1000, revision: 2, request: Requests.Closer() with { Distance = 20 });
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.True((want with { Distance = 20 }).SameAs(rig.Endpoint.Started[^1].Request));
    }

    // The same for a profile that goes by its target's movement; each part by itself.
    [Theory]
    [InlineData(CameraWireAbi.CapLocalMotion)]
    [InlineData(CameraWireAbi.CapLocalCloser)]
    [InlineData(CameraWireAbi.CapLocalMotion | CameraWireAbi.CapLocalCloser)]
    [InlineData(CameraWireAbi.CapLocalTilt)]
    [InlineData(CameraWireAbi.CapLocalTilt | CameraWireAbi.CapLocalMotion)]
    [InlineData(CameraWireAbi.CapLocalTilt | CameraWireAbi.CapLocalMotion | CameraWireAbi.CapLocalCloser | CameraWireAbi.CapLocalKick)]   // 0.2.0-dev.33.27
    [InlineData(0ul)]
    public void A_profile_that_goes_by_speed_reaches_an_older_client_without_that_part(ulong missing)
    {
        var rig = new Rig(clientCaps: CameraWireAbi.RemoteParts & ~missing);
        rig.Bind();
        var closer = Requests.Closer();
        var all = Requests.Tilt() with { Collision = closer.Collision, BallMetres = closer.BallMetres, LeastMetres = closer.LeastMetres, CloserInMs = closer.CloserInMs, CloserOutMs = closer.CloserOutMs };
        var want = (missing & CameraWireAbi.CapLocalTilt) != 0 ? Requests.Motion() : Requests.Tilt();
        if ((missing & CameraWireAbi.CapLocalMotion) != 0)
            want = (missing & CameraWireAbi.CapLocalTilt) != 0 ? Requests.Profile()
                : Requests.Profile() with { Parts = Requests.Profile().Parts | CameraWireAbi.PartTilt, TiltPerRate = 0.045f, TiltMost = 5, TiltEaseMs = 350 };
        if ((missing & CameraWireAbi.CapLocalCloser) == 0)
            want = want with { Collision = closer.Collision, BallMetres = closer.BallMetres, LeastMetres = closer.LeastMetres, CloserInMs = closer.CloserInMs, CloserOutMs = closer.CloserOutMs };
        Assert.Equal(CameraWireAbi.RemoteParts & ~missing, rig.Server.ClientCaps);
        rig.Submit(TransportOp.Apply, lease: 1000, request: all);
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.True(want.SameAs(Assert.Single(rig.Endpoint.Started).Request));
    }

    // 0.2.0-dev.33.28: a push. Sent once, never answered, and it touches nothing of the lease.
    [Fact]
    public void A_push_reaches_the_shown_camera_once_and_is_no_request()
    {
        var rig = Bound();
        Assert.Equal(CameraReasons.UnknownLease, rig.Server.Kick(5, 1000, Requests.Beat));   // nothing is shown
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile());
        rig.Tick();
        var before = (rig.Results.Count, rig.SentToServer.Count, rig.Count(CameraMessage.Apply), rig.Count(CameraMessage.Update));
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat));
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat with { X = 1 }));
        rig.Pump();
        Assert.Equal([(1000ul, Requests.Beat), (1000ul, Requests.Beat with { X = 1 })], rig.Endpoint.Kicks);
        Assert.Equal(before, (rig.Results.Count, rig.SentToServer.Count, rig.Count(CameraMessage.Apply), rig.Count(CameraMessage.Update)));   // no answer
        // twice on the way, or late behind a newer one: once
        var bodies = rig.SentToClient.Where(m => m.Id == CameraMessage.Kick).Select(m => m.Body).ToArray();
        foreach (var body in bodies) rig.Client.Receive(CameraMessage.Kick, body);
        Assert.Equal(2, rig.Endpoint.Kicks.Count);
        // another author's, another lease's, one with wrong numbers: said so, nothing sent
        Assert.Equal(CameraReasons.UnknownLease, rig.Server.Kick(6, 1000, Requests.Beat));
        Assert.Equal(CameraReasons.UnknownLease, rig.Server.Kick(5, 1001, Requests.Beat));
        Assert.Equal(CameraReasons.Bounds, rig.Server.Kick(5, 1000, Requests.Beat with { Y = float.NaN }));
        Assert.Equal(2, rig.Count(CameraMessage.Kick));
        // lost: it was only a push
        rig.DropToClient = (id, _) => id == CameraMessage.Kick;
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Advance(2000);
        Assert.Equal((3, 2), (rig.Count(CameraMessage.Kick), rig.Endpoint.Kicks.Count));
        rig.DropToClient = (_, _) => false;
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.Equal(CameraReasons.UnknownLease, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Client.Receive(CameraMessage.Kick, CameraWire.Kick(new KickMessage(rig.Server.Binding, 5, 1000, 99, Requests.Beat)));   // it came behind the end
        Assert.Equal(2, rig.Endpoint.Kicks.Count);
        rig.Server.Close(CameraEndReasons.PlayerLeft);
        Assert.Equal(CameraReasons.PeerUnavailable, rig.Server.Kick(5, 1000, Requests.Beat));
    }

    [Fact]
    public void A_push_goes_with_a_request_that_is_on_its_way()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile());
        rig.Pump();
        Assert.Single(rig.Endpoint.Started);   // the client works on it, no frame has shown it yet
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Pump();
        Assert.Equal((1000ul, Requests.Beat), Assert.Single(rig.Endpoint.Kicks));
        rig.Submit(TransportOp.End, lease: 1000);
        Assert.Equal(CameraReasons.UnknownLease, rig.Server.Kick(5, 1000, Requests.Beat));   // the end is on its way
    }

    [Fact]
    public void An_older_client_is_never_sent_a_push()
    {
        var rig = new Rig(clientCaps: CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalKick);
        rig.Bind();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile());
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.Equal(CameraReasons.ClientCapability, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Pump();
        Assert.Equal(0, rig.Count(CameraMessage.Kick));
        // and a client that never offered it takes none
        rig.Client.Receive(CameraMessage.Kick, CameraWire.Kick(new KickMessage(rig.Server.Binding, 5, 1000, 1, Requests.Beat)));
        Assert.Empty(rig.Endpoint.Kicks);
    }

    [Fact]
    public void Pushes_are_limited_to_10_a_second_with_a_burst_of_16_apart_from_the_requests()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        for (var i = 0; i < 16; i++) Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat));
        Assert.Equal(CameraReasons.RateLimit, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 2);   // a request still goes out
        rig.Tick();
        Assert.True(Last(rig).Ok);
        rig.Now += 100;
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 1000, Requests.Beat));
        Assert.Equal(CameraReasons.RateLimit, rig.Server.Kick(5, 1000, Requests.Beat));
        rig.Pump();
        Assert.Equal(17, rig.Endpoint.Kicks.Count);
    }

    [Fact]
    public void A_new_binding_counts_its_pushes_from_the_start()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        for (var i = 0; i < 5; i++) rig.Server.Kick(5, 1000, Requests.Beat);
        rig.Pump();
        var old = rig.SentToClient.Last(m => m.Id == CameraMessage.Kick).Body;
        rig.Server = rig.NewServer(incarnation: 78);   // the player came back: a new connection's binding, the client's world is the same
        rig.Server.PeerReady();
        rig.Client = rig.NewClient(0xC11E48, 4);
        rig.Client.Start();
        rig.Pump();
        rig.Tick();
        rig.Submit(TransportOp.Apply, lease: 2000);
        rig.Tick();
        rig.Client.Receive(CameraMessage.Kick, old);   // of the binding before: nothing
        Assert.Equal(5, rig.Endpoint.Kicks.Count);
        Assert.Equal(CameraReasons.None, rig.Server.Kick(5, 2000, Requests.Beat));
        rig.Pump();
        Assert.Equal(2000ul, rig.Endpoint.Kicks[^1].Lease);
        Assert.Equal(6, rig.Endpoint.Kicks.Count);
    }

    [Fact]
    public void A_request_larger_than_the_negotiated_body_is_refused_BodyTooLarge_before_sending()
    {
        var rig = new Rig(clientMaxBody: 4000);
        rig.Bind();
        Assert.Equal(4000, rig.Server.EffectiveMaxBody);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Path());
        rig.Tick();
        var r = Last(rig);
        Assert.Equal((false, CameraReasons.BodyTooLarge), (r.Ok, r.Reason));
        Assert.Equal(0, rig.Count(CameraMessage.Apply));
        Assert.False(r.MayHaveApplied);
    }

    [Fact]
    public void An_equal_serial_replays_its_ACK_and_never_applies_again()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        var apply = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        var ack = rig.SentToServer.Last(m => m.Id == CameraMessage.Ack).Body;
        rig.Client.Receive(CameraMessage.Apply, apply);  // the same message again (a retry that crossed the ACK)
        Assert.Single(rig.Endpoint.Started);
        Assert.Equal(ack, rig.SentToServer.Last(m => m.Id == CameraMessage.Ack).Body);
        Assert.Equal(2, rig.SentToServer.Count(m => m.Id == CameraMessage.Ack));
    }

    [Fact]
    public void A_retry_while_the_request_is_pending_waits_for_its_result()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Pump();
        var apply = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        rig.Client.Receive(CameraMessage.Apply, apply);
        Assert.Single(rig.Endpoint.Started);
        Assert.Equal(0, rig.Count(CameraMessage.Ack, toClient: false));
    }

    [Fact]
    public void A_lower_serial_cannot_mutate_also_after_its_ACK_left_the_cache()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        var first = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        rig.Submit(TransportOp.Apply, lease: 2000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        rig.Advance(10_500, 500);  // every cached ACK and tombstone is older than 10 s now
        Assert.Equal(0, rig.Client.AckCount);
        var starts = rig.Endpoint.Started.Count;
        rig.Client.Receive(CameraMessage.Apply, first);  // serial 1 again, uncached: the highest serial still refuses it
        Assert.Equal(starts, rig.Endpoint.Started.Count);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void An_old_End_cannot_end_a_successor()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        rig.Submit(TransportOp.Apply, lease: 2000);
        rig.Tick();
        // an End for the old lease with a fresh serial: it is tombstoned, so AlreadyEnded; the successor stays
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        var r = Last(rig);
        Assert.True(r.Ok && r.AlreadyEnded);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        // an End for a lease the client never had: refused UnknownLease, the successor stays
        rig.Submit(TransportOp.End, lease: 3000);
        rig.Tick();
        Assert.Equal((false, CameraReasons.UnknownLease), (Last(rig).Ok, Last(rig).Reason));
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        // an End with the right lease but another owner token cannot end it either
        rig.Submit(TransportOp.End, lease: 2000, owner: 6);
        rig.Tick();
        Assert.Equal(CameraReasons.UnknownLease, Last(rig).Reason);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void An_ended_lease_is_never_revived_by_an_Apply()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        Assert.Equal((false, CameraReasons.Cancelled), (Last(rig).Ok, Last(rig).Reason));
        Assert.Equal(0ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void Rebinding_needs_a_new_token_and_the_old_token_s_messages_do_nothing()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        var oldToken = rig.Server.Binding.Token;
        var oldApply = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        // the player's incarnation changes: the server ends the old binding and sends a new Welcome with a new token
        rig.Server.Rebind(78);
        rig.Pump();
        Assert.NotEqual(oldToken, rig.Server.Binding.Token);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        Assert.Equal(78ul, rig.Client.Binding.Incarnation);
        Assert.Contains(rig.Ended, e => e.Lease == 1000 && e.EndReason == CameraEndReasons.PeerDisconnected);
        Assert.Contains(rig.Endpoint.Released, e => e.Lease == 1000);  // the client cleared its old remote owners
        Assert.Equal(0ul, rig.Client.HighestSerial);
        var starts = rig.Endpoint.Started.Count;
        rig.Client.Receive(CameraMessage.Apply, oldApply);   // old token: dropped without effect
        Assert.Equal(starts, rig.Endpoint.Started.Count);
        Assert.Equal(0ul, rig.Client.ActiveLease);
        // a new client world (new nonce): a new binding again, not the old Welcome
        var before = rig.Server.Binding.Token;
        rig.Client = rig.NewClient(0xBEEF, 4);
        rig.Client.Start();
        rig.Pump();
        Assert.NotEqual(before, rig.Server.Binding.Token);
        Assert.Equal(0xBEEFul, rig.Server.Binding.ClientNonce);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
    }

    [Fact]
    public void A_packet_of_another_binding_is_dropped_without_effect()
    {
        var rig = Bound();
        var b = rig.Server.Binding;
        foreach (var wrong in new[] { b with { Token = b.Token + 1 }, b with { ServerEpoch = 10 }, b with { ClientEpoch = 4 }, b with { Player = 43 },
                     b with { Incarnation = 78 }, b with { ServerNonce = 1 } })
        {
            var body = CameraWire.Mutation(CameraMessage.Apply, new WireHeader(wrong, 5, 1000, 1, 50, 1), 0, Requests.Lens(), CameraWireAbi.MaxBody)!;
            rig.Client.Receive(CameraMessage.Apply, body);
        }
        Assert.Empty(rig.Endpoint.Started);
        Assert.Equal(0, rig.Count(CameraMessage.Ack, toClient: false));
        Assert.Equal(0ul, rig.Client.HighestSerial);
    }

    [Fact]
    public void A_malformed_request_on_a_valid_binding_gets_a_bounded_refusal_and_changes_nothing()
    {
        var rig = Bound();
        var body = CameraWire.Mutation(CameraMessage.Apply, new WireHeader(rig.Server.Binding, 5, 1000, 1, 50, 1), 0,
            Requests.Lens() with { InputPolicy = 3 }, CameraWireAbi.MaxBody)!;
        rig.Client.Receive(CameraMessage.Apply, body);
        Assert.Empty(rig.Endpoint.Started);
        Assert.True(CameraWire.TryAck(rig.SentToServer.Last().Body, out var ack));
        Assert.Equal((false, CameraReasons.MalformedRemote, 50ul), (ack.Ok, ack.Reason, ack.Header.Serial));
        Assert.Equal(50ul, rig.Client.HighestSerial);  // a refusal advances the serial
    }

    /// <summary>(0.2.0-dev.31.25 review) What a client answers for numbers past its own limits, as a Kiln client before
    /// 0.2.0-dev.31.25 does for a newer server's lens, profile or shake past its old caps (docs/kiln/services/camera.md,
    /// "Numeric limits"): its wire check takes the request for one it cannot read, MalformedRemote, never Bounds, and
    /// nothing changes there.</summary>
    [Fact]
    public void Numbers_past_the_clients_limits_are_refused_MalformedRemote_and_change_nothing()
    {
        var rig = Bound();
        var body = CameraWire.Mutation(CameraMessage.Apply, new WireHeader(rig.Server.Binding, 5, 1000, 1, 51, 1), 0,
            Requests.Lens(fov: 0.5f), CameraWireAbi.MaxBody)!;
        rig.Client.Receive(CameraMessage.Apply, body);
        Assert.Empty(rig.Endpoint.Started);
        Assert.True(CameraWire.TryAck(rig.SentToServer.Last().Body, out var ack));
        Assert.Equal((false, CameraReasons.MalformedRemote, 51ul), (ack.Ok, ack.Reason, ack.Header.Serial));
    }

    [Fact]
    public void A_lost_ACK_retries_the_same_serial_twice_then_answers_TransportTimeout_with_MayHaveApplied()
    {
        var rig = Bound();
        rig.DropToServer = (id, _) => id == CameraMessage.Ack;
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Pump();
        var sent = rig.SentToClient.Where(m => m.Id == CameraMessage.Apply).ToList();
        Assert.Single(sent);
        rig.Advance(950, 50);
        Assert.Single(rig.SentToClient, m => m.Id == CameraMessage.Apply);   // not before 1 s
        rig.Advance(50, 50);
        Assert.Equal(2, rig.Count(CameraMessage.Apply));                      // retry 1 at 1 s
        rig.Advance(1000, 50);
        Assert.Equal(3, rig.Count(CameraMessage.Apply));                      // retry 2 at 2 s
        var applies = rig.SentToClient.Where(m => m.Id == CameraMessage.Apply).Select(m => m.Body).ToList();
        Assert.All(applies, a => Assert.Equal(applies[0], a));                // the SAME serial and request, no new Apply
        Assert.Single(rig.Endpoint.Started);                                  // the client applied once
        Assert.Empty(rig.Results);
        rig.Advance(950, 50);
        Assert.Empty(rig.Results);                                            // not before 3 s
        rig.Advance(50, 50);
        var r = Last(rig);
        Assert.Equal((false, CameraReasons.TransportTimeout, true), (r.Ok, r.Reason, r.MayHaveApplied));
        Assert.Equal(1000ul, r.Lease);
        Assert.Equal(3, rig.Count(CameraMessage.Apply));                      // no third retry
        // a higher-serial End followed, and the heartbeat no longer covers the lease: the client let it go
        Assert.True(CameraWire.TryMutation(CameraMessage.End, rig.SentToClient.Last(m => m.Id == CameraMessage.End).Body, 16384, 256, out var end));
        Assert.True(CameraWire.TryHeaderOnly(applies[0], 16384, out var applyHeader));
        Assert.True(end!.Header.Serial > applyHeader.Serial);
        Assert.Equal(0ul, rig.Client.ActiveLease);
        rig.Advance(1000);
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(0ul, hb.Lease);
    }

    [Fact]
    public void One_request_in_flight_per_endpoint_and_End_preempts_it()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Submit(TransportOp.Apply, lease: 2000);
        rig.Tick();
        Assert.Equal((false, CameraReasons.Busy, 2000ul), (Last(rig).Ok, Last(rig).Reason, Last(rig).Lease));
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Tick();
        var cancelled = rig.Results.Single(r => r.Lease == 1000 && r.Reason == CameraReasons.Cancelled);
        Assert.True(cancelled.MayHaveApplied);                               // it reached the client
        Assert.Contains(rig.Endpoint.Started[0].Serial, rig.Endpoint.Cancelled);  // the client cancelled its pending Apply
        var end = rig.Results.Last();
        Assert.True(end.Ok);                                                 // cancelled before apply: ended
    }

    [Fact]
    public void The_client_has_1_s_to_a_confirming_frame_then_refuses_NoCameraFrame()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Pump();
        rig.Advance(950, 50);
        Assert.Empty(rig.Results);
        Assert.Empty(rig.Endpoint.Cancelled);
        rig.Advance(50, 50);
        var r = Last(rig);
        Assert.Equal((false, CameraReasons.NoCameraFrame, true), (r.Ok, r.Reason, r.MayHaveApplied));
        Assert.Equal([rig.Endpoint.Started[0].Serial], rig.Endpoint.Cancelled);
        rig.Client.Complete(rig.Endpoint.Started[0].Serial, new NativeOutcome(true, 0, 2, 0, 9));  // too late: ignored
        Assert.Equal(0ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void A_heartbeat_comes_every_second_and_the_client_answers_with_Status()
    {
        var rig = Bound();
        var before = rig.Count(CameraMessage.Heartbeat);
        rig.Advance(950, 50);
        Assert.Equal(before, rig.Count(CameraMessage.Heartbeat));
        rig.Advance(50, 50);
        Assert.Equal(before + 1, rig.Count(CameraMessage.Heartbeat));
        rig.Advance(3000, 100);
        Assert.Equal(before + 4, rig.Count(CameraMessage.Heartbeat));
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.True(CameraWire.TryStatus(rig.SentToServer.Last(m => m.Id == CameraMessage.Status).Body, out var st));
        Assert.Equal(hb.Sequence, st.Sequence);   // Status echoes the heartbeat
    }

    [Fact]
    public void Without_a_valid_heartbeat_for_3_s_the_client_clears_its_remote_lease()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        rig.DropToClient = (id, _) => id == CameraMessage.Heartbeat;
        rig.Advance(2900, 100);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        rig.Advance(200, 100);
        Assert.Equal(0ul, rig.Client.ActiveLease);
        Assert.Contains((1000ul, CameraEndReasons.AuthorityTimeout), rig.Endpoint.Released);
    }

    [Fact]
    public void Mutating_requests_are_limited_to_10_a_second_with_a_burst_of_16()
    {
        var rig = Bound();
        for (var i = 1; i <= 16; i++)
        {
            rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: (ulong)i);
            rig.Pump();
            rig.Server.Tick();
        }
        Assert.DoesNotContain(rig.Results, r => r.Reason == CameraReasons.RateLimit);
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 17);
        rig.Server.Tick();
        Assert.Equal(CameraReasons.RateLimit, Last(rig).Reason);
        rig.Now += 100;  // a tenth of a second: one more
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 18);
        rig.Pump();
        rig.Server.Tick();
        Assert.NotEqual(CameraReasons.RateLimit, Last(rig).Reason);
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 19);
        rig.Server.Tick();
        Assert.Equal(CameraReasons.RateLimit, Last(rig).Reason);
        rig.Submit(TransportOp.End, lease: 1000);   // End is never rate limited: cleanup stays possible
        rig.Pump();
        rig.Server.Tick();
        Assert.NotEqual(CameraReasons.RateLimit, Last(rig).Reason);
    }

    [Fact]
    public void A_request_before_the_Hello_waits_at_most_2_s_then_is_refused_Negotiation()
    {
        var rig = new Rig();
        rig.Server.PeerReady();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Server.Tick();
        Assert.Empty(rig.Results);
        rig.Now += 1999;
        rig.Server.Tick();
        Assert.Empty(rig.Results);
        rig.Now += 1;
        rig.Server.Tick();
        Assert.Equal(CameraReasons.Negotiation, Last(rig).Reason);
        Assert.Equal(ServerBindingState.Failed, rig.Server.State);
        // a late Hello still binds; requests go out from then on
        rig.Client.Start();
        rig.Pump();
        Assert.Equal(ServerBindingState.Bound, rig.Server.State);
    }

    [Fact]
    public void A_request_parked_before_the_Hello_goes_out_once_the_binding_exists()
    {
        var rig = new Rig();
        rig.Server.PeerReady();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Now += 1500;
        rig.Client.Start();
        rig.Pump();
        rig.Tick();
        Assert.True(Last(rig).Ok);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void The_client_keeps_256_ACKs_and_256_tombstones_for_10_s()
    {
        var rig = Bound();
        for (ulong lease = 1; lease <= 150; lease++)
        {
            rig.Submit(TransportOp.Apply, lease: lease * 10);
            rig.Pump();
            rig.Submit(TransportOp.End, lease: lease * 10);
            rig.Pump();
            rig.Server.Tick();
            rig.Now += 100;  // inside the rate limit (10 Apply a second; End is not limited)
        }
        Assert.Equal(256, rig.Client.AckCount);
        Assert.Equal(150, rig.Client.TombstoneCount);
        for (ulong lease = 151; lease <= 300; lease++)
        {
            rig.Submit(TransportOp.Apply, lease: lease * 10);
            rig.Pump();
            rig.Submit(TransportOp.End, lease: lease * 10);
            rig.Pump();
            rig.Server.Tick();
            rig.Now += 100;
        }
        Assert.Equal(256, rig.Client.TombstoneCount);
        Assert.Equal(256, rig.Client.AckCount);
        rig.Advance(10_000, 1000);
        Assert.Equal(0, rig.Client.TombstoneCount);
        Assert.Equal(0, rig.Client.AckCount);
        Assert.True(rig.Results.Take(600).All(r => r.Ok));
    }

    [Fact]
    public void The_client_expires_at_Duration_even_when_the_End_is_lost()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 2000));
        rig.Tick();
        // the End is lost, and so is the heartbeat that would stop authorizing the lease (its own timeout is 3 s)
        rig.DropToClient = (id, _) => id is CameraMessage.End or CameraMessage.Heartbeat;
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Advance(1900, 100);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        rig.Advance(100, 100);
        Assert.Equal(0ul, rig.Client.ActiveLease);
        Assert.Contains((1000ul, CameraEndReasons.Expired), rig.Endpoint.Released);
        Assert.True(CameraWire.TryEnded(rig.SentToServer.Last(m => m.Id == CameraMessage.Ended).Body, out var ended));
        Assert.Equal((1000ul, CameraEndReasons.Expired), (ended.Header.Lease, ended.EndReason));
    }

    [Fact]
    public void A_client_End_is_reported_through_OnEnded_and_a_stale_one_is_not()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        var stale = CameraWire.Ended(new EndedMessage(new WireHeader(rig.Server.Binding, 5, 1000, 0, 9, Revision: 7), CameraEndReasons.TargetLost, 0, 3));
        rig.Server.Receive(CameraMessage.Ended, stale);   // another revision: ignored
        Assert.Empty(rig.Ended);
        rig.Client.LocalEnded(1000, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable, 44);
        rig.Pump();
        var e = Assert.Single(rig.Ended);
        Assert.Equal((1000ul, 1ul, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable, 44ul), (e.Lease, e.Revision, e.EndReason, e.Reason, e.Frame));
    }

    [Fact]
    public void The_server_lets_a_silent_lease_go_after_its_remaining_time_and_a_3_s_grace()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 2000));
        rig.Tick();
        rig.DropToServer = (_, _) => true;        // the client goes silent (no Status, no Ended)
        rig.DropToClient = (_, _) => true;
        rig.Advance(4900, 100);                   // remaining 2000 + grace 3000
        Assert.Empty(rig.Ended);
        rig.Advance(100, 100);
        Assert.Equal(CameraEndReasons.Expired, Assert.Single(rig.Ended).EndReason);
    }

    [Fact]
    public void An_update_preserves_or_restarts_the_timeline()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        rig.Advance(4000, 500);
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 2, request: Requests.Lens(70, 60000));
        rig.Tick();
        var preserved = Last(rig);
        Assert.True(preserved.Ok);
        Assert.InRange(preserved.ElapsedMs, 4000u, 4100u);   // T0 kept
        Assert.Equal(2ul, rig.Client.ActiveRevision);
        rig.Advance(1000, 500);
        rig.Submit(TransportOp.UpdateRestart, lease: 1000, revision: 3, request: Requests.Lens(80, 60000));
        rig.Tick();
        var restarted = Last(rig);
        Assert.Equal(0u, restarted.ElapsedMs);                // T0 reset on the committing update
        Assert.Equal(60000u, restarted.RemainingMs);
        Assert.Equal(CameraWireAbi.TimingRestart, rig.Endpoint.Started.Last().Timing);
    }

    [Fact]
    public void A_rejected_update_advances_the_serial_but_keeps_the_active_revision()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        rig.Endpoint.Refuse = req => req.Kind == CameraMessage.Update ? CameraReasons.InsufficientLifetime : CameraReasons.None;
        rig.Submit(TransportOp.UpdatePreserve, lease: 1000, revision: 2);
        rig.Tick();
        Assert.Equal((false, CameraReasons.InsufficientLifetime), (Last(rig).Ok, Last(rig).Reason));
        Assert.Equal(1ul, rig.Client.ActiveRevision);
        Assert.Equal(rig.Server.HighestSerial, rig.Client.HighestSerial);
    }

    [Fact]
    public void A_part_the_client_does_not_offer_is_refused_ClientCapability()
    {
        var rig = new Rig(clientCaps: CameraWireAbi.CapLocalFov);
        rig.Bind();
        Assert.Equal(CameraWireAbi.CapLocalFov, rig.Server.ClientCaps);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile());
        rig.Tick();
        Assert.Equal(CameraReasons.ClientCapability, Last(rig).Reason);
        Assert.Empty(rig.Endpoint.Started);
        rig.Submit(TransportOp.Apply, lease: 2000, request: Requests.Lens());
        rig.Tick();
        Assert.True(Last(rig).Ok);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void An_aim_candidate_awaiting_input_keeps_the_current_holder_across_a_heartbeat(bool delayed, bool olderServer)
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Tick();
        rig.Advance(950);
        rig.Endpoint.Auto = false;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6,
            request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, Priority = 100 });
        rig.Pump();
        rig.DropToClient = (id, _) => id == CameraMessage.Heartbeat;
        rig.Advance(50);
        // Older servers send the candidate's serial and lease while waiting for its ACK.
        var heartbeat = olderServer ? CameraWire.Heartbeat(new HeartbeatMessage(rig.Client.Binding, 1, rig.Server.HighestSerial, 2000, 1))
            : rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body;
        if (!delayed) rig.Client.Receive(CameraMessage.Heartbeat, heartbeat);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
        rig.Client.Complete(rig.Endpoint.Started[^1].Serial,
            new NativeOutcome(false, CameraReasons.ClientCapability, CameraWireAbi.CommitNone, CameraWireAbi.FlagMayHaveApplied, 0));
        if (delayed) rig.Client.Receive(CameraMessage.Heartbeat, heartbeat);
        rig.Tick();
        Assert.False(Last(rig).Ok);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
        // A later explicit withdrawal still releases the holder.
        rig.Client.Receive(CameraMessage.Heartbeat, CameraWire.Heartbeat(new HeartbeatMessage(rig.Client.Binding, 2, 3, 0, 0)));
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_holder_survives_a_heartbeat_when_a_challenger_is_lost_or_cancelled(bool cancel)
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        rig.Advance(950);
        rig.Endpoint.Auto = false;
        rig.DropToClient = (id, _) => !cancel && id == CameraMessage.Apply;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6,
            request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, Priority = 100 });
        rig.Pump();
        // End and the heartbeat can leave on the same server tick, before the End ACK.
        if (cancel) rig.Submit(TransportOp.End, lease: 2000, owner: 6);
        rig.Advance(50);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
        if (!cancel)
        {
            rig.DropToClient = (_, _) => false;
            rig.Endpoint.Refuse = _ => CameraReasons.Busy;
            rig.Advance(1000);
            Assert.Equal(CameraReasons.Busy, Last(rig).Reason);
            Assert.Equal(1000ul, rig.Client.ActiveLease);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_delayed_past_a_withdrawal_cannot_start_even_if_the_End_was_lost(bool holder)
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        if (holder)
        {
            rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
            rig.Tick();
        }
        rig.DropToClient = (id, _) => id is CameraMessage.Apply or CameraMessage.End;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6, request: aim with { Priority = 100 });
        rig.Pump();
        var delayed = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        rig.Submit(TransportOp.End, lease: 2000, owner: 6);
        rig.Advance(1000);
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(holder ? 1000ul : 0ul, hb.Lease);
        Assert.Equal(rig.Server.HighestSerial, hb.HighestSerial);
        rig.Client.Receive(CameraMessage.Apply, delayed);
        rig.Pump();
        Assert.DoesNotContain(rig.Endpoint.Started, r => r.Lease == 2000);
        Assert.Equal(hb.Lease, rig.Client.ActiveLease);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_withdrawing_both_leases_never_reauthorizes_the_holder(bool candidateReachedClient)
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Tick();
        Assert.True(Last(rig).Ok);
        rig.Endpoint.Auto = false;
        rig.DropToClient = (id, _) => !candidateReachedClient && id == CameraMessage.Apply;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6, request: aim with { Priority = 100 });
        rig.Pump();
        // The holder ends while a higher-priority Apply waits for input. Its End is
        // lost and the candidate's End takes the retry slot before the next tick.
        rig.DropToClient = (id, _) => id == CameraMessage.End;
        rig.Submit(TransportOp.End, lease: 1000);
        rig.Pump();
        rig.DropToClient = (_, _) => false;
        rig.Submit(TransportOp.End, lease: 2000, owner: 6);
        rig.Tick();
        rig.Advance(ServerBinding.HeartbeatIntervalMs);
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal((0ul, 0ul), (hb.Lease, rig.Client.ActiveLease));
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
    }

    // Lease 2000 replaced 1000 on the client, but the server has not heard so when it ends 1000. That End cancels 2000.
    private static Rig CancelledAfterItApplied()
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, DurationMs = 60_000 };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Tick();
        rig.Endpoint.Auto = false;
        rig.DropToServer = (id, _) => id is CameraMessage.Ack or CameraMessage.Ended;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6, request: aim with { Priority = 100 });
        rig.Pump();
        rig.Client.LocalEnded(1000, CameraEndReasons.Superseded, CameraReasons.None, 600);
        rig.Client.Complete(rig.Endpoint.Started[^1].Serial, new NativeOutcome(true, CameraReasons.None, CameraWireAbi.CommitClientFrame, 0, 600));
        rig.Pump();
        rig.Endpoint.Auto = true;
        rig.DropToServer = (_, _) => false;
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        rig.Submit(TransportOp.End, lease: 1000);
        return rig;
    }

    [Fact]
    public void Aim_cancelled_by_another_leases_End_is_ended_on_the_client_at_once()
    {
        var rig = CancelledAfterItApplied();
        rig.Tick();
        var cancelled = Assert.Single(rig.Results, r => r.Lease == 2000);
        Assert.Equal((false, CameraReasons.Cancelled, true), (cancelled.Ok, cancelled.Reason, cancelled.MayHaveApplied));
        Assert.Equal((true, 1000ul), (Last(rig).Ok, Last(rig).Lease));
        Assert.Equal(0ul, rig.Client.ActiveLease);
        Assert.Equal((CameraMessage.End, 2000ul), (rig.Endpoint.Started[^1].Kind, rig.Endpoint.Started[^1].Lease));
    }

    [Fact]
    public void Aim_the_server_let_go_is_not_renewed_by_other_requests_the_client_refuses()
    {
        var rig = CancelledAfterItApplied();
        // the End of 2000 is lost, the one of 1000 arrives
        rig.DropToClient = (id, body) => id == CameraMessage.End &&
            CameraWire.TryMutation(id, body, CameraWireAbi.MaxBody, CameraWireAbi.MaxKeys, out var end) && end!.Header.Lease == 2000;
        rig.Tick();
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        // Another mod retries. The client refuses each Apply while it holds 2000, and every heartbeat
        // leaves the server with such an Apply in flight, so none of them says that nothing is held.
        rig.Endpoint.Refuse = r => r.Kind == CameraMessage.Apply && rig.Client.ActiveLease == 2000 ? CameraReasons.Busy : CameraReasons.None;
        for (var i = 0ul; i < 4; i++)
        {
            rig.Advance(950);
            rig.Submit(TransportOp.Apply, lease: 3000 + i, owner: 7);
            rig.Advance(50);
        }
        Assert.Equal((2000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
        Assert.NotEqual(2000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void Aim_a_heartbeat_that_overtakes_its_Apply_still_speaks_for_the_new_lease()
    {
        var rig = CancelledAfterItApplied();
        // the End of 2000 is lost, and so is the heartbeat that would say nothing is held
        rig.DropToClient = (id, body) => id == CameraMessage.Heartbeat || (id == CameraMessage.End &&
            CameraWire.TryMutation(id, body, CameraWireAbi.MaxBody, CameraWireAbi.MaxKeys, out var end) && end!.Header.Lease == 2000);
        rig.Advance(1950);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        // the first copy of the next Apply is lost: the heartbeat naming it comes before its retry
        rig.DropToClient = (id, _) => id == CameraMessage.Apply;
        rig.Submit(TransportOp.Apply, lease: 3000, owner: 7,
            request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, DurationMs = 60_000, Priority = 200 });
        rig.Advance(500);
        rig.DropToClient = (_, _) => false;
        rig.Advance(1500);
        Assert.Equal((true, 3000ul), (Last(rig).Ok, Last(rig).Lease));
        Assert.Equal(3000ul, rig.Client.ActiveLease);
        Assert.DoesNotContain(rig.Endpoint.Released, r => r.Lease == 3000);
    }

    [Fact]
    public void Aim_the_client_let_go_of_long_ago_ends_on_the_server_once_it_hears_the_client_again()
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo, DurationMs = 60_000 };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Tick();
        // nothing reaches the server for a while, but its heartbeats arrive: the client never stops hearing it
        rig.DropToServer = (_, _) => true;
        rig.Endpoint.Auto = false;
        rig.Submit(TransportOp.Apply, lease: 2000, request: aim);
        rig.Pump();
        rig.Client.LocalEnded(1000, CameraEndReasons.Superseded, CameraReasons.None, 600);
        rig.Client.Complete(rig.Endpoint.Started[^1].Serial, new NativeOutcome(true, CameraReasons.None, CameraWireAbi.CommitClientFrame, 0, 600));
        rig.Endpoint.Auto = true;
        // long enough for the client to forget the lease and the Ended it repeats
        rig.Advance(ServerBinding.AckDeadlineMs + ClientBinding.CacheTtlMs + 1000);
        Assert.Equal((0ul, 0), (rig.Client.ActiveLease, rig.Client.TombstoneCount));
        Assert.Equal(CameraReasons.TransportTimeout, Last(rig).Reason);
        Assert.Empty(rig.Ended);
        rig.DropToServer = (_, _) => false;
        for (var ms = 0L; rig.Ended.Count == 0 && ms < ServerBinding.CleanupGraceMs + 2 * ServerBinding.HeartbeatIntervalMs; ms += 50) rig.Advance(50);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason));
        // the heartbeat of that very step names it no more
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(0ul, hb.Lease);
        Assert.Equal(1, rig.Count(CameraMessage.Welcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_ends_with_the_clients_own_reason_when_its_Ended_is_lost_once_or_late(bool late)
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        byte[]? first = null;
        rig.DropToServer = (id, body) =>
        {
            if (id != CameraMessage.Ended || (!late && first is not null)) return false;
            first ??= body;
            return true;
        };
        rig.Client.LocalEnded(1000, CameraEndReasons.TargetLost, CameraReasons.None, 600);
        rig.Advance(ServerBinding.HeartbeatIntervalMs);
        if (late)
        {
            // the Status that answered the heartbeat names no lease any more and came first
            Assert.True(CameraWire.TryStatus(rig.SentToServer.Last(m => m.Id == CameraMessage.Status).Body, out var status));
            Assert.Equal(0ul, status.Lease);
            rig.Server.Receive(CameraMessage.Ended, first!);
            rig.Tick();
        }
        Assert.Equal((1000ul, CameraEndReasons.TargetLost), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason));
    }

    [Fact]
    public void Aim_a_Status_from_before_the_lease_was_confirmed_does_not_end_it()
    {
        var rig = Bound();
        rig.Advance(950);
        byte[]? old = null;
        rig.DropToServer = (id, body) =>
        {
            if (id == CameraMessage.Status) old ??= body;
            return id == CameraMessage.Status;
        };
        rig.Advance(50);
        rig.DropToServer = (_, _) => false;
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        Assert.True(CameraWire.TryStatus(old!, out var status));
        Assert.Equal(0ul, status.Lease);
        rig.Server.Receive(CameraMessage.Status, old!);
        rig.Advance(ServerBinding.CleanupGraceMs);
        Assert.Empty(rig.Ended);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void Aim_another_owners_lost_End_cannot_withdraw_the_holder()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        rig.DropToClient = (id, _) => id == CameraMessage.End;
        rig.Submit(TransportOp.End, lease: 1000, owner: 6);
        rig.Advance(ServerBinding.AckDeadlineMs + ServerBinding.HeartbeatIntervalMs);
        Assert.Equal(CameraReasons.TransportTimeout, Last(rig).Reason);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
    }

    [Fact]
    public void Aim_holder_survives_all_lost_retries_of_a_challenger_while_heartbeats_arrive()
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Tick();
        rig.Advance(950);
        rig.DropToClient = (id, _) => id == CameraMessage.Apply;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6, request: aim with { Priority = 100 });
        rig.Advance(3100);
        Assert.Equal(CameraReasons.TransportTimeout, Last(rig).Reason);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
    }

    [Fact]
    public void Aim_replacement_already_confirmed_locally_survives_until_the_ACK_retry()
    {
        var rig = Bound();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Tick();
        rig.Advance(950);
        rig.DropToServer = (id, _) => id is CameraMessage.Ack or CameraMessage.Ended;
        rig.Submit(TransportOp.Apply, lease: 2000, owner: 6, request: aim with { Priority = 100 });
        rig.Tick();
        rig.Advance(50);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
        Assert.Empty(rig.Endpoint.Released);
        rig.DropToServer = (_, _) => false;
        rig.Advance(1000);
        Assert.Equal((true, 2000ul), (Last(rig).Ok, Last(rig).Lease));
        // the Status in between named 2000 already: the ACK still says what ended 1000, and it counts for 1000 alone
        rig.Advance(ServerBinding.CleanupGraceMs);
        Assert.Equal((1000ul, CameraEndReasons.Superseded), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason));
        Assert.Equal(2, rig.Endpoint.Started.Count);
        Assert.Equal(2000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void Aim_retry_at_the_heartbeat_serial_is_still_eligible()
    {
        var rig = Bound();
        rig.DropToClient = (id, _) => id == CameraMessage.Apply;
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Advance(1100);
        Assert.Empty(rig.Endpoint.Started);
        rig.DropToClient = (_, _) => false;
        rig.Advance(1000);
        Assert.True(Last(rig).Ok);
        Assert.Equal(1000ul, rig.Client.ActiveLease);
        Assert.Single(rig.Endpoint.Started);
    }

    [Fact]
    public void Aim_authority_expires_despite_copies_of_one_old_heartbeat()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        rig.Advance(1000);
        var heartbeat = rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body;
        for (var i = 0; i < 3; ++i)
        {
            rig.Now += 1000;
            rig.Client.Receive(CameraMessage.Heartbeat, heartbeat);
            rig.Client.Tick();
        }
        Assert.Equal(0ul, rig.Client.ActiveLease);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_authority_loss_retires_the_server_holder_when_delivery_recovers(bool loseEnd)
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        rig.DropToClient = (id, _) => id == CameraMessage.Heartbeat;
        // the client's Hello after the silence tells the server too
        rig.DropToServer = (id, _) => loseEnd && id is CameraMessage.Ended or CameraMessage.Hello;
        rig.Advance(ClientBinding.AuthorityTimeoutMs);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
        Assert.Equal(loseEnd ? 0 : 1, rig.Ended.Count);
        rig.DropToClient = rig.DropToServer = (_, _) => false;
        rig.Advance(ServerBinding.HeartbeatIntervalMs * 2);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason));
        Assert.Equal(CameraReasons.None, rig.Ended[0].Reason);  // the player is still there
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(0ul, hb.Lease);
        Assert.Single(rig.Endpoint.Started);
    }

    [Fact]
    public void Aim_works_again_after_a_Hello_the_server_never_took_comes_late()
    {
        var rig = Bound();
        // a world that came and went: its Hello is still on the way when the next one binds
        rig.Client.Close();
        rig.DropToServer = (id, _) => id == CameraMessage.Hello;
        rig.Client = rig.NewClient(0xB0B1, 4);
        rig.Client.Start();
        rig.Pump();
        var late = rig.SentToServer[^1];
        Assert.Equal(CameraMessage.Hello, late.Id);
        rig.DropToServer = (_, _) => false;
        rig.Client.Close();
        rig.Client = rig.NewClient(0xB0B2, 5);
        rig.Client.Start();
        rig.Pump();
        rig.Advance(ServerBinding.HelloRebindIntervalMs + 100);
        rig.Server.Receive(late.Id, late.Body);
        rig.Pump();
        Assert.NotEqual(rig.Server.Binding, rig.Client.Binding);  // the server cannot tell which world is the newer one
        rig.Advance(ClientBinding.AuthorityTimeoutMs + ClientBinding.HelloRetryMs);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        Assert.Equal((true, 1000ul), (Last(rig).Ok, rig.Client.ActiveLease));
    }

    [Fact]
    public void Aim_requests_from_before_a_silence_never_act_after_it()
    {
        var rig = Bound();
        rig.DropToClient = (_, _) => true;
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Pump();
        var late = rig.SentToClient[^1];
        Assert.Equal(CameraMessage.Apply, late.Id);
        rig.Advance(ClientBinding.AuthorityTimeoutMs + 100);
        rig.DropToClient = (_, _) => false;
        rig.Client.Receive(late.Id, late.Body);
        rig.Pump();
        Assert.Empty(rig.Endpoint.Started);
        rig.Advance(ClientBinding.HelloRetryMs);
        Assert.Equal((ServerBindingState.Bound, ClientBindingState.Bound), (rig.Server.State, rig.Client.State));
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
    }

    [Fact]
    public void Aim_in_a_new_client_world_survives_a_delayed_Hello_from_the_previous_world()
    {
        var rig = Bound();
        var first = rig.SentToServer.First(m => m.Id == CameraMessage.Hello).Body;
        rig.Client = rig.NewClient(0xBEEF, 4);
        rig.Client.Start();
        rig.Pump();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        Assert.True(Last(rig).Ok);
        rig.Advance(1100);  // past the ordinary rebind throttle
        rig.Server.Receive(CameraMessage.Hello, first);
        Assert.Equal(rig.Client.Binding, rig.Server.Binding);
        Assert.Empty(rig.Ended);
    }

    [Fact]
    public void Aim_from_a_previous_binding_cannot_return_with_a_delayed_Welcome()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Tick();
        var welcome = rig.SentToClient.Last(m => m.Id == CameraMessage.Welcome).Body;
        var apply = rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body;
        rig.Server.Rebind(78);
        rig.Pump();
        rig.Client.Receive(CameraMessage.Welcome, welcome);
        rig.Client.Receive(CameraMessage.Apply, apply);
        rig.Pump();
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        Assert.Single(rig.Endpoint.Started);
        Assert.Equal(0ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void Aim_ack_must_belong_to_the_requested_owner_and_name_a_client_frame()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo });
        rig.Pump();
        Assert.True(CameraWire.TryHeaderOnly(rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body, CameraWireAbi.MaxBody, out var h));
        var ack = new AckMessage(h, true, CameraReasons.None, CameraWireAbi.CommitClientFrame, 0, 9, 0, 100, "");
        foreach (var invalid in new[] { ack with { Header = h with { OwnerToken = h.OwnerToken + 1 } },
            ack with { Frame = 0 }, ack with { Scope = CameraWireAbi.CommitNone }, ack with { Scope = CameraWireAbi.CommitServerState },
            ack with { Reason = CameraReasons.ClientCapability }, ack with { Flags = CameraWireAbi.FlagMayHaveApplied } })
        {
            rig.Server.Receive(CameraMessage.Ack, CameraWire.Ack(invalid));
            rig.Server.Tick();
            Assert.Empty(rig.Results);
        }
        rig.Server.Receive(CameraMessage.Ack, CameraWire.Ack(ack));
        rig.Server.Tick();
        Assert.Equal((true, CameraWireAbi.CommitClientFrame, 9ul), (Last(rig).Ok, Last(rig).Scope, Last(rig).Frame));
    }

    [Fact]
    public void Old_peer_never_gets_an_unnegotiated_aim_apply_or_update()
    {
        var rig = new Rig(clientCaps: CameraWireAbi.CapLocalProfile | CameraWireAbi.CapLocalShake);
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        rig.Submit(TransportOp.Apply, lease: 1000, request: aim);
        rig.Bind();
        Assert.Equal(CameraReasons.ClientCapability, Last(rig).Reason);
        Assert.Equal(0, rig.Count(CameraMessage.Apply));
        rig.Submit(TransportOp.Apply, lease: 2000, request: Requests.Profile());
        rig.Tick();
        Assert.True(Last(rig).Ok);
        rig.Submit(TransportOp.UpdateRestart, lease: 2000, revision: 2, request: aim);
        rig.Tick();
        Assert.Equal(CameraReasons.ClientCapability, Last(rig).Reason);
        Assert.Equal(0, rig.Count(CameraMessage.Update));
        Assert.Equal(2000ul, rig.Client.ActiveLease);
    }

    [Fact]
    public void AimToo_needs_the_clients_aim_bit_and_crosses_the_wire_with_it()
    {
        var bare = new Rig(clientCaps: CameraWireAbi.CapLocalFov);   // a client without camera.local_aim
        bare.Bind();
        bare.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens() with { InputPolicy = CameraWireAbi.AimToo });
        bare.Tick();
        Assert.Equal((false, CameraReasons.ClientCapability), (Last(bare).Ok, Last(bare).Reason));
        Assert.Empty(bare.Endpoint.Started);
        bare.Submit(TransportOp.Apply, lease: 2000, request: Requests.Lens());   // VisualOnly asks nothing of it
        bare.Tick();
        Assert.True(Last(bare).Ok);

        var aim = new Rig(clientCaps: CameraWireAbi.CapLocalFov | CameraWireAbi.CapLocalAim);
        aim.Bind();
        Assert.Equal(CameraWireAbi.CapLocalFov | CameraWireAbi.CapLocalAim, aim.Server.ClientCaps);   // negotiated, not masked away
        aim.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens() with { InputPolicy = CameraWireAbi.AimToo });
        aim.Tick();
        Assert.True(Last(aim).Ok);
        Assert.Single(aim.Endpoint.Started);
    }

    [Fact]
    public void A_camera_works_again_after_a_Hello_the_server_never_took_comes_late()
    {
        var rig = Bound();
        // a world that came and went: its Hello is still on the way when the next one binds
        rig.Client.Close();
        rig.DropToServer = (id, _) => id == CameraMessage.Hello;
        rig.Client = rig.NewClient(0xB0B1, 4);
        rig.Client.Start();
        rig.Pump();
        var late = rig.SentToServer[^1];
        Assert.Equal(CameraMessage.Hello, late.Id);
        rig.DropToServer = (_, _) => false;
        rig.Client.Close();
        rig.Client = rig.NewClient(0xB0B2, 5);
        rig.Client.Start();
        rig.Pump();
        rig.Advance(ServerBinding.HelloRebindIntervalMs + 100);
        rig.Server.Receive(late.Id, late.Body);
        rig.Pump();
        Assert.NotEqual(rig.Server.Binding, rig.Client.Binding);  // the server cannot tell which world is the newer one
        rig.Advance(ClientBinding.AuthorityTimeoutMs + ClientBinding.HelloRetryMs);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens());
        rig.Tick();
        Assert.Equal((true, 1000ul), (Last(rig).Ok, rig.Client.ActiveLease));
    }

    [Fact]
    public void Requests_from_before_a_silence_never_act_after_it()
    {
        var rig = Bound();
        rig.DropToClient = (_, _) => true;
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens());
        rig.Pump();
        var late = rig.SentToClient[^1];
        Assert.Equal(CameraMessage.Apply, late.Id);
        rig.Advance(ClientBinding.AuthorityTimeoutMs + 100);
        rig.DropToClient = (_, _) => false;
        rig.Client.Receive(late.Id, late.Body);
        rig.Pump();
        Assert.Empty(rig.Endpoint.Started);
        rig.Advance(ClientBinding.HelloRetryMs);
        Assert.Equal((ServerBindingState.Bound, ClientBindingState.Bound), (rig.Server.State, rig.Client.State));
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
    }

    [Fact]
    public void A_lease_the_client_let_go_ends_on_the_server_also_when_its_Ended_was_lost()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        rig.DropToServer = (id, _) => id == CameraMessage.Ended;
        rig.Client.LocalEnded(1000, CameraEndReasons.TargetLost, CameraReasons.None, 600);
        for (var ms = 0L; rig.Ended.Count == 0 && ms < ServerBinding.CleanupGraceMs + 2 * ServerBinding.HeartbeatIntervalMs; ms += 50) rig.Advance(50);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason));
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(0ul, hb.Lease);
    }

    [Fact]
    public void After_an_outage_the_server_hears_that_the_client_let_go_and_the_next_camera_works()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        rig.DropToClient = rig.DropToServer = (_, _) => true;
        rig.Advance(ClientBinding.AuthorityTimeoutMs + 100);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout), Assert.Single(rig.Endpoint.Released));
        rig.DropToClient = rig.DropToServer = (_, _) => false;
        rig.Advance(ClientBinding.HelloRetryMs + 100);
        Assert.Equal((1000ul, CameraEndReasons.AuthorityTimeout, CameraReasons.None), (Assert.Single(rig.Ended).Lease, rig.Ended[0].EndReason, rig.Ended[0].Reason));
        rig.Submit(TransportOp.Apply, lease: 2000, request: Requests.Lens());
        rig.Tick();
        Assert.Equal((true, 2000ul), (Last(rig).Ok, rig.Client.ActiveLease));
    }

    [Fact]
    public void Closing_ends_everything_on_both_ends()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000);
        rig.Pump();
        rig.Server.Close(CameraEndReasons.WorldStopped);
        var r = Last(rig);   // delivered at once, on the closing thread
        Assert.Equal((false, CameraReasons.PeerUnavailable, true), (r.Ok, r.Reason, r.MayHaveApplied));
        rig.Submit(TransportOp.Apply, lease: 2000);
        rig.Server.Tick();
        Assert.Equal(CameraReasons.PeerUnavailable, Last(rig).Reason);
        rig.Client.Close(CameraEndReasons.WorldStopped);
        Assert.Contains(rig.Endpoint.Started[0].Serial, rig.Endpoint.Cancelled);
        Assert.Equal(ClientBindingState.Closed, rig.Client.State);
    }

    [Fact]
    public void Bad_submit_arguments_throw_and_send_nothing()
    {
        var rig = Bound();
        Assert.Throws<ArgumentException>(() => rig.Server.Submit(TransportOp.End, 5, 1000, 1, Requests.Lens(), _ => { }));
        Assert.Throws<ArgumentException>(() => rig.Server.Submit(TransportOp.Apply, 5, 1000, 1, null, _ => { }));
        Assert.Throws<ArgumentException>(() => rig.Server.Submit(TransportOp.Apply, 5, 0, 1, Requests.Lens(), _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Server.Submit((TransportOp)9, 5, 1000, 1, Requests.Lens(), _ => { }));
        Assert.Equal(0, rig.Count(CameraMessage.Apply));
    }

    [Fact]
    public void An_Ack_cannot_stretch_a_lease_past_its_duration_and_an_ok_visual_answer_is_ClientFrame()
    {
        var rig = Bound(r => r.Endpoint.Auto = false);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 2000));
        rig.Pump();
        Assert.True(CameraWire.TryHeaderOnly(rig.SentToClient.Last(m => m.Id == CameraMessage.Apply).Body, CameraWireAbi.MaxBody, out var h));
        // a hostile client answers by itself: ServerState scope and the largest elapsed and remaining times the wire holds
        rig.DropToServer = (_, _) => true;
        rig.DropToClient = (_, _) => true;
        rig.Server.Receive(CameraMessage.Ack, CameraWire.Ack(new AckMessage(h, true, CameraReasons.None, CameraWireAbi.CommitServerState,
            0, 9, uint.MaxValue, uint.MaxValue, "")));
        rig.Server.Tick();
        var r = Last(rig);
        Assert.True(r.Ok);
        Assert.Equal(CameraWireAbi.CommitClientFrame, r.Scope);       // a remote visual success is ClientFrame, whatever the client wrote
        Assert.Equal((2000u, 2000u), (r.ElapsedMs, r.RemainingMs));   // never more than the request's Duration
        // the bookkeeping lets the silent lease go after its Duration plus the 3 s grace, not after ~49 days
        rig.Advance(4900, 100);
        Assert.Empty(rig.Ended);
        rig.Advance(100, 100);
        var e = Assert.Single(rig.Ended);
        Assert.Equal((1000ul, CameraEndReasons.Expired), (e.Lease, e.EndReason));
        rig.Advance(1000);
        Assert.True(CameraWire.TryHeartbeat(rig.SentToClient.Last(m => m.Id == CameraMessage.Heartbeat).Body, out var hb));
        Assert.Equal(0ul, hb.Lease);                                  // and the heartbeat no longer authorizes it
    }

    [Fact]
    public void A_Status_cannot_keep_a_lease_past_its_own_duration()
    {
        var rig = Bound();
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 2000));
        rig.Tick();   // the ACK arrives now
        Assert.True(Last(rig).Ok);
        rig.DropToServer = (_, _) => true;   // the honest client is cut off; a hostile one keeps saying its lease has time left
        rig.DropToClient = (_, _) => true;
        var binding = rig.Server.Binding;
        byte[] Status(ulong seq, uint remaining) => CameraWire.Status(new StatusMessage(binding, seq, 1000, 1, 0, remaining));
        for (var t = 0; t < 4900; t += 100)
        {
            rig.Server.Receive(CameraMessage.Status, Status((ulong)t + 1, t % 200 == 0 ? uint.MaxValue : 2000u));
            rig.Advance(100, 100);
        }
        Assert.Empty(rig.Ended);             // Duration 2000 + grace 3000 after the ACK: not yet
        rig.Server.Receive(CameraMessage.Status, Status(5000, 2000));
        rig.Advance(100, 100);
        Assert.Equal(CameraEndReasons.Expired, Assert.Single(rig.Ended).EndReason);
    }

    private static byte[] HelloFrom(ulong nonce) =>
        CameraWire.Hello(new HelloMessage(CameraWireAbi.Protocol, nonce, 3, 42, CameraWireAbi.RemoteParts, CameraWireAbi.MaxKeys, CameraWireAbi.MaxBody));

    [Fact]
    public void A_new_client_world_rebinds_at_most_once_a_second_and_the_rest_change_nothing()
    {
        var rig = Bound();
        rig.Client = rig.NewClient(0xBEEF, 4);   // a new client world: its rebind is taken at once
        rig.Client.Start();
        rig.Pump();
        Assert.Equal(0xBEEFul, rig.Server.Binding.ClientNonce);
        Assert.Equal(rig.Server.Binding, rig.Client.Binding);
        rig.Submit(TransportOp.Apply, lease: 1000, request: Requests.Lens(durationMs: 60000));
        rig.Tick();
        Assert.True(Last(rig).Ok);
        var binding = rig.Server.Binding;
        var welcomes = rig.Count(CameraMessage.Welcome);
        // a client churning Hellos with new nonces in the same second: no Welcome, no new token, the lease stays
        for (ulong n = 1; n <= 50; n++) rig.Server.Receive(CameraMessage.Hello, HelloFrom(0xD000 + n));
        Assert.Equal(binding, rig.Server.Binding);
        Assert.Equal(welcomes, rig.Count(CameraMessage.Welcome));
        Assert.Empty(rig.Ended);
        rig.Now += 999;
        rig.Server.Receive(CameraMessage.Hello, HelloFrom(0xE001));
        Assert.Equal(binding, rig.Server.Binding);
        Assert.Equal(welcomes, rig.Count(CameraMessage.Welcome));
        rig.Now += 1;   // a second after the last rebind: the next one is taken
        rig.Server.Receive(CameraMessage.Hello, HelloFrom(0xE002));
        Assert.Equal(0xE002ul, rig.Server.Binding.ClientNonce);
        Assert.NotEqual(binding.Token, rig.Server.Binding.Token);
        Assert.Equal(welcomes + 1, rig.Count(CameraMessage.Welcome));
        Assert.Contains(rig.Ended, e => e.Lease == 1000 && e.EndReason == CameraEndReasons.PeerDisconnected);
        rig.Server.Receive(CameraMessage.Hello, HelloFrom(0xE003));
        Assert.Equal(0xE002ul, rig.Server.Binding.ClientNonce);
    }

    [Fact]
    public void A_repeated_Hello_gets_the_same_Welcome_at_most_once_a_second()
    {
        var rig = Bound();
        var hello = rig.SentToServer.First(m => m.Id == CameraMessage.Hello).Body;
        var welcome = rig.SentToClient.First(m => m.Id == CameraMessage.Welcome).Body;
        var binding = rig.Server.Binding;
        // the Welcome of the bind went out this millisecond: replays of the same Hello are not an amplifier
        for (var i = 0; i < 50; i++) rig.Server.Receive(CameraMessage.Hello, hello);
        Assert.Equal(1, rig.Count(CameraMessage.Welcome));
        rig.Now += 999;
        rig.Server.Receive(CameraMessage.Hello, hello);
        Assert.Equal(1, rig.Count(CameraMessage.Welcome));
        rig.Now += 1;
        for (var i = 0; i < 50; i++) rig.Server.Receive(CameraMessage.Hello, hello);
        Assert.Equal(2, rig.Count(CameraMessage.Welcome));
        Assert.Equal(welcome, rig.SentToClient.Last(m => m.Id == CameraMessage.Welcome).Body);   // still idempotent: the same Welcome
        Assert.Equal(binding, rig.Server.Binding);
    }
}
