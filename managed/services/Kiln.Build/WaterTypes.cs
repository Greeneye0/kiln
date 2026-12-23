// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>How a voxel material treats simulated water. Since 0.2.0-dev.32.17.</summary>
public enum WaterBehaviour
{
    /// <summary>The resource or its reflected enum could not be read.</summary>
    Unknown,
    /// <summary>Water does not drain through this material.</summary>
    Waterproof,
    /// <summary>The material slowly absorbs water.</summary>
    SlowDrain,
    /// <summary>The material quickly absorbs water.</summary>
    FastDrain,
    /// <summary>Water boils away on this material.</summary>
    Boil,
}

/// <summary>Settings for a simulated-water edit. Since 0.2.0-dev.32.17.</summary>
public sealed record WaterOptions
{
    /// <summary>Player for protection checks and history ownership; none means the calling mod.</summary>
    public EntityId Actor { get; init; }
    /// <summary>InBases, RespectZones, DryRun, Transient or GameSave. Transient water only omits the save region;
    /// unlike voxel transients it is not restored on restart inside existing saved areas.</summary>
    public BuildFlags Flags { get; init; }
    /// <summary>Optional explicit journal group, with the same actor/caller.</summary>
    public BuildTransaction? Transaction { get; init; }
    /// <summary>Record sampled before/after columns for best-effort undo. Default true.</summary>
    public bool Journal { get; init; } = true;
    /// <summary>History label; null is treated as an empty label.</summary>
    public string Label { get; init; } = "";
    /// <summary>Maximum wait for each missing chunk or refused water read, and since 1.0 for ground that was just cut.
    /// Default 20 seconds.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Maximum columns processed before yielding to the next update (1 or more, no upper limit). Default 1.</summary>
    public int ColumnsPerStep { get; init; } = 1;
    /// <summary>Optional additional check on every touched base (including with InBases). False refuses the edit.
    /// Can call Kiln.Blocks' Bases.MayBuild for an own-bases-only policy. Null adds no check.</summary>
    public Func<PlayerBase, bool>? BasePermission { get; init; }
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => Label ?? "";
    internal BuildOptions BuildOptions => new() { Actor = Actor, Flags = Flags, Transaction = Transaction,
        Journal = Journal, Label = Label, LoadTimeout = LoadTimeout };
}

/// <summary>Outcome of a water edit; counts include successful work before a partial refusal.
/// Since 0.2.0-dev.32.17.</summary>
/// <param name="Ok">Every requested column or game call succeeded.</param>
/// <param name="Reason">Plain refusal reason; empty on success, never null.</param>
/// <param name="CellsAdded">Full-cell volume added.</param>
/// <param name="CellsRemoved">Full-cell volume removed.</param>
/// <param name="Columns">Columns processed.</param>
/// <param name="ColumnsRefused">Columns refused or left incomplete by a refusal; can include an attempted column counted in Columns.</param>
/// <param name="JournalId">Committed edit id; zero for an uncommitted group or unjournaled edit.</param>
public sealed record WaterResult(bool Ok, string Reason, double CellsAdded, double CellsRemoved, int Columns,
    int ColumnsRefused, long JournalId) : IKilnResult
{
    /// <summary>Never-null outcome name.</summary>
    public string DisplayName => Ok ? "Water edited" : "Water edit incomplete";
}

/// <summary>A sampled water column; array entries cover consecutive cells from Box.Y, quantized to 1/256 cell.
/// Sampling is approximately 2 cm precision, not an exact layer decoder. Since 0.2.0-dev.32.17.</summary>
/// <param name="Ok">Every cell was sampled.</param>
/// <param name="Reason">Plain refusal reason; empty on success, never null.</param>
/// <param name="Box">One XZ column and its half-open height range.</param>
/// <param name="Units">Read-only sampled units, 0 to UnitsPerCell per cell; empty on refusal.</param>
public sealed record WaterColumn(bool Ok, string Reason, CellBox Box, IReadOnlyList<ushort> Units) : IKilnResult
{
    /// <summary>Sampled full-cell volume.</summary>
    public double Cells => Units.Sum(x => (long)x) / (double)Water.UnitsPerCell;
    /// <summary>Never-null UI name.</summary>
    public string DisplayName => $"Water at {Box.X}, {Box.Z}";
}

internal enum WaterStatus { Ok, Off, WrongThread, OutsideArea, ChunkNotLoaded, OutOfMemory, BadArguments, Fault, NotReady, Budget }
internal interface IWaterWrites
{
    bool Available { get; }
    (WaterStatus Status, int Units) Add(WorldPosition at, int units, double radius, bool sphere);
    (WaterStatus Status, int Units) Remove(WorldPosition at, int units, double radius);
    (WaterStatus Status, int Units) ClearBox(WorldPosition min, WorldPosition max);
}
internal interface IWaterWorld
{
    VoxelGrid Grid { get; }
    bool IsLoaded(CellBox box);
    Voxel[] Read(CellBox box);
    (ushort[]? Units, string Reason) Sample(CellBox box);
    string Check(CellBox box, WaterOptions options);
    void Keep(CellBox box);
    Task NextTick();
}
internal sealed record WaterPatch(CellBox Box, ushort[] Before, ushort[] After)
{
    // Signed credit is bounded to what this operation actually changed, not every flow visible in its after-sample.
    // Default is for reversal patches, whose before/after describe an actual per-cell write.
    internal readonly int[] Credits = Before.Zip(After, (b, a) => (int)a - b).ToArray();
    // Non-null only when one patch holds both additions and removals (composed grouped edits in one column): keeps each
    // cell's direction after the draw pass consumes its credits, so the pour sweep never mistakes a drawn cell for a poured one.
    internal sbyte[]? Directions { get; private set; }
    // The edit's own rules, re-applied before every undo or redo write. Composed patches keep every contributing edit's.
    internal WaterRules[] Rules { get; set; } = [];

    internal void UpdateDirections()
    {
        bool pos = false, neg = false;
        foreach (var c in Credits) { pos |= c > 0; neg |= c < 0; }
        if (!pos || !neg) { Directions = null; return; }
        var d = Directions ?? new sbyte[Credits.Length];
        for (var i = 0; i < Credits.Length; i++) d[i] = Credits[i] > 0 ? (sbyte)1 : Credits[i] < 0 ? (sbyte)-1 : (sbyte)0;
        Directions = d;
    }
}
// What a reversal re-checks: the edit's actor, its InBases/RespectZones flags and the bases its BasePermission allowed
// (null: no predicate). Never the mod's predicate itself, which would pin the mod's code after an unload.
internal sealed record WaterRules(EntityId Actor, BuildFlags Flags, IReadOnlySet<EntityId>? Allowed)
{
    internal static readonly WaterRules Default = new(EntityId.None, BuildFlags.None, null);
    // One entry per actor and flags, so grouped edits on one column do not pile up checks: a base must be allowed by
    // every contributing edit that had a predicate.
    internal static WaterRules[] Merge(WaterRules[] a, WaterRules[] b) => a.Concat(b).GroupBy(r => (r.Actor, r.Flags))
        .Select(g => g.Skip(1).Aggregate(g.First(), (x, y) => x with
        {
            Allowed = x.Allowed is null ? y.Allowed : y.Allowed is null ? x.Allowed : x.Allowed.Where(y.Allowed.Contains).ToHashSet(),
        })).ToArray();
    internal WaterOptions Options => new() { Actor = Actor, Flags = Flags, BasePermission = Allowed is null ? null : Permits(Allowed) };
    private static Func<PlayerBase, bool> Permits(IReadOnlySet<EntityId> allowed) => b => allowed.Contains(b.Altar);
}
