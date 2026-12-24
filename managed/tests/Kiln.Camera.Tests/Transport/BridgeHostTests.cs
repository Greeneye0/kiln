// SPDX-License-Identifier: MIT
// S8: the camera transport bridge (CameraBridgeHost) with no game: a dedicated server's bridge and a guest client's bridge
// joined by a fake network, or one hosting client's bridge; native kiln.camera's LOCAL endpoint is a fake that answers
// when the test says. What a server request becomes on each route, the refusals and their reasons, the answers' scope
// and frame, the client's own end, peers that leave, and that the channel is Kiln's whatever mod's code runs.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.CameraTransport;
using Xunit;

namespace Kiln.CameraTests.Transport;

internal sealed class FakeNet : ICameraNet
{
    public bool Available { get; set; } = true;
    public readonly List<CameraPeerView> Peers = [];
    public CameraPeerView? Link;
    public readonly List<(object Peer, CameraMessage Id, byte[] Body)> Sent = [];
    public Action<object, ushort, byte[]>? Deliver;  // where a sent message arrives
    public int Opened;
    public ModContext? OpenedUnder = HostAccess.CreateContext(new ModInfo("sentinel", "sentinel", "1.0.0", "none"), 1, "none");

    public int Open(CameraRawHandler onRaw)
    {
        Opened++;
        OpenedUnder = ModContext.CurrentMod;
        return CameraWireAbi.MaxBody;
    }

    public IReadOnlyList<CameraPeerView> ServerPeers() => Peers.ToList();
    public CameraPeerView? ServerLink() => Link;

    public bool Send(object peer, ushort message, ReadOnlySpan<byte> body)
    {
        var bytes = body.ToArray();
        Sent.Add((peer, (CameraMessage)message, bytes));
        Deliver?.Invoke(peer, message, bytes);
        return true;
    }

    public bool IsClient { get; set; }
    public bool IsHosting { get; set; }
    public uint LocalPlayer { get; set; }
    public uint ServerWorld { get; set; }
    public uint ClientWorld { get; set; }
}

internal sealed class FakeLocal : ICameraLocalNative
{
    public ulong Caps = CameraWireAbi.RemoteParts;
    public int Rc;
    public int? EndRc;
    public readonly List<(string Op, ulong Owner, ulong Lease, CameraWireRequest? Request, nint Key)> Calls = [];
    public readonly List<ulong> Owners = [];
    // Owners far above the TestKit backend's (1001, 1002, ...): LocalEndpoint records these in
    // CameraBridgeStartup.RemoteOwners for the whole process, and a harness mod's lease must not read FromServer.
    private ulong _lease = 100, _owner = 0x7F00_0000_0000_0000;

    public ulong LocalCaps() => Caps;

    public ulong OwnerFor(ulong ownerToken)
    {
        Owners.Add(ownerToken);
        return ++_owner;
    }

    public int Apply(ulong owner, CameraWireRequest request, nint key, out ulong lease)
    {
        lease = Rc == 0 ? ++_lease : 0;
        Calls.Add(("apply", owner, lease, request, key));
        return Rc;
    }

    public int Update(ulong owner, ulong lease, byte timing, CameraWireRequest request, nint key)
    {
        Calls.Add((timing == CameraWireAbi.TimingRestart ? "update-restart" : "update", owner, lease, request, key));
        return Rc;
    }

    public int End(ulong owner, ulong lease, nint key)
    {
        Calls.Add(("end", owner, lease, null, key));
        return EndRc ?? Rc;
    }

    public readonly List<(ulong Owner, ulong Lease, WireKick Kick)> Kicks = [];

    public void Kick(ulong owner, ulong lease, in WireKick kick) => Kicks.Add((owner, lease, kick));
}

public sealed class BridgeHostTests
{
    private const uint Guest = 5, Host = 9;
    private long _now = 1000;
    private ulong _random = 0x1000;
    private readonly List<TransportResult> _results = [];
    private readonly List<RemoteEnded> _ended = [];

    private CameraBridgeHost NewHost(FakeNet net, FakeLocal local) => new(net, local, () => _now, () => ++_random, CameraWireAbi.MaxBody, _ended.Add);

    private static CameraWireRequest Lens(uint ms = 5000, int priority = 0) => new()
    {
        Parts = CameraWireAbi.PartLens, InputPolicy = CameraWireAbi.VisualOnly, DurationMs = ms, Priority = priority,
        LensSource = CameraWireAbi.LensConstant, FovDegrees = 70,
    };

    // A dedicated server's bridge and a guest's bridge on one fake link.
    private sealed class Pair
    {
        public readonly FakeNet ServerNet = new() { ServerWorld = 1 };
        public readonly FakeNet ClientNet = new() { IsClient = true, ClientWorld = 3, LocalPlayer = Guest };
        public readonly FakeLocal ServerLocal = new(), ClientLocal = new();
        public readonly object PeerKey = new(), LinkKey = new();
        public CameraBridgeHost Server = null!, Client = null!;
        public bool UpLost;  // the client's messages to the server are lost (a hitch, a loading screen)

        public void Connect(NetPeerState state = NetPeerState.Ready, bool channel = true)
        {
            ServerNet.Peers.Clear();
            ServerNet.Peers.Add(new CameraPeerView(PeerKey, 0x101, state, Guest, channel, false));
            ClientNet.Link = new CameraPeerView(LinkKey, uint.MaxValue, state, 0, channel, false);
            ServerNet.Deliver = (_, id, body) => Client.OnRaw(LinkKey, false, id, body);
            ClientNet.Deliver = (_, id, body) =>
            {
                if (!UpLost) Server.OnRaw(PeerKey, true, id, body);
            };
        }

        public void Pump(int n = 1)
        {
            for (var i = 0; i < n; i++)
            {
                Server.ServerPump();
                Client.ClientPump();
            }
        }
    }

    private Pair NewPair(NetPeerState state = NetPeerState.Ready, bool channel = true, ulong clientCaps = CameraWireAbi.RemoteParts)
    {
        var p = new Pair();
        p.ClientLocal.Caps = clientCaps;
        p.Server = NewHost(p.ServerNet, p.ServerLocal);
        p.Client = NewHost(p.ClientNet, p.ClientLocal);
        p.Connect(state, channel);
        p.Pump(2);  // the peer is seen, the client says Hello, the server welcomes it
        return p;
    }

    // completes every native LOCAL call the client's fake has not answered yet
    private static void Answer(CameraBridgeHost host, FakeLocal local, bool ok = true, ushort reason = 0, ulong frame = 9, int from = 0)
    {
        foreach (var c in local.Calls.Skip(from)) host.LocalDone(c.Key, new NativeOutcome(ok, reason, ok ? CameraWireAbi.CommitClientFrame : CameraWireAbi.CommitNone, 0, frame));
    }

    [Fact]
    public void A_vanilla_guest_is_refused_RequiresKilnClient_at_the_next_pump_never_inside_submit()
    {
        var p = NewPair(NetPeerState.Vanilla, channel: false);
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        Assert.Empty(_results);
        p.Pump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.RequiresKilnClient, 7ul, 1ul), (r.Ok, r.Reason, r.Lease, r.Revision));
        Assert.Contains("does not run Kiln", r.Diagnostic);
        Assert.DoesNotContain(p.ServerNet.Sent, s => s.Id is CameraMessage.Apply);
    }

    [Fact]
    public void A_Kiln_guest_without_the_camera_channel_is_RequiresKilnClient_too()
    {
        var p = NewPair(NetPeerState.Ready, channel: false);
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.RequiresKilnClient), (r.Ok, r.Reason));
        Assert.Contains("without kiln.camera", r.Diagnostic);
    }

    [Fact]
    public void A_guest_whose_client_lacks_the_part_is_refused_ClientCapability()
    {
        var p = NewPair(clientCaps: CameraWireAbi.CapLocalPose | CameraWireAbi.CapLocalProfile);  // no camera.local_fov
        Assert.Equal(ServerBindingState.Bound, p.Server.BindingOf(Guest)!.State);
        Assert.True(p.Server.Caps(Guest, out var caps));
        Assert.Equal(CameraWireAbi.CapLocalPose | CameraWireAbi.CapLocalProfile, caps);
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.ClientCapability), (r.Ok, r.Reason));
        Assert.Empty(p.ClientLocal.Calls);
    }

    [Fact]
    public void A_player_with_no_connection_here_is_PeerUnavailable()
    {
        var p = NewPair();
        Assert.False(p.Server.Caps(77, out _));
        p.Server.Submit(11, TransportOp.Apply, 7, 1, 77, Lens(), _results.Add);
        p.Pump();
        Assert.Equal((false, CameraReasons.PeerUnavailable), (_results[0].Ok, _results[0].Reason));
        // an End or an Update of a lease with no route: nothing left to end / the connection is gone
        p.Server.Submit(11, TransportOp.End, 8, 1, 0, null, _results.Add);
        p.Server.Submit(11, TransportOp.UpdatePreserve, 8, 2, 0, Lens(), _results.Add);
        p.Pump();
        Assert.Equal((true, CameraWireAbi.FlagAlreadyEnded), (_results[1].Ok, _results[1].Flags));
        Assert.Equal((false, CameraReasons.PeerUnavailable), (_results[2].Ok, _results[2].Reason));
    }

    [Fact]
    public void A_guests_apply_is_Ok_only_on_its_clients_frame_and_end_releases_it()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        var call = Assert.Single(p.ClientLocal.Calls);
        Assert.Equal("apply", call.Op);
        Assert.True(call.Request!.SameAs(Lens()));  // the request crossed the wire unchanged
        Assert.Empty(_results);
        Answer(p.Client, p.ClientLocal, frame: 42);
        p.Pump(2);
        var r = Assert.Single(_results);
        Assert.Equal((true, CameraWireAbi.CommitClientFrame, 42ul, 7ul, 1ul), (r.Ok, r.Scope, r.Frame, r.Lease, r.Revision));
        Assert.Equal(7ul, p.Client.ClientBinding!.ActiveLease);
        // update with a restarted timeline, then end
        p.Server.Submit(11, TransportOp.UpdateRestart, 7, 2, Guest, Lens(9000), _results.Add);
        p.Pump();
        Assert.Equal("update-restart", p.ClientLocal.Calls[^1].Op);
        Assert.Equal(call.Lease, p.ClientLocal.Calls[^1].Lease);
        Answer(p.Client, p.ClientLocal, frame: 43, from: 1);
        p.Pump(2);
        Assert.Equal((true, 2ul, 43ul), (_results[1].Ok, _results[1].Revision, _results[1].Frame));
        p.Server.Submit(11, TransportOp.End, 7, 2, 0, null, _results.Add);
        p.Pump();
        Assert.Equal(("end", call.Lease), (p.ClientLocal.Calls[^1].Op, p.ClientLocal.Calls[^1].Lease));
        Answer(p.Client, p.ClientLocal, frame: 44, from: 2);
        p.Client.LocalChanged(call.Lease, 3, CameraEndReasons.Released, 0, 44);  // its own ENDED: not the client's own end
        p.Pump(2);
        Assert.True(_results[2].Ok);
        Assert.Empty(_ended);
        Assert.Equal(0ul, p.Client.ClientBinding!.ActiveLease);
    }

    // A follow camera with BySpeed, Lead or Tilt, from submit to the client's native call. A client of a Kiln from before
    // 33.28 offers neither motion nor tilt and gets the plain profile.
    [Theory]
    [InlineData(CameraWireAbi.RemoteParts, true)]
    [InlineData(CameraWireAbi.CapLocalPose | CameraWireAbi.CapLocalFov | CameraWireAbi.CapLocalProfile | CameraWireAbi.CapLocalShake, false)]
    public void A_guest_gets_a_camera_that_moves_and_tilts_as_far_as_its_Kiln_reads_it(ulong clientCaps, bool moves)
    {
        var p = NewPair(clientCaps: clientCaps);
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Requests.Tilt(), _results.Add);
        p.Pump();
        var call = Assert.Single(p.ClientLocal.Calls);
        Assert.True(call.Request!.SameAs(moves ? Requests.Tilt() : Requests.Profile()));
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        Assert.True(Assert.Single(_results).Ok);
    }

    [Fact]
    public void The_hosts_own_player_gets_a_camera_that_moves_and_tilts()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Requests.Tilt(), _results.Add);
        host.ServerPump();
        host.ClientPump();
        Assert.True(Assert.Single(local.Calls).Request!.SameAs(Requests.Tilt()));
        Answer(host, local);
        host.ClientPump();
        host.ServerPump();
        Assert.True(Assert.Single(_results).Ok);
    }

    // The same from the mod's own request to what the player's native camera is given, each part by itself, over a link that pads
    // like the game's. Then an update takes the parts away and another brings them back.
    [Theory]
    [InlineData("speed")]
    [InlineData("lead")]
    [InlineData("tilt")]
    [InlineData("tremble")]
    [InlineData("all")]
    public void What_a_mod_asks_of_a_moving_camera_is_what_the_players_native_camera_gets(string what)
    {
        CameraSpeedRow[] rows = [new(0, -1), new(20), new(45, 2.5f, 14)], trembles = [new(20), new(45) { TrembleMetres = 0.03f }];
        var plain = new CameraProfile(new EntityId(77), 8, new Vector3(0, 1.2f, 0), OffsetWorldY: 2);
        var moving = what switch
        {
            "speed" => plain with { BySpeed = rows },
            "lead" => plain with { Lead = new CameraLead { Seconds = -0.5f } },
            "tilt" => plain with { Tilt = new CameraTilt() },
            "tremble" => plain with { BySpeed = trembles, TrembleHz = 12 },
            _ => plain with { BySpeed = [.. rows, new(60, 3, 20) { TrembleMetres = 0.1f }], Lead = new CameraLead(), Tilt = new CameraTilt { DegreesPerTurnRate = -0.1f } },
        };

        var current = NewPair();
        var older = NewPair(clientCaps: CameraWireAbi.CapLocalPose | CameraWireAbi.CapLocalFov | CameraWireAbi.CapLocalProfile | CameraWireAbi.CapLocalShake);
        foreach (var (p, gets) in new[] { (current, moving), (older, plain) })
        {
            p.ServerNet.Deliver = (_, id, body) => p.Client.OnRaw(p.LinkKey, false, id, Rig.GamePad(body));
            _results.Clear();
            Send(p.Server, TransportOp.Apply, 1, Guest, moving);
            Send(p.Server, TransportOp.UpdatePreserve, 2, Guest, plain);
            Send(p.Server, TransportOp.UpdateRestart, 3, Guest, moving);
            Assert.Equal([Given(gets), Given(plain), Given(gets)], p.ClientLocal.Calls.Select(c => Native(c.Request!)));

            void Send(CameraBridgeHost server, TransportOp op, ulong revision, uint player, CameraProfile profile)
            {
                server.Submit(11, op, 7, revision, player, Asked(profile, player), _results.Add);
                p.Pump();
                Answer(p.Client, p.ClientLocal, from: p.ClientLocal.Calls.Count - 1);
                p.Pump(2);
                Assert.True(_results[^1].Ok && _results.Count == (int)revision, $"{op}: {_results[^1].Reason} {_results[^1].Diagnostic}");
            }
        }

        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Asked(moving, Host), _results.Add);
        host.ClientPump();
        Assert.Equal(Given(moving), Native(Assert.Single(local.Calls).Request!));

        // the mod's call, as native kiln.camera hands it to the bridge
        static unsafe CameraWireRequest Asked(CameraProfile profile, uint player)
        {
            var q = CameraRequests.Build(new CameraOverride(Profile: profile), CameraEndpoint.Remote, new EntityId(player), "test").Request;
            return CameraNativeWire.FromNative(&q);
        }

        // what the bridge gives the player's native camera, and what that has to be: the mod's own request for a local camera
        static string Native(CameraWireRequest request) => Bytes(CameraNativeWire.ToNative(request, []));

        static string Given(CameraProfile profile)
        {
            var q = CameraRequests.Build(new CameraOverride(Profile: profile), CameraEndpoint.Local, EntityId.None, "test").Request;
            (q.Size, q.Profile.Size) = ((uint)Unsafe.SizeOf<CameraNative.Request>(), (uint)Unsafe.SizeOf<CameraNative.Profile>());   // Camera.Prepared
            return Bytes(q);
        }

        static string Bytes(CameraNative.Request q) => Convert.ToHexString(MemoryMarshal.AsBytes(new ReadOnlySpan<CameraNative.Request>(in q)));
    }

    // Past the route the wire's own checks still stand: nothing leaves the server for a request its player could not read.
    [Theory]
    [InlineData("motion without a profile")]
    [InlineData("tilt without a profile")]
    [InlineData("a lead that is no number")]
    [InlineData("a tremble without end")]
    public void A_moving_camera_with_wrong_parts_or_numbers_never_leaves_the_server(string what)
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, what switch
        {
            "motion without a profile" => Requests.Motion() with { Parts = CameraWireAbi.PartMotion },
            "tilt without a profile" => Requests.Tilt() with { Parts = CameraWireAbi.PartMotion | CameraWireAbi.PartTilt },
            "a lead that is no number" => Requests.Motion() with { LeadSeconds = float.NaN },
            _ => Requests.Tilt() with { TrembleHz = float.PositiveInfinity },
        }, _results.Add);
        p.Pump(2);
        Assert.Equal((false, CameraReasons.MalformedRemote), (Assert.Single(_results).Ok, _results[0].Reason));
        Assert.DoesNotContain(p.ServerNet.Sent, s => s.Id == CameraMessage.Apply);
        Assert.Empty(p.ClientLocal.Calls);
        Assert.Throws<ArgumentException>(() => p.Server.Submit(11, TransportOp.Apply, 8, 1, Guest, Requests.Tilt() with { Parts = Requests.Tilt().Parts | 128 }, _results.Add));   // a part no Kiln knows
    }

    // 0.2.0-dev.33.28: Camera.Kick on a server's lease, on a guest's client and on the host's own.
    [Fact]
    public void A_push_reaches_the_native_lease_that_shows_the_guests_camera()
    {
        var p = NewPair();
        Assert.Equal(CameraReasons.UnknownLease, p.Server.Kick(11, 7, Requests.Beat));   // no such lease here
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        Assert.True(Assert.Single(_results).Ok);
        Assert.Equal(CameraReasons.None, p.Server.Kick(11, 7, Requests.Beat));
        p.Pump();
        var call = Assert.Single(p.ClientLocal.Calls);
        Assert.Equal((call.Owner, call.Lease, Requests.Beat), Assert.Single(p.ClientLocal.Kicks));   // under the client's own owner and lease
        Assert.Empty(p.ServerLocal.Kicks);
        Assert.Equal(CameraReasons.UnknownLease, p.Server.Kick(12, 7, Requests.Beat));   // another mod's
        p.Pump(3);
        Assert.Single(p.ClientLocal.Kicks);
        Assert.Single(_results);
        Assert.Empty(_ended);
    }

    [Fact]
    public void A_push_for_the_hosts_own_player_waits_for_its_client_world_behind_the_request()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Lens(), _results.Add);
        Assert.Equal(CameraReasons.None, host.Kick(11, 7, Requests.Beat));
        Assert.Empty(local.Kicks);   // the client world's step plays it, not the server's
        host.ServerPump();
        host.ClientPump();
        var call = Assert.Single(local.Calls);
        Assert.Equal((call.Owner, call.Lease, Requests.Beat), Assert.Single(local.Kicks));
        local.Caps = CameraWireAbi.RemoteParts & ~CameraWireAbi.CapLocalKick;   // its row is off
        Assert.Equal(CameraReasons.ClientCapability, host.Kick(11, 7, Requests.Beat));
        local.Caps = CameraWireAbi.RemoteParts;
        Answer(host, local);
        host.ClientPump();
        host.ServerPump();
        host.Submit(11, TransportOp.End, 7, 1, 0, null, _results.Add);
        host.ServerPump();
        host.ClientPump();
        Answer(host, local, from: 1);
        host.ClientPump();
        host.ServerPump();
        Assert.Equal(CameraReasons.UnknownLease, host.Kick(11, 7, Requests.Beat));
        host.ClientPump();
        Assert.Single(local.Kicks);
        Assert.Empty(net.Sent);
    }

    [Fact]
    public void The_client_ending_a_lease_by_itself_reaches_the_server_as_transport_ended()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        var local = p.ClientLocal.Calls[0].Lease;
        p.Client.LocalChanged(local, 3, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable, 50);
        p.Pump(2);
        var e = Assert.Single(_ended);
        Assert.Equal((7ul, 1ul, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable), (e.Lease, e.Revision, e.EndReason, e.Reason));
    }

    [Fact]
    public void Two_server_authors_get_two_client_owners_and_a_token_flood_is_capped()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(priority: 0), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.Server.Submit(22, TransportOp.Apply, 8, 1, Guest, Lens(priority: 100), _results.Add);
        p.Pump();
        Assert.Equal(2, p.ClientLocal.Owners.Distinct().Count());
        Assert.NotEqual(p.ClientLocal.Calls[0].Owner, p.ClientLocal.Calls[1].Owner);
        // both are a remote author's: Camera.InfoOf reads their leases FromServer
        Assert.All(p.ClientLocal.Calls.Take(2), c => Assert.True(CameraBridgeStartup.RemoteOwners.ContainsKey(c.Owner)));
        // the endpoint alone: a client never makes more than 32 native owners, whatever tokens a server sends
        var local = new FakeLocal();
        var endpoint = new LocalEndpoint(local);
        var refused = 0;
        for (ulong t = 1; t <= 40; t++)
            if (endpoint.Start(new RemoteRequest(CameraMessage.Apply, t, 1000 + t, 1, t, 0, Lens())) == CameraReasons.ResourceBusy) refused++;
        Assert.Equal(LocalEndpoint.MaxOwners, local.Owners.Count);
        Assert.Equal(8, refused);
    }

    [Fact]
    public void An_aim_update_waits_for_its_native_deadline_result_instead_of_abandoning_the_revision()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.Server.Submit(11, TransportOp.UpdateRestart, 7, 2, Guest,
            Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo }, _results.Add);
        p.Pump();
        _now += ClientBinding.FrameDeadlineMs;  // managed clock reached 1 s just before the native result
        p.Pump(2);
        Assert.Single(_results);
        Answer(p.Client, p.ClientLocal, from: 1, frame: 75);
        p.Pump(2);
        Assert.Equal((true, 2ul, 75ul), (_results[1].Ok, _results[1].Revision, _results[1].Frame));
        Assert.Equal(2ul, p.Client.ClientBinding!.ActiveRevision);
    }

    [Fact]
    public void Aim_to_visual_update_also_needs_the_native_result_at_the_deadline()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest,
            Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo }, _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.Server.Submit(11, TransportOp.UpdateRestart, 7, 2, Guest, Lens(), _results.Add);
        p.Pump();
        _now += ClientBinding.FrameDeadlineMs;
        p.Pump(2);
        Assert.Single(_results);
        Answer(p.Client, p.ClientLocal, from: 1, frame: 76);
        p.Pump(2);
        Assert.Equal((true, 2ul, 76ul), (_results[1].Ok, _results[1].Revision, _results[1].Frame));
        Assert.Equal(2ul, p.Client.ClientBinding!.ActiveRevision);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData((int)CameraMessage.Ack)]
    [InlineData((int)CameraMessage.Ended)]
    public void Aim_supersession_retires_the_old_route_even_when_one_reply_is_lost(int lost)
    {
        var p = NewPair();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, aim, _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        Assert.True(Assert.Single(_results).Ok);
        var previous = Assert.Single(p.ClientLocal.Calls);
        p.ClientNet.Deliver = (_, id, body) =>
        {
            if (id != lost) p.Server.OnRaw(p.PeerKey, true, id, body);
        };
        p.Server.Submit(12, TransportOp.Apply, 8, 1, Guest, aim with { Priority = 100 }, _results.Add);
        p.Pump();
        p.Client.LocalChanged(previous.Lease, 3, CameraEndReasons.Superseded, CameraReasons.None, 42);
        Answer(p.Client, p.ClientLocal, from: 1, frame: 42);
        p.Pump(2);
        Assert.Equal(8ul, p.Client.ClientBinding!.ActiveLease);
        Assert.Equal(1, p.Server.RouteCount);
        var ended = Assert.Single(_ended);
        Assert.Equal((7ul, CameraEndReasons.Superseded), (ended.Lease, ended.EndReason));
        Assert.Equal(lost == (int)CameraMessage.Ack ? 1 : 2, _results.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_end_before_the_retried_ACK_retires_the_confirmed_revision_once(bool update)
    {
        var p = NewPair();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        if (update)
        {
            p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
            p.Pump();
            Answer(p.Client, p.ClientLocal);
            p.Pump(2);
        }
        var revision = update ? 2ul : 1ul;
        p.Server.Submit(11, update ? TransportOp.UpdateRestart : TransportOp.Apply, 7, revision, Guest, aim, _results.Add);
        p.Pump();
        p.UpLost = true;
        Answer(p.Client, p.ClientLocal, frame: 42, from: _results.Count);
        p.Pump(2);
        p.UpLost = false;
        Assert.True(CameraWire.TryAck(p.ClientNet.Sent.Last(m => m.Id == CameraMessage.Ack).Body, out var ack));
        var h = ack.Header with { RequestId = 0 };
        foreach (var stale in new[] { h with { OwnerToken = h.OwnerToken + 1 }, h with { Serial = h.Serial + 1 },
            h with { Revision = h.Revision + 1 }, h with { Lease = h.Lease + 1 } })
            p.Server.OnRaw(p.PeerKey, true, (ushort)CameraMessage.Ended,
                CameraWire.Ended(new EndedMessage(stale, CameraEndReasons.Expired, 0, 0)));
        p.Client.LocalChanged(p.ClientLocal.Calls[^1].Lease, 3, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable, 43);
        p.Pump(2);
        Assert.Empty(_ended); // Ended alone cannot prove the frame or interrupt the previous revision.
        Assert.Equal(update ? 1 : 0, _results.Count);
        p.ClientNet.Deliver = (_, id, body) =>
        {
            if (id == (ushort)CameraMessage.Ack) p.Server.OnRaw(p.PeerKey, true, id, body);
        };
        _now += ServerBinding.RetryIntervalMs;
        p.Pump(2);
        Assert.Equal((true, revision, 42ul), (_results[^1].Ok, _results[^1].Revision, _results[^1].Frame));
        Assert.Equal(0, p.Server.RouteCount);
        Assert.Equal(new RemoteEnded(7, revision, CameraEndReasons.TargetLost, CameraReasons.TargetUnavailable, 43), Assert.Single(_ended));
        var ended = p.ClientNet.Sent.Last(m => m.Id == CameraMessage.Ended);
        p.Server.OnRaw(p.PeerKey, true, (ushort)ended.Id, ended.Body);
        p.Pump();
        Assert.Single(_ended);
    }

    [Fact]
    public void Aim_withdrawal_after_a_lost_handover_releases_the_new_holder()
    {
        var p = NewPair();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, aim, _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.UpLost = true; // both the end of 7 and the ACK for 8 are lost
        p.Server.Submit(12, TransportOp.Apply, 8, 1, Guest, aim with { Priority = 100 }, _results.Add);
        p.Pump();
        p.Client.LocalChanged(p.ClientLocal.Calls[0].Lease, 3, CameraEndReasons.Superseded, 0, 42);
        Answer(p.Client, p.ClientLocal, from: 1, frame: 42);
        _now += ServerBinding.HeartbeatIntervalMs;
        p.Pump(2);
        Assert.Equal(8ul, p.Client.ClientBinding!.ActiveLease); // still waiting for its ACK
        p.ServerNet.Deliver = (_, id, body) =>
        {
            if (id != (ushort)CameraMessage.End) p.Client.OnRaw(p.LinkKey, false, id, body);
        };
        p.UpLost = false;
        p.Server.Submit(12, TransportOp.End, 8, 1, Guest, null, _results.Add);
        _now += ServerBinding.HeartbeatIntervalMs;
        p.Pump(2); // the heartbeat now covers the lost End and names the already superseded 7
        Assert.Equal(0ul, p.Client.ClientBinding.ActiveLease);
        Assert.Equal(("end", p.ClientLocal.Calls[1].Lease), (p.ClientLocal.Calls[^1].Op, p.ClientLocal.Calls[^1].Lease));
        Assert.Equal(7ul, Assert.Single(_ended).Lease); // the client repeated the missing end notice
        Assert.Equal(0, p.Server.RouteCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Aim_withdrawn_in_the_host_queue_never_starts_on_resume(bool update, bool timeout)
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        if (update)
        {
            host.Submit(11, TransportOp.Apply, 7, 1, Host, Lens(60000), _results.Add);
            host.ClientPump();
            Answer(host, local);
            host.ClientPump();
            host.ServerPump();
        }
        var before = local.Calls.Count;
        host.Submit(11, update ? TransportOp.UpdateRestart : TransportOp.Apply, 7, update ? 2ul : 1ul, Host,
            Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo }, _results.Add);
        if (timeout) _now += HostSelfRoute.AnswerDeadlineMs;
        else host.Submit(11, TransportOp.End, 7, 1, Host, null, _results.Add);
        host.ServerPump();
        local.EndRc = 5; // a full native queue cannot undo a stale start immediately
        host.ClientPump();
        Assert.DoesNotContain(local.Calls.Skip(before), c => c.Op != "end");
        if (update) Assert.Equal(("end", local.Calls[0].Lease), (local.Calls[^1].Op, local.Calls[^1].Lease));
        local.EndRc = 0;
        host.ClientPump();
        Answer(host, local, from: before);
        host.ClientPump();
        host.ServerPump();
        Assert.Equal(0, host.RouteCount);
        Assert.Equal(timeout ? CameraReasons.TransportTimeout : CameraReasons.Cancelled, _results[before].Reason);
    }

    [Fact]
    public void Aim_is_released_on_the_client_when_the_host_server_world_changes_first()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo }, _results.Add);
        host.ClientPump();
        var applied = Assert.Single(local.Calls);
        Answer(host, local);
        host.ClientPump();
        host.ServerPump();
        Assert.True(Assert.Single(_results).Ok);
        net.ServerWorld++;
        host.ClientPump(); // do not wait for a server tick to release the old local input
        Assert.Equal(("end", applied.Lease), (local.Calls[^1].Op, local.Calls[^1].Lease));
        host.ServerPump();
        host.ClientPump();
        Assert.Equal(2, local.Calls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Aim_cleanup_retries_a_full_native_end_queue_even_after_disconnect(bool disconnect)
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest,
            Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo }, _results.Add);
        p.Pump();
        var applied = Assert.Single(p.ClientLocal.Calls);
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.ClientLocal.Rc = 5; // KILN_ERR_BUFFER_TOO_SMALL from Core::end
        if (disconnect) p.ClientNet.Link = null;
        else p.Server.Submit(11, TransportOp.End, 7, 1, 0, null, _results.Add);
        p.Pump();
        Assert.Equal(2, p.ClientLocal.Calls.Count);
        p.ClientLocal.Rc = 0;
        p.Pump(2);
        Assert.Equal(3, p.ClientLocal.Calls.Count);
        Assert.All(p.ClientLocal.Calls.Skip(1), c => Assert.Equal(("end", applied.Owner, applied.Lease), (c.Op, c.Owner, c.Lease)));
        Answer(p.Client, p.ClientLocal, from: 2);
        p.Pump(2);
        Assert.Equal(0ul, p.Client.ClientBinding?.ActiveLease ?? 0);
        Assert.Equal(3, p.ClientLocal.Calls.Count);
    }

    [Theory]
    [InlineData(10u, 2u, 2u)]
    [InlineData(Host, 3u, 2u)]
    [InlineData(Host, 2u, 3u)]
    public void Queued_aim_does_not_follow_a_replacement_host_player_or_world(uint player, uint client, uint server)
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        host.Submit(11, TransportOp.Apply, 7, 1, Host, aim, _results.Add);
        net.LocalPlayer = player;
        net.ClientWorld = client;
        net.ServerWorld = server;
        host.ClientPump();  // the first step of the new client can run before the server sees the change
        host.ServerPump();
        Assert.Empty(local.Calls);
        Assert.False(Assert.Single(_results).Ok);
        Assert.Equal(0, host.RouteCount);
        host.Submit(11, TransportOp.Apply, 8, 1, player, aim, _results.Add);
        host.ClientPump();
        Assert.Equal(aim, Assert.Single(local.Calls).Request);
    }

    [Fact]
    public void Aim_cannot_be_refused_by_an_old_bindings_retried_End()
    {
        var p = NewPair();
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, aim, _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.ClientLocal.EndRc = 5;  // full queue
        p.Server.Submit(11, TransportOp.End, 7, 1, 0, null, _results.Add);
        p.Pump();
        Assert.True(CameraWire.TryHeaderOnly(p.ServerNet.Sent.Last(m => m.Id == CameraMessage.End).Body, CameraWireAbi.MaxBody, out var end));
        Assert.True(CameraWire.TryWelcome(p.ServerNet.Sent.Last(m => m.Id == CameraMessage.Welcome).Body, out var w));
        var b = p.Client.ClientBinding!.Binding with { Token = w.Token + 1 };
        p.Client.OnRaw(p.LinkKey, false, (ushort)CameraMessage.Welcome, CameraWire.Welcome(w with { Token = b.Token }));
        var h = new WireHeader(b, 1, 8, 1, end.Serial, 1);
        p.Client.OnRaw(p.LinkKey, false, (ushort)CameraMessage.Apply, CameraWire.Mutation(CameraMessage.Apply, h, 0, aim, CameraWireAbi.MaxBody)!);
        p.ClientLocal.EndRc = 2;  // old local lease is gone on retry
        p.Client.ClientPump();
        Assert.Equal("apply", p.ClientLocal.Calls[^1].Op);
        Assert.Single(p.ClientNet.Sent, m => m.Id == CameraMessage.Ack);  // only the first Apply
        Answer(p.Client, p.ClientLocal, frame: 43, from: p.ClientLocal.Calls.Count - 1);
        p.Client.ClientPump();
        Assert.Equal(8ul, p.Client.ClientBinding.ActiveLease);
    }

    [Fact]
    public void A_new_binding_cannot_confirm_aim_from_the_previous_bindings_queued_frame()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal, frame: 42);
        // A replacement Welcome, then serial one again in that binding, before ClientPump drains the old done.
        Assert.True(CameraWire.TryWelcome(p.ServerNet.Sent.Last(m => m.Id == CameraMessage.Welcome).Body, out var w));
        var b = p.Client.ClientBinding!.Binding with { Token = w.Token + 1 };
        p.Client.OnRaw(p.LinkKey, false, (ushort)CameraMessage.Welcome, CameraWire.Welcome(w with { Token = b.Token }));
        var h = new WireHeader(b, 1, 8, 1, 1, 1);
        var aim = Requests.Profile() with { InputPolicy = CameraWireAbi.AimToo };
        p.Client.OnRaw(p.LinkKey, false, (ushort)CameraMessage.Apply, CameraWire.Mutation(CameraMessage.Apply, h, 0, aim, CameraWireAbi.MaxBody)!);
        p.Client.ClientPump();
        Assert.Contains(p.ClientLocal.Calls, c => c.Op == "end" && c.Lease == p.ClientLocal.Calls[0].Lease);
        Assert.Equal(CameraWireAbi.AimToo, p.ClientLocal.Calls[^1].Request!.InputPolicy);
        Assert.Equal(0ul, p.Client.ClientBinding.ActiveLease);
        Assert.DoesNotContain(p.ClientNet.Sent, m => m.Id == CameraMessage.Ack);
        Answer(p.Client, p.ClientLocal, frame: 43, from: p.ClientLocal.Calls.Count - 1);
        p.Client.ClientPump();
        Assert.Equal(8ul, p.Client.ClientBinding.ActiveLease);
        Assert.True(CameraWire.TryAck(Assert.Single(p.ClientNet.Sent, m => m.Id == CameraMessage.Ack).Body, out var ack));
        Assert.Equal((h, 43ul), (ack.Header, ack.Frame));
    }

    [Fact]
    public void The_hosts_own_player_goes_through_a_local_queue_with_no_packet()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal { Caps = CameraWireAbi.CapLocalFov };
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        Assert.True(host.Caps(Host, out var caps));
        Assert.Equal(CameraWireAbi.CapLocalFov, caps);  // the host's own local rows (G5)
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Lens(), _results.Add);
        Assert.Empty(local.Calls);  // the client world's step takes it, not the server's
        host.ServerPump();
        host.ClientPump();
        Assert.Equal("apply", Assert.Single(local.Calls).Op);
        Answer(host, local, frame: 12);
        host.ClientPump();
        Assert.Empty(_results);
        host.ServerPump();
        var r = Assert.Single(_results);
        Assert.Equal((true, CameraWireAbi.CommitClientFrame, 12ul), (r.Ok, r.Scope, r.Frame));
        Assert.Empty(net.Sent);  // no packet, no handshake
        // the host's local row is off for a part: the local endpoint refuses it ClientCapability
        local.Rc = 3;  // KILN_ERR_UNAVAILABLE
        host.Submit(11, TransportOp.Apply, 8, 1, Host, Lens(), _results.Add);
        host.ServerPump();
        host.ClientPump();
        host.ServerPump();
        Assert.Equal((false, CameraReasons.ClientCapability), (_results[1].Ok, _results[1].Reason));
        // the host's client ends its lease by itself: transport_ended
        local.Rc = 0;
        host.LocalChanged(local.Calls[0].Lease, 3, CameraEndReasons.Expired, 0, 20);
        host.ClientPump();
        host.ServerPump();
        Assert.Equal((7ul, CameraEndReasons.Expired), (Assert.Single(_ended).Lease, _ended[0].EndReason));
        Assert.Empty(net.Sent);
    }

    [Fact]
    public void A_host_route_with_no_client_answer_times_out_MayHaveApplied()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var host = NewHost(net, new FakeLocal());
        host.ServerPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Lens(), _results.Add);
        _now += HostSelfRoute.AnswerDeadlineMs;
        host.ServerPump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.TransportTimeout, true), (r.Ok, r.Reason, r.MayHaveApplied));
    }

    [Fact]
    public void A_peer_whose_handshake_never_finishes_is_refused_Negotiation_after_two_seconds()
    {
        var p = NewPair(NetPeerState.Connecting);
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Assert.Empty(_results);  // it waits: a negotiating peer may still get ready
        _now += ServerBinding.NegotiationTimeoutMs;
        p.Pump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.Negotiation), (r.Ok, r.Reason));
        Assert.DoesNotContain(p.ServerNet.Sent, s => s.Id is CameraMessage.Apply);
    }

    [Fact]
    public void A_guest_that_leaves_ends_its_leases_PeerDisconnected_and_a_new_world_starts_clean()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        p.ServerNet.Peers.Clear();
        p.Pump();
        Assert.Equal((7ul, CameraEndReasons.PeerDisconnected), (Assert.Single(_ended).Lease, _ended[0].EndReason));
        Assert.Null(p.Server.BindingOf(Guest));
        // the server world stops: whatever waited is refused and the next world binds anew
        p.Connect();
        p.Pump(2);
        p.Server.Submit(11, TransportOp.Apply, 8, 1, Guest, Lens(), _results.Add);
        p.ServerNet.ServerWorld = 0;
        p.Pump();
        Assert.Equal((false, CameraReasons.PeerUnavailable), (_results[^1].Ok, _results[^1].Reason));
        Assert.Null(p.Server.BindingOf(Guest));
    }

    // review S8 M1 (its F1, inverted): an Update whose answer never comes times out TransportTimeout with MayHaveApplied;
    // the client is told to let go, so kiln.camera must hear that the active lease ended (TransportTimeout), else it holds
    // the player's slot forever, also after the player left.
    [Fact]
    public void A_guests_update_that_times_out_ends_its_lease_TransportTimeout()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(60000), _results.Add);
        p.Pump();
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        Assert.True(_results[0].Ok);
        p.UpLost = true;
        p.Server.Submit(11, TransportOp.UpdateRestart, 7, 2, Guest, Lens(60000), _results.Add);
        p.Pump();
        Assert.Equal("update-restart", p.ClientLocal.Calls[^1].Op);
        Answer(p.Client, p.ClientLocal, from: 1);
        for (var t = 0; t < 8; t++)
        {
            _now += 500;
            p.Pump();
        }
        var timeout = _results[^1];
        Assert.Equal((false, CameraReasons.TransportTimeout, true, 2ul), (timeout.Ok, timeout.Reason, timeout.MayHaveApplied, timeout.Revision));
        Assert.Contains(p.ServerNet.Sent, s => s.Id == CameraMessage.End);  // the client is told to let go
        var e = Assert.Single(_ended);                                      // and kiln.camera hears the lease ended
        Assert.Equal((7ul, 1ul, CameraEndReasons.TransportTimeout, CameraReasons.TransportTimeout), (e.Lease, e.Revision, e.EndReason, e.Reason));
        p.UpLost = false;
        for (var t = 0; t < 4; t++)
        {
            _now += 1000;
            p.Pump();
        }
        Assert.Equal(0ul, p.Client.ClientBinding!.ActiveLease);
        p.ServerNet.Peers.Clear();  // the player leaves: nothing more to end, no second Ended
        p.Pump(2);
        Assert.Single(_ended);
    }

    // review S8 M1 (its F1b, inverted): the same on the host's own route (its 3 s answer deadline).
    [Fact]
    public void A_host_route_update_that_times_out_ends_its_lease_TransportTimeout()
    {
        var net = new FakeNet { IsClient = true, IsHosting = true, LocalPlayer = Host, ServerWorld = 2, ClientWorld = 2 };
        var local = new FakeLocal();
        var host = NewHost(net, local);
        host.ServerPump();
        host.ClientPump();
        host.Submit(11, TransportOp.Apply, 7, 1, Host, Lens(60000), _results.Add);
        host.ServerPump();
        host.ClientPump();
        Answer(host, local, frame: 5);
        host.ClientPump();
        host.ServerPump();
        Assert.True(_results[0].Ok);
        host.Submit(11, TransportOp.UpdatePreserve, 7, 2, Host, Lens(60000), _results.Add);
        host.ServerPump();  // the client world does not step (a hitch, a loading screen)
        _now += HostSelfRoute.AnswerDeadlineMs;
        host.ServerPump();
        Assert.Equal((false, CameraReasons.TransportTimeout, true), (_results[^1].Ok, _results[^1].Reason, _results[^1].MayHaveApplied));
        var e = Assert.Single(_ended);
        Assert.Equal((7ul, 1ul, CameraEndReasons.TransportTimeout, CameraReasons.TransportTimeout), (e.Lease, e.Revision, e.EndReason, e.Reason));
        host.ClientPump();
        Assert.Contains(local.Calls, c => c.Op == "end");  // the host's client let go of it
        host.ServerPump();
        Assert.Single(_ended);
    }

    // review S8 N1 (its F4, inverted): a refused apply never becomes a lease and a lease the client ended is gone: neither
    // keeps a route, so a mod retrying against a refusing client does not grow the bridge's table.
    [Fact]
    public void Refused_applies_and_ended_leases_keep_no_route()
    {
        var p = NewPair();
        p.Server.Submit(11, TransportOp.Apply, 100, 1, Guest, Lens(60000), _results.Add);  // in flight
        p.Pump();
        for (ulong l = 101; l <= 150; l++) p.Server.Submit(11, TransportOp.Apply, l, 1, Guest, Lens(60000), _results.Add);
        p.Pump();
        Assert.Equal(50, _results.Count(x => x.Reason == CameraReasons.Busy));
        Assert.Equal(1, p.Server.RouteCount);
        Answer(p.Client, p.ClientLocal);
        p.Pump(2);
        Assert.True(_results[^1].Ok);
        var local = p.ClientLocal.Calls[0].Lease;
        p.Client.LocalChanged(local, 3, CameraEndReasons.Expired, 0, 0);  // the client ends it by itself
        p.Pump(2);
        Assert.Single(_ended);
        Assert.Equal(0, p.Server.RouteCount);
    }

    [Fact]
    public void The_channel_and_the_bridge_are_Kilns_whatever_mods_code_starts_them()
    {
        CameraBridgeStartup.Reset();
        try
        {
            var net = new FakeNet { ServerWorld = 1 };
            var mod = HostAccess.CreateContext(new ModInfo("first.caller", "first.caller", "1.0.0", "none"), 77, "none");
            var outer = HostAccess.Current;
            HostAccess.Current = mod;
            ulong bound = 0;
            try
            {
                CameraBridgeStartup.Start(net, new FakeLocal(), owner =>
                {
                    bound = owner;
                    Assert.Null(ModContext.CurrentMod);  // binding runs as Kiln too
                    return 0;
                });
                Assert.Same(mod, ModContext.CurrentMod);  // the caller's context is back afterwards
            }
            finally
            {
                HostAccess.Current = outer;
            }
            Assert.Equal(1, net.Opened);
            Assert.Null(net.OpenedUnder);  // not the first calling mod's channel: no mod owns it, its unload cannot close it
            // the bridge's native owner is Kiln's own (kiln.camera.transport), never the mod's 77; a null backend has none
            Assert.NotEqual(77ul, bound);
            Assert.True(CameraBridgeStartup.State is "bound" or "no owner", CameraBridgeStartup.State);
            // a second start (another mod's first call) changes nothing
            CameraBridgeStartup.Start(net, new FakeLocal(), _ => 0);
            Assert.Equal(1, net.Opened);
        }
        finally
        {
            CameraBridgeStartup.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lab_stand_in_peer_supersedes_bots_vanilla_peer_in_either_order_and_falls_back_on_removal(bool standInFirst)
    {
        var pair = new Pair();
        pair.Server = NewHost(pair.ServerNet, pair.ServerLocal);
        pair.Client = NewHost(pair.ClientNet, pair.ClientLocal);
        pair.Connect();
        // A lab bot's own connection is Vanilla beside the Ready lab peer standing in for the same player entity.
        var botPeer = new CameraPeerView(new object(), 0x2a90, NetPeerState.Vanilla, Guest, HasChannel: false, IsLocalMachine: false);
        var standInPeer = new CameraPeerView(pair.PeerKey, 0x80000004, NetPeerState.Ready, Guest, HasChannel: true, IsLocalMachine: false, StandsIn: true);
        pair.ServerNet.Peers.Clear();
        if (standInFirst)
        {
            pair.ServerNet.Peers.Add(standInPeer);
            pair.ServerNet.Peers.Add(botPeer);
        }
        else
        {
            pair.ServerNet.Peers.Add(botPeer);
            pair.ServerNet.Peers.Add(standInPeer);
        }

        pair.Pump(4);

        Assert.True(pair.Server.Caps(Guest, out var caps));
        Assert.Equal(CameraWireAbi.RemoteParts, caps);

        // Removing the stand-in drops its camera binding and restores the bot's Vanilla peer cleanly.
        pair.ServerNet.Peers.Remove(standInPeer);
        pair.Pump(2);

        Assert.False(pair.Server.Caps(Guest, out _));
        pair.Server.Submit(11, TransportOp.Apply, 7, 1, Guest, Lens(), _results.Add);
        pair.Pump();
        var r = Assert.Single(_results);
        Assert.Equal((false, CameraReasons.RequiresKilnClient), (r.Ok, r.Reason));
        Assert.Contains("does not run Kiln", r.Diagnostic);
    }
}
