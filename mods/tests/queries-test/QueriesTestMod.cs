// SPDX-License-Identifier: MIT
// kiln.queries lab test, on a dedicated server with no player. Prints "queries-test: PASS ..." / "FAIL ..." / "INFO ..."
// and ends with "queries-test: DONE pass=<n> fail=<n>". It works on the flat plateau build-test uses, 790 m from the lab
// world's only base (3024, ~903, 1548): the walls it writes are transient, outside bases, checked for success before a ray
// counts, and taken away again.
// Rays are spread over steps: the service admits 64 per step for everyone.
// kiln.programs.json declares ray_probe, an entity program whose update asks for a ray while a window is armed: refused
// from inside the program (InsideProgram), also on a game worker with the lab parallel switch (kiln/control/systems.parallel),
// and from a GameSystems.Hook callback on a game system.
using System.Collections.Concurrent;
using Kiln;
using Kiln.Testing;

namespace QueriesTest;

public sealed class QueriesTestMod : Mod
{
    private const double X = 3024.25, Z = 1548.25;
    private const int PerStep = 50, Wanted = 1000;
    private int _pass, _fail;

    public override void OnLoad()
    {
        try { _probeBinding = EcsPrograms.Bind("ray_probe", RayProbe); }
        catch (Exception e) { _bindError = e.Message; }
        _ = Run();
    }

    private void Check(bool ok, string name, string detail)
    {
        if (ok) { _pass++; Context.Log.Info($"queries-test: PASS {name} {detail}"); }
        else { _fail++; Context.Log.Warn($"queries-test: FAIL {name} {detail}"); }
    }

    private void Info(string m) => Context.Log.Info($"queries-test: INFO {m}");

    private async Task Next() => await Context.Scheduler.NextTick();

    private async Task Run()
    {
        try
        {
            for (var i = 0; i < 24 * 300 && !(Spawn.Available && Spawn.WorldRunning && Build.Available && Build.Grid is not null); i++) await Next();
            for (var i = 0; i < 48; i++) await Next();
            Info($"rows: kiln.queries={Capabilities.Is("kiln.queries")} voxel_ray={Capabilities.Is("queries.voxel_ray")} ground={Capabilities.Is("queries.ground")} " +
                 $"line_of_sight={Capabilities.Is("queries.line_of_sight")} overlap_origins={Capabilities.Is("queries.overlap_origins")}");
            if (!Capabilities.Is("queries.voxel_ray")) { Check(false, "queries.rows", Capabilities.Why("queries.voxel_ray")); return; }

            await NotLoaded();
            var ground = await Ground();
            if (ground is not { } y) return;
            await Air(y);
            await InsideProgram(y);
            await Wall(y, Voxel.Of(1), "queries.ray.wall.terrain");
            await Wall(y, Voxel.Of(0x81), "queries.ray.wall.building");
            await Arguments(y);
            await Budget(y);
            await Overlap(y);
            await BodyPlacement(y);
            await Paths(y);
        }
        catch (Exception e)
        {
            Check(false, "queries.run", e.ToString());
        }
        finally
        {
            Context.Log.Info($"queries-test: DONE pass={_pass} fail={_fail}");
        }
    }

    // Before anything asked for it, far from every player and base: not loaded is a refusal, never "clear".
    private async Task NotLoaded()
    {
        var from = new WorldPosition(11000, 1500, 11000);
        var to = new WorldPosition(11000, 1300, 11000);
        int refused = 0, clear = 0, hits = 0;
        string? reason = null;
        for (var i = 0; i < 100; i++)
        {
            if (i % PerStep == 0) await Next();
            var r = Queries.RaycastVoxels(from, to);
            if (!r.Ok) { refused++; reason = r.Reason; }
            else if (r.Hit == null) clear++;
            else hits++;
        }
        Check(refused == 100 && reason == "NotLoaded", "queries.ray.not-loaded", $"n=100 refused={refused} reason={reason} clear={clear} hits={hits}");
    }

    // One answer: a ray that is refused for the step's budget or for data that is still loading is asked again in a later
    // step (at most 20 s). The ray's own cell cache catches up some steps after Build.Load or a write.
    private async Task<VoxelRayResult> One(Func<VoxelRayResult> ray, Func<VoxelRayResult, bool>? until = null)
    {
        var r = ray();
        for (var i = 0; i < 24 * 20 && ((!r.Ok && r.Reason is "BudgetExceeded" or "NotLoaded") || (r.Ok && until != null && !until(r))); i++)
        {
            await Next();
            r = ray();
        }
        return r;
    }

    // `count` answered rays, spread over steps. A ray the budget refuses is not an answer: it is asked again in the next step
    // (the first rays into cold cells are slow, and the budget is also time). Budget counts those refusals.
    private async Task<(int Ok, int Hits, int Refused, string? Reason, VoxelRayHit? Last, int Steps, int Budget)> Many(Func<VoxelRayResult> ray, int count)
    {
        await One(ray);
        int ok = 0, hits = 0, refused = 0, steps = 0, budget = 0, inStep = PerStep;
        string? reason = null;
        VoxelRayHit? last = null;
        while (ok + refused < count && steps < 24 * 60)
        {
            if (inStep >= PerStep) { await Next(); steps++; inStep = 0; }
            inStep++;
            var r = ray();
            if (!r.Ok && r.Reason == "BudgetExceeded") { budget++; inStep = PerStep; continue; }
            if (!r.Ok) { refused++; reason = r.Reason; continue; }
            ok++;
            if (r.Hit != null) { hits++; last = r.Hit; }
        }
        return (ok, hits, refused, reason, last, steps, budget);
    }

    private async Task<double?> Ground()
    {
        var area = Build.BoxAround(new WorldPosition(X, 900, Z), 12, 60, 12);
        var loaded = await Build.Load(area, TimeSpan.FromSeconds(60));
        if (!loaded) { Check(false, "queries.ray.ground", "Build.Load timed out"); return null; }
        var from = new WorldPosition(X, 960, Z);
        var r = await Many(() => Queries.GroundBelow(from, 120), Wanted);
        var p = r.Last?.Position ?? default;
        var finite = r.Last != null && double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z) && r.Last.Material != 0;
        Check(r.Ok == Wanted && r.Hits == Wanted && finite, "queries.ray.ground",
            $"n={Wanted} ok={r.Ok} hits={r.Hits} refused={r.Refused} reason={r.Reason} budget-waits={r.Budget} pos={p} y={p.Y:F4} dist={r.Last?.Distance:F4} mat={r.Last?.Material:x8} voxel={r.Last?.Voxel:x4} steps={r.Steps}");
        if (r.Last == null) return null;
        // upward from below the surface to above it: the same surface from the other side, or the ground's underside
        var up = await One(() => Queries.RaycastVoxels(new WorldPosition(X, p.Y + 30, Z), new WorldPosition(X, p.Y + 0.5, Z)));
        Check(up.Ok && up.Hit == null, "queries.ray.above-ground", $"30 m above to 0.5 m above the surface: ok={up.Ok} hit={up.Hit != null} reason={up.Reason}");
        return p.Y;
    }

    private async Task Air(double ground)
    {
        var a = new WorldPosition(X, ground + 20, Z);
        var b = new WorldPosition(X + 10, ground + 20, Z);
        var r = await Many(() => Queries.RaycastVoxels(a, b), Wanted);
        Check(r.Ok == Wanted && r.Hits == 0, "queries.ray.air", $"n={Wanted} ok={r.Ok} hits={r.Hits} refused={r.Refused} reason={r.Reason} budget-waits={r.Budget} steps={r.Steps}");
    }

    private async Task Wall(double ground, Voxel voxel, string name)
    {
        var a = new WorldPosition(X, ground + 20, Z);
        var b = new WorldPosition(X + 10, ground + 20, Z);
        // 2 cells thick, 12 high, 6 wide, across the ray, 2 m along it
        var corner = Build.CellOf(new WorldPosition(X + 2, ground + 18, Z - 1.5));
        var box = new CellBox(corner.X, corner.Y, corner.Z, 2, 12, 6);
        var before = Build.Read(box);
        var options = new BuildOptions { Flags = BuildFlags.Transient, Journal = false };
        try
        {
            var write = Build.Write(box, Enumerable.Repeat(voxel, (int)box.Count).ToArray(), options);
            if (!(write.Changed && write.Verified))
            {
                Check(false, name, $"the wall was not written (changed={write.Changed} verified={write.Verified} cells={write.CellsChanged}): no ray counts");
                return;
            }
            // the ray's cache sees the write some steps later: wait for the first hit
            await One(() => Queries.RaycastVoxels(a, b), x => x.Hit != null);
            var r = await Many(() => Queries.RaycastVoxels(a, b), Wanted);
            var wallX = Build.CornerOf(corner).X;
            var hitX = r.Last?.Position.X ?? double.NaN;
            Check(r.Ok == Wanted && r.Hits == Wanted && Math.Abs(hitX - wallX) < 0.05 && r.Last!.Voxel == voxel.Raw, name,
                $"n={Wanted} ok={r.Ok} hits={r.Hits} refused={r.Refused} reason={r.Reason} hitX={hitX:F4} wallX={wallX:F4} dist={r.Last?.Distance:F4} mat={r.Last?.Material:x8} voxel={r.Last?.Voxel:x4} write={write.CellsChanged}");
            // from the other side the wall's far face is the first surface
            var back = await One(() => Queries.RaycastVoxels(b, a));
            Check(back is { Ok: true, Hit: not null } && back.Hit.Position.X > hitX + 0.5, name + ".reverse", $"ok={back.Ok} reason={back.Reason} hitX={back.Hit?.Position.X:F4} (the wall's far face)");
        }
        finally
        {
            // Restore even after a partial write, failed verification, or an exception in a ray.
            var undo = Build.Write(box, before, options);
            var clear = await One(() => Queries.RaycastVoxels(a, b), x => x.Hit == null) is { Ok: true, Hit: null };
            Check(undo.Verified && clear, name + ".removed", $"restored={undo.CellsChanged} cells verified={undo.Verified} clear={clear}");
        }
    }

    private async Task Arguments(double ground)
    {
        await Next();
        var a = new WorldPosition(X, ground + 20, Z);
        var threw = 0;
        void Throws(Action call) { try { call(); } catch (ArgumentException) { threw++; } }
        Throws(() => Queries.RaycastVoxels(a, a));
        Throws(() => Queries.RaycastVoxels(a, new WorldPosition(X + 300, ground + 20, Z)));
        Throws(() => Queries.RaycastVoxels(a, new WorldPosition(double.NaN, 0, 0)));
        Throws(() => Queries.RaycastVoxels(new WorldPosition(1000, 0, 0), new WorldPosition(1000.000001, 0, 0)));
        Throws(() => Queries.RaycastVoxels(a, new WorldPosition(X + 1, ground + 20, Z), realm: 200));   // no such realm
        Throws(() => Queries.GroundBelow(a, 0));
        Check(threw == 6, "queries.ray.arguments", $"{threw} of 6 bad rays threw ArgumentException");

        // outside the realm's grid on each side, in both directions: refused before the game is asked, never clear
        var outside = 0;
        var reasons = new HashSet<string?>();
        var far = new[]
        {
            new WorldPosition(-1e6, ground, Z), new WorldPosition(1e6, ground, Z), new WorldPosition(X, -1e6, Z),
            new WorldPosition(X, 1e6, Z), new WorldPosition(X, ground, -1e6), new WorldPosition(X, ground, 1e6),
        };
        foreach (var p in far)
        {
            var near = new WorldPosition(p.X + (Math.Abs(p.X) > 1e5 ? Math.Sign(p.X) * -10 : 0), p.Y + (Math.Abs(p.Y) > 1e5 ? Math.Sign(p.Y) * -10 : 0), p.Z + (Math.Abs(p.Z) > 1e5 ? Math.Sign(p.Z) * -10 : 0));
            foreach (var r in new[] { Queries.RaycastVoxels(p, near), Queries.RaycastVoxels(near, p) })
            {
                reasons.Add(r.Reason);
                if (!r.Ok && r.Reason == "OutOfGrid") outside++;
            }
        }
        Check(outside == 12, "queries.ray.out-of-grid", $"{outside} of 12 rays outside the grid refused; reasons: {string.Join(",", reasons)}");
    }

    private async Task Budget(double ground)
    {
        await Next();
        var a = new WorldPosition(X, ground + 20, Z);
        var b = new WorldPosition(X + 10, ground + 20, Z);
        int ok = 0, over = 0, other = 0;
        for (var i = 0; i < 100; i++)
        {
            var r = Queries.RaycastVoxels(a, b);
            if (r.Ok) ok++;
            else if (r.Reason == "BudgetExceeded") over++;
            else other++;
        }
        var ground2 = Queries.GroundBelow(a).Reason;   // ground shares the budget
        await Next();
        var again = Queries.RaycastVoxels(a, b);
        // 64 by count, or fewer when the 500 microseconds ran out first; never more, and the next step starts again
        Check(ok is > 0 and <= 64 && ok + over == 100 && other == 0 && ground2 == "BudgetExceeded" && again.Ok, "queries.budget",
            $"100 rays in one step: {ok} admitted, {over} BudgetExceeded, {other} other; ground in the same step: {ground2}; next step ok={again.Ok}");
    }

    private async Task Overlap(double ground)
    {
        var at = new WorldPosition(X + 4, ground + 1, Z);
        var one = await Spawn.Entity("Base_LootPickup_Generic_Gravity", at);
        var two = await Spawn.Entity("Base_LootPickup_Generic_Gravity", new WorldPosition(X + 6, ground + 1, Z));
        for (var i = 0; i < 12; i++) await Next();
        if (!World.TryGetPosition(one, out var p1) || !World.TryGetPosition(two, out var p2)) { Check(false, "queries.overlap", "the test pickups have no position"); return; }
        var both = Queries.EntitiesInSphere(p1, p1.DistanceTo(p2) + 0.01);
        var onlyOne = Queries.EntitiesInSphere(p1, 0.01);
        var without = Queries.EntitiesInSphere(p1, p1.DistanceTo(p2) + 0.01, exclude: one);
        var box = Queries.EntitiesInBox(p1, new WorldPosition(0.01, 0.01, 0.01));
        var cut = Queries.EntitiesInSphere(p1, 5000, max: 1);
        var i1 = both.Entities.ToList().IndexOf(one);
        var i2 = both.Entities.ToList().IndexOf(two);
        Check(both.Ok && i1 >= 0 && i2 > i1 && onlyOne.Entities.Contains(one) && !onlyOne.Entities.Contains(two) && !without.Entities.Contains(one) && without.Entities.Contains(two)
              && box.Entities.Contains(one) && !box.Entities.Contains(two) && cut.Entities.Count == 1 && cut.Truncated && cut.Total > 1, "queries.overlap",
            $"sphere over both: {both.Total} (one at {i1}, two at {i2}); r=0.01: {onlyOne.Total}; excluding one: {without.Total}; box: {box.Total}; 5 km max 1: total {cut.Total} truncated {cut.Truncated}");

        var sight = Queries.VoxelLineOfSight(one, two);
        for (var i = 0; i < 24 * 20 && !sight.Ok && sight.Reason is "NotLoaded" or "BudgetExceeded"; i++)
        {
            await Next();
            sight = Queries.VoxelLineOfSight(one, two);
        }
        Check(sight.Ok && sight.Visible, "queries.sight.open", $"ok={sight.Ok} visible={sight.Visible} reason={sight.Reason}");
        Spawn.Destroy(two);
        for (var i = 0; i < 6; i++) await Next();
        var gone = Queries.VoxelLineOfSight(one, two);
        Check(!gone.Ok && gone.Reason == "EntityGone" && !gone.Visible, "queries.sight.entity-gone", $"ok={gone.Ok} reason={gone.Reason}");
        Spawn.Destroy(one);
    }

    private async Task BodyPlacement(double ground)
    {
        var request = new BodyPlacementRequest(new WorldPosition(X, ground + 0.08, Z), 0.2, 0.2, 1.8)
        {
            RequiredCoverage = BodyPlacementCoverage.Sampled,
        };
        async Task<BodyPlacementResult> Observe(Func<BodyPlacementResult> ask, Func<BodyPlacementResult, bool> done)
        {
            var result = default(BodyPlacementResult);
            for (var step = 0; step < 240; step++)
            {
                await Next();
                result = ask();
                if (done(result)) break;
            }
            return result;
        }
        static string Describe(BodyPlacementResult r) => $"{r.Status} {r.Reason}, coverage {r.Coverage}";

        double milliseconds = 0;
        var open = await Observe(() =>
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = Queries.CheckBodyPlacement(request);
            milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return result;
        }, r => r.Status == BodyPlacementStatus.Candidate);
        Check(open.Candidate is not null && open.Coverage == BodyPlacementCoverage.Sampled, "placement.samples",
            $"{Describe(open)}, world entities {World.EntityCount}, last check {milliseconds:F3} ms");
        if (open.Candidate is not { } candidate) return;

        var cell = Build.CellOf(request.Origin);
        var above = Build.CornerOf(new CellPos(cell.X, cell.Y + 1, cell.Z));
        var clearFeet = request.Origin with { Y = above.Y + 0.005 };
        var full = request with { Origin = clearFeet, RequiredCoverage = BodyPlacementCoverage.FullClearance };
        var clear = await Observe(() => Queries.CheckBodyPlacement(full),
            r => r.Status == BodyPlacementStatus.Candidate || r.Reason is "ColliderRegistrationUnverified" or "ColliderResidencyUnverified");
        bool covered = clear.Candidate is not null && clear.Coverage == BodyPlacementCoverage.FullClearance;
        bool held = clear.Status == BodyPlacementStatus.Unresolved && clear.Candidate is null &&
            clear.Coverage.HasFlag(BodyPlacementCoverage.VoxelVolume) &&
            !clear.Coverage.HasFlag(BodyPlacementCoverage.EntityColliders) &&
            clear.Reason is "ColliderRegistrationUnverified" or "ColliderResidencyUnverified";
        Check(covered || held, "placement.residency", $"feet {clearFeet}: {Describe(clear)}");

        var far = request with { Origin = new WorldPosition(11000, 1500, 10500) };
        var unloaded = Queries.CheckBodyPlacement(far);
        Check(unloaded.Status == BodyPlacementStatus.Unresolved && unloaded.Reason == "NotLoaded", "placement.unloaded", Describe(unloaded));

        var groundRay = new WorldPosition(X, ground + 2, Z);
        for (var i = 0; i < 64 && Queries.GroundBelow(groundRay, 4).Ok; i++) { }
        var contention = Queries.CheckBodyPlacement(request);
        Check(contention.Status == BodyPlacementStatus.PendingBudget, "placement.budget", Describe(contention));

        var outside = request.Origin with { X = X + 3 };
        var moving = EntityRef.Of(await Spawn.Entity("Base_NPC_Townfolk", outside, options: new SpawnOptions { Flags = SpawnFlags.Transient }));
        if (!moving.HasSerial) throw new InvalidOperationException("placement mover has no spawn serial");
        try
        {
            var target = request.Origin with { Y = request.Origin.Y + 0.6 };
            var moved = await Teleport.To(moving, target);
            var blocked = await Observe(() => Queries.RevalidateBodyPlacement(candidate, request),
                r => r.Status == BodyPlacementStatus.Blocked && r.Reason == "EntityOriginInBody");
            Check(moving.IsAlive && moved.Moved && blocked.Reason == "EntityOriginInBody", "placement.moving-origin",
                $"{moved}, {Describe(blocked)}");
        }
        finally { Spawn.DestroyIfAlive(moving); }

        var propAt = request.Origin with { X = X + 0.65 };
        var prop = EntityRef.Of(await Spawn.Entity("Prop_Furniture_Comfort1_Table_A_Wood", propAt,
            options: new SpawnOptions { Flags = SpawnFlags.Transient }));
        if (!prop.HasSerial) throw new InvalidOperationException("placement table has no spawn serial");
        try
        {
            var strict = request with { RequiredCoverage = BodyPlacementCoverage.FullClearance };
            var measured = await Observe(() => Queries.CheckBodyPlacement(strict),
                r => r.Reason is "ColliderInBody" or "InsufficientCoverage" or "VolumeQueryUnavailable");
            Check(prop.IsAlive && measured.Status == BodyPlacementStatus.Blocked && measured.Reason == "ColliderInBody",
                "placement.off-origin-table", $"table {prop} at {(prop.IsAlive ? World.Position(prop) : null)}: {Describe(measured)}");
        }
        finally { Spawn.DestroyIfAlive(prop); }

        var roof = Build.CellOf(request.Origin with { Y = request.Origin.Y + 1 });
        var box = new CellBox(roof.X, roof.Y, roof.Z, 1, 1, 1);
        var before = Build.Read(box);
        var transient = new BuildOptions { Flags = BuildFlags.Transient, Journal = false };
        try
        {
            var write = Build.Write(box, [Voxel.Of(0x81)], transient);
            var blocked = await Observe(() => Queries.RevalidateBodyPlacement(candidate, request),
                r => r.Reason == "VoxelObstruction");
            Check(write.Verified && blocked.Reason == "VoxelObstruction", "placement.low-roof", Describe(blocked));
        }
        finally { Build.Write(box, before, transient); }
    }

    // ---- paths (02): the game's own path search, with a pickup as the anchor and no player --------------------------------

    private async Task<QueryPathResult> Ended(Task<QueryPathResult> task, int steps = 24 * 15)
    {
        for (var i = 0; i < steps && !task.IsCompleted; i++) await Next();
        return task.IsCompleted ? task.Result : new QueryPathResult(false, "TestGaveUp", 0, 0, QueryPathStatus.Pending, null, false, [], 0, 0);
    }

    private static string Show(QueryPathResult r) =>
        $"status={r.Status} ok={r.Ok} reason={r.Reason} game={r.GameResult} reaches={r.ReachesTarget} points={r.Points.Count} length={r.Length:F2} steps={r.Steps}";

    private async Task Paths(double ground)
    {
        Info($"rows: queries.path={Capabilities.Is("queries.path")} queries.reachability={Capabilities.Is("queries.reachability")}");
        if (!Capabilities.Is("queries.path")) { Check(false, "queries.path.rows", Capabilities.Why("queries.path")); return; }
        var from = new WorldPosition(X, ground + 0.5, Z);
        var anchor = await Spawn.Entity("Base_LootPickup_Generic_Gravity", from);
        for (var i = 0; i < 24; i++) await Next();
        if (!World.TryGetPosition(anchor, out var at)) { Check(false, "queries.path.short", "the anchor pickup has no position"); return; }
        var to = new WorldPosition(at.X + 3, at.Y, at.Z);

        // a short walk: found, with points, the states in order, the event of the end before the task
        var states = new List<string>();
        var endSeenBeforeTask = false;
        QueryPathTicket? ticket = null;
        using (Events.On<PathQueryChangedEvent>(e =>
               {
                   if (ticket == null || e.Request != ticket.Request) return;
                   states.Add($"{e.Before}->{e.After}");
                   if (e.TerminalStatus != null) endSeenBeforeTask = !ticket.Completion.IsCompleted;
               }))
        {
            ticket = Queries.RequestPath(new QueryPathRequest(anchor, at, to));
            var r = await Ended(ticket.Completion);
            Check(ticket.Ok && r.Status == QueryPathStatus.Found && r.ReachesTarget && r.Points.Count >= 2 && r.Points.All(p => p.Move == QueryPathMove.Walk) && r.GameResult == 1,
                "queries.path.short", $"{Show(r)} first={r.Points.FirstOrDefault()?.Position} last={r.Points.LastOrDefault()?.Position}");
            Check(string.Join(",", states) == "Created->Queued,Queued->Searching,Searching->Completed" && endSeenBeforeTask, "queries.path.states",
                $"{string.Join(",", states)}; the end's event came before the task: {endSeenBeforeTask}");
            // the points are a copy: the game's query is destroyed by now, and they still read the same some steps later
            var copy = r.Points.Select(p => p.Position).ToList();
            for (var i = 0; i < 24; i++) await Next();
            Check(copy.SequenceEqual(r.Points.Select(p => p.Position)) && copy.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)), "queries.path.copy-after-destroy",
                $"{copy.Count} points unchanged 24 steps after the result");
        }

        // numbers that are no request, and what is refused as a ticket
        var threw = 0;
        void Throws(Action call) { try { call(); } catch (ArgumentException) { threw++; } }
        Throws(() => Queries.RequestPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 200.5, at.Y, at.Z))));
        Throws(() => Queries.RequestPath(new QueryPathRequest(default, at, to)));
        Throws(() => Queries.RequestPath(new QueryPathRequest(anchor, at, to) { MaxIterations = 0 }));
        Check(threw == 3, "queries.path.arguments", $"{threw} of 3 bad requests threw ArgumentException");
        var far = Queries.RequestPath(new QueryPathRequest(anchor, new WorldPosition(-1e6, at.Y, at.Z), new WorldPosition(-1e6 + 3, at.Y, at.Z)));
        Check(!far.Ok && far.Completion.IsCompleted && far.Completion.Result.Status == QueryPathStatus.OutOfGrid && far.Request == 0, "queries.path.out-of-grid",
            $"ok={far.Ok} reason={far.Reason} status={far.Completion.Result.Status}");

        // a target the search cannot stand on (30 m up in the air): never "found", and an empty answer is not success
        var air = await Ended(Queries.FindPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 3, at.Y + 30, at.Z))));
        Check(!air.ReachesTarget && air.Status != QueryPathStatus.Found && air.Status != QueryPathStatus.Pending && (air.Ok || air.Points.Count == 0), "queries.path.empty-not-success", Show(air));
        var reachAir = Queries.CanReach(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 3, at.Y + 30, at.Z)));
        for (var i = 0; i < 24 * 15 && !reachAir.IsCompleted; i++) await Next();
        var reachGround = Queries.CanReach(new QueryPathRequest(anchor, at, to));
        for (var i = 0; i < 24 * 15 && !reachGround.IsCompleted; i++) await Next();
        Check(reachGround.IsCompleted && reachGround.Result is { Ok: true, Reachable: true } && reachAir.IsCompleted && !reachAir.Result.Reachable, "queries.path.can-reach",
            $"ground: ok={reachGround.Result.Ok} reachable={reachGround.Result.Reachable}; air: ok={reachAir.Result.Ok} reachable={reachAir.Result.Reachable} reason={reachAir.Result.Reason} status={reachAir.Result.Status}");

        // the closest-node fallback ends somewhere: partial or found, never a refusal by itself
        var fallback = await Ended(Queries.FindPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 3, at.Y + 30, at.Z)) { ClosestFallback = true }));
        Info($"closest fallback to a point in the air: {Show(fallback)}");

        // an iteration limit of 1 on a longer walk
        var limited = await Ended(Queries.FindPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 9, at.Y, at.Z + 6)) { MaxIterations = 1 }));
        Check(limited.Status is QueryPathStatus.IterationLimit or QueryPathStatus.Found or QueryPathStatus.Partial, "queries.path.iteration-limit", Show(limited));

        // cancel: one end, as Cancelled; a second cancel finds nothing
        var cancelled = Queries.RequestPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 9, at.Y, at.Z + 6)));
        var c1 = Queries.CancelPath(cancelled.Request);
        var c2 = Queries.CancelPath(cancelled.Request);
        var cr = await Ended(cancelled.Completion);
        Check(c1.Ok && !c2.Ok && c2.Reason == "UnknownRequest" && cr.Status == QueryPathStatus.Cancelled, "queries.path.cancel-once", $"first={c1.Ok} second={c2.Ok}/{c2.Reason} end={cr.Status}");

        // eight at once are admitted, the ninth is refused QueueFull; all eight end, and the slots come back
        var many = Enumerable.Range(0, 9).Select(i => Queries.RequestPath(new QueryPathRequest(anchor, at, new WorldPosition(at.X + 2 + i * 0.5, at.Y, at.Z)))).ToList();
        var admitted = many.Count(t => t.Ok);
        var ninth = many[8];
        var ends = new List<QueryPathResult>();
        foreach (var t in many.Take(8)) ends.Add(await Ended(t.Completion));
        var again = Queries.RequestPath(new QueryPathRequest(anchor, at, to));
        var againEnd = await Ended(again.Completion);
        Check(admitted == 8 && !ninth.Ok && ninth.Reason == "QueueFull" && ends.All(e => e.Status != QueryPathStatus.Pending) && again.Ok && againEnd.Status == QueryPathStatus.Found, "queries.path.queue-full",
            $"{admitted} of 9 admitted, the ninth: {ninth.Reason}; ends: {string.Join(",", ends.Select(e => e.Status))}; after them: {againEnd.Status}");

        // the anchor goes while a request waits
        var doomed = await Spawn.Entity("Base_LootPickup_Generic_Gravity", from);
        for (var i = 0; i < 12; i++) await Next();
        var orphan = Queries.RequestPath(new QueryPathRequest(doomed, at, new WorldPosition(at.X + 9, at.Y, at.Z + 6)));
        Spawn.Destroy(doomed);
        var gone = await Ended(orphan.Completion);
        Check(orphan.Ok && gone.Status is QueryPathStatus.OwnerGone or QueryPathStatus.Found or QueryPathStatus.Partial, "queries.path.owner-gone", Show(gone));

        // everything this test asked for has ended and left nothing open: a fresh batch of eight is admitted
        for (var i = 0; i < 24; i++) await Next();
        var fresh = Enumerable.Range(0, 8).Select(_ => Queries.RequestPath(new QueryPathRequest(anchor, at, to))).ToList();
        var freshEnds = new List<QueryPathResult>();
        foreach (var t in fresh) freshEnds.Add(await Ended(t.Completion));
        Check(fresh.All(t => t.Ok) && freshEnds.All(e => e.Status == QueryPathStatus.Found), "queries.path.cleanup-baseline", $"8 of 8 admitted and found after the earlier requests: {fresh.Count(t => t.Ok)}/{freshEnds.Count(e => e.Status == QueryPathStatus.Found)}");
        Spawn.Destroy(anchor);
    }

    // ---- from inside a world program (kiln.world's in_program, since 0.2.0-dev.28) ----
    // ray_probe's update runs per entity, per slice; while a window is armed it asks for a ray (at most 4 times on each
    // thread, so the slices of every thread are seen) and once for a path, and records what came back and on which
    // thread. An exception must not leave the callback (it would disable the program).
    private IDisposable? _probeBinding;
    private string? _bindError;
    private int _probeArmed, _probeWindow, _probePath, _tickThread;
    [ThreadStatic] private static int t_probeWindow, t_probeCalls;
    private WorldPosition _probeA, _probeB;
    private readonly ConcurrentQueue<(int Thread, bool Tick, string Outcome)> _probe = new();

    private void RayProbe(EcsProgramContext context)
    {
        if (Volatile.Read(ref _probeArmed) == 0) return;
        var window = Volatile.Read(ref _probeWindow);
        if (t_probeWindow != window) (t_probeWindow, t_probeCalls) = (window, 0);
        if (++t_probeCalls > 4) return;
        var thread = Environment.CurrentManagedThreadId;
        var tick = thread == Volatile.Read(ref _tickThread);
        var entity = context.Entity;
        _probe.Enqueue((thread, tick, Outcome(() =>
        {
            var r = Queries.RaycastVoxels(_probeA, _probeB);
            return $"answered ok={r.Ok} hit={r.Hit != null} reason={r.Reason}";
        })));
        if (Interlocked.Exchange(ref _probePath, 0) == 1)
            _probe.Enqueue((thread, tick, "path " + Outcome(() =>
            {
                var t = Queries.RequestPath(new QueryPathRequest(entity, _probeA, _probeB));
                return $"answered ok={t.Ok} reason={t.Reason}";
            })));
    }

    private static string Outcome(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    // Arms the probe until it has `want` answers from `threads` threads (at most 5 s), then waits two steps for an update
    // that had started.
    private async Task<List<(int Thread, bool Tick, string Outcome)>> ProbeWindow(bool path, int want, int threads)
    {
        while (_probe.TryDequeue(out _)) { }
        Interlocked.Increment(ref _probeWindow);
        Volatile.Write(ref _probePath, path ? 1 : 0);
        Volatile.Write(ref _probeArmed, 1);
        for (var i = 0; i < 24 * 5 && !(_probe.Count >= want && _probe.Select(p => p.Thread).Distinct().Count() >= threads); i++) await Next();
        Volatile.Write(ref _probeArmed, 0);
        await Next();
        await Next();
        return [.. _probe];
    }

    private async Task InsideProgram(double ground)
    {
        await Next();
        _tickThread = Environment.CurrentManagedThreadId;
        _probeA = new WorldPosition(X, ground + 20, Z);
        _probeB = new WorldPosition(X + 10, ground + 20, Z);
        if (_probeBinding == null) { Check(false, "queries.ray.inside-program", $"ray_probe is not bound: {_bindError}"); return; }
        static bool Guarded(string answer) => answer.Contains("inside a world program") ||
            answer.Contains("program wrap's handler");

        // serial (no player): the program runs on the world's thread, which is the tick thread; kiln.queries refuses there
        var path = Capabilities.Is("queries.path");
        var serial = await ProbeWindow(path, 4, 1);
        var rays = serial.Where(p => !p.Outcome.StartsWith("path ")).ToList();
        var fromTick = await One(() => Queries.RaycastVoxels(_probeA, _probeB));
        Check(rays.Count > 0 && rays.All(p => p.Tick && Guarded(p.Outcome)) && fromTick is { Ok: true, Hit: null }, "queries.ray.inside-program",
            $"program updates={rays.Count} on the tick thread={rays.Count(p => p.Tick)} refused={rays.Count(p => Guarded(p.Outcome))}; " +
            $"the same ray from a tick handler: ok={fromTick.Ok} hit={fromTick.Hit != null} reason={fromTick.Reason}; first: {rays.FirstOrDefault().Outcome}");
        if (path)
        {
            var request = serial.FirstOrDefault(x => x.Outcome.StartsWith("path "));
            Check(request.Outcome != null && Guarded(request.Outcome), "queries.path.inside-program", request.Outcome ?? "the program made no path request");
        }
        else Info("queries.path is off here: the path request from inside a program is not run");

        // a game system hook's callback (GameSystems.Hook, kiln.types) on the world's thread: refused the same way. Several
        // systems are hooked, since which ones run depends on what the world holds; the first callback that runs answers.
        var hookSeen = new ConcurrentQueue<(string System, bool Tick, string Outcome)>();
        var hookArmed = 1;
        var hooks = new List<IDisposable>();
        void FromHook(string system)
        {
            if (Interlocked.Exchange(ref hookArmed, 0) == 0) return;
            hookSeen.Enqueue((system, Environment.CurrentManagedThreadId == _tickThread, Outcome(() =>
            {
                var r = Queries.RaycastVoxels(_probeA, _probeB);
                return $"answered ok={r.Ok} hit={r.Hit != null} reason={r.Reason}";
            })));
        }
        try
        {
            foreach (var system in new[] { "impact_prepare", "move_colliders", "despawn_link", "is_actor_in_shape", "environment_sensor", "network_level_attribute", "fuel_setup" })
            {
                try { hooks.Add(GameSystems.Hook(system, before: () => FromHook(system))); }
                catch (Exception e) { Info($"no hook on {system}: {e.Message}"); }
            }
            for (var i = 0; i < 24 * 5 && hookSeen.IsEmpty; i++) await Next();
        }
        finally
        {
            foreach (var x in hooks) x.Dispose();
        }
        var seen = hookSeen.TryPeek(out var h) ? h : default;
        Check(seen.Tick && seen.Outcome != null && Guarded(seen.Outcome), "queries.ray.inside-system-hook",
            $"{hooks.Count} systems hooked; {seen.System ?? "none"}'s before callback on the tick thread={seen.Tick}: {seen.Outcome ?? "none ran in 5 s"}");

        // parallel: the lab switch puts entity programs on the game's workers; the refusal holds there too
        if (!LabSystems.Enabled) { Info("the lab parallel switch is off (no kiln/control/systems.parallel at start): queries.ray.inside-program.worker is not run"); return; }
        var forced = LabSystems.ForceParallel(600);
        for (var i = 0; i < 8; i++) await Next();
        var parallel = await ProbeWindow(false, 12, 3);
        var mask = LabSystems.PlayersMask;
        LabSystems.StopParallel();
        var workers = parallel.Where(p => !p.Tick).ToList();
        Check(forced && workers.Count > 0 && parallel.All(p => !p.Outcome.Contains("answered")) &&
              workers.All(p => p.Outcome.Contains("must be called on the tick thread")), "queries.ray.inside-program.worker",
            $"forced={forced} mask=0x{mask:x4} program updates={parallel.Count} on {parallel.Select(p => p.Thread).Distinct().Count()} threads, " +
            $"{workers.Count} off the tick thread; answered={parallel.Count(p => p.Outcome.Contains("answered"))}; first off the tick thread: {workers.FirstOrDefault().Outcome}");
        for (var i = 0; i < 4; i++) await Next();
    }
}
