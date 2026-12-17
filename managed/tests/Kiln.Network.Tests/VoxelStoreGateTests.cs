// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>Dynamic Solid VoxelStore co-op handshake, vanilla-envelope admission, config opt-out,
/// early pending-mip guard, and mid-session crossing tests (0.2.0-dev.33.10).</summary>
[Collection(nameof(SteamGuardRelayTests))]  // shares NetEngine / NetAdmission statics
public sealed class VoxelStoreGateTests : IDisposable
{
    private const uint PeerLocalHost = 0x00;
    private const uint PeerVanilla = 0xD1;
    private const uint PeerOldKiln = 0xD2;
    private const uint PeerModernKiln = 0xD3;
    private const ulong MiB = 1UL << 20;

    private readonly AdmissionTests.FakeGate _gate = new();
    private readonly AdmissionTests.FakeNet _net = new();
    private readonly LogBackend _log = new();
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly List<string> _chatWarnings = [];

    public VoxelStoreGateTests()
    {
        Backend.Current = _log;
        NetNative.TestTransport = _net;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
        ModsBackend.Current = new NoMods();
        VoxelStoreGate.ResetForTests();
        VoxelStoreGate.TestBroadcastWarning = msg => _chatWarnings.Add(msg);
        VoxelStoreGate.Start();
    }

    public void Dispose()
    {
        foreach (var id in new[] { PeerLocalHost, PeerVanilla, PeerOldKiln, PeerModernKiln })
            NetEngine.OnPeer(id, false);
        VoxelStoreGate.ResetForTests();
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetEngine.UseConfigForTests(new NetworkConfig());
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
        NetEngine.TestHosting = null;
        ModsBackend.Current = null;
        Backend.Current = _previousBackend;
    }

    private sealed class LogBackend : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "0.2.0-dev.33.10";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add($"[{level}] {text}"); }
        public nint Service(string name, uint minVersion) => 0;
    }

    private sealed class NoMods : IModsBackend
    {
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;
        public bool Send(ModContext? sender, string targetId, string method, object? payload) => false;
        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    private static VoxelStoreGate.Snapshot MakeSnap(
        bool dynamicEnabled = true,
        bool serverActive = true,
        uint serverChunks = 15_000,
        uint serverPools = 1,
        uint serverPendingMips = 0,
        ulong serverPhysMiB = 18,
        ulong serverCapMiB = 38,
        bool clientActive = false,
        ulong clientCapMiB = 0,
        ulong osHeadroomMiB = 8_192,
        ulong configuredMaxMiB = 0) =>
        new(
            DynamicEnabled: dynamicEnabled,
            ServerActive: serverActive,
            ServerChunks: serverChunks,
            ServerPoolCount: serverPools,
            ServerPendingMips: serverPendingMips,
            ServerUsedPayload: serverPhysMiB * MiB,
            ServerTruePhysical: serverPhysMiB * MiB,
            ServerCapacityBytes: serverCapMiB * MiB,
            ClientActive: clientActive,
            ClientChunks: 0,
            ClientPoolCount: clientActive ? 1u : 0u,
            ClientPendingMips: 0,
            ClientUsedPayload: 0,
            ClientTruePhysical: 0,
            ClientCapacityBytes: clientCapMiB * MiB,
            OsSafeHeadroom: osHeadroomMiB * MiB,
            ConfiguredMaxBytes: configuredMaxMiB * MiB);

    private void SendHello(uint peerId, Dictionary<string, string>? props = null, NetworkConfig? cfg = null)
    {
        NetEngine.UseConfigForTests(cfg ?? new NetworkConfig { Advertise = false });
        NetEngine.OnPeer(peerId, true);
        NetEngine.OnFrame(peerId, Wire.EncodeHello(
            new Wire.Hello(Wire.Protocol, "0.2.0-dev.33.10", 42, [], [], props ?? new Dictionary<string, string>())));
    }

    private Wire.Reject? LastReject(uint peerId) =>
        _net.Sent.Where(s => s.Peer == peerId && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Reject)
            .Select(s => Wire.DecodeReject(s.Frame)).LastOrDefault();

    private Wire.Welcome? LastWelcome(uint peerId) =>
        _net.Sent.Where(s => s.Peer == peerId && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Welcome)
            .Select(s => Wire.DecodeWelcome(s.Frame)).LastOrDefault();

    private string Logs() { lock (_log.Lines) return string.Join("\n", _log.Lines); }

    [Fact]
    public void Below_vanilla_envelope_allows_vanilla_old_kiln_and_modern_kiln()
    {
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(serverChunks: 20_000, serverPools: 1, serverPendingMips: 0, serverPhysMiB: 22);
        VoxelStoreGate.ServerTick();

        Assert.False(VoxelStoreGate.OverVanillaEnvelope);
        Assert.False(NetAdmission.VanillaRefused(false, out _));

        // Older < 33.10 Kiln client (no voxelStoreDynamic property) passes freely.
        SendHello(PeerOldKiln, new Dictionary<string, string>());
        Assert.Null(LastReject(PeerOldKiln));
        var welcome = LastWelcome(PeerOldKiln);
        Assert.NotNull(welcome);
        Assert.Equal("1", welcome!.Properties[VoxelStoreGate.KeyDynamic]);

        // Modern 33.10+ Kiln client passes freely.
        SendHello(PeerModernKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "4096",
            [VoxelStoreGate.KeyMaxMiB] = "0",
        });
        Assert.Null(LastReject(PeerModernKiln));
        Assert.NotNull(LastWelcome(PeerModernKiln));
    }

    [Theory]
    [InlineData(2u, 15_000u, 20UL, 0u)]      // Trigger 1: server_pool_count > 1
    [InlineData(1u, 30_000u, 25UL, 0u)]      // Trigger 2: server_chunks >= 30,000
    [InlineData(1u, 20_000u, 32UL, 0u)]      // Trigger 3: server_true_physical >= 32 MiB
    [InlineData(1u, 25_000u, 25UL, 128u)]    // Trigger 4: pending_mips > 0 && chunks >= 25,000 (early L6 guard)
    public void Over_vanilla_envelope_refuses_vanilla_unless_opted_out(uint pools, uint chunks, ulong physMiB, uint pendingMips)
    {
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(
            serverChunks: chunks, serverPools: pools, serverPendingMips: pendingMips, serverPhysMiB: physMiB,
            serverCapMiB: pools > 1 ? 70UL : 38UL);
        VoxelStoreGate.ServerTick();

        Assert.True(VoxelStoreGate.OverVanillaEnvelope);
        Assert.True(NetAdmission.VanillaRefused(false, out var reason));
        Assert.NotNull(reason);
        Assert.Contains("0.2.0-dev.33.10", reason);

        // Admin opt-out via network.json "allowVanillaOverVoxelCap": true lets vanilla in.
        using var doc = JsonDocument.Parse("""{"allowVanillaOverVoxelCap": true}""");
        var optOut = NetworkConfig.Parse(doc.RootElement);
        Assert.True(optOut.AllowVanillaOverVoxelCap);
        NetEngine.UseConfigForTests(optOut);
        Assert.False(NetAdmission.VanillaRefused(false, out _));
    }

    [Fact]
    public void Pending_mips_below_25000_chunks_stays_within_vanilla_envelope()
    {
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(serverChunks: 24_999, serverPools: 1, serverPendingMips: 500, serverPhysMiB: 26);
        VoxelStoreGate.ServerTick();

        Assert.False(VoxelStoreGate.OverVanillaEnvelope);
        Assert.False(NetAdmission.VanillaRefused(false, out _));
    }

    [Fact]
    public void Over_envelope_refuses_pre_33_10_and_disabled_dynamic_kiln_clients()
    {
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(serverChunks: 35_500, serverPools: 2, serverPhysMiB: 48, serverCapMiB: 70);
        VoxelStoreGate.ServerTick();

        // Pre-33.10 Kiln client (missing voxelStoreDynamic key)
        SendHello(PeerOldKiln, new Dictionary<string, string>());
        var rejectOld = LastReject(PeerOldKiln);
        Assert.NotNull(rejectOld);
        Assert.Contains("0.2.0-dev.33.10+", rejectOld!.Reason);
        Assert.Contains("48 MiB", rejectOld.Reason);

        // 33.10+ client with voxelStoreDynamic: false ("0")
        SendHello(PeerModernKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "0",
            [VoxelStoreGate.KeyAvailMiB] = "8192",
            [VoxelStoreGate.KeyMaxMiB] = "0",
        });
        var rejectDisabled = LastReject(PeerModernKiln);
        Assert.NotNull(rejectDisabled);
        Assert.Contains("0.2.0-dev.33.10+", rejectDisabled!.Reason);
    }

    [Fact]
    public void Over_envelope_admits_modern_client_with_sufficient_ram_and_refuses_low_ram_or_low_cap()
    {
        // Server uses 200 MiB -> client needs >= 216 MiB (200 + 16 safety margin).
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(serverChunks: 180_000, serverPools: 4, serverPhysMiB: 200, serverCapMiB: 262);
        VoxelStoreGate.ServerTick();

        // Low OS RAM client (180 MiB headroom < 216 MiB) -> refused with clear RAM message.
        SendHello(PeerOldKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "180",
            [VoxelStoreGate.KeyMaxMiB] = "0",
        });
        var rejectRam = LastReject(PeerOldKiln);
        Assert.NotNull(rejectRam);
        Assert.Contains("216 MiB", rejectRam!.Reason);
        Assert.Contains("180 MiB", rejectRam.Reason);

        // Client with plenty of RAM but low explicit voxelStoreMaxMiB (128 < 216) -> refused cleanly.
        NetEngine.OnPeer(PeerOldKiln, false);
        SendHello(PeerOldKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "8192",
            [VoxelStoreGate.KeyMaxMiB] = "128",
        });
        var rejectCap = LastReject(PeerOldKiln);
        Assert.NotNull(rejectCap);
        Assert.Contains("128 MiB", rejectCap!.Reason);
        Assert.Contains("voxelStoreMaxMiB", rejectCap.Reason);

        // Client with sufficient RAM (512 MiB >= 216 MiB) -> admitted automatically with zero config!
        SendHello(PeerModernKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "512",
            [VoxelStoreGate.KeyMaxMiB] = "0",
        });
        Assert.Null(LastReject(PeerModernKiln));
        Assert.NotNull(LastWelcome(PeerModernKiln));
    }

    [Fact]
    public void Mid_session_crossing_warns_log_and_chat_for_already_connected_incompatible_peers()
    {
        var snap = MakeSnap(serverChunks: 20_000, serverPools: 1, serverPhysMiB: 20, serverCapMiB: 38);
        VoxelStoreGate.TestStatsProvider = () => snap;
        VoxelStoreGate.ServerTick();

        // Connect 3 peers while world is still within vanilla limits:
        // 1. Vanilla peer
        NetEngine.OnPeer(PeerVanilla, true);
        var vanilla = NetEngine.ServerPeers().Single(p => p.Id == PeerVanilla);
        vanilla.Name = "VanillaFriend";
        vanilla.State = NetPeerState.Vanilla;

        // 2. Pre-33.10 Kiln peer (Ready, no voxelStoreDynamic)
        SendHello(PeerOldKiln, new Dictionary<string, string>());
        var oldKiln = NetEngine.ServerPeers().Single(p => p.Id == PeerOldKiln);
        oldKiln.Name = "OldKilnFriend";

        // 3. Modern 33.10+ Kiln peer (Ready, voxelStoreDynamic == "1")
        SendHello(PeerModernKiln, new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "4096",
            [VoxelStoreGate.KeyMaxMiB] = "0",
        });
        var modern = NetEngine.ServerPeers().Single(p => p.Id == PeerModernKiln);
        modern.Name = "ModernFriend";

        Assert.Empty(_chatWarnings);

        // World expands past vanilla limit mid-session!
        snap = MakeSnap(serverChunks: 34_000, serverPools: 2, serverPhysMiB: 42, serverCapMiB: 70);
        VoxelStoreGate.ServerTick();

        // Must log both incompatible peers (and NOT list ModernFriend), and emit chat warning once.
        var logs = Logs();
        Assert.Contains("crossed vanilla limit mid-session", logs);
        Assert.Contains("VanillaFriend (vanilla)", logs);
        Assert.Contains("OldKilnFriend (Kiln < 33.10 / dynamic off)", logs);
        Assert.DoesNotContain("ModernFriend", logs);
        Assert.Single(_chatWarnings);
        Assert.Contains("42 MiB", _chatWarnings[0]);
        Assert.Contains("0.2.0-dev.33.10+", _chatWarnings[0]);

        // Subsequent ticks while still over envelope must NOT spam duplicate chat warnings.
        VoxelStoreGate.ServerTick();
        Assert.Single(_chatWarnings);

        // World closes/reloads below envelope, then crosses again -> warns fresh!
        snap = MakeSnap(serverActive: false);
        VoxelStoreGate.ServerTick();
        snap = MakeSnap(serverChunks: 35_000, serverPools: 2, serverPhysMiB: 44, serverCapMiB: 70);
        VoxelStoreGate.ServerTick();
        Assert.Equal(2, _chatWarnings.Count);
    }

    [Fact]
    public void Client_avail_mib_uses_primary_38_mib_when_client_store_not_loaded_yet()
    {
        var menuSnap = MakeSnap(clientActive: false, clientCapMiB: 0, osHeadroomMiB: 1000, configuredMaxMiB: 512);
        VoxelStoreGate.TestStatsProvider = () => menuSnap;
        var props = VoxelStoreGate.Properties();
        Assert.Equal("1", props[VoxelStoreGate.KeyDynamic]);
        Assert.Equal("1038", props[VoxelStoreGate.KeyAvailMiB]);
        Assert.Equal("512", props[VoxelStoreGate.KeyMaxMiB]);

        var activeSnap = MakeSnap(clientActive: true, clientCapMiB: 134, osHeadroomMiB: 1000, configuredMaxMiB: 0);
        VoxelStoreGate.TestStatsProvider = () => activeSnap;
        var activeProps = VoxelStoreGate.Properties();
        Assert.Equal("1134", activeProps[VoxelStoreGate.KeyAvailMiB]);
        Assert.Equal("0", activeProps[VoxelStoreGate.KeyMaxMiB]);
    }

    [Fact]
    public void Local_host_is_never_refused_by_own_voxel_store_cap_or_headroom_while_remote_client_is()
    {
        // Regression test: locally hosted world at 120 MiB -> neededMiB = 136 MiB.
        // Host's own client (slot 0, same process) with voxelStoreMaxMiB=128 or tight availMiB=120 MUST be admitted,
        // while a remote client with the exact same properties MUST still be refused.
        NetEngine.TestHosting = true;
        VoxelStoreGate.TestStatsProvider = () => MakeSnap(
            serverChunks: 95_000, serverPools: 3, serverPhysMiB: 120, serverCapMiB: 134, configuredMaxMiB: 128);
        VoxelStoreGate.ServerTick();

        var tightProps = new Dictionary<string, string>
        {
            [VoxelStoreGate.KeyDynamic] = "1",
            [VoxelStoreGate.KeyAvailMiB] = "120",
            [VoxelStoreGate.KeyMaxMiB] = "128",
        };

        SendHello(PeerLocalHost, tightProps);
        Assert.Null(LastReject(PeerLocalHost));
        Assert.NotNull(LastWelcome(PeerLocalHost));

        SendHello(PeerModernKiln, tightProps);
        var remoteReject = LastReject(PeerModernKiln);
        Assert.NotNull(remoteReject);
        Assert.Contains("136 MiB", remoteReject!.Reason);
        Assert.Contains("120 MiB", remoteReject.Reason);
    }

    [Fact]
    public void Transition_below_envelope_server_role_loss_and_server_stopping_reset_state_cleanly()
    {
        // Start above envelope with an incompatible connected peer -> warns once and arms admission.
        NetEngine.OnPeer(PeerVanilla, true);
        var vanilla = NetEngine.ServerPeers().Single(p => p.Id == PeerVanilla);
        vanilla.Name = "VanillaFriend";
        vanilla.State = NetPeerState.Vanilla;

        var snap = MakeSnap(serverChunks: 34_000, serverPools: 2, serverPhysMiB: 42, serverCapMiB: 70);
        VoxelStoreGate.TestStatsProvider = () => snap;
        VoxelStoreGate.ServerTick();
        Assert.True(NetAdmission.VanillaRefused(false, out _));
        Assert.Single(_chatWarnings);

        // Drop back below envelope (world reload to small vanilla world): must signal AdmissionChanged and un-arm refusal.
        NetEngine.AdmissionChanged = false;
        snap = MakeSnap(serverChunks: 10_000, serverPools: 1, serverPhysMiB: 12, serverCapMiB: 38);
        VoxelStoreGate.ServerTick();
        Assert.True(NetEngine.AdmissionChanged);
        Assert.False(NetAdmission.VanillaRefused(false, out _));

        // Cross again -> fresh warning #2.
        snap = MakeSnap(serverChunks: 34_000, serverPools: 2, serverPhysMiB: 42, serverCapMiB: 70);
        VoxelStoreGate.ServerTick();
        Assert.Equal(2, _chatWarnings.Count);

        // Losing server role (host returns to main menu) resets crossing state so next hosted world warns fresh (#3).
        NetEngine.TestServerRole = false;
        VoxelStoreGate.ServerTick();
        NetEngine.TestServerRole = true;
        VoxelStoreGate.ServerTick();
        Assert.Equal(3, _chatWarnings.Count);

        // ServerStoppingEvent also resets crossing state so next session warns fresh (#4).
        Events.Post(new ServerStoppingEvent(1, "world-stopping"));
        VoxelStoreGate.ServerTick();
        Assert.Equal(4, _chatWarnings.Count);
    }

    [Fact]
    public void Ceil_mib_is_overflow_safe_for_extreme_byte_counts()
    {
        Assert.Equal(1UL, VoxelStoreGate.CeilMiB(0UL));
        Assert.Equal(1UL, VoxelStoreGate.CeilMiB(1UL));
        Assert.Equal(1UL, VoxelStoreGate.CeilMiB(MiB));
        Assert.Equal(2UL, VoxelStoreGate.CeilMiB(MiB + 1UL));
        Assert.Equal((ulong.MaxValue >> 20) + 1UL, VoxelStoreGate.CeilMiB(ulong.MaxValue));
    }
}
