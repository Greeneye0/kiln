// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.Network.Tests.LibraryProtocolTests;

namespace Kiln.Network.Tests;

// The service uses the real frame decoder, peer state, channel mapping, mandatory protocol,
// per-peer holds and gate decisions. Only kiln.net and the clock inputs are controlled.
[Collection(nameof(SteamGuardRelayTests))]
public sealed partial class LibrarySessionTests : IDisposable
{
    private const uint A = 0xb1, B = 0xb2, Local = 0x80;
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly AdmissionTests.FakeNet _net = new();
    private readonly LibraryProtocol _protocol = new(Agreement, Output);
    private bool _provider = true, _companion = true;
    private LibraryPeerEvidence Server => new(LibraryEndpoint.Authority, Agreement.Revision, 19, () => _provider);
    private LibraryPeerEvidence Hosted => new(LibraryEndpoint.HostedClient, Agreement.ClientDigest, 19, () => _companion);

    public LibrarySessionTests()
    {
        NetNative.TestTransport = _net;
        NetEngine.TestServerRole = true;
        NetEngine.TestHosting = false;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        Policy(ModSyncPolicy.Refuse);
    }

    private static void Policy(ModSyncPolicy policy, bool stated = true) =>
        NetEngine.UseConfigForTests(new NetworkConfig { ModSync = policy, ModSyncStated = stated });

    public void Dispose()
    {
        foreach (var peer in new[] { A, B, Local }) NetEngine.OnPeer(peer, false);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetEngine.TestHosting = null;
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
    }

    private NetLibrarySession Start(bool hosted = false)
    {
        NetEngine.TestHosting = hosted;
        var gate = Assert.IsType<NetLibrarySession>(NetLibrarySession.Reserve(_protocol));
        Assert.True(gate.Protects(Agreement.Revision));
        Assert.False(gate.Active(Agreement.Revision, 19));
        Assert.True(gate.Activate(Server, hosted ? Hosted : null));
        Assert.True(gate.Active(Agreement.Revision, 19));
        Assert.False(gate.Active(Agreement.Revision, 20));
        Assert.Null(NetLibrarySession.Reserve(_protocol));
        return gate;
    }

    private LibraryClientProof Inventory(bool local = false) => new(_protocol, local ? Hosted :
        new(LibraryEndpoint.JoinedClient, Agreement.ClientDigest, 2, () => _companion));

    private NetPeer Connect(uint id = A)
    {
        _net.Flags[id] = NetNative.PeerProved | (id == Local ? 0u : NetNative.PeerHeld);
        NetEngine.OnPeer(id, true);
        return Assert.Single(NetEngine.ServerPeers(), peer => peer.Id == id);
    }

    private static void Announce(NetPeer peer, Wire.Hello hello) => NetEngine.OnFrame(peer.Id, Wire.EncodeHello(hello));
    private static void Announce(NetPeer peer, LibraryClientProof client) => Announce(peer, Hello(client.Declare()!));

    private static byte[] Frame(ushort id, byte[] bytes) => Wire.Begin(Wire.Type.Data)
        .UInt16(NetLibrarySession.Reserved!.ChannelId).UInt16(id).Raw(bytes).ToArray();

    private static bool Send(NetPeer peer, ushort id, byte[] bytes)
    {
        NetEngine.OnFrame(peer.Id, Frame(id, bytes));
        return true;
    }

    private byte[] Last(NetPeer peer, ushort id)
    {
        foreach (var item in _net.Sent.Reverse())
        {
            if (item.Peer != peer.Id || !Wire.TryHeader(item.Frame, out var type) || type != Wire.Type.Data) continue;
            var r = new NetReader(item.Frame.AsSpan(Wire.HeaderSize));
            if (r.UInt16() == NetLibrarySession.Reserved!.ChannelId && r.UInt16() == id) return r.Rest().ToArray();
        }
        throw new InvalidOperationException($"Missing message {id} for peer {peer.Id} after {peer.State}");
    }

    private void Prove(NetPeer peer, LibraryClientProof client)
    {
        bool Echo(ushort id, byte[] bytes) => Send(peer, id, bytes);
        var gate = NetLibrarySession.Reserved!;
        Assert.Equal(NetPeerState.Ready, peer.State);
        Assert.False(gate.Admitted(peer));
        Assert.True(client.Receive(LibraryProtocol.Challenge, Last(peer, LibraryProtocol.Challenge), Echo));
        Assert.False(gate.Admitted(peer));
        Assert.True(client.Receive(LibraryProtocol.Grant, Last(peer, LibraryProtocol.Grant), Echo));
        Assert.True(gate.Admitted(peer));
        Assert.False(client.Active);
        Assert.True(client.Receive(LibraryProtocol.Start, Last(peer, LibraryProtocol.Start), Echo));
        Assert.True(client.Active);
    }

    [Theory]
    [InlineData(ModSyncPolicy.Off, true)]
    [InlineData(ModSyncPolicy.Warn, true)]
    [InlineData(ModSyncPolicy.Warn, false)]
    [InlineData(ModSyncPolicy.Refuse, false)]
    public void NoPolicyUpgradeOrSilentReservation(ModSyncPolicy policy, bool stated)
    {
        Policy(policy, stated);
        Assert.Null(NetLibrarySession.Reserve(_protocol));
        Assert.Equal(policy, NetEngine.Config.ModSync);
        Assert.Equal(stated, NetEngine.Config.ModSyncStated);
        Assert.False(NetAdmission.HoldsKilnPeers);
        Assert.DoesNotContain(NetEngine.AllChannels(), c => c.Name == LibraryProtocol.Channel);
        var peer = Connect();
        Announce(peer, Hello("") with { Mods = [], Channels = [] });
        Assert.Equal(NetPeerState.Ready, peer.State);
    }

    [Fact]
    public void DoNotRetrofitAPeerOrReserveAnUnenforceableFeature()
    {
        var caps = _gate.Caps;
        _gate.Caps = NetNative.GateCanHold;
        Assert.Null(NetLibrarySession.Reserve(_protocol));
        _gate.Caps = caps;
        _net.MaxFrameBytes = 128;
        Assert.Null(NetLibrarySession.Reserve(_protocol));
        _net.MaxFrameBytes = 1200;
        using (NetEngine.Open(LibraryProtocol.Channel, "1", false, 0))
            Assert.Null(NetLibrarySession.Reserve(_protocol));
        Connect();
        Assert.Null(NetLibrarySession.Reserve(_protocol));
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Theory]
    [InlineData("vanilla")]
    [InlineData("kiln")]
    [InlineData("channel")]
    [InlineData("duplicate-channel")]
    [InlineData("helper")]
    [InlineData("role")]
    [InlineData("version")]
    [InlineData("duplicate-mod")]
    [InlineData("output")]
    [InlineData("incomplete")]
    [InlineData("not-started")]
    public void MissingRequirementsRefuseBeforeWelcome(string fault)
    {
        var gate = fault == "not-started" ? NetLibrarySession.Reserve(_protocol)! : Start();
        var peer = Connect();
        var hello = Hello(Inventory().Declare()!);
        var invalid = fault switch
        {
            "kiln" => hello with { Channels = [], Mods = [], Properties = new Dictionary<string, string>() },
            "channel" => hello with { Channels = [hello.Channels[0] with { Version = "2" }] },
            "duplicate-channel" => hello with { Channels = [hello.Channels[0], hello.Channels[0]] },
            "helper" => hello with { Mods = [hello.Mods[1]] },
            "role" => hello with { Mods = [hello.Mods[0], hello.Mods[1] with { Side = ModSide.Server }] },
            "version" => hello with { Mods = [hello.Mods[0], hello.Mods[1] with { Version = "1.1.3" }] },
            "duplicate-mod" => hello with { Mods = [.. hello.Mods, hello.Mods[0]] },
            "output" => Hello($"{Guid.NewGuid():N}.{new string('a', 64)}"),
            _ => hello
        };
        if (fault == "vanilla")
        {
            _net.Flags[peer.Id] = NetNative.PeerHeld;
            peer.State = NetPeerState.Vanilla;
            NetAdmission.DecideVanilla(peer, false, "", DateTime.UtcNow);
        }
        else if (fault == "incomplete") NetEngine.OnFrame(peer.Id, Wire.EncodeHello(invalid)[..^2]);
        else Announce(peer, invalid);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.False(gate.Admitted(peer));
        Assert.DoesNotContain(_net.Sent, item => Wire.TryHeader(item.Frame, out var t) && t == Wire.Type.Welcome);
        var refusal = Assert.Single(_net.Sent, item => Wire.TryHeader(item.Frame, out var t) && t == Wire.Type.Reject);
        Assert.Contains(fault == "not-started" ? "restart" : "Stall", Wire.DecodeReject(refusal.Frame).Reason);
        Assert.Empty(_gate.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WelcomeAndLateJoinDoNotReleaseUntilProofAndInWorldRenewalNeverReholds(bool hosted)
    {
        var gate = Start(hosted);
        var first = Connect(hosted ? Local : A);
        var client = Inventory(hosted);
        Announce(first, client);
        Assert.Equal(NetPeerState.Ready, first.State);
        Assert.Equal(hosted, NetAdmission.MayRelease(first, out _));
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Prove(first, client);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(hosted ? Array.Empty<uint>() : [A], _gate.Released);
        var late = Connect(B);
        var other = Inventory();
        Announce(late, other);
        Assert.False(NetAdmission.MayRelease(late, out _));
        var old = Last(first, LibraryProtocol.Grant);
        Announce(first, client);
        Assert.False(gate.Admitted(first));
        Assert.True(NetAdmission.MayRelease(first, out _));
        Send(first, LibraryProtocol.Receipt, old);
        Assert.False(gate.Admitted(first));
        Prove(first, client);
        Assert.NotEqual(old, Last(first, LibraryProtocol.Grant));
        Prove(late, other);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.True(gate.Admitted(late));
        Assert.Equal(hosted ? [B] : new uint[] { A, B }, _gate.Released);
        var cached = Last(late, LibraryProtocol.Grant);
        NetEngine.OnPeer(B, false);
        Assert.False(gate.Admitted(late));
        var again = Connect(B);
        Announce(again, other);
        Send(again, LibraryProtocol.Receipt, cached);
        Assert.False(gate.Admitted(again));
        Assert.False(NetAdmission.MayRelease(again, out _));
        Prove(again, other);
    }

    [Fact]
    public void RetryDoesNotExtendInitialHoldAndAStaleGrantCannotReleaseIt()
    {
        var gate = Start();
        var peer = Connect();
        var client = Inventory();
        peer.HeldSince = DateTime.UtcNow.AddSeconds(-20);
        Announce(peer, client);
        Send(peer, LibraryProtocol.Response, Last(peer, LibraryProtocol.Challenge));
        var grant = Last(peer, LibraryProtocol.Grant);
        Announce(peer, client);
        Send(peer, LibraryProtocol.Receipt, grant);
        Assert.False(gate.Admitted(peer));
        NetAdmission.Step(DateTime.UtcNow.AddSeconds(6));
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.Empty(_gate.Released);
    }

    [Theory]
    [InlineData("declaration")]
    [InlineData("truncated")]
    [InlineData("policy")]
    [InlineData("caps")]
    [InlineData("provider")]
    [InlineData("hosted-client")]
    public void SameChannelIsInsufficientAndTheRequirementSurvivesLoss(string change)
    {
        var gate = Start(change == "hosted-client");
        var peer = Connect();
        var client = Inventory();
        Announce(peer, client);
        Prove(peer, client);
        NetAdmission.Step(DateTime.UtcNow);
        switch (change)
        {
            case "declaration": Announce(peer, Hello("")); break;
            case "truncated": NetEngine.OnFrame(peer.Id, Wire.EncodeHello(Hello(client.Declare()!))[..8]); break;
            case "policy": Policy(ModSyncPolicy.Off); break;
            case "caps": _gate.Caps = NetNative.GateCanHold; break;
            case "provider": _provider = false; break;
            case "hosted-client": _companion = false; break;
        }
        Assert.False(gate.Admitted(peer));
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.True(NetAdmission.HasProtocol(LibraryProtocol.Channel, LibraryProtocol.Version));
        Assert.True(NetAdmission.VanillaRefused(false, out _));
        _provider = _companion = true;
        Policy(ModSyncPolicy.Refuse);
        _gate.Caps |= NetAdmission.GateCanHoldAll;
        var next = Connect(B);
        var replacement = Inventory();
        Announce(next, replacement);
        if (change is "declaration" or "truncated") Prove(next, replacement);
        else Assert.Equal(NetPeerState.Rejected, next.State);
    }
}
