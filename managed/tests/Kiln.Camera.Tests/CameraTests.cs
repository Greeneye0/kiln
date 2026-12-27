// SPDX-License-Identifier: MIT
// Kiln.Camera's own code on the test kit's kiln.camera: what a request must look like, which row each part asks for,
// how the service's answers come back (a task, never inside the call), and what Camera.Changed says and when.
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace CameraTests;

public sealed class CameraProbeMod : Mod
{
    public override void OnLoad() { }
}

public sealed class CameraTests
{
    private static readonly EntityId Player = new(5);
    private static readonly TimeSpan Minute = TimeSpan.FromSeconds(60);

    // A harness whose server world runs, with a mod loaded: camera leases belong to a mod (owner 0 is refused).
    private static KilnHarness Started(out ModHandle mod)
    {
        var kiln = new KilnHarness();
        mod = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe"));
        kiln.Step(2);
        return kiln;
    }

    // The entries throw before they return a task: the call is run for the exception, not awaited.
    private static void Sync(KilnHarness kiln, ModHandle mod, Func<Task<CameraResult>> call) => _ = kiln.As(mod, call);

    private static CameraOverride Lens(float degrees = 40) => new(Lens: new CameraLens(degrees));

    [Fact]
    public void LocalLevelViewFollowsTheConfirmedRevision()
    {
        using var kiln = Started(out var mod);
        var q = new CameraOverride(Duration: Minute)
        {
            CutAbove = 12.6f, CutSlope = new(123456.789, -2, .25f, -.125f), DetailCentre = new(-1.25, 10, 170), DetailRadius = 120
        };
        Assert.NotEmpty(default(CameraCutSlope).DisplayName);
        foreach (var invalid in new[] { q with { CutAbove = null }, q with { CutSlope = new(double.NaN, 0, 0, 0) },
                     q with { CutSlope = new(0, 0, 0, float.PositiveInfinity) } })
            Assert.Throws<ArgumentException>(() => CameraRequests.Build(invalid, CameraEndpoint.Local, default, "test"));
        kiln.Capabilities.Override("camera.local_detail", false, "one focus missing");
        Assert.Equal("camera.local_detail", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetLocal(q))).Capability);
        kiln.Capabilities.ClearOverride("camera.local_detail");
        var task = kiln.As(mod, () => Camera.SetLocal(q));
        kiln.Step();
        var lease = task.Result.Lease;
        Assert.Equal(q, Camera.InfoOf(lease)!.Request);
        var revision = kiln.As(mod, () => Camera.Update(lease, Lens()));
        Assert.Equal(q, Camera.InfoOf(lease)!.Request);
        kiln.Step();
        Assert.True(revision.Result.Ok);
        Assert.Null(Camera.InfoOf(lease)!.Request.DetailCentre);
        Assert.Null(Camera.InfoOf(lease)!.Request.CutAbove);
        Assert.Null(Camera.InfoOf(lease)!.Request.CutSlope);
        Assert.Null(Camera.InfoOf(lease)!.Request.DetailRadius);
    }

    private static CameraPose At(double x) => new(new WorldPosition(x, 10, 0), Quaternion.Identity);

    // Runs `call` as code of a mod context the host would make (owner 77), for a harness that has loaded no mod yet.
    private static T AsModContext<T>(Func<T> call)
    {
        var outer = HostAccess.Current;
        HostAccess.Current = HostAccess.CreateContext(new ModInfo("camera-context", "camera-context", "1.0.0", "no-such-folder"), 77, "no-such-folder");
        try
        {
            return call();
        }
        finally
        {
            HostAccess.Current = outer;
        }
    }

    [Fact]
    public void Writes_outside_mod_code_are_refused_before_the_service_is_asked()
    {
        using var kiln = Started(out var mod);
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraBuildingFirstPerson, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        var calls = kiln.Camera.Calls.Count;
        var mode = new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting), InputPolicy: CameraInputPolicy.StockMode);
        foreach (var call in new Func<Task<CameraResult>>[]
                 {
                     () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute),
                     () => Camera.Set(Player, mode),
                     () => Camera.SetLocal(Lens()),
                     () => Camera.SetLocal(mode),
                     () => Camera.Update(lease, mode),
                     () => Camera.End(lease),
                     () => Task.FromResult(Camera.Kick(lease, Vector3.UnitY, TimeSpan.Zero, TimeSpan.FromSeconds(1))),
                 })
        {
            var e = Assert.Throws<InvalidOperationException>(() => Sync0(kiln, call));
            Assert.Contains("mod code", e.Message);
        }
        Assert.Equal(calls, kiln.Camera.Calls.Count);   // nothing reached the service
        var end = kiln.As(mod, () => Camera.End(lease));
        kiln.Step();
        Assert.Equal((true, false), (end.Result.Ok, end.Result.AlreadyEnded));   // the mod's own lease was untouched
    }

    // As Kiln itself (no mod): owner 0.
    private static void Sync0(KilnHarness kiln, Func<Task<CameraResult>> call) => _ = kiln.Run(call);

    [Fact]
    public void A_mode_lock_is_answered_a_step_later_and_Changed_follows_the_answer()
    {
        using var kiln = Started(out var mod);
        var seen = new List<(CameraChange Change, bool TaskDone)>();
        Task<CameraResult>? task = null;
        Action<CameraChange> handler = c => seen.Add((c, task!.IsCompleted));
        kiln.Run(() => Camera.Changed += handler);
        try
        {
            task = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraBuildingFirstPerson, Minute, CameraTransitionOverride.CameraTransitionLerpSpeed, priority: 7));
            Assert.False(task.IsCompleted);   // accepted is not applied: never inside the call
            Assert.Empty(seen);
            var call = Assert.Single(kiln.Camera.Calls);
            Assert.Equal((FakeCameraCallKind.Apply, 1u, Player, 1u, 60000u, 7, 0u), (call.Kind, call.Endpoint, call.Player, call.Parts, call.DurationMs, call.Priority, call.Refusal));
            kiln.Step();
            Assert.True(task.IsCompleted);
            var result = task.Result;
            Assert.True(result.Ok);
            Assert.Null(result.Reason);
            Assert.Equal((CameraReason.None, 1ul, CameraCommitScope.ServerState, false, false), (result.ReasonCode, result.Revision, result.CommitScope, result.MayHaveApplied, result.AlreadyEnded));
            Assert.Equal(new CameraLease(call.Lease, CameraEndpoint.ServerMode, Player, 1), result.Lease);
            var (change, done) = Assert.Single(seen);
            Assert.True(done);   // the request's own answer comes before its event
            Assert.Equal((result.Lease, 1ul, CameraChangeKind.Applied, CameraEndReason.None), (change.Lease, change.Revision, change.Kind, change.EndReason));
            kiln.Step(3);
            Assert.Single(seen);   // once
        }
        finally
        {
            kiln.Run(() => Camera.Changed -= handler);
        }
    }

    [Fact]
    public void Update_and_end_follow_the_lease_and_a_second_end_says_already_ended()
    {
        using var kiln = Started(out var mod);
        var seen = new List<CameraChange>();
        Action<CameraChange> handler = seen.Add;
        kiln.Run(() => Camera.Changed += handler);
        try
        {
            var applied = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraBuildingFirstPerson, Minute));
            kiln.Step();
            var lease = applied.Result.Lease;
            var updated = kiln.As(mod, () => Camera.Update(lease, new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting), Duration: Minute, InputPolicy: CameraInputPolicy.StockMode),
                CameraUpdateTiming.Restart));
            kiln.Step();
            Assert.Equal((true, 2ul, CameraCommitScope.ServerState), (updated.Result.Ok, updated.Result.Revision, updated.Result.CommitScope));
            // a mode lease stays a mode lease; a lease of another player is another endpoint
            var visual = kiln.As(mod, () => Camera.Update(lease with { Endpoint = CameraEndpoint.ServerMode }, Lens()));
            var other = kiln.As(mod, () => Camera.Update(lease with { Player = new EntityId(6) },
                new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting), InputPolicy: CameraInputPolicy.StockMode)));
            var unknown = kiln.As(mod, () => Camera.End(lease with { Value = 987654 }));
            kiln.Step();
            Assert.Equal((false, CameraReason.LeaseKind), (visual.Result.Ok, visual.Result.ReasonCode));
            Assert.Equal((false, CameraReason.WrongEndpoint), (other.Result.Ok, other.Result.ReasonCode));
            Assert.Equal((false, CameraReason.UnknownLease), (unknown.Result.Ok, unknown.Result.ReasonCode));
            Assert.NotNull(unknown.Result.Reason);   // a refusal always has words
            var ended = kiln.As(mod, () => Camera.End(lease));
            Assert.False(ended.IsCompleted);
            kiln.Step();
            Assert.Equal((true, false), (ended.Result.Ok, ended.Result.AlreadyEnded));
            var again = kiln.As(mod, () => Camera.End(lease));
            kiln.Step();
            Assert.Equal((true, true, CameraReason.None), (again.Result.Ok, again.Result.AlreadyEnded, again.Result.ReasonCode));
            Assert.Equal([CameraChangeKind.Applied, CameraChangeKind.Updated, CameraChangeKind.Ended], seen.Select(c => c.Kind));
            Assert.Equal((CameraEndReason.Released, 2ul), (seen[2].EndReason, seen[2].Revision));   // one Ended, however often it is ended
            Assert.Empty(kiln.Camera.Leases);
        }
        finally
        {
            kiln.Run(() => Camera.Changed -= handler);
        }
    }

    [Fact]
    public void One_owner_updates_another_owner_needs_a_higher_priority_and_the_old_lease_ends_first()
    {
        using var kiln = Started(out var mod);
        var other = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe-2"));
        kiln.Step();
        var seen = new List<CameraChange>();
        Action<CameraChange> handler = seen.Add;
        kiln.Run(() => Camera.Changed += handler);
        try
        {
            var first = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraBuildingFirstPerson, Minute, priority: 10));
            kiln.Step();
            var same = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, priority: 900));          // the same mod again
            var equal = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, priority: 10));      // another mod, not higher
            kiln.Step();
            Assert.Equal((false, CameraReason.AlreadyOwned), (same.Result.Ok, same.Result.ReasonCode));
            Assert.Equal((false, CameraReason.Busy), (equal.Result.Ok, equal.Result.ReasonCode));
            Assert.Single(seen);
            var foreign = kiln.As(other, () => Camera.End(first.Result.Lease));
            var higher = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, priority: 11));
            kiln.Step();
            Assert.Equal((false, CameraReason.ForeignOwner), (foreign.Result.Ok, foreign.Result.ReasonCode));
            Assert.True(higher.Result.Ok);
            Assert.Equal([(CameraChangeKind.Applied, first.Result.Lease.Value), (CameraChangeKind.Ended, first.Result.Lease.Value), (CameraChangeKind.Applied, higher.Result.Lease.Value)],
                seen.Select(c => (c.Kind, c.Lease.Value)));
            Assert.Equal(CameraEndReason.Superseded, seen[1].EndReason);
            // the old lease's owner can still "end" it: it has ended, and the successor is not touched
            var late = kiln.As(mod, () => Camera.End(first.Result.Lease));
            kiln.Step();
            Assert.Equal((true, true), (late.Result.Ok, late.Result.AlreadyEnded));
            Assert.Equal([higher.Result.Lease.Value], kiln.Camera.Leases);
            // a lease that runs out says so
            Assert.True(kiln.Camera.Expire(higher.Result.Lease.Value));
            kiln.Step();
            Assert.Equal((CameraChangeKind.Ended, CameraEndReason.Expired), (seen[^1].Kind, seen[^1].EndReason));
        }
        finally
        {
            kiln.Run(() => Camera.Changed -= handler);
        }
    }

    [Fact]
    public void Each_part_asks_for_its_own_row()
    {
        using var kiln = Started(out var mod);
        // a lens needs no pose row
        kiln.Capabilities.Override("camera.local_pose", false, "switched off by the test");
        kiln.Capabilities.Override("camera.local_profile", false, "switched off by the test");
        var lens = kiln.As(mod, () => Camera.SetLocal(Lens()));
        kiln.Step();
        Assert.Equal((true, CameraCommitScope.ClientFrame, CameraEndpoint.Local), (lens.Result.Ok, lens.Result.CommitScope, lens.Result.Lease.Endpoint));
        var call = kiln.Camera.Calls[^1];
        Assert.Equal((2u, 16u, 10000u), (call.Endpoint, call.Parts, call.DurationMs));   // the local endpoint, the lens part alone, 10 s by default
        var path = new CameraOverride(Path: new CameraPath([new CameraKey(TimeSpan.Zero, At(1)), new CameraKey(TimeSpan.FromSeconds(1), At(2))]));
        Assert.Equal("camera.local_pose", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetLocal(path))).Capability);
        var follow = new CameraOverride(Profile: new CameraProfile(EntityId.None, 8, Vector3.Zero), Lens: new CameraLens(70));
        Assert.Equal("camera.local_profile", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetLocal(follow))).Capability);
        Assert.Equal(CameraCapability.LocalFov | CameraCapability.LocalShake | CameraCapability.LocalAim | CameraCapability.LocalCut | CameraCapability.LocalDetail, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local)));
        kiln.Capabilities.ClearOverride("camera.local_pose");
        kiln.Capabilities.ClearOverride("camera.local_profile");
        const CameraCapability parts = CameraCapability.LocalPose | CameraCapability.LocalFov | CameraCapability.LocalProfile | CameraCapability.LocalShake
            | CameraCapability.LocalAim | CameraCapability.LocalCut | CameraCapability.LocalDetail;
        Assert.Equal(parts | CameraCapability.LocalCloser | CameraCapability.LocalMotion | CameraCapability.LocalTilt | CameraCapability.LocalKick, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local)));
        // a follow camera that comes closer, goes by its target's movement, leans or trembles needs no row of its own: without it the profile works
        // as before, and the bit says so
        kiln.Capabilities.Override("camera.local_closer", false, "switched off by the test");
        kiln.Capabilities.Override("camera.local_motion", false, "switched off by the test");
        kiln.Capabilities.Override("camera.local_tilt", false, "switched off by the test");
        kiln.Capabilities.Override("camera.local_kick", false, "switched off by the test");
        Assert.Equal(parts, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local)));
        var closer = follow with { Profile = follow.Profile! with { Collision = CameraCollisionPolicy.Closer, BySpeed = [new(20), new(45, 2.5f, 14) { TrembleMetres = 0.03f }], Lead = new(), Tilt = new() } };
        var held = kiln.As(mod, () => Camera.Update(lens.Result.Lease, closer));
        kiln.Step();
        Assert.True(held.Result.Ok);
        kiln.Capabilities.ClearOverride("camera.local_closer");
        kiln.Capabilities.ClearOverride("camera.local_motion");
        kiln.Capabilities.ClearOverride("camera.local_tilt");
        kiln.Capabilities.ClearOverride("camera.local_kick");
        Assert.Equal(CameraCapability.ServerMode, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.ServerMode)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Camera.GetCapabilities((CameraEndpoint)9)));

        kiln.Capabilities.Override("camera.local_fov", false, "switched off by the test");
        Assert.Equal("camera.local_fov", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetLocal(Lens()))).Capability);
        kiln.Capabilities.Override("camera.server_mode", false, "switched off by the test");
        Assert.Equal("camera.server_mode",
            Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute))).Capability);
        // a server's visual request for a player's client needs the transport: with its row off, it is named
        kiln.Capabilities.Override("camera.remote", false, "switched off by the test");
        Assert.Equal("camera.remote", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.Set(Player, Lens()))).Capability);
        Assert.Equal("camera.rendered_snapshot", Assert.Throws<KilnUnavailableException>(() => kiln.Run(Camera.GetVisual)).Capability);
        // an update asks only for camera.service itself; the service's "unavailable" is named by the part row that is off
        Assert.Equal("camera.local_fov", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.Update(lens.Result.Lease, Lens(50)))).Capability);
        // ending still works while a row is off
        var end = kiln.As(mod, () => Camera.End(lens.Result.Lease));
        kiln.Step();
        Assert.True(end.Result.Ok);
    }

    [Fact]
    public void The_aggregate_rows_follow_the_part_rows()
    {
        using var kiln = Started(out var mod);
        kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local));   // Kiln.Camera has started: its rows are reported
        bool Is(string row) => kiln.Run(() => Capabilities.Is(row));
        Assert.True(Is("camera.service"));
        Assert.True(Is("camera.local"), kiln.Run(() => Capabilities.Why("camera.local")));
        Assert.True(Is("camera.server"), kiln.Run(() => Capabilities.Why("camera.server")));
        Assert.True(Is("camera.remote"));   // the kit models a server's requests for players it made Kiln clients
        Assert.False(Is("camera.resource_profile"));
        // the local aggregate goes with the last local part; the server aggregate still has the mode lock
        foreach (var row in new[] { "camera.local_pose", "camera.local_fov", "camera.local_profile", "camera.local_shake", "camera.local_cut", "camera.local_detail" })
            kiln.Capabilities.Override(row, false, "switched off by the test");
        kiln.Step(25);   // the rows are reported again every 25 steps
        Assert.False(Is("camera.local"));
        Assert.True(Is("camera.server"));
        kiln.Capabilities.Override("camera.server_mode", false, "switched off by the test");
        kiln.Step(25);
        Assert.True(Is("camera.server"));   // camera.remote still serves a server's requests
        kiln.Capabilities.Override("camera.remote", false, "switched off by the test");
        kiln.Step(25);
        Assert.False(Is("camera.server"));
    }

    // Since 0.2.0-dev.32.17: on a dedicated server kiln.camera reports every camera.local_* row wrong-side, and then the
    // aggregate is wrong-side too (it was service-missing, so the launcher counted it as a feature that is off). One part
    // that is off for another reason keeps the aggregate service-missing. The kit's camera fake has no side, so the test
    // reports the parts itself (Kiln's own owner, in the kit's process-wide registry) and takes them back at the end.
    [Fact]
    public void The_local_aggregate_is_wrong_side_when_every_local_part_is()
    {
        using var kiln = Started(out _);
        kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local));
        string[] parts = ["camera.local_pose", "camera.local_fov", "camera.local_profile", "camera.local_shake", "camera.local_cut", "camera.local_detail"];
        void Side(string row) => kiln.Run(() => Capabilities.Report(row, CapabilityState.Unavailable, CapabilityReason.WrongSide,
            "the local camera of a game client"));
        try
        {
            foreach (var row in parts[..^1]) Side(row);
            kiln.Capabilities.Override(parts[^1], false, "switched off by the test");
            kiln.Step(25);
            var local = kiln.Run(() => Capabilities.Get("camera.local"));
            Assert.Equal(CapabilityState.Unavailable, local.State);
            Assert.Equal(CapabilityReason.ServiceMissing, local.Reason);
            Assert.Equal("no camera.local_* row is on", local.ReasonText);
            kiln.Capabilities.ClearOverride(parts[^1]);
            Side(parts[^1]);
            kiln.Step(25);
            local = kiln.Run(() => Capabilities.Get("camera.local"));
            Assert.Equal(CapabilityReason.WrongSide, local.Reason);
            Assert.Equal("no camera.local_* row is on: the local camera of a game client", local.ReasonText);
            Assert.True(kiln.Run(() => Capabilities.Is("camera.server")));  // the server's requests are not the client's
        }
        finally
        {
            // an available report hides behind every other: the fake's rows stand again for the next tests
            foreach (var row in parts) kiln.Run(() => Capabilities.Report(row, CapabilityState.Available));
            kiln.Step(25);
        }
        Assert.True(kiln.Run(() => Capabilities.Is("camera.local")), kiln.Run(() => Capabilities.Why("camera.local")));
    }

    [Fact]
    public void A_mode_lock_is_not_a_local_request_and_takes_StockMode_only()
    {
        using var kiln = Started(out var mod);
        var mode = new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting), InputPolicy: CameraInputPolicy.StockMode);
        var local = kiln.As(mod, () => Camera.SetLocal(mode));
        Assert.True(local.IsCompleted);   // nothing was asked of the service
        Assert.Equal((false, CameraReason.WrongEndpoint, 0ul), (local.Result.Ok, local.Result.ReasonCode, local.Result.Lease.Value));
        Assert.NotNull(local.Result.Reason);
        Assert.Empty(kiln.Camera.Calls);
        // AimToo on a mode lock: the stock mode already moves the game's own camera and aim (StockMode)
        var aimLock = kiln.As(mod, () => Camera.Set(Player, mode with { InputPolicy = CameraInputPolicy.AimToo }));
        kiln.Step();
        Assert.Equal((false, CameraReason.InputPolicyUnsupported), (aimLock.Result.Ok, aimLock.Result.ReasonCode));
        Assert.Empty(kiln.Camera.Leases);
        // the server's entry takes a mode lock as SetMode does
        var set = kiln.As(mod, () => Camera.Set(Player, mode));
        kiln.Step();
        Assert.Equal((true, CameraEndpoint.ServerMode), (set.Result.Ok, set.Result.Lease.Endpoint));
    }

    [Fact]
    public void AimToo_needs_camera_local_aim_here_and_the_aim_bit_of_a_remote_client()
    {
        using var kiln = Started(out var mod);
        // a local AimToo request is a visual request: answered for the client frame that showed it (and the input took it)
        var aim = kiln.As(mod, () => Camera.SetLocal(Lens() with { InputPolicy = CameraInputPolicy.AimToo }));
        kiln.Step();
        Assert.Equal((true, CameraCommitScope.ClientFrame, CameraEndpoint.Local), (aim.Result.Ok, aim.Result.CommitScope, aim.Result.Lease.Endpoint));
        var end = kiln.As(mod, () => Camera.End(aim.Result.Lease));
        kiln.Step();
        Assert.True(end.Result.Ok);
        // no input path in this client: unavailable at once, and the row is named; VisualOnly is not touched
        kiln.Capabilities.Override("camera.local_aim", false, "switched off by the test");
        Assert.Equal("camera.local_aim",
            Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.SetLocal(Lens() with { InputPolicy = CameraInputPolicy.AimToo }))).Capability);
        Assert.Equal(CameraCapability.LocalPose | CameraCapability.LocalFov | CameraCapability.LocalProfile | CameraCapability.LocalShake |
            CameraCapability.LocalCloser | CameraCapability.LocalMotion | CameraCapability.LocalKick | CameraCapability.LocalTilt | CameraCapability.LocalCut | CameraCapability.LocalDetail,
            kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local)));
        var plain = kiln.As(mod, () => Camera.SetLocal(Lens()));
        kiln.Step();
        Assert.True(plain.Result.Ok);
        Assert.Equal("camera.local_aim",
            Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.Update(plain.Result.Lease, Lens(50) with { InputPolicy = CameraInputPolicy.AimToo }))).Capability);
        kiln.Capabilities.ClearOverride("camera.local_aim");
        // a server's AimToo for a player: that player's client must offer the aim bit, as for any part
        kiln.Camera.KilnClient(Player);   // the four parts, no aim
        var noAim = kiln.As(mod, () => Camera.Set(Player, Lens() with { InputPolicy = CameraInputPolicy.AimToo }));
        kiln.Step();
        Assert.Equal((false, CameraReason.ClientCapability), (noAim.Result.Ok, noAim.Result.ReasonCode));
        kiln.Camera.KilnClient(Player, 30 | (ulong)CameraCapability.LocalAim);
        Assert.Equal(CameraCapability.Remote | (CameraCapability)30 | CameraCapability.LocalAim, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Remote, Player)));
        var remote = kiln.As(mod, () => Camera.Set(Player, Lens() with { InputPolicy = CameraInputPolicy.AimToo }));
        kiln.Step();
        Assert.Equal((true, CameraEndpoint.Remote, CameraCommitScope.ClientFrame), (remote.Result.Ok, remote.Result.Lease.Endpoint, remote.Result.CommitScope));
    }

    [Fact]
    public void Without_a_world_the_answer_is_at_once_and_not_a_wait()
    {
        using var kiln = new KilnHarness();   // no step yet: no world runs, and no mod is loaded (mods load at the first step)
        var (mode, local) = kiln.Run(() => AsModContext(() =>
            (Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute), Camera.SetLocal(Lens()))));
        Assert.True(mode.IsCompleted);
        Assert.Equal((false, CameraReason.PeerUnavailable), (mode.Result.Ok, mode.Result.ReasonCode));
        Assert.True(local.IsCompleted);
        Assert.Equal((false, CameraReason.NoCameraFrame), (local.Result.Ok, local.Result.ReasonCode));
    }

    [Fact]
    public void A_mod_that_unloads_has_its_waiting_request_cancelled()
    {
        using var kiln = Started(out var stays);
        var mod = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe-2"));
        kiln.Step();
        var waiting = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        var calls = 0;
        kiln.As(mod, () => Camera.Changed += _ => calls++);
        kiln.Unload(mod, checkCollected: false);
        Assert.True(waiting.IsCanceled);
        kiln.Step(2);   // the service's late answer finds nobody, and the mod's handler is gone
        Assert.Equal(0, calls);
        Assert.Throws<ArgumentException>(() => Sync(kiln, stays, () => Camera.End(default)));
    }

    [Fact]
    public void A_handler_that_throws_does_not_stop_the_others()
    {
        using var kiln = Started(out var mod);
        var calls = 0;
        Action<CameraChange> bad = _ => throw new InvalidOperationException("the test's handler throws");
        Action<CameraChange> good = _ => calls++;
        kiln.Run(() => { Camera.Changed += bad; Camera.Changed += good; });
        try
        {
            var task = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
            kiln.Step();
            Assert.True(task.Result.Ok);
            Assert.Equal(1, calls);
        }
        finally
        {
            kiln.Run(() => { Camera.Changed -= bad; Camera.Changed -= good; });
        }
    }

    [Fact]
    public void A_servers_visual_reaches_only_a_Kiln_client_that_offers_the_parts()
    {
        using var kiln = Started(out var mod);
        Assert.Equal(CameraCapability.Remote, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Remote, Player)));
        // nobody of that id is connected: PeerUnavailable, as the bridge says (review S8 N7)
        var absent = kiln.As(mod, () => Camera.Set(Player, Lens()));
        kiln.Step();
        Assert.Equal((false, CameraReason.PeerUnavailable), (absent.Result.Ok, absent.Result.ReasonCode));
        // a connected player whose client has no Kiln: RequiresKilnClient
        var guest = kiln.Players.Join("vanilla-guest");
        kiln.Step();
        var vanilla = kiln.As(mod, () => Camera.Set(guest.Entity, Lens()));
        kiln.Step();
        Assert.Equal((false, CameraReason.RequiresKilnClient), (vanilla.Result.Ok, vanilla.Result.ReasonCode));
        kiln.Camera.KilnClient(Player, (ulong)CameraCapability.LocalProfile);
        Assert.Equal(CameraCapability.Remote | CameraCapability.LocalProfile, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Remote, Player)));
        var noLens = kiln.As(mod, () => Camera.Set(Player, Lens()));
        kiln.Step();
        Assert.Equal((false, CameraReason.ClientCapability), (noLens.Result.Ok, noLens.Result.ReasonCode));
        kiln.Camera.KilnClient(Player);
        var ok = kiln.As(mod, () => Camera.Set(Player, Lens()));
        kiln.Step();
        Assert.True(ok.Result.Ok);
        Assert.Equal((CameraCommitScope.ClientFrame, CameraEndpoint.Remote, Player), (ok.Result.CommitScope, ok.Result.Lease.Endpoint, ok.Result.Lease.Player));
        Assert.Throws<ArgumentException>(() => kiln.Camera.KilnClient(Player, 1));  // not a local part
        var end = kiln.As(mod, () => Camera.End(ok.Result.Lease));
        kiln.Step();
        Assert.True(end.Result.Ok);
    }

    // 0.2.0-dev.33.28
    [Fact]
    public void A_push_is_answered_in_the_call_and_leaves_the_lease_as_it_is()
    {
        using var kiln = Started(out var mod);
        var seen = new List<CameraChange>();
        Action<CameraChange> handler = seen.Add;
        var up = new Vector3(0, 0.12f, -0.05f);
        CameraResult Kick(CameraLease lease, ModHandle? by = null) => kiln.As(by ?? mod, () => Camera.Kick(lease, up, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(220)));
        var set = kiln.As(mod, () => Camera.SetLocal(Lens()));
        var early = new CameraLease(kiln.Camera.Calls[^1].Lease, CameraEndpoint.Local, EntityId.None, 1);
        Assert.Equal((false, CameraReason.UnknownLease), (Kick(early).Ok, Kick(early).ReasonCode));   // not applied yet
        kiln.Step();
        var lease = set.Result.Lease;
        kiln.Run(() => Camera.Changed += handler);
        try
        {
            var r = Kick(lease);
            Assert.Null(r.Reason);
            Assert.Equal((true, CameraReason.None, lease, 0ul, CameraCommitScope.None), (r.Ok, r.ReasonCode, r.Lease, r.Revision, r.CommitScope));
            var call = kiln.Camera.Calls[^1];
            Assert.Equal((FakeCameraCallKind.Kick, lease.Value, 2u, up, 300u, 0u), (call.Kind, call.Lease, call.Endpoint, call.KickMetres, call.DurationMs, call.Refusal));
            Assert.True(Kick(lease).Ok && Kick(lease).Ok);   // they add up: the service's business
            kiln.Step(3);
            Assert.Empty(seen);                              // no revision, no change
            Assert.Equal(lease.Value, Assert.Single(kiln.Camera.Leases));
        }
        finally
        {
            kiln.Run(() => Camera.Changed -= handler);
        }
        // another mod's lease, and one that is over
        var other = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe-2"));
        kiln.Step();
        var foreign = Kick(lease, other);
        Assert.Equal((false, CameraReason.ForeignOwner), (foreign.Ok, foreign.ReasonCode));
        Assert.NotNull(foreign.Reason);
        kiln.As(mod, () => Camera.End(lease));
        kiln.Step();
        Assert.Equal((false, CameraReason.UnknownLease), (Kick(lease).Ok, Kick(lease).ReasonCode));
        // a mode lock has no view of its own
        var mode = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        Assert.Equal((false, CameraReason.LeaseKind), (Kick(mode.Result.Lease).Ok, Kick(mode.Result.Lease).ReasonCode));
    }

    [Fact]
    public void A_wrong_push_throws_before_the_service_is_asked_and_a_local_one_needs_its_row()
    {
        using var kiln = Started(out var mod);
        var set = kiln.As(mod, () => Camera.SetLocal(Lens()));
        kiln.Step();
        var lease = set.Result.Lease;
        var calls = kiln.Camera.Calls.Count;
        void No<T>(Vector3 metres, double rises, double falls, CameraLease of) where T : Exception =>
            Assert.Throws<T>(() => { kiln.As(mod, () => Camera.Kick(of, metres, TimeSpan.FromMilliseconds(rises), TimeSpan.FromMilliseconds(falls))); });
        No<ArgumentException>(Vector3.UnitY, 1, 1, default);                         // no lease at all
        No<ArgumentException>(new Vector3(0, float.NaN, 0), 1, 1, lease);
        No<ArgumentException>(Vector3.UnitY, 0, 0, lease);
        No<ArgumentException>(Vector3.UnitY, -1, 1, lease);
        kiln.Capabilities.Override("camera.local_kick", false, "switched off by the test");
        Assert.Equal("camera.local_kick", Assert.Throws<KilnUnavailableException>(() => { kiln.As(mod, () => Camera.Kick(lease, Vector3.UnitY, TimeSpan.Zero, TimeSpan.FromSeconds(1))); }).Capability);
        Assert.Equal(calls, kiln.Camera.Calls.Count);
    }

    [Fact]
    public void A_servers_push_goes_only_to_a_client_that_knows_it()
    {
        using var kiln = Started(out var mod);
        const ulong older = (ulong)(CameraCapability.LocalPose | CameraCapability.LocalFov | CameraCapability.LocalProfile | CameraCapability.LocalShake);
        foreach (var knows in new[] { false, true })
        {
            kiln.Camera.KilnClient(Player, knows ? older | (ulong)CameraCapability.LocalKick : older);
            Assert.Equal(knows, kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Remote, Player)).HasFlag(CameraCapability.LocalKick));
            var set = kiln.As(mod, () => Camera.Set(Player, Lens()));
            kiln.Step();
            Assert.True(set.Result.Ok);
            // the row of this machine's own client says nothing about the player's
            kiln.Capabilities.Override("camera.local_kick", false, "switched off by the test");
            var r = kiln.As(mod, () => Camera.Kick(set.Result.Lease, Vector3.UnitZ, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
            Assert.Equal((knows, knows ? CameraReason.None : CameraReason.ClientCapability), (r.Ok, r.ReasonCode));
            kiln.Capabilities.ClearOverride("camera.local_kick");
            kiln.As(mod, () => Camera.End(set.Result.Lease));
            kiln.Step();
        }
    }

    // review S8 S1: Camera.Set needs camera.server_mode (a mode lock) or camera.remote (visual parts, also for the host's
    // own player); a local part row alone serves no server request, so the aggregate must not read available on it.
    [Fact]
    public void The_server_aggregate_needs_a_mode_lock_or_the_remote_row_not_a_local_part()
    {
        using var kiln = Started(out var mod);
        kiln.Run(() => Camera.GetCapabilities(CameraEndpoint.Local));
        bool Is(string row) => kiln.Run(() => Capabilities.Is(row));
        kiln.Capabilities.Override("camera.server_mode", false, "switched off by the test");
        kiln.Capabilities.Override("camera.remote", false, "switched off by the test");
        kiln.Step(25);
        Assert.True(Is("camera.local"));
        Assert.False(Is("camera.server"), kiln.Run(() => Capabilities.Why("camera.server")));
        Assert.Equal("camera.remote", Assert.Throws<KilnUnavailableException>(() => Sync(kiln, mod, () => Camera.Set(Player, Lens()))).Capability);
    }
}
