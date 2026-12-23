// SPDX-License-Identifier: MIT
// Camera.InfoOf, LeasesOf and CurrentOf (since 1.0) on the test kit's kiln.camera: what each request reads back and whose
// it is, Pending until the answer, an update that waits, the holder before a waiting candidate, the lease clock, and a
// lease that is gone (ended, its mod unloaded) reads null at once, also for the unloaded mod's own late code. A late call
// (ModContext.TryReader's rule, batch 6b) reads nothing, also of another mod's live lease.
using System.Numerics;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.CameraTransport;
using Kiln.TestKit;
using Xunit;

namespace CameraTests;

public sealed unsafe class LeaseReadTests
{
    private static readonly EntityId Player = new(5);
    private static readonly TimeSpan Minute = TimeSpan.FromSeconds(60);

    // Two named mods on a server world that runs; one step is 50 ms (the fake's lease clock counts steps).
    private static KilnHarness Started(out ModHandle mod, out ModHandle other)
    {
        var kiln = new KilnHarness(new KilnHarnessOptions { WallDeltaMs = 50 });
        mod = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe") { Name = "Photo Mode" });
        other = kiln.Load<CameraProbeMod>(new ModManifest("camera-probe-2") { Name = "Cutscenes" });
        kiln.Step(2);
        return kiln;
    }

    private static CameraOverride Sitting(int priority = 0) =>
        new(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting), Duration: Minute, Priority: priority, InputPolicy: CameraInputPolicy.StockMode);

    private static CameraPose At(double x) => new(new WorldPosition(x, 10, 0), Quaternion.Identity);

    [Fact]
    public void A_mode_lock_reads_Pending_then_Active_with_its_request_and_its_mod()
    {
        using var kiln = Started(out var mod, out var other);
        var task = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, CameraTransitionOverride.BlinkLerpSpeed, priority: 3));
        // before the answer: Pending, no revision and no clock yet, and nothing in force
        var pending = Assert.Single(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
        Assert.Equal((CameraLeaseState.Pending, 0ul, TimeSpan.Zero, false), (pending.State, pending.Revision, pending.Elapsed, pending.UpdatePending));
        Assert.Null(Camera.CurrentOf(CameraEndpoint.ServerMode, Player));
        kiln.Step();
        var lease = task.Result.Lease;
        Assert.Equal(lease.Value, pending.Lease.Value);

        var info = kiln.As(mod, () => Camera.InfoOf(lease))!;
        Assert.Equal(lease, info.Lease);
        Assert.Equal((CameraLeaseState.Active, 1ul, "camera-probe", true, false, false), (info.State, info.Revision, info.Mod, info.Mine, info.FromServer, info.UpdatePending));
        Assert.Equal(new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraSitting, CameraTransitionOverride.BlinkLerpSpeed), Duration: Minute, Priority: 3,
            InputPolicy: CameraInputPolicy.StockMode), info.Request);
        Assert.Equal("Photo Mode: stock camera mode", info.DisplayName);
        // any mod reads it, and outside mod code too; only its own mod reads Mine
        var byOther = kiln.As(other, () => Camera.InfoOf(lease))!;
        Assert.Equal((false, "camera-probe"), (byOther.Mine, byOther.Mod));
        Assert.Equal((false, "camera-probe"), (Camera.InfoOf(lease)!.Mine, Camera.InfoOf(lease)!.Mod));
        Assert.Equal(lease, Camera.CurrentOf(CameraEndpoint.ServerMode, Player)!.Lease);
        // the clock runs from the answer's step
        Assert.Equal(TimeSpan.Zero, info.Elapsed);
        kiln.Step(4);
        Assert.Equal(TimeSpan.FromMilliseconds(200), Camera.InfoOf(lease)!.Elapsed);
    }

    [Fact]
    public void An_update_waits_on_the_old_request_then_replaces_it_and_an_end_leaves_nothing()
    {
        using var kiln = Started(out var mod, out _);
        var set = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = set.Result.Lease;
        kiln.Step(2);

        var first = new CameraOverride(Mode: new CameraModeRequest(CameraMode.PlayerCameraBuildingFirstPerson), Duration: Minute * 2, Priority: 9,
            InputPolicy: CameraInputPolicy.StockMode);
        var updated = kiln.As(mod, () => Camera.Update(lease, first));
        var waiting = Camera.InfoOf(lease)!;
        Assert.Equal((true, 1ul, Sitting()), (waiting.UpdatePending, waiting.Revision, waiting.Request));
        kiln.Step();
        Assert.True(updated.Result.Ok);
        var now = Camera.InfoOf(lease)!;
        Assert.Equal((false, 2ul, first), (now.UpdatePending, now.Revision, now.Request));
        Assert.Equal(TimeSpan.FromMilliseconds(150), now.Elapsed);   // Preserve: the clock goes on

        var restarted = kiln.As(mod, () => Camera.Update(lease, first with { Priority = 10 }, CameraUpdateTiming.Restart));
        kiln.Step();
        Assert.True(restarted.Result.Ok);
        Assert.Equal((3ul, 10, TimeSpan.Zero), (Camera.InfoOf(lease)!.Revision, Camera.InfoOf(lease)!.Request.Priority, Camera.InfoOf(lease)!.Elapsed));

        // a refused update leaves the request in force
        var refused = kiln.As(mod, () => Camera.Update(lease with { Player = new EntityId(6) }, first));
        kiln.Step();
        Assert.False(refused.Result.Ok);
        Assert.Equal((3ul, 10, false), (Camera.InfoOf(lease)!.Revision, Camera.InfoOf(lease)!.Request.Priority, Camera.InfoOf(lease)!.UpdatePending));

        var ended = kiln.As(mod, () => Camera.End(lease));
        kiln.Step();
        Assert.True(ended.Result.Ok);
        Assert.Null(Camera.InfoOf(lease));
        Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
        Assert.Null(Camera.CurrentOf(CameraEndpoint.ServerMode, Player));
    }

    [Fact]
    public void A_visual_request_reads_back_whole_on_its_endpoint()
    {
        using var kiln = Started(out var mod, out _);
        kiln.Camera.KilnClient(Player);
        var shake = new CameraShake(0.2f, 5, TimeSpan.FromMilliseconds(400), 3);
        var remote = new CameraOverride(Lens: new CameraLens(55), Shake: shake, Duration: TimeSpan.FromSeconds(4), Priority: 2,
            Blend: new CameraBlend(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)));
        var set = kiln.As(mod, () => Camera.Set(Player, remote));
        var path = new CameraOverride(Path: new CameraPath([new CameraKey(TimeSpan.Zero, At(1)), new CameraKey(TimeSpan.FromSeconds(1), At(2))]),
            Lens: new CameraLens(65), Duration: TimeSpan.FromSeconds(2));
        var local = kiln.As(mod, () => Camera.SetLocal(path));
        kiln.Step();
        Assert.True(set.Result.Ok && local.Result.Ok);

        var onClient = Camera.CurrentOf(CameraEndpoint.Remote, Player)!;
        Assert.Equal((set.Result.Lease, CameraEndpoint.Remote, remote), (onClient.Lease, onClient.Lease.Endpoint, onClient.Request));
        Assert.Equal("Photo Mode: lens, shake", onClient.DisplayName);

        var mine = Camera.CurrentOf(CameraEndpoint.Local)!;   // the local view: no player
        Assert.Equal((local.Result.Lease.Value, CameraEndpoint.Local), (mine.Lease.Value, mine.Lease.Endpoint));
        Assert.Equal(path.Path!.Keys, mine.Request.Path!.Keys);
        Assert.Equal(path with { Path = null }, mine.Request with { Path = null });
        Assert.Equal("Photo Mode: camera path, lens", mine.DisplayName);
        Assert.Equal(mine.Lease, Assert.Single(Camera.LeasesOf(CameraEndpoint.Local, new EntityId(99))).Lease);   // the player is ignored there
        Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
    }

    // The parts of 33.28 read back too: a camera that stays out of rock with its numbers, null for the default ones.
    [Fact]
    public void A_camera_that_stays_out_of_rock_reads_back_with_its_numbers()
    {
        using var kiln = Started(out var mod, out _);
        var profile = new CameraProfile(Player, 8, new Vector3(0, 1.8f, 0), 0.2f, Collision: CameraCollisionPolicy.Closer)
        {
            Closer = new CameraCloser { BallMetres = 0.5f, LeastMetres = 2, In = TimeSpan.FromMilliseconds(80), Out = TimeSpan.FromMilliseconds(900) },
        };
        var asked = new CameraOverride(Profile: profile, Duration: TimeSpan.FromSeconds(4));
        var set = kiln.As(mod, () => Camera.SetLocal(asked));
        kiln.Step();
        Assert.True(set.Result.Ok);
        Assert.Equal(asked, Camera.InfoOf(set.Result.Lease)!.Request);
        var plain = asked with { Profile = profile with { Closer = new CameraCloser() } };
        var held = kiln.As(mod, () => Camera.Update(set.Result.Lease, plain));
        kiln.Step();
        Assert.True(held.Result.Ok);
        Assert.Equal(plain with { Profile = profile with { Closer = null } }, Camera.InfoOf(set.Result.Lease)!.Request);
    }

    [Fact]
    public void A_camera_that_goes_by_its_targets_movement_reads_back_with_its_numbers()
    {
        using var kiln = Started(out var mod, out _);
        CameraSpeedRow[] rows = [new(4), new(18, 3, 8) { TrembleMetres = 0.02f }];
        var profile = new CameraProfile(Player, 8, new Vector3(0, 1.8f, 0))
        {
            BySpeed = rows, SpeedEase = TimeSpan.FromMilliseconds(450), TrembleHz = 7,
            Lead = new CameraLead { Seconds = 0.2f, MostMetres = 3, Ease = TimeSpan.FromMilliseconds(500) },
            Tilt = new CameraTilt { DegreesPerTurnRate = 0.05f, MostDegrees = 6, Ease = TimeSpan.FromMilliseconds(300) },
        };
        var asked = new CameraOverride(Profile: profile, Duration: TimeSpan.FromSeconds(4));
        var set = kiln.As(mod, () => Camera.SetLocal(asked));
        kiln.Step();
        Assert.True(set.Result.Ok);
        var read = Camera.InfoOf(set.Result.Lease)!.Request;
        Assert.Equal(rows, read.Profile!.BySpeed);
        Assert.Equal(asked, read with { Profile = read.Profile with { BySpeed = rows } });

        // what does nothing reads as the record's own defaults
        var still = asked with
        {
            Profile = profile with { BySpeed = [new(4), new(18, 3)], TrembleHz = 7, Lead = new CameraLead { MostMetres = 0 }, Tilt = new CameraTilt { MostDegrees = 0 } },
        };
        var held = kiln.As(mod, () => Camera.Update(set.Result.Lease, still));
        kiln.Step();
        Assert.True(held.Result.Ok);
        var after = Camera.InfoOf(set.Result.Lease)!.Request.Profile!;
        Assert.Equal((null, null, 9f), (after.Lead, after.Tilt, after.TrembleHz));
        Assert.Equal([new(4), new(18, 3)], after.BySpeed!);
    }

    [Fact]
    public void The_lease_in_force_reads_first_and_a_waiting_candidate_after_it()
    {
        using var kiln = Started(out var mod, out var other);
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, priority: 1));
        kiln.Step();
        var higher = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute, priority: 5));
        var both = Camera.LeasesOf(CameraEndpoint.ServerMode, Player);
        Assert.Equal([(held.Result.Lease.Value, CameraLeaseState.Active, "camera-probe"), (both[1].Lease.Value, CameraLeaseState.Pending, "camera-probe-2")],
            both.Select(l => (l.Lease.Value, l.State, l.Mod)));
        Assert.Equal(held.Result.Lease, Camera.CurrentOf(CameraEndpoint.ServerMode, Player)!.Lease);   // the old one holds until the new one applies
        Assert.Equal("Cutscenes: stock camera mode", both[1].DisplayName);
        kiln.Step();
        Assert.True(higher.Result.Ok);
        Assert.Null(Camera.InfoOf(held.Result.Lease));   // superseded
        Assert.Equal(higher.Result.Lease, Assert.Single(Camera.LeasesOf(CameraEndpoint.ServerMode, Player)).Lease);
        Assert.Equal(higher.Result.Lease, Camera.CurrentOf(CameraEndpoint.ServerMode, Player)!.Lease);
    }

    [Fact]
    public void A_mod_that_unloads_has_its_leases_gone_at_once_and_its_late_code_reads_null()
    {
        using var kiln = Started(out var mod, out _);
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        var flow = kiln.As(mod, () => ExecutionContext.Capture())!;   // the mod's logical thread, for a call after it is gone
        Assert.True(kiln.As(mod, () => Camera.InfoOf(lease))!.Mine);
        kiln.Unload(mod, checkCollected: false);
        // before kiln.camera's next step ends it
        Assert.Null(Camera.InfoOf(lease));
        Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
        Assert.Null(Camera.CurrentOf(CameraEndpoint.ServerMode, Player));
        CameraLeaseInfo? late = new() { Lease = lease, Request = new CameraOverride() };
        IReadOnlyList<CameraLeaseInfo>? lateList = null;
        ExecutionContext.Run(flow, _ =>
        {
            late = Camera.InfoOf(lease);
            lateList = Camera.LeasesOf(CameraEndpoint.ServerMode, Player);
        }, null);
        Assert.Null(late);
        Assert.Empty(lateList!);
        kiln.Step();
        Assert.Null(Camera.InfoOf(lease));
    }

    // Batch 6b (CUTOVER 11:32 AM): the reads take the any-thread reads' one rule (ModContext.TryReader, as Map.PanLimitOf). A
    // late call reads nothing, never throws and says so once per read, also of another mod's lease that is still live: the
    // retired instance on the thread (the tick's or a worker's), and its own thread, timer or await (no mod on the thread,
    // its flow). A live mod and Kiln's own code read that lease as before. RED before: each late shape read the lease.
    [Fact]
    public void A_late_call_reads_nothing_also_of_another_mods_live_lease()
    {
        using var kiln = Started(out var mod, out var other);
        var held = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        Assert.False(kiln.As(mod, () => Camera.InfoOf(lease))!.Mine);         // a live mod reads another mod's lease
        Assert.NotNull(Camera.InfoOf(lease));                                  // and so does Kiln's own code
        var gone = kiln.Run(() => mod.Context);
        kiln.Unload(mod, checkCollected: false);
        var seen = new List<object?>();
        LateCalls.LateCall(gone, () =>
        {
            var info = Camera.InfoOf(lease);
            var all = Camera.LeasesOf(CameraEndpoint.ServerMode, Player);
            var current = Camera.CurrentOf(CameraEndpoint.ServerMode, Player);
            lock (seen) seen.AddRange([info, all.Count == 0 ? null : all, current]);
        }, () => Camera.InfoOf(lease)?.Revision, refused: static _ => false);
        Assert.Equal(9, seen.Count);
        Assert.All(seen, Assert.Null);
        foreach (var read in new[] { "Camera.InfoOf", "Camera.LeasesOf", "Camera.CurrentOf" })
            Assert.Single(kiln.FindLogs($"camera-probe: {read} was called after the mod unloaded, so it did nothing"));
        Assert.True(kiln.As(other, () => Camera.InfoOf(lease))!.Mine);         // the holder still reads its lease
        Assert.Equal(lease, Camera.CurrentOf(CameraEndpoint.ServerMode, Player)!.Lease);
    }

    // Batch 6b: a boot-time author's code after its OnBoot returned (a callback it left, its own thread or a task under its
    // flow) makes late calls: nothing, never a throw, as for an unloaded mod. RED before: it read the lease.
    [Fact]
    public void A_boot_authors_code_after_its_OnBoot_reads_nothing()
    {
        using var kiln = Started(out _, out var other);
        var held = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        var boot = HostAccess.CreateContext(new ModInfo("camera-boot", "Camera Boot", "1.0.0", "."), 0x6b0, ".");
        boot.EndBoot();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = boot;
        try
        {
            Assert.Null(Camera.InfoOf(lease));
            Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
            Assert.Null(Camera.CurrentOf(CameraEndpoint.ServerMode, Player));
        }
        finally { ModContext.CurrentMod = outer; }
        var flow = ModAttribution.Enter(boot);  // a task its OnBoot started: no mod on the thread, its flow
        Task<CameraLeaseInfo?> task;
        try { task = Task.Run(() => Camera.InfoOf(lease)); }
        finally { ModAttribution.Restore(flow); }
        Assert.Null(task.Result);
        Assert.True(kiln.HasLog("camera-boot: Camera.InfoOf was called after its OnBoot returned, so it did nothing"));
        Assert.NotNull(Camera.InfoOf(lease));                                  // Kiln's own code still reads
    }

    [Fact]
    public void A_server_request_shown_here_reads_FromServer_with_no_mod()
    {
        using var kiln = Started(out var mod, out _);
        var local = kiln.As(mod, () => Camera.SetLocal(new CameraOverride(Lens: new CameraLens(70))));
        kiln.Step();
        // the bridge's native owner for a remote author (LocalEndpoint records it); here the mod's own stands in for it
        var owner = kiln.Run(() => mod.Context.Owner);
        Assert.True(CameraBridgeStartup.RemoteOwners.TryAdd(owner, 0));
        try
        {
            var info = Camera.InfoOf(local.Result.Lease)!;
            Assert.Equal((true, (string?)null, "Server: lens"), (info.FromServer, info.Mod, info.DisplayName));
        }
        finally
        {
            CameraBridgeStartup.RemoteOwners.TryRemove(owner, out _);
        }
        Assert.Equal((false, "camera-probe"), (Camera.InfoOf(local.Result.Lease)!.FromServer, Camera.InfoOf(local.Result.Lease)!.Mod));
    }

    [Fact]
    public void Nothing_reads_null_or_empty_and_a_bad_camera_throws()
    {
        using var kiln = Started(out var mod, out _);
        Assert.Null(Camera.InfoOf(default));
        Assert.Null(Camera.InfoOf(new CameraLease(999_999, CameraEndpoint.ServerMode, Player, 1)));
        Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
        Assert.Null(Camera.CurrentOf(CameraEndpoint.Local));
        Assert.Throws<ArgumentException>(() => Camera.LeasesOf(CameraEndpoint.ServerMode));       // a player's camera needs the player
        Assert.Throws<ArgumentException>(() => Camera.CurrentOf(CameraEndpoint.Remote));
        Assert.Throws<ArgumentException>(() => Camera.LeasesOf((CameraEndpoint)4, Player));
        // a refused request never was a lease: its number reads null
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        var again = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        var refusedId = kiln.Camera.Calls[^1].Lease;
        kiln.Step();
        Assert.Equal((true, CameraReason.AlreadyOwned), (held.Result.Ok, again.Result.ReasonCode));
        Assert.Null(Camera.InfoOf(new CameraLease(refusedId, CameraEndpoint.ServerMode, Player, 1)));

        // a kiln.camera older than 1.0 (an 88-byte table) has no read: null and empty, never a throw
        var header = (uint*)CameraNative.T;
        var size = header[0];
        header[0] = (uint)Marshal.OffsetOf<CameraNative.Table>(nameof(CameraNative.Table.LeaseInfo));
        Assert.Equal(88u, header[0]);
        try
        {
            Assert.Null(Camera.InfoOf(held.Result.Lease));
            Assert.Empty(Camera.LeasesOf(CameraEndpoint.ServerMode, Player));
            Assert.Null(Camera.CurrentOf(CameraEndpoint.ServerMode, Player));
        }
        finally
        {
            header[0] = size;
        }
        Assert.NotNull(Camera.InfoOf(held.Result.Lease));
    }

    // review of L8: [AnyThread] reads on a thread the mod started itself, with nothing flowed to it (no tick frame, no task
    // of the mod's), still read its lease Mine: the calling code's load context names the mod (ModContext.OwnerOfAssembly),
    // as for Registries.Outcomes. The same code in no mod's load context reads Mine false, and the reads still answer.
    [Fact]
    public void A_mods_own_code_on_a_thread_of_its_own_reads_its_lease_Mine()
    {
        using var kiln = Started(out var mod, out _);
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("lease-read-mod", isCollectible: true);
        var code = alc.LoadFromAssemblyPath(typeof(BareThreadReads).Assembly.Location);
        ModContext.Remember(code, kiln.Run(() => mod.Context));
        var reads = code.GetType(typeof(BareThreadReads).FullName!)!.GetMethod(nameof(BareThreadReads.Mine))!;
        Assert.Equal((true, true, true), ((bool, bool, bool))reads.Invoke(null, [lease])!);
        Assert.Equal((false, false, false), BareThreadReads.Mine(lease));
    }

    // Batch 6b: the same thread after its mod unloaded (it outlived the mod, nothing flowed to it): its load context still
    // names the mod, now gone, so the read is a late call and reads nothing, also of another mod's live lease. The same code
    // in no mod's load context (Kiln's own) still reads it. RED before: the gone mod's thread read the lease.
    [Fact]
    public void A_mods_own_thread_after_its_unload_reads_nothing()
    {
        using var kiln = Started(out var mod, out var other);
        var held = kiln.As(other, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var lease = held.Result.Lease;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("lease-read-gone-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(BareThreadReads).Assembly.Location);
            ModContext.Remember(code, kiln.Run(() => mod.Context));
            var reads = code.GetType(typeof(BareThreadReads).FullName!)!.GetMethod(nameof(BareThreadReads.Any))!;
            Assert.Equal((true, 1, true), ((bool, int, bool))reads.Invoke(null, [lease])!);
            kiln.Unload(mod, checkCollected: false);
            Assert.Equal((false, 0, false), ((bool, int, bool))reads.Invoke(null, [lease])!);
            Assert.Equal((true, 1, true), BareThreadReads.Any(lease));
        }
        finally { alc.Unload(); }
    }

    // review of L8: a mod whose kiln.mod.json name is empty reads as its id, not as Kiln's own
    [Fact]
    public void A_mod_with_an_empty_name_reads_its_id_in_the_display_name()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<CameraProbeMod>(new ModManifest("camera-unnamed") { Name = "" });
        kiln.Step(2);
        var held = kiln.As(mod, () => Camera.SetMode(Player, CameraMode.PlayerCameraSitting, Minute));
        kiln.Step();
        var info = Camera.InfoOf(held.Result.Lease)!;
        Assert.Equal(("camera-unnamed", "camera-unnamed: stock camera mode"), (info.Mod, info.DisplayName));
    }

    [Fact]
    public void The_display_name_is_never_null_or_empty()
    {
        Assert.Equal("Kiln", new CameraLeaseInfo { Lease = default, Request = new CameraOverride() }.DisplayName);
        Assert.Equal("Kiln", new CameraLeaseInfo { Lease = default, Request = new CameraOverride(), DisplayName = "" }.DisplayName);
        Assert.Equal("Kiln", new CameraLeaseInfo { Lease = default, Request = new CameraOverride(), DisplayName = null! }.DisplayName);
        Assert.Equal("Photo Mode: lens", new CameraLeaseInfo { Lease = default, Request = new CameraOverride(), DisplayName = "Photo Mode: lens" }.DisplayName);
    }
}

/// <summary>Code that reads a lease on a thread it starts itself, with no execution context flowed to it (review of L8).
/// Loaded once more in a mod's load context by <see cref="LeaseReadTests"/>.</summary>
public static class BareThreadReads
{
    public static (bool Info, bool Leases, bool Current) Mine(CameraLease lease)
    {
        (bool, bool, bool) seen = default;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = (Camera.InfoOf(lease)?.Mine ?? false, Camera.LeasesOf(lease.Endpoint, lease.Player) is [{ Mine: true }],
                Camera.CurrentOf(lease.Endpoint, lease.Player)?.Mine ?? false));
            thread.Start();
        }
        thread.Join();
        return seen;
    }

    /// <summary>Whether each read answers anything, on a thread of its own with nothing flowed to it (batch 6b).</summary>
    public static (bool Info, int Leases, bool Current) Any(CameraLease lease)
    {
        (bool, int, bool) seen = default;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = (Camera.InfoOf(lease) is not null, Camera.LeasesOf(lease.Endpoint, lease.Player).Count,
                Camera.CurrentOf(lease.Endpoint, lease.Player) is not null));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
