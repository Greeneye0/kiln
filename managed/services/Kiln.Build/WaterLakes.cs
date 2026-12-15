// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A lake currently tracked by the server. Use a fresh snapshot each tick. Its box includes dry cells
/// and can overlap another lake. Since 0.2.0-dev.33.7.</summary>
public sealed class WaterLake
{
    internal WaterLake(QueriesNative.Lake row)
    {
        Id = row.Id;
        ColumnCount = row.Columns;
        AverageSurfaceY = row.AverageY;
        KeepHeightY = row.Keep != 0 ? row.TargetY : null;
        Min = row.Min.Position;
        Max = row.Max.Position;
    }

    internal long Session { get; } = Lifecycle.ServerSession;
    internal ulong Step { get; } = ServiceTick.Step;
    /// <summary>Runtime id. The simulation can reuse ids.</summary>
    public uint Id { get; }
    /// <summary>Number of columns in the lake.</summary>
    public uint ColumnCount { get; }
    /// <summary>Average surface in world metres at the last simulation measurement.</summary>
    public double AverageSurfaceY { get; }
    /// <summary>Target in world metres, or null if the simulation is not maintaining a level.</summary>
    public double? KeepHeightY { get; }
    /// <summary>Inclusive low corner of the simulation bounds in world metres.</summary>
    public WorldPosition Min { get; }
    /// <summary>Exclusive high corner of the simulation bounds in world metres.</summary>
    public WorldPosition Max { get; }
    /// <summary>Never-null name for a UI.</summary>
    public string DisplayName => $"Lake {Id}";
}

/// <summary>All tracked lakes, or a refusal. An empty successful list is possible before chunks load.</summary>
public sealed class WaterLakeList : IKilnResult
{
    internal WaterLakeList(QueriesNative.Lake[] rows, string? reason)
    {
        Lakes = Array.AsReadOnly(Array.ConvertAll(rows, row => new WaterLake(row)));
        Reason = reason;
    }

    public bool Ok => Reason == null;
    public string? Reason { get; }
    /// <summary>The read-only snapshot of tracked lakes. Check <see cref="Ok"/> to distinguish an empty result from a refusal.</summary>
    public IReadOnlyList<WaterLake> Lakes { get; }
    /// <summary>A label with the lake count on success or an availability message on refusal.</summary>
    public string DisplayName => Ok ? $"Lakes ({Lakes.Count})" : "Lakes unavailable";
}

/// <summary>Readback of the lake target, or a refusal. The physical water settles later.</summary>
public sealed class WaterLakeChange : IKilnResult
{
    internal WaterLakeChange(string? reason, WaterLake? lake = null) => (Reason, Lake) = (reason, lake);
    public bool Ok => Lake != null;
    public string? Reason { get; }
    /// <summary>The lake as read back after the target change, or <see langword="null"/> on refusal. The water can still be settling.</summary>
    public WaterLake? Lake { get; }
    /// <summary>The updated lake’s label or a message that the change was refused.</summary>
    public string DisplayName => Lake?.DisplayName ?? "Lake edit refused";
}

public static partial class Water
{
    /// <summary>Whether this build has the runtime lake capability and both native slots. Since 0.2.0-dev.33.7.</summary>
    [AnyThread, CapabilityGuard("queries.water_lakes")]
    public static bool LakesAvailable => QueriesNative.LakesAvailable;

    /// <summary>Read the server's current lake records. Since 0.2.0-dev.33.7.</summary>
    [TickThreadOnly, RequiresCapability("queries.water_lakes")]
    public static WaterLakeList Lakes()
    {
        Services.RequireTickThread("Water.Lakes");
        if (Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle) return new([], "WorldNotReady");
        var (rows, reason) = QueriesNative.ReadLakes();
        return new(rows, reason);
    }

    /// <summary>Set a tracked lake's target surface in world metres. Use a lake read this tick. Only InBases and
    /// RespectZones apply. No journal or save region is added. Disabled keep-level dispensers stay disabled.
    /// Since 0.2.0-dev.33.7.</summary>
    [TickThreadOnly, RequiresCapability("queries.water_lakes")]
    public static WaterLakeChange SetLakeLevel(WaterLake lake, double surfaceY, BuildFlags flags = BuildFlags.None,
        EntityId actor = default) => ChangeLakeLevel(lake, surfaceY, flags, actor);

    /// <summary>Stop keeping this lake at a target and pause and unlink its keep-level dispensers.
    /// Same rules as SetLakeLevel. Since 0.2.0-dev.33.7.</summary>
    [TickThreadOnly, RequiresCapability("queries.water_lakes")]
    public static WaterLakeChange ReleaseLakeLevel(WaterLake lake, BuildFlags flags = BuildFlags.None,
        EntityId actor = default) => ChangeLakeLevel(lake, null, flags, actor);

    private static WaterLakeChange ChangeLakeLevel(WaterLake lake, double? surfaceY, BuildFlags flags, EntityId actor)
    {
        Services.RequireTickThread("Water.ChangeLakeLevel");
        ArgumentNullException.ThrowIfNull(lake);
        if ((flags & ~(BuildFlags.InBases | BuildFlags.RespectZones)) != 0)
            throw new ArgumentOutOfRangeException(nameof(flags));
        if (surfaceY is double y && !double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(surfaceY));
        bool Stopping() => Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle;
        bool Stale() => lake.Session != Lifecycle.ServerSession || lake.Step != ServiceTick.Step || ModContext.CurrentMod?.Unloading == true;
        if (Stopping()) return new("WorldNotReady");
        if (Stale()) return new("StaleLake");
        if (!LakesAvailable) return new("LakeServiceUnavailable");
        if (surfaceY <= lake.Min.Y) return new("InvalidLakeHeight");

        // Check the entire box including any rise and the current target. No voxel writes or history allocation.
        CellBox box;
        try
        {
            var grid = World.Grid;
            var lo = Cell(lake.Min);
            var top = Math.Max(lake.Max.Y, Math.Max(lake.KeepHeightY ?? lake.Max.Y, surfaceY ?? lake.Max.Y));
            int End(double n, double origin) => checked((int)Math.Ceiling((n - origin) / grid.CellSize));
            box = new(lo.X, lo.Y, lo.Z, checked(End(lake.Max.X, grid.Origin.X) - lo.X),
                checked(End(top, grid.Origin.Y) - lo.Y), checked(End(lake.Max.Z, grid.Origin.Z) - lo.Z));
        }
        catch (OverflowException) { return new("InvalidLakeHeight"); }
        catch (BuildException e) { return new(e.Message); }
        if (box.IsEmpty) return new("InvalidLakeBounds");
        var options = new WaterOptions { Flags = flags, Actor = actor, Journal = false, Label = lake.DisplayName };
        if (!Build.Editing(BuildEditKind.Water, box, options.BuildOptions)) return new("the water edit was canceled");
        var denial = World.Check(box, options);
        if (denial.Length != 0) return new(denial);
        if (Stopping()) return new("WorldNotReady");
        if (Stale()) return new("StaleLake");
        // Editing handlers can change a lake in the same tick. Never act on a box checked for an old target.
        var (current, refusal) = QueriesNative.ReadLakes();
        if (refusal != null) return new(refusal);
        QueriesNative.Lake same = default;
        var matches = 0;
        foreach (var item in current)
            if (item.Id == lake.Id && ++matches == 1) same = item;
        if (matches > 1) return new("AmbiguousLake");
        if (matches == 0 || same.Min.Position != lake.Min || same.Max.Position != lake.Max ||
            same.Columns != lake.ColumnCount || (same.Keep != 0 ? same.TargetY : (double?)null) != lake.KeepHeightY)
            return new("StaleLake");
        var (row, reason) = QueriesNative.ChangeLake(lake.Id, surfaceY);
        if (reason != null) return new(reason);
        var result = new WaterLake(row);
        if (Events.HasSubscribers<BuildEditEvent>())
            Events.Post(new BuildEditEvent(BuildEditKind.Water, box, actor, Build.Caller, options.Label, null, [], [], 0,
                historyChanged: false));
        return new(null, result);
    }
}
