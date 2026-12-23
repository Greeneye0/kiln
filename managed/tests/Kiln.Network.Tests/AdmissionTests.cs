// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Xunit;

namespace Kiln.Network.Tests;

/// <summary>NetAdmission's registry on a fake gate: which mode the gate is set to, who keeps a peer out, deadlines,
/// refusals and the unavailable paths. The transport half is tools/nettest's admission cases.</summary>
[Collection(nameof(SteamGuardRelayTests))]  // the engine's statics (TestTransport, TestServerRole): never at once
public sealed class AdmissionTests : IDisposable
{
    private const uint A = 0xA1, B = 0xA2;
    private readonly FakeGate _gate = new();
    private readonly FakeNet _net = new();

    internal sealed class FakeGate : NetAdmission.IGate
    {
        public uint Caps = NetNative.GateCanHold | NetAdmission.GateCanHoldAll;
        public uint Mode = uint.MaxValue;
        public readonly List<uint> Modes = new();
        public readonly List<uint> Released = new();
        public readonly List<uint> Kicked = new();
        public int KickResult = NetNative.Ok;
        public int Set(uint mode)
        {
            Mode = mode;
            Modes.Add(mode);
            return NetNative.Ok;
        }
        public int Release(uint peer)
        {
            Released.Add(peer);
            return NetNative.Ok;
        }
        public NetNative.GateInfo Read() => new() { Caps = Caps, Mode = Mode };
        public int Kick(uint peer, uint reason)
        {
            Kicked.Add(peer);
            return KickResult;
        }
    }

    internal sealed class FakeNet : INetTransport
    {
        public readonly ConcurrentDictionary<uint, uint> Flags = new();
        public readonly ConcurrentDictionary<uint, uint> Entities = new();
        public readonly ConcurrentQueue<(uint Peer, byte[] Frame)> Sent = new();
        public int Send(uint peer, byte[] frame)
        {
            Sent.Enqueue((peer, frame));
            return frame.Length <= MaxFrameBytes ? NetNative.Ok : NetNative.TooBig;
        }
        public uint MaxFrameBytes = 1200;
        public readonly ConcurrentDictionary<uint, string> Names = new();
        public NetNative.Status Status() => new() { Roles = NetNative.RoleServer, MaxFrame = MaxFrameBytes };
        public unsafe NetNative.PeerInfo? Info(uint peer)
        {
            var i = new NetNative.PeerInfo { Peer = peer, Flags = Flags.GetValueOrDefault(peer), Entity = Entities.GetValueOrDefault(peer) };
            System.Text.Encoding.UTF8.GetBytes(Names.GetValueOrDefault(peer, ""), new Span<byte>(i.Name, 63));
            return i;
        }
        public int Kick(uint peer, uint reason) => NetNative.Ok;
    }

    public AdmissionTests()
    {
        NetNative.TestTransport = _net;
        NetEngine.TestServerRole = true;
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = _gate;
    }

    public void Dispose()
    {
        foreach (var p in new[] { A, B }) NetEngine.OnPeer(p, false);
        NetAdmission.ResetForTests();
        NetAdmission.TestGate = null;
        NetNative.TestTransport = null;
        NetEngine.TestServerRole = null;
    }

    private NetPeer Up(uint id, bool held = false)
    {
        _net.Flags[id] = held ? NetNative.PeerHeld : 0;
        NetEngine.OnPeer(id, true);
        var p = NetEngine.ServerPeers().Single(x => x.Id == id);
        if (held) p.HeldSince = DateTime.UtcNow;
        return p;
    }

    private static readonly TimeSpan Ten = TimeSpan.FromSeconds(10);

    [Fact]
    public void Late_proof_does_not_release_a_pending_vanilla_peer_around_its_join_decider()
    {
        var p = Up(A, held: true);
        p.State = NetPeerState.Vanilla;
        using var decider = NetAdmission.OnJoin("policy", _ => null);
        var h = NetAdmission.HoldJoins("menus", "wait", Ten);
        NetAdmission.DecideVanilla(p, false, "unused", DateTime.UtcNow);
        _net.Flags[A] |= NetNative.PeerProved;
        h.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Rejected, p.State);
    }

    [Fact]
    public void Refusing_joins_checks_native_holds_that_arrived_since_the_last_peer_refresh()
    {
        var p = Up(A);
        var h = NetAdmission.HoldJoins("menus", "wait", Ten);
        _net.Flags[A] = NetNative.PeerHeld; // Gameplay Ready arrived after UP and the last managed refresh
        Assert.Null(p.HeldSince);
        h.Refuse("menus failed");
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
    }

    [Fact]
    public void Server_stop_ends_all_holds_without_releasing_peers_into_the_stopping_world()
    {
        var p = Up(A, held: true);
        var joins = NetAdmission.HoldJoins("menus", "wait", Ten);
        var peer = NetAdmission.HoldPeer(p, "policy", "ack", Ten);
        Events.Post(new ServerStoppingEvent(1, "test"));
        p.State = NetPeerState.Ready;
        NetAdmission.Step(DateTime.UtcNow);
        Assert.True(joins.Ended);
        Assert.True(peer.Ended);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
    }

    [Fact]
    public void Starting_the_engine_preserves_requirements_registered_before_autostart()
    {
        using var hold = NetAdmission.HoldJoins("early", "wait", Ten);
        NetAdmission.Start();
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
    }

    [Fact]
    public void Proof_without_hello_cannot_bypass_an_onjoin_decision_as_vanilla()
    {
        var p = Up(A, held: true);
        _net.Flags[A] |= NetNative.PeerProved;
        using var decider = NetAdmission.OnJoin("policy", _ => throw new InvalidOperationException("must not be bypassed"));
        p.State = NetPeerState.Vanilla; // the handshake timer elapsed without HELLO
        NetAdmission.DecideVanilla(p, false, "unused", DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Contains(_net.Sent, s => Wire.DecodeReject(s.Frame).Reason.Contains("handshake"));
    }

    // A handshake on its way in parts (NetEngine.HoldForParts) turns on "hold all", which holds every other joining player too.

    [Theory]
    [InlineData(0u, false)]                    // the gate would be off: nobody is held
    [InlineData(0u, true)]
    [InlineData(1u, true)]                     // it would hold clients without Kiln: a proved one passes
    public void A_handshake_on_its_way_keeps_nobody_else_waiting(uint templates, bool proved)
    {
        NetAdmission.UpdateGate(true, false, templates);
        var arriving = Up(A, held: true);
        Up(B, held: true);
        _net.Flags[A] |= NetNative.PeerProved;
        if (proved) _net.Flags[B] |= NetNative.PeerProved;
        using var hold = NetAdmission.HoldPeer(arriving, "kiln.network", "its Kiln handshake is still arriving", Ten);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal([B], _gate.Released);
    }

    [Theory]
    [InlineData(1u, false)]                    // a client without Kiln, or one that has not said so yet: judged as ever
    [InlineData(0u, true)]                     // another requirement decides Kiln clients: it waits for its hello as ever
    public void A_handshake_on_its_way_lets_nobody_in_early(uint templates, bool decides)
    {
        NetAdmission.UpdateGate(true, false, templates);
        using var decider = decides ? NetAdmission.OnJoin("policy", _ => null) : null;
        var arriving = Up(A, held: true);
        Up(B, held: true);
        if (decides) _net.Flags[B] |= NetNative.PeerProved;
        using var hold = NetAdmission.HoldPeer(arriving, "kiln.network", "its Kiln handshake is still arriving", Ten);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
    }

    [Fact]
    public void A_player_whose_handshake_cannot_be_read_is_not_refused_because_another_ones_is_on_its_way()
    {
        NetAdmission.UpdateGate(true, false, 0);
        var arriving = Up(A, held: true);
        var other = Up(B, held: true);
        _net.Flags[B] |= NetNative.PeerProved;
        using var hold = NetAdmission.HoldPeer(arriving, "kiln.network", "its Kiln handshake is still arriving", Ten);
        other.State = NetPeerState.Vanilla;
        NetAdmission.DecideVanilla(other, false, "unused", DateTime.UtcNow);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal(NetPeerState.Vanilla, other.State);
        Assert.Equal([B], _gate.Released);
    }

    private sealed class OffThreadBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => false;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void Registration_and_disposal_reject_a_non_tick_thread_without_consuming_the_handle()
    {
        var h = NetAdmission.HoldJoins("owner", "wait", Ten);
        var d = NetAdmission.OnJoin("owner", _ => null);
        var previous = Backend.Current;
        Backend.Current = new OffThreadBackend();
        try
        {
            Assert.Throws<InvalidOperationException>(() => NetAdmission.OnJoin("worker", _ => null));
            Assert.Throws<InvalidOperationException>(() => NetAdmission.PeersLacking("kiln:x", "1"));
            Assert.Throws<InvalidOperationException>(h.End);
            Assert.False(h.Ended);
            Assert.Throws<InvalidOperationException>(() => h.Refuse("worker"));
            Assert.Throws<InvalidOperationException>(d.Dispose);
        }
        finally { Backend.Current = previous; }
        h.End();
        d.Dispose();
        Assert.DoesNotContain(NetAdmission.Active, e => e.Kind is AdmissionKind.JoinHold or AdmissionKind.OnJoin);
    }

    [Fact]
    public void An_unloaded_owner_loses_its_requirements_and_callbacks_and_ends_its_holds()
    {
        var owner = HostAccess.CreateContext(new ModInfo("admission-owner", "owner", "1", Path.GetTempPath()), 993, Path.GetTempPath());
        var previous = ModContext.CurrentMod;
        AdmissionHold h;
        var calls = 0;
        try
        {
            ModContext.CurrentMod = owner;
            h = NetAdmission.HoldJoins("owner", "wait", Ten);
            NetAdmission.OnJoin("owner", _ => { calls++; return null; });
            NetAdmission.Require("owner", () => false, "no remap");
            Assert.True(NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x required").Ok);
        }
        finally { ModContext.CurrentMod = previous; }
        owner.Retire();
        Assert.True(h.Ended);
        Assert.DoesNotContain(NetAdmission.Active, e => e.Kind != AdmissionKind.BuiltIn);
        NetAdmission.Joined(Up(A));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void A_join_callback_runs_as_its_owner_and_its_peer_hold_ends_on_retirement()
    {
        var owner = HostAccess.CreateContext(new ModInfo("admission-owner", "owner", "1", Path.GetTempPath()), 994, Path.GetTempPath());
        var previous = ModContext.CurrentMod;
        AdmissionHold? h = null;
        ModContext? seen = null;
        try
        {
            ModContext.CurrentMod = owner;
            NetAdmission.OnJoin("owner", p => { seen = ModContext.CurrentMod; return h = NetAdmission.HoldPeer(p, "owner", "ack", Ten); });
        }
        finally { ModContext.CurrentMod = previous; }
        NetAdmission.Joined(Up(A, held: true));
        owner.Retire();
        Assert.Same(owner, seen);
        Assert.True(h?.Ended);
    }

    [Fact]
    public void Admission_kicks_run_each_step_and_a_failed_kick_stays_held_for_retry()
    {
        var p = Up(A, held: true);
        var h = NetAdmission.HoldPeer(p, "policy", "ack missing", Ten);
        h.Refuse("ack missing");
        _gate.KickResult = 3;
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(2));
        Assert.Equal([A], _gate.Kicked);
        Assert.NotNull(p.KickAt);
        Assert.True(NetEngine.KicksPending);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        _gate.KickResult = NetNative.Ok;
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(3));
        Assert.Equal([A, A], _gate.Kicked);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode); // until DOWN, even after a successful kick
    }

    [Fact]
    public void A_kick_the_game_s_session_kick_ended_counts_as_a_kick()
    {
        var p = Up(A, held: true);
        NetAdmission.HoldPeer(p, "policy", "ack missing", Ten).Refuse("ack missing");
        _gate.KickResult = NetNative.Ok; // kiln.net: no login failure on this build, the session kick ends it
        _net.Flags[A] = NetNative.PeerHeld | NetNative.PeerRefused | NetNative.PeerEnding;
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(2));
        Assert.Equal([A], _gate.Kicked);
        Assert.Null(p.KickAt);
        Assert.False(NetEngine.KicksPending);
        NetEngine.RefreshInfo(p);
        Assert.True(p.Ending);
        Assert.Null(p.BlockedSince);
        Assert.Contains(NetAdmission.StatusLines(), l => l.StartsWith("ending: ", StringComparison.Ordinal) && l.Contains("(0xa1)", StringComparison.Ordinal));
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode); // like any kicked peer: until it is gone
    }

    [Fact]
    public void A_refused_peer_nothing_can_end_is_not_retried_is_named_and_stops_holding_the_gate_after_kiln_net_s_limit()
    {
        var p = Up(A, held: true);
        NetAdmission.HoldPeer(p, "policy", "ack missing", Ten).Refuse("ack missing");
        _gate.KickResult = NetNative.Unavailable;
        _net.Flags[A] = NetNative.PeerHeld | NetNative.PeerRefused | NetNative.PeerBlocked;
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(2));
        Assert.Equal([A], _gate.Kicked);
        Assert.Null(p.KickAt); // another try changes nothing
        Assert.False(NetEngine.KicksPending);
        Assert.NotNull(p.BlockedSince);
        Assert.True(p.BlockedLogged);
        Assert.Contains(NetAdmission.StatusLines(), l => l.StartsWith("blocked: ", StringComparison.Ordinal) && l.Contains("(0xa1)", StringComparison.Ordinal));
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode); // within kiln.net's own hold limit it still holds the gate
        p.BlockedSince = DateTime.UtcNow - NetAdmission.BlockedCountsFor - TimeSpan.FromSeconds(1);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.NotEqual(NetAdmission.GateHoldAll, _gate.Mode); // then only kiln.net's refusal keeps it out
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Empty(_gate.Released);
    }

    [Fact]
    public void A_failed_kick_kiln_net_does_not_call_blocked_is_retried_and_keeps_holding_the_gate()
    {
        var p = Up(A, held: true);
        NetAdmission.HoldPeer(p, "policy", "ack missing", Ten).Refuse("ack missing");
        _gate.KickResult = NetNative.Unavailable;
        _net.Flags[A] = NetNative.PeerHeld; // an older kiln.net reports no refusal: only "hold all" keeps it out
        NetEngine.RunDueKicks(DateTime.UtcNow.AddSeconds(2));
        Assert.NotNull(p.KickAt);
        Assert.True(NetEngine.KicksPending);
        Assert.Null(p.BlockedSince);
        p.HeldSince = DateTime.UtcNow - TimeSpan.FromMinutes(5);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
    }

    [Fact]
    public void A_pending_vanilla_peer_rechecks_conditions_before_its_hold_ends()
    {
        var p = Up(A, held: true);
        p.State = NetPeerState.Vanilla;
        var h = NetAdmission.HoldJoins("menus", "menus", Ten);
        NetAdmission.DecideVanilla(p, false, "unused", DateTime.UtcNow);
        using var condition = NetAdmission.Require("remap", () => false, "remap missing");
        h.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Rejected, p.State);
    }

    [Fact]
    public void A_vanilla_event_cannot_waive_a_mandatory_requirement()
    {
        Assert.True(NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x required").Ok);
        var p = Up(A, held: true);
        NetAdmission.DecideVanilla(p, false, "unused", DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.Contains(_net.Sent, s => Wire.DecodeReject(s.Frame).Reason == "x required");
    }

    [Fact]
    public void With_nothing_registered_the_gate_follows_todays_rule()
    {
        NetAdmission.UpdateGate(modListKnown: true, builtInRefuse: false, kilnTemplates: 0);
        Assert.Equal(NetNative.GateOff, _gate.Mode);
        NetAdmission.UpdateGate(true, true, 0);
        Assert.Equal(NetNative.GateHold, _gate.Mode);
        NetAdmission.UpdateGate(false, false, 0);
        Assert.Equal(NetNative.GateHold, _gate.Mode);
        NetAdmission.UpdateGate(true, false, 3);
        Assert.Equal(NetNative.GateHold, _gate.Mode);
        Assert.Equal([NetNative.GateOff, NetNative.GateHold], _gate.Modes.Distinct());  // set only when it changes
        Assert.Equal(2, _gate.Modes.Count);
    }

    [Fact]
    public void Two_holders_one_ends_the_peer_stays_held()
    {
        var p = Up(A, held: true);
        var first = NetAdmission.HoldPeer(p, "one", "waits for one", Ten);
        var second = NetAdmission.HoldPeer(p, "two", "waits for two", Ten);
        Assert.False(NetAdmission.MayRelease(p, out var holder));
        Assert.Equal("one", holder);
        first.End();
        Assert.False(NetAdmission.MayRelease(p, out holder));
        Assert.Equal("two", holder);
        second.Dispose();
        Assert.True(NetAdmission.MayRelease(p, out holder));
        Assert.Null(holder);
    }

    [Fact]
    public void A_join_hold_keeps_every_peer_out_while_it_lives()
    {
        var a = Up(A, held: true);
        var b = Up(B, held: true);
        var h = NetAdmission.HoldJoins("menus", "menu declarations are not ready", Ten);
        Assert.False(NetAdmission.MayRelease(a, out var holder));
        Assert.Equal("menus", holder);
        Assert.False(NetAdmission.MayRelease(b, out _));
        var peerHold = NetAdmission.HoldPeer(b, "policy", "waits for its ack", Ten);
        h.End();
        Assert.True(NetAdmission.MayRelease(a, out _));
        Assert.False(NetAdmission.MayRelease(b, out holder));  // its own hold still lives
        Assert.Equal("policy", holder);
        peerHold.End();
        Assert.True(NetAdmission.MayRelease(b, out _));
    }

    [Fact]
    public void The_gate_goes_off_only_when_no_requirement_wants_a_hold()
    {
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetNative.GateOff, _gate.Mode);
        var joins = NetAdmission.HoldJoins("x", "x", Ten);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        var vanilla = NetAdmission.Require("remap", () => false, "no remap");
        joins.End();
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetNative.GateHold, _gate.Mode);  // only clients without Kiln wait now
        vanilla.Dispose();
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetNative.GateOff, _gate.Mode);
    }

    [Fact]
    public void Each_kind_of_requirement_wants_the_hold_all_mode_and_is_listed()
    {
        var p = Up(A, held: true);
        using var onJoin = NetAdmission.OnJoin("late-join", _ => null);
        Assert.True(NetAdmission.HoldsKilnPeers);
        Assert.Contains(NetAdmission.Active, e => e is { Kind: AdmissionKind.OnJoin, Holder: "late-join" });
        onJoin.Dispose();
        Assert.False(NetAdmission.HoldsKilnPeers);
        var h = NetAdmission.HoldPeer(p, "ack", "waits for the ack", Ten);
        Assert.Contains(NetAdmission.Active, e => e is { Kind: AdmissionKind.PeerHold, Holder: "ack", Peer: A } && e.Deadline != null);
        h.End();
        p.Declared["kiln:x"] = "1";  // a connected peer without it would keep it from being installed
        Assert.Equal(AdmissionResult.Success, NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x protocol 1 required"));
        Assert.True(NetAdmission.HoldsKilnPeers);
        Assert.Contains(NetAdmission.Active, e => e is { Kind: AdmissionKind.MandatoryProtocol, Holder: "kiln:x" });
        NetAdmission.SetMandatoryProtocol("kiln:x", "1", false, "");
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Fact]
    public void Vanilla_is_refused_by_the_built_in_rule_a_protocol_or_a_condition()
    {
        Assert.False(NetAdmission.VanillaRefused(false, out _));
        Assert.True(NetAdmission.VanillaRefused(true, out var why));
        Assert.Null(why);
        var allowed = true;
        using (NetAdmission.Require("remap", () => allowed, "Kiln-only items without a look-alike"))
        {
            Assert.False(NetAdmission.VanillaRefused(false, out _));
            allowed = false;
            Assert.True(NetAdmission.VanillaRefused(false, out why));
            Assert.Equal("Kiln-only items without a look-alike", why);
        }
        Assert.False(NetAdmission.VanillaRefused(false, out _));
        using (NetAdmission.Require("broken", () => throw new InvalidOperationException("boom"), "broken says no"))
            Assert.True(NetAdmission.VanillaRefused(false, out why));  // a condition that throws refuses
        NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x protocol 1 required");
        Assert.True(NetAdmission.VanillaRefused(false, out why));
        Assert.Equal("x protocol 1 required", why);
    }

    [Fact]
    public void A_peer_hold_past_its_deadline_refuses_the_peer_with_the_holders_reason()
    {
        var p = Up(A, held: true);
        var h = NetAdmission.HoldPeer(p, "policy", "base policy ack missing", TimeSpan.FromSeconds(1));
        NetAdmission.Expire(DateTime.UtcNow);
        Assert.False(h.Ended);
        NetAdmission.Expire(DateTime.UtcNow.AddSeconds(2));
        Assert.True(h.Ended);
        Assert.Equal(NetPeerState.Rejected, p.State);
        Assert.NotNull(p.KickAt);
        Assert.Contains(_net.Sent, s => s.Peer == A && Wire.TryHeader(s.Frame, out var t) && t == Wire.Type.Reject &&
                                        Wire.DecodeReject(s.Frame).Reason == "base policy ack missing");
        Assert.True(NetAdmission.MayRelease(p, out _));  // nothing holds it; it is on its way out
        Assert.Empty(_gate.Released);
    }

    [Fact]
    public void A_refused_kiln_client_keeps_hold_all_on_until_it_is_gone()
    {
        var p = Up(A, held: true);
        p.State = NetPeerState.Ready;
        var h = NetAdmission.HoldPeer(p, "policy", "ack missing", TimeSpan.FromSeconds(1));
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        NetAdmission.Expire(DateTime.UtcNow.AddSeconds(2));
        Assert.True(h.Ended);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);  // lowering the gate now would let the refused peer in
        NetEngine.OnPeer(A, false);  // kicked: it left
        Assert.NotEqual(NetAdmission.GateHoldAll, _gate.Mode);
    }

    [Fact]
    public void A_join_hold_past_its_deadline_ends_and_lets_the_others_decide()
    {
        var p = Up(A, held: true);
        var h = NetAdmission.HoldJoins("menus", "menus", TimeSpan.FromSeconds(1));
        NetAdmission.Expire(DateTime.UtcNow.AddSeconds(2));
        Assert.True(h.Ended);
        Assert.Equal(NetPeerState.Connecting, p.State);  // not refused
        Assert.True(NetAdmission.MayRelease(p, out _));
    }

    [Fact]
    public void Refusing_a_join_hold_refuses_the_peers_it_holds()
    {
        var a = Up(A, held: true);
        var b = Up(B);  // not held: not in the gate yet
        var h = NetAdmission.HoldJoins("policy", "policy change", Ten);
        h.Refuse("the policy change failed");
        Assert.Equal(NetPeerState.Rejected, a.State);
        Assert.NotEqual(NetPeerState.Rejected, b.State);
        Assert.True(NetAdmission.HoldsKilnPeers);  // "hold all" stays on until the refused peer is kicked
        NetEngine.OnPeer(A, false);
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Fact]
    public void Deadlines_are_bounded()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NetAdmission.HoldJoins("x", "x", TimeSpan.FromSeconds(26)));
        Assert.Throws<ArgumentOutOfRangeException>(() => NetAdmission.HoldJoins("x", "x", TimeSpan.Zero));
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Fact]
    public void Without_hold_all_the_kiln_holds_are_unavailable()
    {
        var p = Up(A, held: true);
        _gate.Caps = NetNative.GateCanHold;
        var e = Assert.Throws<KilnUnavailableException>(() => NetAdmission.HoldJoins("x", "x", Ten));
        Assert.Equal("net.gate.hold_all", e.Capability);
        Assert.Equal("net.gate.hold_all", Assert.Throws<KilnUnavailableException>(() => NetAdmission.HoldPeer(p, "x", "x", Ten)).Capability);
        Assert.Equal("net.gate.hold_all", Assert.Throws<KilnUnavailableException>(() => NetAdmission.OnJoin("x", _ => null)).Capability);
        Assert.False(NetAdmission.CanHoldKilnPeers);
        // a protocol needs only the plain gate: clients without it are refused in the hello
        Assert.False(NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x").Ok);  // peer A lacks it: not installed
        Assert.False(NetAdmission.HoldsKilnPeers);
        p.Declared["kiln:x"] = "1";
        Assert.True(NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x").Ok);
        NetAdmission.UpdateGate(true, false, 0);
        Assert.Equal(NetNative.GateHold, _gate.Mode);  // no hold-all here: today's hold for clients without Kiln
    }

    [Fact]
    public void Without_the_gate_hook_holds_and_protocols_are_refused()
    {
        _gate.Caps = 0;
        Assert.Equal("net.gate", Assert.Throws<KilnUnavailableException>(() => NetAdmission.HoldJoins("x", "x", Ten)).Capability);
        var r = NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x");
        Assert.False(r.Ok);
        Assert.Contains("net.gate", r.Reason);
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Fact]
    public void Without_a_server_role_every_call_answers_ok_and_registers_nothing()
    {
        NetEngine.TestServerRole = false;
        Assert.False(NetAdmission.CanHoldKilnPeers);
        Assert.Empty(NetAdmission.PeersLacking("kiln:x", "1"));
        Assert.True(NetAdmission.SetMandatoryProtocol("kiln:x", "1", true, "x").Ok);
        Assert.True(NetAdmission.HoldJoins("x", "x", Ten).Ended);
        NetAdmission.OnJoin("x", _ => null).Dispose();
        NetAdmission.Require("x", () => false, "x").Dispose();
        Assert.False(NetAdmission.HoldsKilnPeers);
        Assert.Empty(NetAdmission.Active.Where(e => e.Kind != AdmissionKind.BuiltIn));
    }

    [Fact]
    public void A_peer_in_the_world_is_not_held_again_and_a_leaving_peer_takes_its_holds()
    {
        var p = Up(A, held: true);
        p.InGameSince = DateTime.UtcNow;
        Assert.True(NetAdmission.HoldPeer(p, "late", "x", Ten).Ended);
        var q = Up(B, held: true);
        var h = NetAdmission.HoldPeer(q, "ack", "x", Ten);
        NetEngine.OnPeer(B, false);
        Assert.True(h.Ended);
        Assert.False(NetAdmission.HoldsKilnPeers);
    }

    [Fact]
    public void Under_hold_all_a_held_kiln_client_goes_in_when_its_last_hold_ends()
    {
        var p = Up(A, held: true);
        p.State = NetPeerState.Ready;
        var decider = NetAdmission.OnJoin("late-join", _ => null);  // keeps "hold all" on after the holds end
        var joins = NetAdmission.HoldJoins("menus", "menus", Ten);
        var mine = NetAdmission.HoldPeer(p, "ack", "waits for the ack", Ten);
        Assert.Equal(NetAdmission.GateHoldAll, _gate.Mode);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        joins.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);  // its own hold still lives
        mine.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal([A], _gate.Released);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Single(_gate.Released);  // once
        decider.Dispose();
        Assert.NotEqual(NetAdmission.GateHoldAll, _gate.Mode);  // nothing left: kiln.net's own rule lets proved peers go
    }

    [Fact]
    public void Under_hold_all_a_peer_whose_hello_did_not_pass_is_never_let_in()
    {
        var connecting = Up(A, held: true);  // no hello yet
        var rejected = Up(B, held: true);
        rejected.State = NetPeerState.Rejected;
        using var onJoin = NetAdmission.OnJoin("x", _ => null);
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.Equal(NetPeerState.Connecting, connecting.State);
    }

    [Fact]
    public void A_vanilla_client_let_in_while_a_hold_lives_waits_for_it()
    {
        var p = Up(A, held: true);
        var joins = NetAdmission.HoldJoins("menus", "menus", Ten);
        NetAdmission.DecideVanilla(p, refuse: false, "unused", DateTime.UtcNow);
        Assert.Empty(_gate.Released);
        Assert.True(NetAdmission.StepNeeded);
        joins.End();
        NetAdmission.Step(DateTime.UtcNow);
        Assert.Equal([A], _gate.Released);
    }

    [Fact]
    public void An_onjoin_decider_holds_a_joining_peer_and_one_that_throws_refuses_it()
    {
        var p = Up(A, held: true);
        p.State = NetPeerState.Ready;
        using (NetAdmission.OnJoin("late-join", peer => NetAdmission.HoldPeer(peer, "late-join", "waits for the ack", Ten)))
        {
            NetAdmission.Joined(p);
            Assert.False(NetAdmission.MayRelease(p, out var holder));
            Assert.Equal("late-join", holder);
        }
        var q = Up(B, held: true);
        q.State = NetPeerState.Ready;
        using (NetAdmission.OnJoin("broken", _ => throw new InvalidOperationException("boom")))
            NetAdmission.Joined(q);
        Assert.Equal(NetPeerState.Rejected, q.State);
    }

    [Fact]
    public void Frames_are_counted_per_peer_and_a_peer_that_never_spoke_has_none()
    {
        var a = Up(A);
        var b = Up(B);
        var hello = new Wire.Hello(Wire.Protocol, Game.KilnVersion, 1, [], [], new Dictionary<string, string>());
        NetEngine.OnFrame(A, Wire.EncodeHello(hello));  // in: the hello; out: its Welcome
        NetEngine.OnFrame(A, [1, 2, 3]);                // a frame without Kiln's header still came on channel 12
        Assert.Equal(2, a.FramesIn);
        Assert.Equal(1, a.FramesOut);
        Assert.Equal(0, b.FramesIn);
        Assert.Equal(0, b.FramesOut);
        NetAdmission.DecideVanilla(b, refuse: true, "needs Kiln", DateTime.UtcNow);  // the REJECT its game discards
        Assert.Equal(1, b.FramesOut);
        Assert.Equal(0, b.FramesIn);
    }

    [Fact]
    public void Letting_a_vanilla_client_in_or_refusing_it_goes_through_one_place()
    {
        var p = Up(A, held: true);
        NetAdmission.DecideVanilla(p, refuse: false, "unused", DateTime.UtcNow);
        Assert.Equal([A], _gate.Released);
        Assert.True(NetAdmission.InWorld(p));
        var q = Up(B, held: true);
        NetAdmission.DecideVanilla(q, refuse: true, "needs Kiln", DateTime.UtcNow);
        Assert.NotNull(q.KickAt);
        Assert.Single(_gate.Released);
        Assert.Contains(_net.Sent, s => s.Peer == B && Wire.DecodeReject(s.Frame).Reason == "needs Kiln");
    }
}
