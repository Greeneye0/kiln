// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Network.Tests;

[Collection(nameof(SteamGuardRelayTests))]
public sealed class VoxelStoreAdmissionTests : IDisposable
{
    private const uint Remote = 0xD2;
    private readonly VoxelStoreGateTests _fixture = new();
    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly AdmissionTests.FakeNet _transport = new();
    private bool _over = true;

    public VoxelStoreAdmissionTests()
    {
        NetNative.TestTransport = _transport;
        NetAdmission.TestGate = _gate;
        VoxelStoreGate.TestStatsProvider = () => new VoxelStoreGate.Snapshot
        {
            ServerActive = true, DynamicEnabled = true, ServerPoolCount = 1,
            ServerChunks = _over ? 31_000u : 20_000u, ServerTruePhysical = 28UL << 20
        };
        NetEngine.UseConfigForTests(new NetworkConfig { Advertise = false, ModSync = ModSyncPolicy.Off });
    }

    public void Dispose() => _fixture.Dispose();

    private NetPeer Hello(Dictionary<string, string> properties, string version = "0.2.0-dev.33.10")
    {
        if (!NetEngine.ServerPeers().Any(p => p.Id == Remote)) NetEngine.OnPeer(Remote, true);
        NetEngine.OnFrame(Remote, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, version, 42, [], [], properties)));
        return NetEngine.ServerPeers().Single(p => p.Id == Remote);
    }

    [Fact]
    public void Turning_off_mod_sync_cannot_waive_voxel_compatibility()
    {
        VoxelStoreGate.ServerTick();
        Assert.Equal(NetPeerState.Rejected, Hello([], "0.2.0-dev.33.9").State);
    }

    [Theory]
    [InlineData("0.2.0-dev.33.9", NetPeerState.Rejected)]
    [InlineData("0.2.0-dev.32.99", NetPeerState.Rejected)]
    [InlineData("0.1.0", NetPeerState.Rejected)]
    [InlineData("0.0.0-unknown", NetPeerState.Rejected)]
    [InlineData("0.2.0-dev+20261216.abc1234", NetPeerState.Ready)]
    [InlineData("0.2.0-dev.33.10.local+20261216.abc1234", NetPeerState.Ready)]
    [InlineData("0.2.0-dev.33.10", NetPeerState.Ready)]
    [InlineData("0.2.0-dev.34", NetPeerState.Ready)]
    [InlineData("0.2.0", NetPeerState.Ready)]
    public void Explicitly_old_core_cannot_be_mistaken_for_modern_by_a_property_collision(string version, NetPeerState expected)
    {
        VoxelStoreGate.ServerTick();
        Assert.Equal(expected, Hello(new() { [VoxelStoreGate.KeyDynamic] = "1", [VoxelStoreGate.KeyAvailMiB] = "1024",
            [VoxelStoreGate.KeyMaxMiB] = "0" }, version).State);
    }

    [Fact]
    public void Local_machine_can_join_before_the_hosting_status_is_published()
    {
        NetEngine.TestHosting = false;
        VoxelStoreGate.ServerTick();
        NetEngine.OnPeer(0, true);
        NetEngine.OnFrame(0, Wire.EncodeHello(new Wire.Hello(Wire.Protocol, "0.2.0-dev.33.10", 42, [], [], new Dictionary<string, string>())));
        Assert.Equal(NetPeerState.Ready, NetEngine.ServerPeers().Single(p => p.Id == 0).State);
    }

    [Theory]
    [InlineData(null, "0")]
    [InlineData("2048", "invalid")]
    [InlineData("unavailable", "4096")]
    [InlineData("18446744073709551616", "0")]
    [InlineData("18446744073709551615", "0")]
    [InlineData("2048", "17592186044416")]
    [InlineData("2048", "0\0")]
    [InlineData("2048\0", "0")]
    public void Incomplete_budget_never_proves_fit(string? available, string maximum)
    {
        Dictionary<string, string> props = new() { [VoxelStoreGate.KeyDynamic] = "1", [VoxelStoreGate.KeyMaxMiB] = maximum };
        if (available != null) props[VoxelStoreGate.KeyAvailMiB] = available;
        Assert.NotNull(VoxelStoreGate.Difference(props));
        _over = false;
        Assert.Null(VoxelStoreGate.Difference(props));
    }

    [Fact]
    public void Threshold_crossed_during_the_handshake_is_checked_before_welcome()
    {
        _over = false;
        VoxelStoreGate.ServerTick();
        NetAdmission.UpdateGate(true, false, 0);
        using var sub = Events.On<NetClientHandshakeEvent>(e => { _over = true; e.Refuse = false; });
        var peer = Hello([]);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        Assert.Empty(_gate.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ending_the_last_hold_before_the_next_tick_must_not_release_proved_clients(bool allowVanilla)
    {
        _over = false;
        NetEngine.UseConfigForTests(new NetworkConfig
            { Advertise = false, ModSync = ModSyncPolicy.Off, AllowVanillaOverVoxelCap = allowVanilla });
        VoxelStoreGate.ServerTick();
        NetAdmission.UpdateGate(true, false, 0);
        using var hold = NetAdmission.HoldJoins("test", "loading", TimeSpan.FromSeconds(10));
        _transport.Flags[Remote] = NetNative.PeerHeld | NetNative.PeerProved;
        var peer = Hello([], "0.2.0-dev.33.9");
        Assert.Equal(NetPeerState.Ready, peer.State);
        _over = true;
        hold.End();
        // Native gate_pump automatically forwards proved peers in BOTH lower modes.
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        VoxelStoreGate.ServerTick();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.Empty(_gate.Released);
    }

    [Fact]
    public void Late_compatible_hello_replaces_the_pending_vanilla_decision()
    {
        _over = false;
        VoxelStoreGate.ServerTick();
        using var hold = NetAdmission.HoldJoins("test", "loading", TimeSpan.FromSeconds(10));
        _transport.Flags[Remote] = NetNative.PeerHeld;
        NetEngine.OnPeer(Remote, true);
        var peer = NetEngine.ServerPeers().Single(p => p.Id == Remote);
        peer.State = NetPeerState.Vanilla;
        NetAdmission.DecideVanilla(peer, false, "unused", DateTime.UtcNow);
        _transport.Flags[Remote] |= NetNative.PeerProved;
        Hello(new() { [VoxelStoreGate.KeyDynamic] = "1", [VoxelStoreGate.KeyAvailMiB] = "1024",
            [VoxelStoreGate.KeyMaxMiB] = "0" });
        _over = true;
        VoxelStoreGate.ServerTick();
        hold.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Ready, peer.State);
        Assert.Contains(Remote, _gate.Released);
    }

    [Fact]
    public void Proved_peers_wait_only_above_the_envelope_and_release_is_rechecked()
    {
        _over = false;
        VoxelStoreGate.ServerTick();
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetNative.GateOff, _gate.Mode);
        var peer = Hello([], "0.2.0-dev.33.9");
        Assert.Equal(NetPeerState.Ready, peer.State);
        peer.HeldSince = DateTime.UtcNow;
        _over = true;
        VoxelStoreGate.ServerTick();
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        Assert.True(NetAdmission.StepNeeded);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        Assert.Empty(_gate.Released);
    }

    [Fact]
    public void A_compatible_held_peer_still_enters_the_world()
    {
        VoxelStoreGate.ServerTick();
        NetAdmission.UpdateGate(true, false, 0);
        var p = Hello(new() { [VoxelStoreGate.KeyDynamic] = "1", [VoxelStoreGate.KeyAvailMiB] = "1024",
            [VoxelStoreGate.KeyMaxMiB] = "0" });
        p.HeldSince = DateTime.UtcNow;
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Ready, p.State);
        Assert.Contains(Remote, _gate.Released);
    }

    [Fact]
    public void Pending_vanilla_player_is_refused_at_live_crossing_before_release()
    {
        _over = false;
        VoxelStoreGate.ServerTick();
        using var hold = NetAdmission.HoldJoins("test", "loading", TimeSpan.FromSeconds(10));
        NetEngine.OnPeer(Remote, true);
        var peer = NetEngine.ServerPeers().Single(p => p.Id == Remote);
        peer.HeldSince = DateTime.UtcNow;
        peer.State = NetPeerState.Vanilla;
        NetAdmission.DecideVanilla(peer, false, "unused", DateTime.UtcNow);
        _over = true;
        VoxelStoreGate.ServerTick();
        hold.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Rejected, peer.State);
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(2));
        Assert.Contains(Remote, _gate.Kicked);
    }

    [Fact]
    public void Reannouncement_cannot_drop_dynamic_support()
    {
        VoxelStoreGate.ServerTick();
        Assert.Equal(NetPeerState.Ready, Hello(new() { [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "1024", [VoxelStoreGate.KeyMaxMiB] = "0" }).State);
        Assert.Equal(NetPeerState.Rejected, Hello([]).State);
    }

    [Fact]
    public void A_local_host_without_a_hello_is_exempt_from_voxel_refusal()
    {
        NetEngine.TestHosting = true;
        VoxelStoreGate.ServerTick();
        NetEngine.OnPeer(0, true);
        var local = NetEngine.ServerPeers().Single(p => p.Id == 0);
        local.State = NetPeerState.Vanilla;
        NetAdmission.DecideVanilla(local, true, VoxelStoreGate.VanillaRefusalReason, DateTime.UtcNow);
        Assert.Null(local.KickAt);
        Assert.Equal(NetPeerState.Vanilla, local.State);
    }
}
