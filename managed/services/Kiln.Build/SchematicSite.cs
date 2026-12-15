// SPDX-License-Identifier: MIT
// An opt-in site descriptor, independent of .kschem v1 and PasteOptions.
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>Source masks use the unrotated schematic's x-fastest order. Omitted masks include all matter,
/// clear no air and grow no supports. The planner retains no reference to a mask.</summary>
public sealed record SchematicSiteOptions
{
    /// <summary>Include these source cells. False also excludes the cell from clearance and floor selection.</summary>
    public bool[]? Included { get; init; }
    /// <summary>Clear exactly these included air cells.</summary>
    public bool[]? Clearance { get; init; }
    /// <summary>Look down from these included, solid bottom-layer cells.</summary>
    public bool[]? Supports { get; init; }
    /// <summary>Maximum new cells per column. One more cell must prove its footing.</summary>
    public int MaxDepth { get; init; }
    /// <summary>Raw nonzero material for new columns. Buildings use zero paint, terrain full fill.</summary>
    public byte SupportMaterial { get; init; }
    /// <summary>Quarter turns about +Y, 0 through 3.</summary>
    public int Rotation { get; init; }
    /// <summary>Added in world cells after rotation.</summary>
    public CellPos Offset { get; init; }
    /// <summary>Include furniture. Requires one measured box per prop.</summary>
    public bool Props { get; init; } = true;
    /// <summary>Conservative boxes in metres relative to the source low corner, already including each
    /// prop's original orientation and scale. Include its origin. Supply from trusted server data.</summary>
    public IReadOnlyList<WorldAabb>? PropBounds { get; init; }
    /// <summary>Maximum changed voxels, including clearances and supports.</summary>
    public int MaxWrites { get; init; } = int.MaxValue;
    /// <summary>Maximum placed props.</summary>
    public int MaxProps { get; init; } = int.MaxValue;
    /// <summary>Allow changes to existing building cells at structure and clearance positions only.</summary>
    public bool ReplaceBuildings { get; init; }
    /// <summary>Allow a base only with a current authorization decision from the server mod.</summary>
    public bool InBases { get; init; }
    /// <summary>The player for protection checks and undo. None uses unowned zone checks.</summary>
    public EntityId Actor { get; init; }
    /// <summary>Stable, versioned name for the mod's rules. Required with Authorize.</summary>
    public string PolicyId { get; init; } = "";
    /// <summary>Additional server-only check of grants, prices, protected cells and other rules.
    /// Return null to allow or a refusal to display. Called again after editing handlers, before fresh reads.</summary>
    public Func<SchematicSitePlan, string?>? Authorize { get; init; }
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => $"Schematic site (drop {MaxDepth})";
}

/// <summary>How a site treats a destination cell.</summary>
public enum SiteCellKind
{
    /// <summary>Leave this source air alone.</summary>
    UntouchedAir,
    /// <summary>Outside the inclusion mask.</summary>
    Excluded,
    /// <summary>Must be clear, even if already clear.</summary>
    Clearance,
    /// <summary>Included matter.</summary>
    Structure,
    /// <summary>A new cell below the box.</summary>
    Support,
}

/// <summary>UI labels for site decisions.</summary>
public static class SiteCellKinds
{
    /// <summary>Never-null label, including unrecognized values.</summary>
    [AnyThread]
    public static string DisplayName(SiteCellKind kind) => kind switch
    {
        SiteCellKind.UntouchedAir => "Untouched air",
        SiteCellKind.Excluded => "Excluded",
        SiteCellKind.Clearance => "Clearance",
        SiteCellKind.Structure => "Structure",
        SiteCellKind.Support => "Support",
        _ => $"Site cell {(int)kind}",
    };
}

/// <summary>One decision in world cells. Before and After are absent for ignored cells.</summary>
/// <param name="Cell">Destination on the world grid.</param>
/// <param name="Kind">How the site treats this cell.</param>
/// <param name="Before">Observed raw value, null if ignored or unavailable.</param>
/// <param name="After">Intended value, null if ignored.</param>
public readonly record struct SiteCell(CellPos Cell, SiteCellKind Kind, Voxel? Before, Voxel? After)
{
    /// <summary>Whether the site proposes a change.</summary>
    public bool Changes => Before.HasValue && After.HasValue && Before != After;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => $"{SiteCellKinds.DisplayName(Kind)} at {Cell}";
}

/// <summary>A floor point and the first bearing cell or obstruction below. Depth counts the gap.
/// Ground is null on a failed probe. No writes are proposed for a failed column.</summary>
/// <param name="Floor">Selected floor in destination cells.</param>
/// <param name="End">Bearing cell or failed probe.</param>
/// <param name="Depth">Number of air cells between Floor and End.</param>
/// <param name="Ground">Raw bearing value, null on failure.</param>
public sealed record SiteColumn(CellPos Floor, CellPos End, int Depth, Voxel? Ground)
{
    /// <summary>Whether the column found suitable support.</summary>
    public bool Supported => Ground.HasValue;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => Supported ? $"Drop {Depth} at {Floor}" : $"Unsupported at {Floor}";
}

/// <summary>The exact template, item, pose and enclosing world box of a proposed placement, in source order.</summary>
/// <param name="Template">Template GUID.</param>
/// <param name="ItemId">Dismantling item, as in SchematicProp.</param>
/// <param name="Position">Transformed origin in world metres.</param>
/// <param name="Rotation">Final unit quaternion.</param>
/// <param name="Bounds">Transformed conservative box in world metres.</param>
public sealed record SiteProp(Guid Template, uint ItemId, WorldPosition Position, Quaternion Rotation, WorldAabb Bounds)
{
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => $"Prop {Template} at {Position}";
}

/// <summary>A stable category, explanation, and (where known) location or obstructing prop.</summary>
/// <param name="Code">Machine-readable refusal category.</param>
/// <param name="Reason">Human-readable explanation.</param>
/// <param name="Cell">Relevant destination cell, when known.</param>
/// <param name="Prop">Obstructing entity or none.</param>
public sealed record SiteConflict(string Code, string Reason, CellPos? Cell = null, EntityId Prop = default)
{
    /// <summary>Never-null explanation for a UI.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Reason) ? "Site conflict" : Reason;
}

/// <summary>One site attempt. Applied lists observed changes. Props corresponds to the successful prefix
/// of the plan's props. Unverified lists attempts whose readback was lost, excluded from Applied.</summary>
/// <param name="Applied">Read-back changes in plan order, including any unexpected values.</param>
/// <param name="Props">Placed entities in order.</param>
/// <param name="JournalId">Single undo handle, zero when nothing was recorded.</param>
/// <param name="Conflict">Why the operation stopped, null on success.</param>
/// <param name="Unverified">Attempted writes without readable results.</param>
public sealed record SchematicSiteResult(IReadOnlyList<SiteCell> Applied, IReadOnlyList<EntityId> Props,
    long JournalId, SiteConflict? Conflict, IReadOnlyList<SiteCell> Unverified) : IKilnResult
{
    /// <summary>Every planned change succeeded.</summary>
    public bool Ok => Conflict is null;
    /// <summary>Why the attempt stopped.</summary>
    public string? Reason => Conflict?.DisplayName;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => Reason ?? $"{Applied?.Count ?? 0} cells and {Props?.Count ?? 0} props";
}

/// <summary>An immutable preview. Create is pure. Build.PlanSite adds server checks and binds a plan to its
/// caller, player and world session. Only the latter can be passed to Build.ApplySite.</summary>
public sealed class SchematicSitePlan : IKilnResult
{
    private readonly List<SiteCell> _cells = [];
    private readonly List<SiteCell> _writes = [];
    private readonly List<SiteColumn> _columns = [];
    private readonly List<SiteProp> _props = [];
    private readonly List<SiteConflict> _conflicts = [];
    private readonly Dictionary<byte, int> _materials = [];
    internal readonly Dictionary<CellPos, Voxel> PropCells = [];
    internal readonly VoxelGrid Grid;
    internal readonly int CellsY;
    internal readonly Func<SchematicSitePlan, string?>? Authorize;
    internal readonly bool InBases;
    internal CellBox WriteBox;
    internal bool Applying;
    internal (string Caller, ModContext? Mod, long Session, PlayerRef Player)? Binding;

    private SchematicSitePlan(SchematicSiteOptions options, VoxelGrid grid, int cellsY)
    {
        Grid = grid;
        CellsY = cellsY;
        Authorize = options.Authorize;
        InBases = options.InBases;
        Actor = options.Actor;
        Cells = _cells.AsReadOnly();
        Writes = _writes.AsReadOnly();
        Columns = _columns.AsReadOnly();
        Props = _props.AsReadOnly();
        Conflicts = _conflicts.AsReadOnly();
        Materials = new System.Collections.ObjectModel.ReadOnlyDictionary<byte, int>(_materials);
    }

    /// <summary>Hash of normalized instructions, transform, policy, grid and relevant observations.
    /// It does not confer permission.</summary>
    public string Id { get; private set; } = "";
    /// <summary>Player the server checks.</summary>
    public EntityId Actor { get; }
    /// <summary>Rotated source box.</summary>
    public CellBox Box { get; private set; }
    /// <summary>Smallest box covering changed cells and furniture. Empty for no changes.</summary>
    public CellBox Bounds { get; private set; }
    /// <summary>Complete validation region including the source box, prop bounds and support probes.</summary>
    public CellBox Footprint { get; private set; }
    /// <summary>Source decisions in source order, with each support run following its floor point.</summary>
    public IReadOnlyList<SiteCell> Cells { get; }
    /// <summary>Exact changed cells, in plan order. No no-ops.</summary>
    public IReadOnlyList<SiteCell> Writes { get; }
    /// <summary>Support endpoints, including failed probes.</summary>
    public IReadOnlyList<SiteColumn> Columns { get; }
    /// <summary>Planned placements in source order.</summary>
    public IReadOnlyList<SiteProp> Props { get; }
    /// <summary>Voxels to add per raw material, excluding no-ops and clearance.</summary>
    public IReadOnlyDictionary<byte, int> Materials { get; }
    /// <summary>Unselected included air.</summary>
    public int UntouchedAir { get; private set; }
    /// <summary>Changed structural cells.</summary>
    public int StructuralWrites { get; private set; }
    /// <summary>Actual cuts required.</summary>
    public int ClearanceWrites { get; private set; }
    /// <summary>New column cells.</summary>
    public int SupportWrites { get; private set; }
    /// <summary>Every reported refusal. A blocked plan cannot be applied.</summary>
    public IReadOnlyList<SiteConflict> Conflicts { get; }
    /// <summary>No conflicts were found in the inputs examined.</summary>
    public bool Ok => _conflicts.Count == 0;
    /// <summary>First refusal, if any.</summary>
    public string? Reason => Ok ? null : _conflicts[0].DisplayName;
    /// <summary>Never-null label for a UI.</summary>
    public string DisplayName => Reason ?? $"{Writes.Count} changes and {Props.Count} props";

    internal void Block(string code, string reason, CellPos? at = null, EntityId prop = default) =>
        _conflicts.Add(new(code, reason, at, prop));

    /// <summary>Plan against a stable snapshot. Return null for unavailable cells. Pass the grid's exclusive
    /// Y limit. This method makes no game calls and does not run the server authorization callback.</summary>
    [AnyThread]
    public static SchematicSitePlan Create(Schematic schematic, CellPos target, SchematicSiteOptions options,
        VoxelGrid grid, int cellsY, Func<CellPos, Voxel?> read)
    {
        ArgumentNullException.ThrowIfNull(schematic);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(read);
        var plan = new SchematicSitePlan(options, grid, cellsY);
        plan.Prepare(schematic, target, options, read);
        return plan;
    }

    private static bool Bearing(Voxel v) => v.IsBuilding || v.Material != 0 && v.IsSolid;
    private static bool Occupied(Voxel v) => v.IsBuilding || !v.IsAir;
    private static CellBox One(CellPos p) => new(p.X, p.Y, p.Z, 1, 1, 1);
    private static CellBox Union(CellBox a, CellBox b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        var z = Math.Min(a.Z, b.Z);
        return new(x, y, z, Math.Max(a.End.X, b.End.X) - x, Math.Max(a.End.Y, b.End.Y) - y, Math.Max(a.End.Z, b.End.Z) - z);
    }

    private static CellBox Align(CellBox box, int edge)
    {
        if (box.IsEmpty || edge <= 1) return box;
        int Down(int v) => Math.DivRem(v, edge, out var r) is var q && r < 0 ? (q - 1) * edge : q * edge;
        int Up(long v) => checked((int)((v >= 0 ? (v + edge - 1) / edge : -((-v) / edge)) * edge));
        int x0 = Down(box.X), y0 = Down(box.Y), z0 = Down(box.Z);
        return new(x0, y0, z0, Up((long)box.X + box.SizeX) - x0, Up((long)box.Y + box.SizeY) - y0, Up((long)box.Z + box.SizeZ) - z0);
    }

    private bool Extend(CellBox box)
    {
        var combined = Union(Footprint, box);
        try { Build.CheckBox(combined); }
        catch (ArgumentException e) { Block("Size", e.Message, box.Min); return false; }
        Footprint = combined;
        return true;
    }

    private void Add(SiteCell cell)
    {
        _cells.Add(cell);
        if (cell.Kind == SiteCellKind.UntouchedAir) UntouchedAir++;
        if (!cell.Changes) return;
        _writes.Add(cell);
        WriteBox = Union(WriteBox, One(cell.Cell));
        if (cell.Kind == SiteCellKind.Clearance) { ClearanceWrites++; return; }
        if (cell.Kind == SiteCellKind.Support) SupportWrites++; else StructuralWrites++;
        var material = cell.After!.Value.Material;
        _materials[material] = _materials.GetValueOrDefault(material) + 1;
    }

    private void Prepare(Schematic s, CellPos target, SchematicSiteOptions o, Func<CellPos, Voxel?> read)
    {
        bool Wrong(bool[]? mask) => mask != null && mask.Length != s.Count;
        if (Wrong(o.Included) || Wrong(o.Clearance) || Wrong(o.Supports))
        { Block("Mask", "Each mask needs one flag per source cell."); return; }
        if (o.Rotation is < 0 or > 3 || o.MaxDepth < 0 || o.MaxWrites < 0 || o.MaxProps < 0 ||
            o.Authorize != null && string.IsNullOrWhiteSpace(o.PolicyId) || o.InBases && o.Authorize == null)
        { Block("Options", "Check rotation, limits and the named server authorization policy."); return; }
        if (!double.IsFinite(Grid.CellSize) || Grid.CellSize <= 0 || Grid.CellSize != s.CellSize ||
            !new WorldAabb(Grid.Origin, Grid.Origin).Valid || Grid.CellsX <= 0 || Grid.CellsZ <= 0 || CellsY <= 0 ||
            Grid.BlockEdge < 0)
        { Block("Grid", "The schematic and destination need the same valid grid scale."); return; }
        var source = new CellBox(0, 0, 0, s.SizeX, s.SizeY, s.SizeZ);
        if (!source.Contains(s.Anchor))
        { Block("Anchor", "Anchor outside the source box."); return; }

        CellPos Turn(CellPos p) => o.Rotation switch
        {
            1 => new(p.Z, p.Y, s.SizeX - 1 - p.X),
            2 => new(s.SizeX - 1 - p.X, p.Y, s.SizeZ - 1 - p.Z),
            3 => new(s.SizeZ - 1 - p.Z, p.Y, p.X),
            _ => p,
        };
        var a = Turn(s.Anchor);
        long x0 = (long)target.X + o.Offset.X - a.X, y0 = (long)target.Y + o.Offset.Y - a.Y, z0 = (long)target.Z + o.Offset.Z - a.Z;
        var sx = o.Rotation % 2 == 0 ? s.SizeX : s.SizeZ;
        var sz = o.Rotation % 2 == 0 ? s.SizeZ : s.SizeX;
        if (x0 < 0 || y0 < 0 || z0 < 0 || x0 + sx > Grid.CellsX || y0 + s.SizeY > CellsY || z0 + sz > Grid.CellsZ)
        { Block("Outside", "The transformed schematic extends outside the grid.", target); return; }
        Box = new((int)x0, (int)y0, (int)z0, sx, s.SizeY, sz);
        if (!Extend(Box)) return;
        if (o.Props && s.Props.Count > o.MaxProps)
        { Block("Cost", $"{s.Props.Count} props exceed the limit of {o.MaxProps}."); return; }
        if (o.Props && (o.PropBounds?.Count ?? 0) != s.Props.Count)
        { Block("PropBounds", "Supply a measured box for each prop or disable props."); return; }

        // Use a binary, culture-independent digest, separate from Schematic.Hash. Include the effective
        // masks even when two options happen to produce identical writes on this particular ground.
        using var sha = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using var buffer = new BufferedStream(sink);
        using var w = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        static double Canon(double v) => v == 0 ? 0 : v;
        static float CanonF(float v) => v == 0 ? 0 : v;
        void Pos(CellPos p) { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); }
        void Point(WorldPosition p) { w.Write(Canon(p.X)); w.Write(Canon(p.Y)); w.Write(Canon(p.Z)); }
        w.Write("kiln.site/1"); Pos(target); Pos(s.Anchor); Pos(o.Offset); w.Write(o.Rotation);
        w.Write(s.SizeX); w.Write(s.SizeY); w.Write(s.SizeZ); w.Write(Canon(Grid.CellSize)); Point(Grid.Origin);
        w.Write(Grid.CellsX); w.Write(CellsY); w.Write(Grid.CellsZ);
        w.Write(o.MaxDepth); w.Write(o.SupportMaterial); w.Write(o.MaxWrites); w.Write(o.MaxProps);
        w.Write(o.ReplaceBuildings); w.Write(o.Props); w.Write(o.InBases); w.Write(o.Actor.Value);
        w.Write(o.Authorize != null); w.Write(o.PolicyId ?? "");

        for (int z = 0, i = 0; z < s.SizeZ; z++)
        for (var y = 0; y < s.SizeY; y++)
        for (var x = 0; x < s.SizeX; x++, i++)
        {
            var p = Box.Min + Turn(new(x, y, z));
            var v = s.Cells[i];
            var included = o.Included?[i] ?? true;
            var clear = o.Clearance?[i] ?? false;
            var support = o.Supports?[i] ?? false;
            w.Write(v.Raw); w.Write(included); w.Write(clear); w.Write(support);
            if (clear && (!included || Occupied(v)) ||
                support && (!included || y != 0 || !Bearing(v) || o.SupportMaterial == 0))
            { Block("Mask", $"Invalid clearance or support selection at {p}.", p); return; }
            if (!included || !clear && !Occupied(v))
            {
                Add(new(p, included ? SiteCellKind.UntouchedAir : SiteCellKind.Excluded, null, null));
                continue;
            }
            if (v.Material == 0 && !v.IsAir)
            { Block("Material", $"Matter without a material at {p}.", p); return; }
            var before = read(p);
            if (before is null) Block("Unloaded", $"Cell {p} is unavailable.", p);
            // A terrain material with zero fill is already clear. Preserve its surface metadata.
            Voxel? after = clear ? before is { } b && !Occupied(b) ? b : Voxel.Air : v;
            if (before is { IsBuilding: true } && before != after && !o.ReplaceBuildings)
                Block("Occupied", $"An existing building occupies {p}.", p);
            Add(new(p, clear ? SiteCellKind.Clearance : SiteCellKind.Structure, before, after));
            if (support && !Probe(p, o, read)) return;
        }
        Bounds = WriteBox;
        if (!WriteBox.IsEmpty && Grid.BlockEdge > 1)
        {
            try { Build.CheckBox(Align(WriteBox, Grid.BlockEdge)); }
            catch (Exception e) when (e is ArgumentException or OverflowException)
            { Block("Size", e.Message, WriteBox.Min); return; }
        }
        if (_writes.Count > o.MaxWrites) Block("Cost", $"{_writes.Count} changes exceed the limit of {o.MaxWrites}.");
        if (o.Props && s.Props.Count != 0 && !Furniture(s, o, read)) return;

        w.Write(_cells.Count);
        foreach (var c in _cells)
        {
            Pos(c.Cell); w.Write((int)c.Kind); w.Write((int?)c.Before?.Raw ?? -1); w.Write((int?)c.After?.Raw ?? -1);
        }
        w.Write(_columns.Count);
        foreach (var c in _columns) { Pos(c.End); w.Write((int?)c.Ground?.Raw ?? -1); }
        w.Write(_props.Count);
        foreach (var p in _props)
        {
            w.Write(p.Template.ToByteArray()); w.Write(p.ItemId); Point(p.Position);
            w.Write(CanonF(p.Rotation.X)); w.Write(CanonF(p.Rotation.Y)); w.Write(CanonF(p.Rotation.Z)); w.Write(CanonF(p.Rotation.W));
            Point(p.Bounds.Min); Point(p.Bounds.Max);
        }
        w.Write(PropCells.Count);
        foreach (var (p, v) in PropCells) { Pos(p); w.Write(v.Raw); }
        w.Flush(); sink.FlushFinalBlock();
        Id = Convert.ToHexStringLower(sha.Hash!);
    }

    private bool Probe(CellPos floor, SchematicSiteOptions o, Func<CellPos, Voxel?> read)
    {
        var gap = new List<Voxel>();
        for (var p = floor with { Y = floor.Y - 1 }; ; p = p with { Y = p.Y - 1 })
        {
            if (p.Y < 0) Block("Outside", $"The column under {floor} left the grid.", p);
            else if (!Extend(One(p))) return false;
            else if (read(p) is not { } v) Block("Unloaded", $"Unknown support at {p}.", p);
            else if (Bearing(v))
            {
                _columns.Add(new(floor, p, gap.Count, v));
                var material = Voxel.Of(o.SupportMaterial, o.SupportMaterial >= 128 ? (byte)0 : byte.MaxValue);
                for (var i = gap.Count - 1; i >= 0; i--)
                    Add(new(floor with { Y = floor.Y - 1 - i }, SiteCellKind.Support, gap[i], material));
                return true;
            }
            else if (Occupied(v)) Block("Uncertain", $"Obstacle at {p} is not reliable support.", p);
            else if (gap.Count >= o.MaxDepth) Block("Depth", $"No support within a drop of {o.MaxDepth} under {floor}.", p);
            else { gap.Add(v); continue; }
            _columns.Add(new(floor, p, gap.Count, null));
            return true;
        }
    }

    private bool Furniture(Schematic s, SchematicSiteOptions o, Func<CellPos, Voxel?> read)
    {
        var size = Grid.CellSize;
        var corner = new WorldPosition(Grid.Origin.X + Box.X * size, Grid.Origin.Y + Box.Y * size, Grid.Origin.Z + Box.Z * size);
        WorldPosition Translate(WorldPosition p) => new(corner.X + p.X, corner.Y + p.Y, corner.Z + p.Z);
        WorldPosition Turn(WorldPosition p) => Translate(o.Rotation switch
        {
            1 => new(p.Z, p.Y, s.SizeX * size - p.X),
            2 => new(s.SizeX * size - p.X, p.Y, s.SizeZ * size - p.Z),
            3 => new(s.SizeZ * size - p.Z, p.Y, p.X),
            _ => p,
        });
        // Match Schematic.Rotate90's quaternion convention without allocating rotated cell arrays,
        // and transform both origin and bounds in double so tight origin-on-face boxes stay consistent.
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var final = _writes.ToDictionary(c => c.Cell, c => c.After!.Value);
        for (var i = 0; i < s.Props.Count; i++)
        {
            var prop = s.Props[i];
            if (prop is null || prop.Template == Guid.Empty ||
                !float.IsFinite(prop.Offset.X) || !float.IsFinite(prop.Offset.Y) || !float.IsFinite(prop.Offset.Z) ||
                !float.IsFinite(prop.Rotation.LengthSquared()) || prop.Rotation.LengthSquared() < 1e-12f)
            { Block("PropBounds", $"Unknown template or invalid transform for prop {i}."); return false; }
            var src = o.PropBounds![i];
            var srcOrigin = new WorldPosition(prop.Offset.X, prop.Offset.Y, prop.Offset.Z);
            if (src is not { Valid: true } || src.Min.X >= src.Max.X || src.Min.Y >= src.Max.Y || src.Min.Z >= src.Max.Z)
            { Block("PropBounds", $"Missing or invalid bounds for prop {i}."); return false; }
            if (!src.Contains(srcOrigin))
            { Block("PropBounds", $"Bounds do not contain the origin of prop {i}."); return false; }
            var position = Turn(srcOrigin);
            var a = Turn(src.Min); var b = Turn(src.Max);
            var bounds = new WorldAabb(new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)),
                new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)));
            if (!bounds.Valid || bounds.Min.X >= bounds.Max.X || bounds.Min.Y >= bounds.Max.Y || bounds.Min.Z >= bounds.Max.Z ||
                !bounds.Contains(position))
            { Block("PropBounds", $"Transformed bounds are invalid or exclude the origin of prop {i}."); return false; }
            // Test the cells with positive volume in the box. A prop resting on a floor or flush against a wall
            // does not occupy the neighbouring solid cell; the origin itself must still land on the grid.
            int Low(double v, double origin) => checked((int)Math.Floor((v - origin) / size));
            int High(double v, double origin) => checked((int)Math.Ceiling((v - origin) / size) - 1);
            CellPos lo, hi, origin;
            try
            {
                origin = new(Low(position.X, Grid.Origin.X), Low(position.Y, Grid.Origin.Y), Low(position.Z, Grid.Origin.Z));
                lo = new(Low(bounds.Min.X, Grid.Origin.X), Low(bounds.Min.Y, Grid.Origin.Y), Low(bounds.Min.Z, Grid.Origin.Z));
                hi = new(High(bounds.Max.X, Grid.Origin.X), High(bounds.Max.Y, Grid.Origin.Y), High(bounds.Max.Z, Grid.Origin.Z));
            }
            catch (OverflowException) { Block("Outside", $"Prop {i} extends outside the grid."); return false; }
            if (lo.X < 0 || lo.Y < 0 || lo.Z < 0 || hi.X >= Grid.CellsX || hi.Y >= CellsY || hi.Z >= Grid.CellsZ ||
                origin.X < 0 || origin.Y < 0 || origin.Z < 0 || origin.X >= Grid.CellsX || origin.Y >= CellsY || origin.Z >= Grid.CellsZ ||
                hi.X < lo.X || hi.Y < lo.Y || hi.Z < lo.Z)
            { Block("Outside", $"Prop {i} extends outside the grid.", lo); return false; }
            var box = CellBox.FromCorners(lo, hi);
            if (!Extend(box)) return false;
            Bounds = Union(Bounds, box);
            foreach (var other in _props)
                if (bounds.Intersects(other.Bounds)) Block("Occupied", $"Prop {i} overlaps another proposed prop.", lo);
            var rotation = prop.Rotation;
            if (o.Rotation == 0) rotation = Quaternion.Normalize(rotation);
            else for (var turn = 0; turn < o.Rotation; turn++) rotation = Quaternion.Normalize(quarter * rotation);
            _props.Add(new(prop.Template, prop.ItemId, position, rotation, bounds));
            void CheckVolume(CellPos p)
            {
                if (PropCells.ContainsKey(p)) return;
                if (read(p) is not { } v) { Block("Unloaded", $"Unknown cell {p} under prop {i}.", p); return; }
                PropCells.Add(p, v);
                if (Occupied(final.GetValueOrDefault(p, v))) Block("Occupied", $"Prop {i} would occupy matter at {p}.", p);
            }
            for (var z = lo.Z; z <= hi.Z; z++)
            for (var y = lo.Y; y <= hi.Y; y++)
            for (var x = lo.X; x <= hi.X; x++)
                CheckVolume(new(x, y, z));
        }
        return true;
    }
}
