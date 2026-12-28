// SPDX-License-Identifier: MIT
// Managed API over kiln.build (native/core/abi/services/kiln_build.h). Usage: docs/kiln/services/build.md.
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// Changes the world the way the game saves and replicates it, so vanilla clients see the result: voxel cells
/// (terrain and building blocks), shape edits (dig, add, flatten, smooth, paint, replace), props, schematics
/// (<see cref="Schematic"/>), a per-session undo journal and <see cref="PlaceOnce(string, Schematic, WorldPosition, PasteOptions)"/>.
/// </summary>
/// <remarks>
/// Everything that touches the world runs on the tick thread (a mod's handlers, <c>OnLoad</c>, continuations after
/// <c>await</c>). The game streams voxel tiles in only around players and bases on a dedicated server; the async
/// methods ask for the tiles they need and wait until they are loaded (<see cref="BuildOptions.LoadTimeout"/>), the
/// sync ones throw <see cref="BuildException"/> when a tile is missing (and ask for it, so a retry a few steps later
/// works). Kiln's edits bypass <c>Gameplay.Protect</c> zones unless <see cref="BuildFlags.RespectZones"/> is set and
/// refuse to touch player bases unless <see cref="BuildFlags.InBases"/>. The game itself saves terrain only inside
/// bases; Kiln adds the chunks it edits to the game's save (unless <see cref="BuildFlags.Transient"/>).
/// </remarks>
[ServerOnly]
public static partial class Build
{
    private static unsafe BuildNative.Table* T => BuildNative.T;

    /// <summary>True when kiln.build runs on this game build (capability <c>kiln.build</c>).</summary>
    [AnyThread]
    public static unsafe bool Available => T != null;

    /// <summary>The capability names Kiln.Build answers for.</summary>
    internal static class Caps
    {
        /// <summary>The native table is here (the core's row).</summary>
        public const string Service = "kiln.build";

        /// <summary>The sigdb features kiln.build serves.</summary>
        public static readonly string[] Features = ["build.read", "build.write", "build.persist", "build.items", "build.zones",
            "build.block_info", "build.block_metadata", "build.block_provenance", "build.find_wall", "build.break_building",
            "build.break_damage", "build.break_drops", "build.break_terrain", PlacementCapability];

        /// <summary>Kiln.Build's row (since 0.2.0-dev.31): <see cref="Build.BaseLimits"/> reads kiln.base_rules and the world.</summary>
        public const string BaseLimits = "build.base_limits";

        /// <summary>kiln.content's row (since 0.2.0-dev.31): base rules can be staged and are written in this process.</summary>
        public const string BaseRules = "build.base_rules";

        /// <summary>Read-only surface previews (since 0.2.0-dev.32.16), using only build.read.</summary>
        public const string Surface = "build.surface";

        /// <summary>kiln.build's row (since 0.2.0-dev.32.17): props placed at a scale (<see cref="BuildOptions.Scale"/>).</summary>
        public const string PropScale = "build.prop_scale";
    }

    // Since 0.2.0-dev.32.16 the first service tick reports the managed transaction/job rows too. Native feature
    // decisions are unchanged: a missing or older kiln.build only lowers the features that need it.
    internal static readonly ServiceCapRows Rows = new(Caps.Service, ReportCapabilities);

    private static unsafe void ReportCapabilities()
    {
        ServiceCaps.Static("build.transactions", Available, CapabilityReason.ServiceMissing, "kiln.build is not running");
        ServiceCaps.Static("build.jobs", Available, CapabilityReason.ServiceMissing, "kiln.build is not running");
        ServiceCaps.Static("build.water", Water.RawAvailable, CapabilityReason.ServiceMissing,
            "water writes or their voxel/water readers are unavailable", "kiln.build", "build.read", "queries.water", "queries.water_write");
        ServiceCaps.Static(Caps.BaseLimits, BaseRulesNative.Here && World.Available, CapabilityReason.ServiceMissing,
            BaseRulesNative.Here ? "kiln.world is not running" : "kiln.base_rules is not in this build (kiln.content of 0.2.0-dev.31 or later publishes it)");
        ServiceCaps.Static(Caps.Surface, Available && Capabilities.Is("build.read"), CapabilityReason.ServiceMissing,
            "kiln.build's voxel reader is unavailable", Caps.Service, "build.read");
        // the table alone (PatchesAvailable reads build.read and build.write when asked: they may be decided after this tick)
        ServiceCaps.Static(PatchesCapability, Available && BuildPatchNative.Blocks(T) != null, CapabilityReason.ServiceOlder,
            "kiln.build is older than the block-patch writer (0.2.0-dev.32.18)", Caps.Service);
        if (!Available)
        {
            ServiceCaps.LowerFeatures(Caps.Service, Caps.Features);
            // kiln.build's own row (no sigdb row to lower): declared, so its absence reads as the service's feature
            ServiceCaps.Lower(Caps.PropScale, CapabilityReason.ServiceMissing, "kiln.build is not running");
            foreach (var name in GeometryCaps.All) ServiceCaps.Lower(name, CapabilityReason.ServiceMissing, "kiln.build is not running");
            return;
        }
        var geometry = PropGeometryNative.Of(T);
        foreach (var name in GeometryCaps.All)
        {
            if (geometry == null)
                ServiceCaps.LowerOff(name, CapabilityReason.ServiceOlder, "kiln.build is older than prop extents (0.2.0-dev.33.3)");
            else if ((name is GeometryCaps.ColliderBounds or GeometryCaps.ColliderOverlap) && PropGeometryNative.Colliders(geometry) == null)
                ServiceCaps.LowerOff(name, CapabilityReason.ServiceOlder, "kiln.build is older than authored collider bounds");
            else ServiceCaps.TakeBackOff(name);
        }
        if (T->Header.Size < 184)
            foreach (var name in Caps.Features.AsSpan(5))
                ServiceCaps.LowerOff(name, CapabilityReason.ServiceOlder, "kiln.build is older than the block API");
        else if (BuildNative.Zones(T) == null)
            ServiceCaps.LowerOff(PlacementCapability, CapabilityReason.ServiceOlder, "kiln.build is older than the placement checks (0.2.0-dev.32.17)");
        else ServiceCaps.TakeBackOff(PlacementCapability);  // decided again from the table of now (a test kit's grows)
    }

    private static KilnUnavailableException Unavailable()
    {
        Rows.Ensure();
        return ServiceCaps.Unavailable(Caps.Service, "kiln.build is unavailable on this game build");
    }

    internal static string Caller => ModContext.CurrentMod?.Info.Id ?? "kiln";

    private static void Ensure(string api)
    {
        if (!Available) throw Unavailable();
        Services.RequireTickThread(api);
    }

    private static unsafe BuildNative.Table* Require(string api)
    {
        var t = T;
        if (t == null) throw Unavailable();
        Services.RequireTickThread(api);
        return t;
    }

    /// <summary>kiln.build's state (any thread). Null when unavailable.</summary>
    [AnyThread]
    public static unsafe BuildStatus? Status
    {
        get
        {
            var t = T;
            if (t == null) return null;
            BuildNative.Status s;
            s.Size = (uint)sizeof(BuildNative.Status);
            if (t->GetStatus(&s) != BuildNative.Ok) return null;
            return new BuildStatus(s.Read != 0, s.Write != 0, s.Props != 0, s.World != 0, s.Persist != 0, s.Reads, s.Writes,
                s.CellsRead, s.CellsWritten, s.BlocksWritten, s.PropsPlaced, s.PropsRemoved, s.Refused, s.KeptChunks,
                s.SavesSeen, BuildNative.Utf8Z(s.Detail, 160));
        }
    }

    private static VoxelGrid? _grid;

    /// <summary>The voxel grid's geometry (tick thread; null before the world runs).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe VoxelGrid? Grid
    {
        get
        {
            if (_grid is not null) return _grid;
            var t = Require("Build.Grid");
            BuildNative.Grid g;
            g.Size = (uint)sizeof(BuildNative.Grid);
            if (t->GetGrid(&g) != BuildNative.Ok) return null;
            // at most the native write bound per axis (kiln_build.h: dims 1..4096); 0 = the grid names no block
            _blockEdge = (int)Math.Min(g.Block, 4096u);
            return _grid = new VoxelGrid(g.CellSize, g.Origin.ToPosition(), g.CellsMax[0], g.CellsMax[2], (int)g.TileCells[0],
                (int)g.Level) { BlockEdge = _blockEdge };
        }
    }

    private static int _blockEdge;

    // The engine's commit block in cells per edge, as the native grid reports it (KilnBuildGrid.block), never compiled in;
    // 1 (no alignment) without a grid or a block. Job slices and undo/redo slices are made of whole blocks of this edge.
    internal static int BlockEdge => Grid is not null && _blockEdge > 0 ? _blockEdge : 1;

    private static VoxelGrid G => Grid ?? throw new BuildException("the voxel world is not running yet", BuildNative.Unavailable);

    // ---- coordinates ----

    /// <summary>The cell that contains a world position.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static CellPos CellOf(WorldPosition p)
    {
        var g = G;
        return new CellPos((int)Math.Floor((p.X - g.Origin.X) / g.CellSize), (int)Math.Floor((p.Y - g.Origin.Y) / g.CellSize),
            (int)Math.Floor((p.Z - g.Origin.Z) / g.CellSize));
    }

    /// <summary>World position of a cell's low corner.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static WorldPosition CornerOf(CellPos c)
    {
        var g = G;
        return new WorldPosition(g.Origin.X + c.X * g.CellSize, g.Origin.Y + c.Y * g.CellSize, g.Origin.Z + c.Z * g.CellSize);
    }

    /// <summary>World position of a cell's centre.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static WorldPosition CenterOf(CellPos c)
    {
        var g = G;
        return new WorldPosition(g.Origin.X + (c.X + 0.5) * g.CellSize, g.Origin.Y + (c.Y + 0.5) * g.CellSize,
            g.Origin.Z + (c.Z + 0.5) * g.CellSize);
    }

    /// <summary>The cells covering the box between two world positions.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static CellBox BoxBetween(WorldPosition a, WorldPosition b) => CellBox.FromCorners(CellOf(a), CellOf(b));

    /// <summary>The cells covering <paramref name="center"/> ± half extents (metres).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static CellBox BoxAround(WorldPosition center, double halfX, double halfY, double halfZ) =>
        BoxBetween(new(center.X - halfX, center.Y - halfY, center.Z - halfZ), new(center.X + halfX, center.Y + halfY, center.Z + halfZ));

    // ---- loading ----

    /// <summary>Whether every voxel tile under the box is loaded. Asks the game for the missing ones (they arrive within
    /// a few seconds), so polling this each step loads the area.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe bool IsLoaded(CellBox box)
    {
        var t = Require("Build.IsLoaded");
        CheckBox(box);
        int* o = stackalloc int[3] { box.X, box.Y, box.Z };
        uint* d = stackalloc uint[3] { (uint)box.SizeX, (uint)box.SizeY, (uint)box.SizeZ };
        return t->Ready(o, d) == BuildNative.Ok;
    }

    /// <summary>Waits (on the tick thread) until the tiles under the box are loaded. False after the timeout (a timeout
    /// longer than the clock's dates reach, such as <see cref="TimeSpan.MaxValue"/>, waits without an end, and so does
    /// <see cref="Timeout.InfiniteTimeSpan"/> since 0.2.0-dev.32.18, as in .NET's own waits; any other negative timeout
    /// has already run out). Mod code waits on its mod's scheduler, Kiln's own code (such as the <c>/build</c> command) on
    /// Kiln's service tick.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static async Task<bool> Load(CellBox box, TimeSpan? timeout = null)
    {
        var mod = ModContext.CurrentMod;
        var until = Until(Build.Elapsed, timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            if (IsLoaded(box)) return true;
            if (Build.Elapsed >= until) return false;
            if (mod is not null) await mod.Scheduler.NextTick();
            else await NextServiceTick();
        }
    }

    // Only elapsed time governs waits. Keep persisted dates on the wall clock.
    internal static TimeSpan Elapsed => TimeSpan.FromMilliseconds(Environment.TickCount64);

    internal static TimeSpan Until(TimeSpan now, TimeSpan wait) =>
        wait == Timeout.InfiniteTimeSpan || wait >= TimeSpan.MaxValue - now ? TimeSpan.MaxValue
        : wait < TimeSpan.Zero ? TimeSpan.MinValue : now + wait;

    // What is left of a deadline from Until, as a timeout Load takes: no end stays no end, and a deadline already past stays
    // past (never -1 ms, which Load reads as no end).
    private static TimeSpan Left(TimeSpan until)
    {
        if (until == TimeSpan.MaxValue) return Timeout.InfiniteTimeSpan;
        var now = Elapsed;
        return until < now ? TimeSpan.MinValue : until - now;
    }

    private static readonly object WaitLock = new();
    private static List<Action> _waiting = [];
    private static IDisposable? _waitTick;

    // Runs action on the next service tick (tick thread, no mod context, no SynchronizationContext capture).
    internal static void OnNextServiceTick(Action action)
    {
        lock (WaitLock)
        {
            _waiting.Add(action);
            _waitTick ??= ServiceTick.Add("kiln.build waits", static (in TickInfo _) =>
            {
                List<Action> due;
                lock (WaitLock)
                {
                    if (_waiting.Count == 0) return;
                    due = _waiting;
                    _waiting = [];
                }
                foreach (var w in due) w();
            });
        }
    }

    // Completes at the next service tick (tick thread, no mod context): Kiln's own code has no mod scheduler to wait on.
    internal static Task NextServiceTick()
    {
        var next = new TaskCompletionSource();
        OnNextServiceTick(() => next.TrySetResult());
        return next.Task;
    }

    // ---- cells ----

    /// <summary>Reads the cells of a box (x fastest). Throws <see cref="BuildException"/> when a tile is not loaded.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Voxel[] Read(CellBox box) =>
        TryRead(box, out var cells) ? cells : throw new BuildException($"voxel tiles under {box} are not loaded yet", BuildNative.Unavailable);

    /// <summary>Reads the cells of a box; false (cells still filled from what is loaded) when a tile is missing.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe bool TryRead(CellBox box, out Voxel[] cells)
    {
        var t = Require("Build.Read");
        CheckBox(box);
        cells = new Voxel[box.Count];
        int* o = stackalloc int[3] { box.X, box.Y, box.Z };
        uint* d = stackalloc uint[3] { (uint)box.SizeX, (uint)box.SizeY, (uint)box.SizeZ };
        int rc;
        fixed (Voxel* p = cells) rc = t->Read(o, d, (ushort*)p, (nuint)cells.Length);
        if (rc == BuildNative.Unavailable)
        {
            t->Ready(o, d);  // ask for the tiles
            return false;
        }
        Check(rc, "read");
        return true;
    }

    /// <summary>Loads the tiles, then reads.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static async Task<Voxel[]> ReadAsync(CellBox box, TimeSpan? timeout = null)
    {
        if (!await Load(box, timeout)) throw new BuildException($"voxel tiles under {box} did not load", BuildNative.Unavailable);
        return Read(box);
    }

    /// <summary>One cell.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Voxel ReadCell(CellPos c) => Read(new CellBox(c.X, c.Y, c.Z, 1, 1, 1))[0];

    /// <summary>Writes exact cells (x fastest) through the game's block writer. Tiles must be loaded
    /// (<see cref="WriteAsync"/> waits for them). <paramref name="mask"/>: optional, same layout, false = keep the
    /// world's cell.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static BuildResult Write(CellBox box, ReadOnlySpan<Voxel> cells, BuildOptions? options = null, ReadOnlySpan<bool> mask = default)
    {
        Ensure("Build.Write");
        var o = options ?? BuildOptions.Default;
        if (!Editing(BuildEditKind.Write, box, o)) return Canceled(box);
        var entry = o.Journal ? Journal.Begin(BuildEditKind.Write, o) : null;
        BuildResult r;
        try { r = WriteCore(box, cells, mask, o, entry); }
        catch (BuildException e) when (e.Code == BuildNative.Internal) { Faulted(BuildEditKind.Write, box, o); throw; }
        Finish(BuildEditKind.Write, box, o, r, entry);
        return r;
    }

    /// <summary>Loads the tiles, then <see cref="Write"/>s.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static async Task<BuildResult> WriteAsync(CellBox box, Voxel[] cells, BuildOptions? options = null, bool[]? mask = null)
    {
        var o = options ?? BuildOptions.Default;
        if (!await Load(box, o.LoadTimeout)) return NotLoaded(box);
        return Write(box, cells, o, mask);
    }

    /// <summary>A compare-and-write: <see cref="Write"/>s <paramref name="cells"/> only if the world still holds
    /// <paramref name="expected"/> when the edit commits, which is after the <see cref="BuildEditingEvent"/> handlers
    /// ran. If one compared cell differs (a handler, or anything since the caller read the box, changed it), nothing is
    /// written and the result is <see cref="BuildRefusal.Changed"/>. Compared are the cells the write would set: where
    /// <paramref name="mask"/> is true, or every cell without a mask. Since 0.2.0-dev.28.</summary>
    /// <param name="box">The cells to write.</param>
    /// <param name="cells">The new value of each cell of <paramref name="box"/>, in the box's order.</param>
    /// <param name="expected">The cells the caller read (<see cref="Read"/>) and based its edit on; same layout as
    /// <paramref name="cells"/>.</param>
    /// <param name="options">How to write (journal, flags), or null for the defaults.</param>
    /// <param name="mask">Empty: every cell is written and compared. Otherwise one flag per cell: only the cells where it is true
    /// are written and compared.</param>
    /// <remarks>The compare and the commit are one step: they run in the same call on the tick thread, where no other
    /// mod's code and no job of the game's world runs between them. The tiles must be loaded (a missing tile is
    /// <see cref="BuildRefusal.NotLoaded"/>, also with <see cref="BuildFlags.Unloaded"/>). A refusal by the compare
    /// posts <see cref="BuildEditEvent"/> with its result, as a refusal by the world does.</remarks>
    /// <exception cref="ArgumentException">The box is empty or too big, or <paramref name="cells"/>,
    /// <paramref name="expected"/> or <paramref name="mask"/> does not have one value per cell of it.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static BuildResult WriteIfUnchanged(CellBox box, ReadOnlySpan<Voxel> cells, ReadOnlySpan<Voxel> expected, BuildOptions? options = null,
        ReadOnlySpan<bool> mask = default)
    {
        CheckBox(box);
        if (cells.Length != box.Count) throw new ArgumentException($"{cells.Length} cells for a box of {box.Count}", nameof(cells));
        if (expected.Length != box.Count) throw new ArgumentException($"{expected.Length} expected cells for a box of {box.Count}", nameof(expected));
        if (!mask.IsEmpty && mask.Length != box.Count) throw new ArgumentException("mask size", nameof(mask));
        Ensure("Build.WriteIfUnchanged");
        var o = options ?? BuildOptions.Default;
        if (!Editing(BuildEditKind.Write, box, o)) return Canceled(box);
        var entry = o.Journal ? Journal.Begin(BuildEditKind.Write, o) : null;
        BuildResult r;
        try { r = WriteCore(box, cells, mask, o, entry, expected); }
        catch (BuildException e) when (e.Code == BuildNative.Internal) { Faulted(BuildEditKind.Write, box, o); throw; }
        Finish(BuildEditKind.Write, box, o, r, entry);
        return r;
    }

    // ---- shapes ----

    /// <summary>Removes terrain and blocks inside the shape (a smooth one-cell edge).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Dig(BuildShape shape, BuildOptions? options = null) =>
        RunShape(ShapeOp.Dig, shape, 0, 0, double.NaN, 0, 0, options);

    /// <summary>Fills the shape with <paramref name="material"/> (a voxel material id, e.g. from <see cref="MaterialOf"/>).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Add(BuildShape shape, byte material, BuildOptions? options = null) =>
        RunShape(ShapeOp.Add, shape, material, 0, double.NaN, 0, 0, options);

    /// <summary>Levels the shape's footprint to <paramref name="levelY"/> metres: solid below (each column's own
    /// material, or <paramref name="material"/>), air above, within the shape's height.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Flatten(BuildShape shape, double levelY, byte material = 0, BuildOptions? options = null) =>
        RunShape(ShapeOp.Flatten, shape, material, 0, levelY, 0, 0, options);

    /// <summary>Blurs the surface inside the shape (<paramref name="strength"/> 0..1 per pass, 1..8 passes).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Smooth(BuildShape shape, float strength = 0.5f, int passes = 2, BuildOptions? options = null) =>
        RunShape(ShapeOp.Smooth, shape, 0, 0, double.NaN, strength, passes, options);

    /// <summary>Gives every non-air cell inside <paramref name="material"/>, keeping its fill.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Paint(BuildShape shape, byte material, BuildOptions? options = null) =>
        RunShape(ShapeOp.Paint, shape, material, 0, double.NaN, 0, 0, options);

    /// <summary>Cells of material <paramref name="from"/> inside become <paramref name="to"/>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static Task<BuildResult> Replace(BuildShape shape, byte from, byte to, BuildOptions? options = null) =>
        RunShape(ShapeOp.Replace, shape, to, from, double.NaN, 0, 0, options);

    private static unsafe BuildNative.Shape MakeShape(ShapeOp op, BuildShape s, byte material, byte from, double level, float strength, int passes,
        BuildOptions o)
    {
        return new BuildNative.Shape
        {
            Size = (uint)sizeof(BuildNative.Shape),
            Flags = (uint)o.Flags,
            Op = (uint)op,
            Kind = (uint)s.Kind,
            Center = new BuildNative.Vec3(s.Center),
            Half = new BuildNative.Vec3(s.Half.X, s.Half.Y, s.Half.Z),
            LevelY = level,
            Strength = strength,
            Passes = (uint)Math.Clamp(passes, 0, 8),
            Material = material,
            FromMaterial = from,
            Actor = o.Actor.Value,
        };
    }

    /// <summary>The cells a shape edit touches.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe CellBox ShapeBox(ShapeOp op, BuildShape shape, double levelY = double.NaN)
    {
        var t = Require("Build.ShapeBox");
        var sh = MakeShape(op, shape, 1, 1, levelY, 0, 1, BuildOptions.Default);
        int* o = stackalloc int[3];
        uint* d = stackalloc uint[3];
        Check(t->ShapeBox(&sh, o, d), "shape");
        return new CellBox(o[0], o[1], o[2], (int)d[0], (int)d[1], (int)d[2]);
    }

    private static async Task<BuildResult> RunShape(ShapeOp op, BuildShape shape, byte material, byte from, double level, float strength,
        int passes, BuildOptions? options)
    {
        Ensure("Build." + op);
        var o = options ?? BuildOptions.Default;
        var box = ShapeBox(op, shape, level);
        if (!await Load(box, o.LoadTimeout)) return NotLoaded(box);
        return ShapeCore(op, shape, material, from, level, strength, passes, o, box);
    }

    private static unsafe BuildResult ShapeCore(ShapeOp op, BuildShape shape, byte material, byte from, double level, float strength,
        int passes, BuildOptions o, CellBox box)
    {
        var t = Require("Build." + op);
        var kind = (BuildEditKind)((int)BuildEditKind.Dig + ((int)op - 1));
        if (!Editing(kind, box, o)) return Canceled(box);
        var entry = o.Journal ? Journal.Begin(kind, o) : null;
        Voxel[]? before = entry is null ? null : Read(box);
        var sh = MakeShape(op, shape, material, from, level, strength, passes, o);
        var originBytes = System.Text.Encoding.UTF8.GetBytes(Caller);
        BuildNative.Result r;
        r.Size = (uint)sizeof(BuildNative.Result);
        int rc;
        fixed (byte* ob = originBytes)
        {
            sh.OriginMod = new NativeStr { Ptr = ob, Len = (nuint)originBytes.Length };
            rc = BuildNative.By(t, out var owner) is var by && by != null ? by->RunShapeBy(owner, &sh, &r) : t->RunShape(&sh, &r);
        }
        // Only these operations can open cells (Replace turns unpainted building blocks to air in shapes.cpp); one that
        // faulted may have opened some before it did (RecentCuts.cs). A dry run opens nothing.
        var opens = (o.Flags & BuildFlags.DryRun) == 0 && op is ShapeOp.Dig or ShapeOp.Flatten or ShapeOp.Smooth or ShapeOp.Replace;
        if (rc == BuildNative.Internal && opens) RecentCuts.Note(box);
        // A shape that faulted partway, in a transaction: what it did write joins the group, as a faulted write's does, so
        // that a Rollback (or an undo) takes it back (since 1.0).
        if (rc == BuildNative.Internal && entry is not null && before is not null && o.Transaction is { } transaction)
        {
            try
            {
                var observed = Read(box);
                if (!before.AsSpan().SequenceEqual(observed))
                {
                    entry.AddCells(box, before, observed);
                    transaction.Append(entry);
                    Journal.Edited(entry.Owner);
                }
            }
            catch (BuildException) { /* the tiles may have gone: what the shape wrote is then not known */ }
        }
        BuildResult result;
        try { result = ToResult(rc, &r, box); }
        catch (BuildException e) when (e.Code == BuildNative.Internal) { Faulted(kind, box, o); throw; }
        if (entry is not null && before is not null && result.Changed)
        {
            var after = Read(box);
            if (opens) RecentCuts.Note(box, after, default, before);  // before the history takes the arrays over
            entry.AddCells(box, before, after);
        }
        else if (result.Changed && opens) RecentCuts.Note(box);
        Finish(kind, box, o, result, entry);
        return result;
    }

    // ---- internals shared with schematics ----

    /// <param name="box">The cells to write.</param>
    /// <param name="cells">The new value of each cell, in the box's order.</param>
    /// <param name="mask">Empty: every cell. Otherwise one flag per cell: only those that are true are written.</param>
    /// <param name="o">The options of the write.</param>
    /// <param name="entry">The undo journal entry to record the change in, or null.</param>
    /// <param name="expected">Empty: write. Otherwise <see cref="WriteIfUnchanged"/>'s guard: compared right before the
    /// commit.</param>
    internal static unsafe BuildResult WriteCore(CellBox box, ReadOnlySpan<Voxel> cells, ReadOnlySpan<bool> mask, BuildOptions o, JournalEntry? entry,
        ReadOnlySpan<Voxel> expected = default)
    {
        var t = Require("Build.Write");
        CheckBox(box);
        if (cells.Length != box.Count) throw new ArgumentException($"{cells.Length} cells for a box of {box.Count}", nameof(cells));
        if (!mask.IsEmpty && mask.Length != box.Count) throw new ArgumentException("mask size", nameof(mask));
        Voxel[]? before = null;
        if (entry is not null)
        {
            if (!TryRead(box, out before)) return NotLoaded(box);
        }
        byte[]? maskBytes = null;
        if (!mask.IsEmpty)
        {
            maskBytes = new byte[mask.Length];
            for (var i = 0; i < mask.Length; i++) maskBytes[i] = mask[i] ? (byte)1 : (byte)0;
        }
        var originBytes = System.Text.Encoding.UTF8.GetBytes(Caller);
        BuildNative.Write w = default;
        w.Size = (uint)sizeof(BuildNative.Write);
        w.Flags = (uint)o.Flags;
        w.Origin[0] = box.X; w.Origin[1] = box.Y; w.Origin[2] = box.Z;
        w.Dims[0] = (uint)box.SizeX; w.Dims[1] = (uint)box.SizeY; w.Dims[2] = (uint)box.SizeZ;
        w.Actor = o.Actor.Value;
        BuildNative.Result r;
        r.Size = (uint)sizeof(BuildNative.Result);
        // the guard: after the BuildEditingEvent handlers, and nothing that runs a mod's code between it and the commit
        var was = before;  // what was there, when this call read it
        if (!expected.IsEmpty)
        {
            var now = before;
            if (now is null && !TryRead(box, out now)) return NotLoaded(box);
            if (!Unchanged(now, expected, mask)) return Stale(box);
            was = now;
        }
        int rc;
        fixed (Voxel* c = cells)
        fixed (byte* m = maskBytes)
        fixed (byte* ob = originBytes)
        {
            w.Cells = (ushort*)c;
            w.Mask = m;
            w.OriginMod = new NativeStr { Ptr = ob, Len = (nuint)originBytes.Length };
            rc = BuildNative.By(t, out var owner) is var by && by != null ? by->WriteCellsBy(owner, &w, &r) : t->WriteCells(&w, &r);
        }
        // The cells this write opened, for a water call that follows (RecentCuts.cs); a faulted one may have opened some.
        const uint Nothing = BuildNative.RZone | BuildNative.RBase | BuildNative.RNotLoaded | BuildNative.RDryRun;
        if ((o.Flags & BuildFlags.DryRun) == 0 && (rc == BuildNative.Internal || r.CellsChanged > 0 && (r.Flags & Nothing) == 0))
            RecentCuts.Note(box, cells, mask, was);
        // A native block writer can fail after committing some blocks. New grouped/job callers must retain that
        // slice too, before ToResult throws, or a cancel would lose precisely the partially written cells.
        if (rc == BuildNative.Internal && entry is not null && before is not null && o.Transaction is { } transaction)
        {
            var after = before.ToArray();
            for (var i = 0; i < after.Length; i++)
                if (mask.IsEmpty || mask[i]) after[i] = cells[i];
            try { if (TryRead(box, out var observed)) after = observed; }
            catch (BuildException) { /* tiles may have gone: reversal compares the attempted values after loading */ }
            if (!before.AsSpan().SequenceEqual(after))
            {
                entry.AddCells(box, before, after);
                transaction.Append(entry);
                Journal.Edited(entry.Owner);
            }
        }
        var result = ToResult(rc, &r, box);
        if (entry is not null && before is not null && result.Changed) entry.AddCells(box, before, Read(box));
        return result;
    }

    private static unsafe BuildResult ToResult(int rc, BuildNative.Result* r, CellBox box)
    {
        var refusal = BuildRefusal.None;
        if ((r->Flags & BuildNative.RZone) != 0) refusal = BuildRefusal.Zone;
        else if ((r->Flags & BuildNative.RBase) != 0) refusal = BuildRefusal.Base;
        else if ((r->Flags & BuildNative.RNotLoaded) != 0) refusal = BuildRefusal.NotLoaded;
        else if ((r->Flags & BuildNative.RDryRun) != 0) refusal = BuildRefusal.DryRun;
        if (refusal == BuildRefusal.None && rc != BuildNative.Ok) Check(rc, "edit");
        return new BuildResult(refusal is BuildRefusal.None or BuildRefusal.DryRun ? (long)r->CellsChanged : 0, (int)r->BlocksWritten,
            (r->Flags & BuildNative.RVerified) != 0, (r->Flags & BuildNative.RKept) != 0, box, r->Milliseconds, refusal, r->Zone);
    }

    internal static BuildResult NotLoaded(CellBox box) => new(0, 0, false, false, box, 0, BuildRefusal.NotLoaded);
    internal static BuildResult Canceled(CellBox box) => new(0, 0, false, false, box, 0, BuildRefusal.Canceled);
    internal static BuildResult Stale(CellBox box) => new(0, 0, false, false, box, 0, BuildRefusal.Changed);

    /// <summary><see cref="WriteIfUnchanged"/>'s compare: the world's cells equal <paramref name="expected"/> wherever
    /// the write sets a cell (where <paramref name="mask"/> is true; every cell without a mask).</summary>
    internal static bool Unchanged(ReadOnlySpan<Voxel> world, ReadOnlySpan<Voxel> expected, ReadOnlySpan<bool> mask)
    {
        if (mask.IsEmpty) return world.SequenceEqual(expected);
        for (var i = 0; i < world.Length; i++)
            if (mask[i] && world[i] != expected[i]) return false;
        return true;
    }

    internal static bool Editing(BuildEditKind kind, CellBox box, BuildOptions o)
    {
        if (o.Transaction is { IsInert: true }) return false;  // a late call's: its edit would have no history
        o.Transaction?.Validate(o);
        if (!Events.HasSubscribers<BuildEditingEvent>()) return true;
        return !Events.Post(new BuildEditingEvent(kind, box, o.Actor, Caller, o.Label)).Canceled;
    }

    // The event of a write the engine faulted in: its call throws, and some of its cells may have been written (since 1.0).
    internal static void Faulted(BuildEditKind kind, CellBox box, BuildOptions o)
    {
        if ((o.Flags & BuildFlags.DryRun) != 0 || !Events.HasSubscribers<BuildEditEvent>()) return;
        Events.Post(new BuildEditEvent(kind, box, o.Actor, Caller, o.Label, new BuildResult(0, 0, false, false, box, 0), [], [], 0,
            historyChanged: true) { Cells = (box, false) });
    }

    internal static void Finish(BuildEditKind kind, CellBox box, BuildOptions o, BuildResult? r, JournalEntry? entry)
    {
        long id = 0;
        // Before a transaction takes the entry: it rewrites the cells recorded before with what it had first.
        var heard = Events.HasSubscribers<BuildEditEvent>();
        var changed = heard ? BuildCells.Changed(box, r, entry) : null;
        if (entry is not null && entry.HasContent)
        {
            if (o.Transaction is { } transaction) { transaction.Append(entry); Journal.Edited(entry.Owner); }
            else id = Journal.Commit(entry, o.Label ?? kind.ToString().ToLowerInvariant());
        }
        else if (r?.Changed == true || (r is null && kind is BuildEditKind.PlaceProp or BuildEditKind.RemoveProp))
            Journal.Edited(Journal.OwnerOf(o));
        if (heard)
            Events.Post(new BuildEditEvent(kind, box, o.Actor, Caller, o.Label, r, entry?.Placed ?? [], entry?.RemovedIds ?? [], id)
            { Cells = changed });
    }

    internal static void CheckBox(CellBox box)
    {
        if (box.IsEmpty || box.SizeX > 4096 || box.SizeY > 4096 || box.SizeZ > 4096 || box.Count > (1 << 22))
            throw new ArgumentException($"cell box {box} is empty or too big (at most 4096 per axis, 4194304 cells)", nameof(box));
    }

    // the guard needs both: Game.IsHost is false on a dedicated server, Mods.Side is Client in a hosting player's game
    internal static string NotOnServerWorld(string api) =>
        $"{api} requires a local server world (dedicated server or hosted world); it cannot run on a joined client or in the main menu. Code that runs there too starts with: if (Mods.Side != ModSide.Server && !Game.IsHost) return;";

    internal static void Check(int rc, string what)
    {
        switch (rc)
        {
            case BuildNative.Ok: return;
            case BuildNative.InvalidArgument: throw new ArgumentException($"kiln.build {what}: invalid argument");
            case BuildNative.NotFound: throw new BuildException($"kiln.build {what}: not found", rc);
            case BuildNative.Unavailable: throw new BuildException($"kiln.build {what}: unavailable (world not running, or a tile not loaded)", rc);
            case BuildNative.WrongThread: throw new InvalidOperationException(ServerWorldLinks.MustWait ? NotOnServerWorld($"kiln.build {what}") : $"kiln.build {what} must run on the tick thread");
            case BuildNative.Revoked: throw new BuildException($"kiln.build {what}: refused (zone or base)", rc);
            default: throw new BuildException($"kiln.build {what} failed ({rc}); see kiln.log", rc);
        }
    }

    // ---- props ----

    /// <summary>Places a prop the way the game's building helper does (CurrentTransform, DisableRandomLootOnDestroy,
    /// UsedItem). <paramref name="template"/>: a template name ("Prop_Storage_24_T1_Box"), GUID text, or the debug
    /// name of the item that places it. <paramref name="itemId"/>: what dismantling gives back (0 = the item that
    /// places the template, when known; <see cref="uint.MaxValue"/> = none).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static EntityId PlaceProp(string template, WorldPosition position, Quaternion? rotation = null, uint itemId = 0,
        BuildOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        return Guid.TryParse(template, out var g)
            ? PlaceProp(g, position, rotation, itemId, options)
            : PlacePropCore(Guid.Empty, template, position, rotation ?? Quaternion.Identity, itemId, options ?? BuildOptions.Default, null);
    }

    /// <summary>Places a prop by the GUID of its template; see
    /// <see cref="PlaceProp(string, WorldPosition, Quaternion?, uint, BuildOptions?)"/>. Returns <see cref="EntityId.None"/>
    /// when a zone, a base, a flame altar without <see cref="BuildFlags.AllowAltars"/> or a <see cref="BuildEditingEvent"/>
    /// handler refused it.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static EntityId PlaceProp(Guid template, WorldPosition position, Quaternion? rotation = null, uint itemId = 0,
        BuildOptions? options = null) =>
        PlacePropCore(template, null, position, rotation ?? Quaternion.Identity, itemId, options ?? BuildOptions.Default, null);

    /// <summary>Whether props can be placed at a scale (<see cref="BuildOptions.Scale"/>; capability <c>build.prop_scale</c>):
    /// kiln.build checked its view of the game's transform and of ScaleComponent against this build's own type table.
    /// Since 0.2.0-dev.32.17.</summary>
    [AnyThread]
    [CapabilityGuard("build.prop_scale")]
    public static bool PropScaleAvailable { get { Rows.Ensure(); return Available && Capabilities.Is(Caps.PropScale); } }

    // A scaled placement's scale is kept beside the save for the calling mod (the game's save keeps none) and set again
    // after a restart, as World.SetTransformScale's is (Kiln.World's TransformScaleKeeper); with no mod context (Kiln's
    // own tools) it is for this session only, as there. The template's own scale was not observed: keep it unknown,
    // so an explicit scale of 1 is kept too (a template's own may differ). Tests replace it.
    internal static Func<EntityId, float, string?, bool> KeepScale =
        static (e, s, mod) => TransformScaleKeeper.Record(e, before: null, Scale3.Uniform(s), mod);

    internal static unsafe EntityId PlacePropCore(Guid template, string? name, WorldPosition position, Quaternion rotation, uint itemId,
        BuildOptions o, JournalEntry? into)
    {
        var t = Require("Build.PlaceProp");
        if (!Enum.IsDefined(o.Loot))
            throw new ArgumentOutOfRangeException(nameof(o), o.Loot, "BuildOptions.Loot is not a PropLoot value");
        if (o.LootNode != 0 && o.Loot != PropLoot.Fresh)
            throw new ArgumentException("BuildOptions.LootNode goes with PropLoot.Fresh only", nameof(o));
        var scale = o.Scale;
        if (scale is { } v)
        {
            if (!float.IsFinite(v) || !(v > 0f))
                throw new ArgumentOutOfRangeException(nameof(o), v, "BuildOptions.Scale must be finite and above 0 (null: the template's own scale)");
            if (!PropScaleAvailable)
                throw ServiceCaps.Unavailable(Caps.PropScale, "props cannot be placed at a scale on this game build");
        }
        var box = new CellBox(CellOf(position).X, CellOf(position).Y, CellOf(position).Z, 1, 1, 1);
        var own = into is null;
        if (own && !Editing(BuildEditKind.PlaceProp, box, o)) return EntityId.None;
        var entry = own && o.Journal ? Journal.Begin(BuildEditKind.PlaceProp, o) : into;
        var (rc, id) = SubmitProp(t, template, name, position, rotation, itemId, o);
        if (rc == BuildNative.Revoked) return EntityId.None;  // zone / base / altar: refused
        if (rc == BuildNative.Unavailable && o.Loot != PropLoot.Template)
            throw new BuildException($"kiln.build place prop {name ?? template.ToString()}: unavailable (this game build takes no "
                + "BuildOptions.Loot, or the world is not running); see kiln.log", rc);
        Check(rc, $"place prop {name ?? template.ToString()}");
        var e = new EntityId(id);
        // A reversal's inverse records the id at once (since 1.0; the reversal reserved the room), so an exception from here
        // on (out of memory included) never loses the prop or puts it back twice.
        var recorded = into is { Literal: true } && !e.IsNone;
        if (recorded) into!.Placed.Add(e);
        if (scale is { } kept && (o.Flags & BuildFlags.DryRun) == 0 && !e.IsNone)
        {
            TransformScaleKeeper.Touched(e);
            try { KeepScale(e, kept, ModContext.CurrentMod?.Info.Id); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.build: the scale {kept} of prop {e} is not kept for the next start: {ex.Message}");
            }
        }
        if (own)
        {
            entry?.AddPlaced(e, position);
            Finish(BuildEditKind.PlaceProp, box, o, null, entry);
        }
        else if (recorded)
        {
            into!.NotePlaced(e, position);
        }
        else if (!e.IsNone)
        {
            into!.AddPlaced(e, position);
        }
        return e;
    }

    // Shared with the site's native dry run, which must distinguish success with id 0 from a refusal.
    private static unsafe (int Code, uint Id) SubmitProp(BuildNative.Table* t, Guid template, string? name,
        WorldPosition position, Quaternion rotation, uint itemId, BuildOptions o)
    {
        var p = new BuildNative.Prop
        {
            Size = (uint)sizeof(BuildNative.Prop),
            Flags = (uint)o.Flags,
            Position = new BuildNative.Vec3(position),
            ItemId = itemId,
            Actor = o.Actor.Value,
            Scale = o.Scale ?? 0f,  // 0: the template's own scale, untouched
            Loot = (uint)o.Loot,
            LootNode = o.LootNode,
        };
        p.Rotation[0] = rotation.X; p.Rotation[1] = rotation.Y; p.Rotation[2] = rotation.Z; p.Rotation[3] = rotation.W;
        if (template != Guid.Empty) BuildNative.WriteGuid(template, &p.Template);
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name ?? "");
        var originBytes = System.Text.Encoding.UTF8.GetBytes(Caller);
        uint id = 0;
        int rc;
        fixed (byte* n = nameBytes)
        fixed (byte* ob = originBytes)
        {
            p.TemplateName = new NativeStr { Ptr = n, Len = (nuint)nameBytes.Length };
            p.OriginMod = new NativeStr { Ptr = ob, Len = (nuint)originBytes.Length };
            rc = BuildNative.By(t, out var owner) is var by && by != null ? by->PropPlaceBy(owner, &p, &id) : t->PropPlace(&p, &id);
        }
        return (rc, id);
    }

    /// <summary>Removes a prop (any static entity; never creatures, villagers or players). False when it does not
    /// exist, a <see cref="BuildEditingEvent"/> handler canceled it, or (since 0.2.0-dev.32.18)
    /// <see cref="BuildOptions.KeepFilledContainers"/> left it because it holds items, or (since 1.0, before it ignored the
    /// flag) <see cref="BuildFlags.RespectZones"/> is set and a zone denies the actor breaking there;
    /// <see cref="TryRemoveProp"/> says which.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static bool RemoveProp(EntityId entity, BuildOptions? options = null)
    {
        Ensure("Build.RemoveProp");
        return RemovePropChecked(entity, options ?? BuildOptions.Default).Ok;  // PropRemoval.cs
    }

    internal static unsafe bool RemovePropCore(PlacedProp info, JournalEntry? into)
    {
        var t = Require("Build.RemoveProp");
        // A journaled removal records what goes with the prop (a loot chest's policy, the items it holds; since
        // 0.2.0-dev.32.18), read before the game destroys it, so undo puts them back on the prop it recreates.
        var states = into is null ? null : JournalStates.Removing(info.Entity);
        var items = into is null ? null : JournalItems.Snapshot(info);
        var loot = into is null ? default : LootToKeep(info.Entity);  // since 1.0: so that no chest comes back full
        // A reversal's inverse records it before the removal (since 1.0), so an exception after the game destroyed the prop
        // (out of memory included) never loses it; taken back when the prop is still there.
        var first = into is { Literal: true };
        var mark = first ? into!.States.Count : 0;
        if (first) into!.AddRemoved(info, states, items, loot);
        var rc = BuildNative.By(t, out var owner) is var by && by != null ? by->PropRemoveBy(owner, info.Entity.Value) : t->PropRemove(info.Entity.Value);
        if (first && rc != BuildNative.Ok && (rc == BuildNative.NotFound || Prop(info.Entity) is not null)) into!.DropRemoved(info, mark);
        if (rc == BuildNative.NotFound) return false;
        // A removal that answers an error can still have destroyed the prop: recorded then too (since 1.0).
        if (!first && into is not null && rc != BuildNative.Ok && Prop(info.Entity) is null) into.AddRemoved(info, states, items, loot);
        Check(rc, "remove prop");
        if (!first) into?.AddRemoved(info, states, items, loot);
        return true;
    }

    /// <summary>The prop's template, transform and UsedItem; null when it does not exist.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe PlacedProp? Prop(EntityId entity)
    {
        var t = Require("Build.Prop");
        BuildNative.PropInfo p;
        p.Size = (uint)sizeof(BuildNative.PropInfo);
        return t->PropInfoOf(entity.Value, &p) == BuildNative.Ok ? ToProp(&p) : null;
    }

    /// <summary>Props whose position lies in the box between <paramref name="min"/> and <paramref name="max"/>,
    /// nearest to its centre first. Child entities (lights, offers) come with their parent and are not listed.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe IReadOnlyList<PlacedProp> Props(WorldPosition min, WorldPosition max, PropFilter filter = PropFilter.Placed)
    {
        var t = Require("Build.Props");
        var lo = new BuildNative.Vec3(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z));
        var hi = new BuildNative.Vec3(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z));
        var cap = 256;
        while (true)
        {
            var buf = new BuildNative.PropInfo[cap];
            for (var i = 0; i < cap; i++) buf[i].Size = (uint)sizeof(BuildNative.PropInfo);
            nuint count = 0;
            int rc;
            fixed (BuildNative.PropInfo* b = buf) rc = t->PropsInBox(lo, hi, (uint)filter, b, (nuint)cap, &count);
            if (rc == BuildNative.BufferTooSmall || (int)count > cap)
            {
                cap = (int)count + 16;
                continue;
            }
            Check(rc, "props");
            var list = new List<PlacedProp>((int)count);
            fixed (BuildNative.PropInfo* b = buf)
                for (var i = 0; i < (int)count; i++) list.Add(ToProp(b + i));
            return list;
        }
    }

    /// <summary>Props inside a cell box (positions within its world-space bounds).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static IReadOnlyList<PlacedProp> Props(CellBox box, PropFilter filter = PropFilter.Placed) =>
        Props(CornerOf(box.Min), CornerOf(box.End), filter);

    internal static unsafe PlacedProp ToProp(BuildNative.PropInfo* p) => new(new EntityId(p->Entity), BuildNative.ReadGuid(&p->Template),
        BuildNative.Utf8Z(p->Name, 128), p->Position.ToPosition(), new Quaternion(p->Rotation[0], p->Rotation[1], p->Rotation[2], p->Rotation[3]),
        new Vector3(p->Scale[0], p->Scale[1], p->Scale[2]), p->ItemId, (TemplateKind)p->Kind, (PropFlags)p->Flags);

    // ---- bases, items, regions ----

    /// <summary>Player bases (the game's base build zones, rebuilt every step). Requires a local server world
    /// (dedicated server or hosted world; throws <see cref="InvalidOperationException"/> on a joined client or in the
    /// main menu). Code of a mod that players have too starts with
    /// <c>if (Mods.Side != ModSide.Server &amp;&amp; !Game.IsHost) return;</c>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe IReadOnlyList<PlayerBase> Bases
    {
        get
        {
            var t = Require("Build.Bases");
            if (ServerWorldLinks.MustWait) throw new InvalidOperationException(NotOnServerWorld("Build.Bases"));
            var buf = new BuildNative.Base[64];
            for (var i = 0; i < buf.Length; i++) buf[i].Size = (uint)sizeof(BuildNative.Base);
            nuint n = 0;
            int rc;
            fixed (BuildNative.Base* b = buf) rc = t->Bases(b, (nuint)buf.Length, &n);
            if (rc == BuildNative.Unavailable) return [];
            if (rc != BuildNative.BufferTooSmall) Check(rc, "bases");
            var list = new List<PlayerBase>();
            for (var i = 0; i < Math.Min((int)n, buf.Length); i++)
                list.Add(new PlayerBase(new EntityId(buf[i].Altar), buf[i].Center.ToPosition(),
                    new Vector3((float)buf[i].Half.X, (float)buf[i].Half.Y, (float)buf[i].Half.Z), buf[i].Abandoned != 0));
            return list;
        }
    }

    /// <summary>The voxel material a building-material item places ("Stone Block" ...), 0 when none.</summary>
    public static unsafe byte MaterialOf(uint itemId) => T == null ? (byte)0 : (byte)T->ItemMaterial(itemId);

    /// <summary>The template a prop item places, or null.</summary>
    public static unsafe Guid? TemplateOf(uint itemId)
    {
        var t = T;
        if (t == null) return null;
        BuildNative.GuidBytes g;
        return t->ItemTemplate(itemId, &g) == BuildNative.Ok ? BuildNative.ReadGuid(&g) : null;
    }

    /// <summary>Adds a box to Kiln's save regions: the game then saves every terrain change there, players' digging
    /// included (as inside a base). Kiln's own edits are kept by default.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe void Keep(CellBox box)
    {
        var t = Require("Build.Keep");
        CheckBox(box);
        int* o = stackalloc int[3] { box.X, box.Y, box.Z };
        uint* d = stackalloc uint[3] { (uint)box.SizeX, (uint)box.SizeY, (uint)box.SizeZ };
        Check(t->Keep(o, d), "keep");
    }

    /// <summary>Forgets the save regions inside a box: their terrain reverts at the next restart unless a base covers
    /// it. Returns the 16 m chunks released.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe long Release(CellBox box)
    {
        var t = Require("Build.Release");
        CheckBox(box);
        int* o = stackalloc int[3] { box.X, box.Y, box.Z };
        uint* d = stackalloc uint[3] { (uint)box.SizeX, (uint)box.SizeY, (uint)box.SizeZ };
        ulong n = 0;
        Check(t->Release(o, d, &n), "release");
        return (long)n;
    }

    /// <summary><see cref="Release(CellBox)"/> that can ask protected zones first: with
    /// <see cref="BuildFlags.RespectZones"/> set, a zone that denies <see cref="BuildOptions.Actor"/> terraforming anywhere
    /// in the 16 m chunks the box touches (or zones that cannot be checked) refuses the whole release, and the answer says
    /// which. A release forgets those chunks whole, so terrain beside the box reverts too.
    /// <see cref="BuildFlags.DryRun"/> asks and releases nothing. The other options are not used. Since 1.0.</summary>
    /// <remarks>A late call (the calling mod has unloaded) releases nothing and answers
    /// <see cref="BuildRefusal.Canceled"/>.</remarks>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuildReleaseResult ReleaseWith(CellBox box, BuildOptions options)
    {
        var late = new BuildReleaseResult(box, 0, BuildRefusal.Canceled, 0) { Why = "the calling mod has unloaded" };
        if (!ModContext.TryCallerOrRetired("Build.ReleaseWith", Assembly.GetCallingAssembly(), out var mod)) return late;
        Ensure("Build.ReleaseWith");
        CheckBox(box);
        ArgumentNullException.ThrowIfNull(options);
        if (ModContext.LateCall("Build.ReleaseWith", mod)) return late;  // the retired instance
        if ((options.Flags & BuildFlags.RespectZones) != 0
            && WholeChunks(box) is var chunks
            && ZoneRefusing(options.Actor, CornerOf(chunks.Min), CornerOf(chunks.End), GameplayActions.Terraform) is var zone and not 0)
            return new(box, 0, BuildRefusal.Zone, zone);
        return (options.Flags & BuildFlags.DryRun) != 0 ? new(box, 0, BuildRefusal.DryRun, 0) : new(box, Release(box), BuildRefusal.None, 0);
    }

    // The save chunks a box touches: what a release forgets (regions.cpp, kChunk: 32 cells an edge).
    private static CellBox WholeChunks(CellBox box)
    {
        const int edge = 32;
        static int Down(int v) => (int)Math.Floor(v / (double)edge) * edge;
        static int Up(int v) => (int)Math.Ceiling(v / (double)edge) * edge;
        int x = Down(box.X), y = Down(box.Y), z = Down(box.Z);
        return new(x, y, z, Up(box.X + box.SizeX) - x, Up(box.Y + box.SizeY) - y, Up(box.Z + box.SizeZ) - z);
    }
}
