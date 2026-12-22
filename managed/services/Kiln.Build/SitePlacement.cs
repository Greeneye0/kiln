// SPDX-License-Identifier: MIT
// Site placement runs synchronously on the server tick. The preview carries observations, never a grant.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public static partial class Build
{
    // Like OfflineOverlap, used only by the managed harness, which has no kiln.gameplay zone table.
    internal static Func<EntityId, WorldPosition, WorldPosition, GameplayActions, uint>? OfflineSiteDenial;

    /// <summary>Preview an anchored site against the current server world. No loading wait, writes or journal
    /// entry. Check conflicts and present the plan's Id before confirming this same plan with ApplySite.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability("kiln.build")]
    public static SchematicSitePlan PlanSite(Schematic schematic, CellPos target, SchematicSiteOptions options)
    {
        Ensure("Build.PlanSite");
        ArgumentNullException.ThrowIfNull(schematic);
        ArgumentNullException.ThrowIfNull(options);
        var session = Lifecycle.ServerSession;
        var grid = G;
        var height = SiteHeight(grid, "Build.PlanSite");
        // Cache small reads, including off-box probes. Never read to the configured maximum depth
        // just to size an allocation. A column can stop immediately even with an enormous limit.
        var edge = SiteReadEdge(grid);
        var blocks = new Dictionary<CellPos, BuildSnapshot?>();
        Voxel? ReadSite(CellPos p)
        {
            var low = new CellPos(p.X / edge * edge, p.Y / edge * edge, p.Z / edge * edge);
            if (!blocks.TryGetValue(low, out var snapshot))
            {
                var box = new CellBox(low.X, low.Y, low.Z, Math.Min(edge, grid.CellsX - low.X),
                    Math.Min(edge, height - low.Y), Math.Min(edge, grid.CellsZ - low.Z));
                blocks[low] = snapshot = TryRead(box, out var cells) ? new BuildSnapshot(box, grid, cells) : null;
            }
            return snapshot?.At(p);
        }

        var plan = SchematicSitePlan.Create(schematic, target, options, grid, height, ReadSite);
        if (!plan.Ok) return plan;
        try
        {
            var player = PlayerRef.Of(plan.Actor);
            if (CheckSite(plan, session, player, "Build.PlanSite", out _) is { } conflict)
                plan.Block(conflict.Code, conflict.Reason, conflict.Cell, conflict.Prop);
            else plan.Binding = (Caller, ModContext.CurrentMod, session, player);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { plan.Block("Unavailable", e.Message); }
        return plan;
    }

    private static int SiteReadEdge(VoxelGrid grid)
    {
        var edge = grid.BlockEdge > 0 ? Math.Min(grid.BlockEdge, 32) : 8;
        if (grid.TileCells > 0)
        {
            int a = edge, b = grid.TileCells;
            while (b != 0) (a, b) = (b, a % b);
            edge = Math.Max(1, a);
        }
        return edge;
    }

    // VoxelGrid predates the Y extent. Read the actual server limits, and reject a stale cached grid.
    private static unsafe int SiteHeight(VoxelGrid grid, string api)
    {
        var t = Require(api);
        var g = new BuildNative.Grid { Size = (uint)sizeof(BuildNative.Grid) };
        Check(t->GetGrid(&g), "site grid");
        return g.CellsMin[0] == 0 && g.CellsMin[1] == 0 && g.CellsMin[2] == 0 &&
            g.CellsMax[0] == grid.CellsX && g.CellsMax[2] == grid.CellsZ &&
            g.CellSize == grid.CellSize && g.Origin.ToPosition() == grid.Origin && g.Level == grid.Level &&
            g.TileCells[0] == (uint)grid.TileCells && (int)Math.Min(g.Block, 4096u) == grid.BlockEdge
            ? g.CellsMax[1] : 0;
    }

    private static bool SameActor(EntityId actor, PlayerRef bound)
    {
        if (actor.IsNone) return true;
        if (!actor.IsPlayer || bound.Entity.Id != actor) return false;
        var current = PlayerRef.Of(actor);
        return current == bound && bound.IsSamePerson(current);
    }

    private static BuildOptions SiteOptions(SchematicSitePlan plan, bool dry = false) => new()
    {
        Actor = plan.Actor, Label = "schematic site",
        Flags = BuildFlags.RespectZones | (plan.InBases ? BuildFlags.InBases : 0) | (dry ? BuildFlags.DryRun : 0),
    };

    // A single masked write. Before/After outside the mask are identical, so undo never claims a hole.
    private sealed class SiteWrite(SchematicSitePlan plan)
    {
        public readonly CellBox Box = plan.WriteBox;
        public readonly Voxel[] Before = new Voxel[plan.WriteBox.Count];
        public readonly Voxel[] After = new Voxel[plan.WriteBox.Count];
        public readonly bool[] Mask = new bool[plan.WriteBox.Count];
        public int Index(CellPos p) => Box.Index(p.X - Box.X, p.Y - Box.Y, p.Z - Box.Z);
    }

    private static unsafe SiteConflict? CheckSite(SchematicSitePlan plan, long session, PlayerRef player, string api, out SiteWrite? write)
    {
        write = null;
        if (!Lifecycle.IsServerRunning || session != Lifecycle.ServerSession || G != plan.Grid || SiteHeight(G, api) != plan.CellsY)
            return new("Session", "The original server world or voxel grid changed.");
        if (!SameActor(plan.Actor, player))
            return new("Actor", "The original player is no longer present.");

        // The final mod callback runs before *all* the live checks. A handler can edit the destination,
        // revoke permission, disable history or close the world while the preview is on screen.
        if (plan.Authorize?.Invoke(plan) is { } reason)
            return new("Denied", string.IsNullOrWhiteSpace(reason) ? "Server policy denied the site." : reason);
        if (!Lifecycle.IsServerRunning || session != Lifecycle.ServerSession || G != plan.Grid || SiteHeight(G, api) != plan.CellsY)
            return new("Session", "The server world or voxel grid changed.");
        if (!SameActor(plan.Actor, player))
            return new("Actor", "The player changed after preview.");

        var area = plan.Footprint;
        var min = CornerOf(area.Min); var max = CornerOf(area.End);
        foreach (var p in plan.Props)
        {
            min = new(Math.Min(min.X, p.Bounds.Min.X), Math.Min(min.Y, p.Bounds.Min.Y), Math.Min(min.Z, p.Bounds.Min.Z));
            max = new(Math.Max(max.X, p.Bounds.Max.X), Math.Max(max.Y, p.Bounds.Max.Y), Math.Max(max.Z, p.Bounds.Max.Z));
        }
        var zones = CheckPlacementZones(min, max, min, max);
        if (zones != PlacementZones.None) return new("Protected", $"Placement zone refused the footprint ({zones}).", area.Min);
        if (!plan.InBases)
        {
            var bases = BuildWaterWorld.ReadBases();
            if (bases is null) return new("Protected", "Player-base coverage is unavailable.");
            foreach (var b in bases)
                if (max.X >= b.Center.X - b.Half.X && min.X <= b.Center.X + b.Half.X &&
                    max.Y >= b.Center.Y - b.Half.Y && min.Y <= b.Center.Y + b.Half.Y &&
                    max.Z >= b.Center.Z - b.Half.Z && min.Z <= b.Center.Z + b.Half.Z)
                    return new("Protected", $"The site touches base {b.Altar}.", CellOf(b.Center));
        }
        var actor = plan.Actor.IsNone ? Gameplay.Unowned : plan.Actor;
        var (low, high) = Inward(CornerOf(area.Min), CornerOf(area.End));
        var zone = AskSite(actor, low, high);
        if (zone == uint.MaxValue)
            return new("Protected", "The protection zones around this site are too intricate to check.", area.Min);
        if (zone != 0)
        {
            var denied = DeniedCell(area, actor);
            return new("Protected", $"Protected site at {denied}.", denied);
        }

        if (!TryRead(area, out var current)) return new("Unloaded", "The full site is not loaded.", area.Min);
        Voxel At(CellPos p) => current[area.Index(p.X - area.X, p.Y - area.Y, p.Z - area.Z)];
        foreach (var c in plan.Cells)
            if (c.Before is { } before && At(c.Cell) != before)
                return new("Changed", $"Destination changed at {c.Cell}.", c.Cell);
        foreach (var c in plan.Columns)
            if (At(c.End) != c.Ground) return new("Changed", $"Support changed at {c.End}.", c.End);
        foreach (var (p, expected) in plan.PropCells)
            if (At(p) != expected) return new("Changed", $"Furniture clearance changed at {p}.", p);

        // Collider extents catch a chest reaching in from outside the box. A known-empty shape
        // can still have an origin here. Neither an incomplete read nor unknown geometry proves clearance.
        var overlap = PropsOverlapping(min, max, PropExtent.Collider, PropFilter.All);
        foreach (var hit in overlap.Matches)
        {
            if (hit.Collider is not { } collider)
                return new("Coverage", $"Prop {hit.Prop.Entity} is missing collider bounds.", CellOf(hit.Prop.Position), hit.Prop.Entity);
            if (Obstruction(plan, collider) is { } p)
                return new("Occupied", $"Prop {hit.Prop.Entity} reaches {p}.", p, hit.Prop.Entity);
        }
        if (!overlap.Complete) return new("Coverage", $"Prop coverage is incomplete. {overlap.Reason}");
        foreach (var prop in Props(min, max, PropFilter.All))
            if (Obstruction(plan, new(prop.Position, prop.Position)) is { } p)
                return new("Occupied", $"Prop {prop.Entity} occupies {p}.", p, prop.Entity);

        var dry = SiteOptions(plan, dry: true);
        foreach (var prop in plan.Props)
        {
            var (rc, _) = SubmitProp(Require(api), prop.Template, null, prop.Position, prop.Rotation, prop.ItemId, dry);
            if (rc != BuildNative.Ok) return new("Prop", $"Prop {prop.Template} failed preflight ({rc}).", CellOf(prop.Position));
        }
        if (plan.Writes.Count != 0)
        {
            write = new(plan);
            foreach (var c in plan.Writes)
            {
                var i = write.Index(c.Cell);
                write.Mask[i] = true;
                write.Before[i] = c.Before!.Value;
                write.After[i] = c.After!.Value;
            }
            var check = WriteCore(write.Box, write.After, write.Mask, dry, null, write.Before);
            if (check.Refused) return new(check.Refusal.ToString(), check.Reason!, write.Box.Min);
            if (check.Refusal != BuildRefusal.DryRun || check.CellsChanged != plan.Writes.Count)
                return new("Changed", "The writer could not confirm the planned changes.");
        }
        if (!plan.Bounds.IsEmpty && !Journal.CanRetainSite(Journal.OwnerOf(dry), plan.WriteBox.Count))
            return new("History", $"History cannot reserve one entry with {plan.WriteBox.Count} cells.");
        return null;
    }

    // RespectZones for a box Kiln.Build checks itself (water, sites): kiln.gameplay answers for the whole box, as for
    // kiln.build's edits (native/services/build/policy.cpp). Touching a zone is not inside it, so the box asked about is
    // 1 cm smaller on every face. 0 = allowed; uint.MaxValue = cannot be decided.
    internal static uint ZoneInBox(EntityId actor, WorldPosition low, WorldPosition high)
    {
        var (a, b) = Inward(low, high);
        return Gameplay.ZoneInBox(actor, a, b, GameplayActions.Build | GameplayActions.Terraform);
    }

    private static (WorldPosition Low, WorldPosition High) Inward(WorldPosition low, WorldPosition high)
    {
        static (double, double) Axis(double a, double b)
        {
            var t = Math.Min(0.01, (b - a) / 2);
            return (a + t, b - t);
        }
        var (x0, x1) = Axis(low.X, high.X);
        var (y0, y1) = Axis(low.Y, high.Y);
        var (z0, z1) = Axis(low.Z, high.Z);
        return (new(x0, y0, z0), new(x1, y1, z1));
    }

    private static uint AskSite(EntityId actor, WorldPosition low, WorldPosition high) =>
        AskZones(actor, low, high, GameplayActions.Build | GameplayActions.Terraform);

    private static uint AskZones(EntityId actor, WorldPosition low, WorldPosition high, GameplayActions actions) =>
        OfflineSiteDenial?.Invoke(actor, low, high, actions) ?? Gameplay.ZoneInBox(actor, low, high, actions);

    // RespectZones for one box: the zone that denies one of the actions there (uint.MaxValue: it cannot be decided, also on
    // a server with no zone check), else 0. Asked 1 cm inward, as kiln.build asks (policy.cpp).
    internal static uint ZoneRefusing(EntityId actor, WorldPosition low, WorldPosition high, GameplayActions actions)
    {
        var (a, b) = Inward(low, high);
        try { return AskZones(actor, a, b, actions); }
        catch (KilnUnavailableException) { return uint.MaxValue; }  // the native refuses such an edit then too
    }

    // RespectZones for the props one edit places or removes one at a time, asked before its first write: the zone that
    // refuses one of them (uint.MaxValue: it cannot be decided), else 0. Each box is kiln.build's own for a prop
    // (props.cpp: half a metre round its position).
    internal static uint ZoneOfProps(EntityId actor, IEnumerable<WorldPosition> positions, GameplayActions actions = GameplayActions.Build)
    {
        foreach (var p in positions)
            if (ZoneRefusing(actor, new(p.X - .5, p.Y - .5, p.Z - .5), new(p.X + .5, p.Y + .5, p.Z + .5), actions) is var zone and not 0)
                return zone;
        return 0;
    }

    // The cell a refusal names: the refused footprint halved along cell faces. The halves share their face, so together
    // they are the box that was refused.
    private static CellPos DeniedCell(CellBox box, EntityId actor)
    {
        var (low, high) = Inward(CornerOf(box.Min), CornerOf(box.End));
        while (box.Count > 1)
        {
            int x = box.SizeX / 2, y = box.SizeY / 2, z = box.SizeZ / 2;
            CellBox first, rest;
            WorldPosition end = high, start = low;  // where the first half ends and the rest starts
            if (x >= y && x >= z)
            {
                (first, rest) = (box with { SizeX = x }, box with { X = box.X + x, SizeX = box.SizeX - x });
                end = high with { X = CornerOf(rest.Min).X };
                start = low with { X = end.X };
            }
            else if (y >= z)
            {
                (first, rest) = (box with { SizeY = y }, box with { Y = box.Y + y, SizeY = box.SizeY - y });
                end = high with { Y = CornerOf(rest.Min).Y };
                start = low with { Y = end.Y };
            }
            else
            {
                (first, rest) = (box with { SizeZ = z }, box with { Z = box.Z + z, SizeZ = box.SizeZ - z });
                end = high with { Z = CornerOf(rest.Min).Z };
                start = low with { Z = end.Z };
            }
            if (AskSite(actor, low, end) != 0) (box, high) = (first, end);
            else (box, low) = (rest, start);
        }
        return box.Min;
    }

    private static CellPos? Obstruction(SchematicSitePlan plan, WorldAabb bounds)
    {
        foreach (var c in plan.Cells)
            if (c.Before.HasValue && bounds.Intersects(new(CornerOf(c.Cell), CornerOf(c.Cell + new CellPos(1, 1, 1)))))
                return c.Cell;
        foreach (var p in plan.Props)
            if (bounds.Intersects(p.Bounds)) return CellOf(p.Position);
        return null;
    }

    /// <summary>Apply the confirmed server preview as one reversible edit. Revalidates after editing
    /// handlers. On interruption inspect Applied, Props, Unverified and JournalId before retrying.</summary>
    /// <remarks>A late call (the calling mod has unloaded) writes nothing: the result's conflict has code "Unloaded". Since
    /// 1.0.</remarks>
    [ServerOnly, TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static SchematicSiteResult ApplySite(SchematicSitePlan plan)
    {
        static SchematicSiteResult Unloaded() => new([], [], 0, new("Unloaded", "the calling mod has unloaded"), []);
        if (!ModContext.TryCallerOrRetired("Build.ApplySite", Assembly.GetCallingAssembly(), out var caller)) return Unloaded();
        Ensure("Build.ApplySite");
        ArgumentNullException.ThrowIfNull(plan);
        static SchematicSiteResult Stop(SiteConflict why) => new([], [], 0, why, []);
        if (!plan.Ok) return Stop(plan.Conflicts[0]);
        if (plan.Binding is not { } binding || binding.Caller != Caller || binding.Mod != ModContext.CurrentMod ||
            binding.Session != Lifecycle.ServerSession || !Lifecycle.IsServerRunning)
            return Stop(new("Session", "Confirm a server plan from this caller and world."));
        if (ModContext.LateCall("Build.ApplySite", caller)) return Unloaded();  // the retired instance
        if (plan.Applying) return Stop(new("Busy", "This site is already being applied."));
        plan.Applying = true;
        try
        {
            var options = SiteOptions(plan);
            SiteWrite? write;
            try
            {
                if (G != plan.Grid || SiteHeight(G, "Build.ApplySite") != plan.CellsY)
                    return Stop(new("Session", "The server world or voxel grid changed."));
                if (!SameActor(plan.Actor, binding.Player))
                    return Stop(new("Actor", "The original player is no longer present."));
                if (!Editing(BuildEditKind.Paste, plan.Footprint, options))
                    return Stop(new("Canceled", "The editing event canceled the site."));
                if (CheckSite(plan, binding.Session, binding.Player, "Build.ApplySite", out write) is { } conflict)
                    return Stop(conflict);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return Stop(new("Unavailable", e.Message)); }
            return CommitSite(plan, options, write);
        }
        finally { plan.Applying = false; }
    }

    private static SchematicSiteResult CommitSite(SchematicSitePlan plan, BuildOptions options, SiteWrite? write)
    {
        var applied = new List<SiteCell>(plan.Writes.Count);
        var observed = new Voxel[plan.WriteBox.Count];
        IReadOnlyList<SiteCell> unknown = [];
        BuildResult? result = null;
        SiteConflict? failure = null;
        using var tx = BeginTransaction(options);
        var entry = tx.Entry;
        entry.Cells.EnsureCapacity(1);
        entry.Placed.EnsureCapacity(plan.Props.Count);
        entry.PlacedState.EnsureCapacity(plan.Props.Count);
        try
        {
            if (write != null)
            {
                try { result = WriteCore(write.Box, write.After, write.Mask, tx.Options, null, write.Before); }
                catch (BuildException e) when (e.Code == BuildNative.Internal)
                { failure = new("Write", e.Message); }

                if (result is { Refused: true }) failure = new(result.Refusal.ToString(), result.Reason!);
                else
                {
                    // Even on a writer fault recover what actually changed. If tiles disappeared, keep a
                    // guarded inverse for the attempts and report uncertainty separately from applied cells.
                    bool read;
                    try { read = ReadInto(write.Box, observed); }
                    catch (Exception e) when (e is not OutOfMemoryException) { read = false; }
                    if (!read)
                    {
                        unknown = plan.Writes;
                        entry.AddCells(write.Box, write.Before, write.After);
                        failure = new("Unverified", "Write readback unavailable. Undo will compare attempted values.");
                        result = result is null ? new(0, 0, false, false, write.Box, 0) : result with { Verified = false };
                    }
                    else
                    {
                        foreach (var c in plan.Writes)
                        {
                            var i = write.Index(c.Cell);
                            write.After[i] = observed[i];
                            if (observed[i] != c.Before) applied.Add(c with { After = observed[i] });
                            if (observed[i] != c.After) failure ??= new("Write", $"Write stopped at {c.Cell}.", c.Cell);
                        }
                        if (applied.Count != 0) entry.AddCells(write.Box, write.Before, write.After);
                        // Native verification covers the entire aligned block, including neighbours
                        // outside the requested mask. A successful masked read cannot clear its warning.
                        if (result is { Verified: false })
                            failure ??= new("Unverified", "The native writer could not verify the whole commit.");
                        result = new(applied.Count, result?.BlocksWritten ?? 0, failure == null,
                            result?.Kept ?? false, write.Box, result?.Milliseconds ?? 0);
                    }
                }
            }
            if (failure == null)
                foreach (var prop in plan.Props)
                {
                    var id = PlacePropCore(prop.Template, null, prop.Position, prop.Rotation, prop.ItemId, tx.Options, entry);
                    if (id.IsNone)
                    {
                        failure = new("Prop", $"Could not place {prop.Template}.", CellOf(prop.Position));
                        break;
                    }
                }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { failure = new("Interrupted", e.Message); }
        var journalId = tx.Commit();
        var placed = entry.Placed.ToArray();
        if (Events.HasSubscribers<BuildEditEvent>())
            Events.Post(new BuildEditEvent(BuildEditKind.Paste, plan.Footprint, plan.Actor, Caller, options.Label,
                result, Array.AsReadOnly(placed), [], journalId));
        return new(applied.AsReadOnly(), Array.AsReadOnly(placed), journalId, failure, unknown);
    }
}
