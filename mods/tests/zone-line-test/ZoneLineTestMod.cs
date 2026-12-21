// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.23, lane api-zone-line-across). With three lab bots in the world (drive.py: "Zone Caster", "Zone High",
// "Zone Low"), this mod takes the caster out of the Cinder Vault a new character starts in (a place apart from the overworld, whose
// voxel rays answer NotLoaded there: aim-effects-test does the same) to open ground by a save point, finds a slope there, puts the
// caster in its middle and one bot near each end of a 12 m line across the caster's facing (Teleport.To), then casts that line twice:
//  - level (ZoneBlock.Across, Facing Level): the ends stand more than half its 2 m width above and below it, so neither is hit;
//  - following the ground (FollowsGround): each stretch stands on the ground under it, so both are hit, and its six VFX copies
//    stand on the ground under each.
// It prints "zone-line-test: PASS|FAIL|INFO ..." and "zone-line-test: done".
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace ZoneLineTest;

public static class Marks
{
    internal static readonly ConcurrentQueue<(uint Impact, EntityId Target, Vector3 At)> Hits = new();

    // the zone's effect runs this first, once per one it hits at each of its hits
    [ImpactNative("Mark")]
    public static bool Mark(in NativeContext ctx, EntityId target, ref Vector3 position)
    {
        Hits.Enqueue((ctx.ImpactId, target, position));
        return true;
    }
}

public sealed class ZoneLineTestMod : Mod
{
    private const string Me = "zone-line-test";
    private const string CasterName = "Zone Caster", HighName = "Zone High", LowName = "Zone Low";
    private const float Length = 12, HalfWidth = 1, End = 5.25f;
    // what a site needs: each end's ground this far off the middle's, one end up and one down (more than half the width, within the
    // 4 m reach)
    private const double Off = 1.4, Reach = 3.6;
    // where to look: by save points at least this far from the start (out of the Cinder Vault), at most this many of them
    private const double OpenGround = 400;
    private const int Places = 5;
    // the overworld plateau queries-test and crops-test use, when no save point is far enough
    private static readonly WorldPosition Plateau = new(3024.25, 903, 1548.25);
    private int _pass, _fail;
    private volatile bool _done;
    private readonly List<ImpactSpawnEvent> _spawns = [];

    public override void OnLoad()
    {
        ZoneBlock Wall(bool ground) => new()
        {
            Shape = AreaShape.Line, Length = Length, Width = 2 * HalfWidth, VfxSpacing = 2, Across = true, Facing = ZoneFacing.Level,
            FollowsGround = ground, Seconds = 2.5, TickEvery = 1, Vfx = VfxRef.Game("VFX_Dummy_Impact"), Affects = AreaAffects.Friends,
            Effects = [new EffectBlock { Run = Natives.Mark, Heal = 1 }],
        };
        Blocks.Define("level", new AbilityBlock { Name = "Level Wall", Delivery = Wall(false) });
        Blocks.Define("ground", new AbilityBlock { Name = "Ground Wall", Delivery = Wall(true) });
        Events.On<ImpactNativeEvent>(e =>
        {
            if (e is ImpactSpawnEvent s && s.Template != Guid.Empty) lock (_spawns) _spawns.Add(s);
        });
        _ = Run();
    }

    private void Info(string s) => Log.Info($"{Me}: INFO " + s);

    private bool Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"{Me}: {(ok ? "PASS" : "FAIL")} {what}");
        return ok;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static string F(WorldPosition p) => $"({p.X:F2}, {p.Y:F2}, {p.Z:F2})";

    private static float Heading(Quaternion q)
    {
        var f = Vector3.Transform(Vector3.UnitZ, q);
        return MathF.Atan2(f.X, f.Z);
    }

    // the level right of a heading (its local +X turned about Y), as kiln.ZoneLine lays a line across it
    private static Vector3 RightOf(float heading) => Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, heading));

    private static WorldPosition Along(WorldPosition p, Vector3 d, double m) => new(p.X + d.X * m, p.Y, p.Z + d.Z * m);

    // what the site search's rays answered, for the log
    private readonly SortedDictionary<string, int> _rays = new();
    private void Count(string what) => _rays[what] = _rays.GetValueOrDefault(what) + 1;
    private int _unloadedSteps;

    // the first surface below (x, top, z), looked for `depth` m down. Null when nothing is there, when the ground there is not
    // loaded, or when the ray starts inside the ground or out of the grid (Lower: a start lower down may answer: rock above a cave,
    // an overhang, a roof, or above the grid's top)
    private async Task<(double? Y, bool Lower)> Surface(double x, double top, double z, double depth)
    {
        for (int waits = 0, unloaded = 0; waits < 600; waits++)
        {
            var r = Queries.GroundBelow(new WorldPosition(x, top, z), depth);
            if (r.Ok)
            {
                if (r.Hit is not { } h) { Count("nothing below"); return (null, false); }
                // the game's ray answers a start in an occupied cell as a hit at distance 0 (docs/kiln/services/queries.md)
                if (h.Distance < 0.01) { Count("starts inside the ground"); return (null, true); }
                Count("ground");
                return (h.Position.Y, false);
            }
            // not loaded: wait a step, at most 30 for one ray and _unloadedSteps for a whole search (961 columns of unloaded ground
            // would otherwise take half an hour)
            if (r.Reason == "NotLoaded" && (++unloaded > 30 || ++_unloadedSteps > 300)) break;
            if (r.Reason is "BudgetExceeded" or "NotLoaded") { await Steps(1); continue; }
            Count(r.Reason ?? "refused");
            return (null, r.Reason == "OutOfGrid");
        }
        Count("not loaded");
        return (null, false);
    }

    // the ground near a height: from Reach + 2 m above `y` down to as far below it
    private async Task<double?> Near(double x, double y, double z) => (await Surface(x, y + Reach + 2, z, 2 * Reach + 4)).Y;

    // the top surface of a column: from high above the caster, lower when that start is inside a mountain (or, out of the grid, refused)
    private async Task<double?> Top(double x, double y, double z)
    {
        foreach (var up in (double[])[160, 80, 40, 3])
        {
            var (g, lower) = await Surface(x, y + up, z, up + 60);
            if (g is not null || !lower) return g;
        }
        return null;
    }

    private static double Flat(WorldPosition a, WorldPosition b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    // where to look for a slope: by the save points at least OpenGround from the start, nearest first (aim-effects-test's way out of the
    // Cinder Vault), then the plateau
    private static List<WorldPosition> OpenPlaces(WorldPosition start)
    {
        var saves = World.Find("PlayerSpawnPoint").Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 1)
            .Select(e => World.Position(e)).Where(p => p is not null).Select(p => p!.Value).Where(p => Flat(p, start) > OpenGround)
            .OrderBy(p => Flat(p, start)).Take(Places).Select(p => p with { X = p.X + 12 }).ToList();
        saves.Add(Plateau);
        return saves;
    }

    private async Task<bool> Put(EntityId bot, WorldPosition to, bool findGround)
    {
        var r = await Teleport.To(bot, to, new TeleportOptions { FindGround = findGround });
        if (!r.Moved) Info($"teleport of {bot} to {F(to)}: {r}");
        return r.Moved && await Arrive(bot, to);
    }

    private static Player? Named(string name) => Players.All.FirstOrDefault(p => p.Name == name);

    private async Task Run()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            while (!Spawn.WorldRunning && sw.Elapsed.TotalSeconds < 300) await Steps(1);
            while ((Abilities.Status?.ProgramsTotal ?? 0) < 500 && sw.Elapsed.TotalSeconds < 360) await Steps(10);
            while (sw.Elapsed.TotalSeconds < 900 && (Named(CasterName) is null || Named(HighName) is null || Named(LowName) is null)) await Steps(15);
            var caster = Named(CasterName);
            var high = Named(HighName);
            var low = Named(LowName);
            if (caster is null || high is null || low is null)
            {
                Check(false, $"three lab bots joined (players: {string.Join(", ", Players.All.Select(p => p.Name))})");
                return;
            }
            await Steps(120);
            if (World.Position(caster.Entity) is not { } start) { Check(false, "the caster's position is known"); return; }
            Info($"caster {caster.Entity} starts at {F(start)}; dedicated server {Client.IsDedicatedServer}");

            // out of the Cinder Vault to open ground, then a site there: a middle whose ground is more than half the width below one end's
            // and above the other's, within reach
            Site? site = null;
            foreach (var place in OpenPlaces(start))
            {
                var moved = await Teleport.To(caster.Entity, place, new TeleportOptions { FindGround = true });
                await Steps(240);
                if (World.Transform(caster.Entity) is not { } t0) { Info($"out to {F(place)}: {moved}; the caster's transform is not known"); continue; }
                var heading = Heading(t0.Rotation);
                bool loaded;
                try { loaded = await Build.Load(Build.BoxAround(t0.Position, 80, 8, 80), TimeSpan.FromSeconds(60)); }
                catch (Exception e) when (e is BuildException or KilnUnavailableException or ArgumentException) { Info($"Build.Load: {e.Message}"); loaded = false; }
                await Steps(10);
                Info($"out to {F(place)}: {moved.Status}, caster at {F(t0.Position)}, heading {heading * 180 / MathF.PI:F1} deg; 160 m square loaded {loaded}");
                _rays.Clear();
                _unloadedSteps = 0;
                site = await FindSite(t0.Position, heading);
                if (site is not null) break;
            }
            if (site is not { } s) { Check(false, $"a slope for a 12 m line across the caster's facing (none within 75 m of {Places} save points or the plateau)"); return; }
            Info($"site: middle {F(s.Middle)}, ground at the ends {s.Plus:F2} / {s.Minus:F2} (middle {s.Middle.Y:F2})");

            // the caster to the middle (a teleport keeps its heading); then the ends from where it really stands and faces
            if (!await Put(caster.Entity, s.Middle with { Y = s.Middle.Y + 0.3 }, findGround: false)) { Check(false, "the caster moved to the site"); return; }
            await Steps(60);
            if (World.Transform(caster.Entity) is not { } t1) { Check(false, "the caster's transform is known after the move"); return; }
            var right = RightOf(Heading(t1.Rotation));
            var c = t1.Position;
            var plusAt = Along(c, right, End);
            var minusAt = Along(c, right, -End);
            var plusY = await Near(plusAt.X, c.Y, plusAt.Z);
            var minusY = await Near(minusAt.X, c.Y, minusAt.Z);
            if (plusY is null || minusY is null) { Check(false, $"ground at both ends after the move ({plusY}, {minusY})"); return; }
            Info($"caster at {F(c)}, heading {Heading(t1.Rotation) * 180 / MathF.PI:F1} deg; ground at the ends {plusY:F2} (+) / {minusY:F2} (-)");
            if (!await Put(high.Entity, plusAt with { Y = plusY.Value + 0.3 }, findGround: false) ||
                !await Put(low.Entity, minusAt with { Y = minusY.Value + 0.3 }, findGround: false))
            {
                Check(false, "both end bots moved to the ends");
                return;
            }
            await Steps(90);

            var cNow = World.Position(caster.Entity) ?? c;
            var hNow = World.Position(high.Entity) ?? plusAt;
            var lNow = World.Position(low.Entity) ?? minusAt;
            Info($"standing: caster {F(cNow)}, + end {F(hNow)} ({hNow.Y - cNow.Y:+0.00;-0.00} m), - end {F(lNow)} ({lNow.Y - cNow.Y:+0.00;-0.00} m)");
            var offEnds = Math.Abs(hNow.Y - cNow.Y) > HalfWidth + 0.2 && Math.Abs(lNow.Y - cNow.Y) > HalfWidth + 0.2;
            var inReach = Math.Abs(hNow.Y - cNow.Y) < Reach + 0.3 && Math.Abs(lNow.Y - cNow.Y) < Reach + 0.3;
            Check(offEnds && inReach, $"both end bots stand off the line's height by more than half its width and within its reach ({hNow.Y - cNow.Y:F2}, {lNow.Y - cNow.Y:F2})");

            var level = await Cast(caster.Entity, "level", [high.Entity, low.Entity]);
            Check(!level.Hit.Contains(high.Entity) && !level.Hit.Contains(low.Entity),
                $"a level line across misses both ends standing on the slope (hit: {Names(level.Hit, high, low)})");
            Check(level.Copies.Count == 6 && level.Copies.All(p => Math.Abs(p.Y - cNow.Y) < 0.15),
                $"a level line's six VFX copies stand at its height: {string.Join("; ", level.Copies.Select(F))}");

            var ground = await Cast(caster.Entity, "ground", [high.Entity, low.Entity]);
            Check(ground.Hit.Contains(high.Entity) && ground.Hit.Contains(low.Entity),
                $"a line that follows the ground hits both ends standing on the slope (hit: {Names(ground.Hit, high, low)})");
            var copies = new List<string>();
            var onGround = ground.Copies.Count == 6;
            foreach (var p in ground.Copies)
            {
                var under = await Near(p.X, p.Y, p.Z);
                copies.Add($"{F(p)} ground {under:F2}");
                if (under is not { } g || Math.Abs(p.Y - g) > 0.35) onGround = false;
            }
            Check(onGround, $"its six VFX copies stand on the ground under each: {string.Join("; ", copies)}");
            Check(ground.Copies.Count == 6 && ground.Copies.Max(p => p.Y) - ground.Copies.Min(p => p.Y) > 2 * HalfWidth,
                "its copies follow the slope (more than its width from the lowest to the highest)");
        }
        catch (Exception e)
        {
            Check(false, $"threw: {e}");
        }
        finally
        {
            Info($"summary: {_pass} PASS, {_fail} FAIL");
            Log.Info($"{Me}: done");
            _done = true;
        }
    }

    private static string Names(IReadOnlyCollection<EntityId> hit, Player high, Player low) =>
        hit.Count == 0 ? "none" : string.Join(", ", hit.Select(e => e == high.Entity ? "+ end" : e == low.Entity ? "- end" : e.ToString()));

    private readonly record struct Site(WorldPosition Middle, double Plus, double Minus);

    // a 31 x 31 grid 5 m apart around the caster (75 m each way): the top surface of each column as the middle, its ends 5.25 m
    // right and left of the caster's heading. A site is a slope (one end above the middle's ground, the other below) with both ends
    // more than Off off it and within Reach; of those, one with each end at least 0.3 m inside those limits and nearest the caster,
    // else the one whose smaller offset is largest
    private async Task<Site?> FindSite(WorldPosition from, float heading)
    {
        var right = RightOf(heading);
        var forward = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromAxisAngle(Vector3.UnitY, heading));
        Site? best = null, nearest = null;
        double bestScore = 0, nearestDistance = double.MaxValue, low = double.MaxValue, high = double.MinValue;
        var columns = 0;
        for (var a = -15; a <= 15; a++)
        for (var b = -15; b <= 15; b++)
        {
            var m = Along(Along(from, forward, a * 5), right, b * 5);
            if (await Top(m.X, from.Y, m.Z) is not { } hm) continue;
            columns++;
            low = Math.Min(low, hm);
            high = Math.Max(high, hm);
            var p = Along(m, right, End);
            var n = Along(m, right, -End);
            if (await Near(p.X, hm, p.Z) is not { } hp || await Near(n.X, hm, n.Z) is not { } hn) continue;
            double dp = Math.Abs(hp - hm), dn = Math.Abs(hn - hm);
            if (dp > Reach || dn > Reach || (hp - hm) * (hn - hm) >= 0) continue;
            var site = new Site(m with { Y = hm }, hp, hn);
            var score = Math.Min(dp, dn);
            if (score > bestScore) (bestScore, best) = (score, site);
            var distance = Math.Sqrt(a * a + b * b);
            if (score > Off + 0.3 && Math.Max(dp, dn) < Reach - 0.3 && distance < nearestDistance) (nearestDistance, nearest) = (distance, site);
        }
        Info($"site search: {columns} of 961 columns have ground (top surface {(columns > 0 ? $"{low:F1} to {high:F1}" : "none")}); " +
             $"rays: {string.Join(", ", _rays.Select(kv => $"{kv.Key} {kv.Value}"))}; best smaller end offset {bestScore:F2} m (wanted more than {Off})");
        return nearest ?? (bestScore > Off ? best : null);
    }

    // until it is there (within 1.5 m across the ground), at most 60 s
    private async Task<bool> Arrive(EntityId bot, WorldPosition to)
    {
        for (var i = 0; i < 60 * 60; i += 15)
        {
            if (World.Position(bot) is { } p && Math.Sqrt((p.X - to.X) * (p.X - to.X) + (p.Z - to.Z) * (p.Z - to.Z)) < 1.5) return true;
            await Steps(15);
        }
        return false;
    }

    private async Task<(HashSet<EntityId> Hit, List<WorldPosition> Copies)> Cast(EntityId caster, string block, EntityId[] watch)
    {
        while (Marks.Hits.TryDequeue(out _)) { }
        int before;
        lock (_spawns) before = _spawns.Count;
        var id = Blocks.Find(block, Me)!.GameName;
        var r = Abilities.Cast(caster, id);
        if (!Check(r.Ok, $"{block}: cast ({r.Reason})")) return ([], []);
        await Steps(4 * 60);
        var hit = new HashSet<EntityId>();
        var seen = new List<string>();
        while (Marks.Hits.TryDequeue(out var h))
        {
            if (watch.Contains(h.Target)) hit.Add(h.Target);
            seen.Add($"{h.Target}@({h.At.X:F1}, {h.At.Y:F1}, {h.At.Z:F1})");
        }
        List<WorldPosition> copies;
        lock (_spawns) copies = _spawns.Skip(before).Where(s => s.Impact.Root == caster).Select(s => s.Position).ToList();
        Info($"{block}: marks {string.Join(", ", seen.Distinct())}; {copies.Count} VFX copies");
        return (hit, copies);
    }
}
