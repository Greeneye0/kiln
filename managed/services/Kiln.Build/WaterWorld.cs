// SPDX-License-Identifier: MIT
namespace Kiln;

// The only host/game seam beyond the small native write adapter. Tests never need game memory or a running server.
internal sealed class BuildWaterWorld : IWaterWorld
{
    public VoxelGrid Grid => Build.Grid ?? throw new BuildException("the voxel world is not running yet", BuildNative.Unavailable);
    public bool IsLoaded(CellBox box) => Build.IsLoaded(box);
    public Voxel[] Read(CellBox box) => Build.Read(box);
    public void Keep(CellBox box) => Build.Keep(box);
    public async Task NextTick()
    {
        if (ModContext.CurrentMod is { } mod) await mod.Scheduler.NextTick();
        else await Build.NextServiceTick();
    }
    public (ushort[]? Units, string Reason) Sample(CellBox box)
    {
        var result = new ushort[box.SizeY];
        var size = Grid.CellSize;
        for (var y = 0; y < result.Length; y++)
        {
            var p = Water.Corner(new(box.X, box.Y + y, box.Z));
            // Start just above the cell's bottom, not at its centre (which would miss shallow water).
            var r = Queries.WaterDepth(new(p.X + size / 2, p.Y + size / Water.UnitsPerCell, p.Z + size / 2), size);
            if (!r.Ok) return (null, r.Reason == "OtherThread" ? "not on the server's water thread" : r.Reason ?? "water could not be sampled");
            result[y] = r.Wet ? (ushort)Math.Clamp(Math.Round((r.Depth / size + 1.0 / Water.UnitsPerCell) * Water.UnitsPerCell), 0, Water.UnitsPerCell) : (ushort)0;
        }
        return (result, "");
    }
    public string Check(CellBox box, WaterOptions options)
    {
        var g = Grid;
        if (box.X < 0 || box.Y < 0 || box.Z < 0 || (long)box.X + box.SizeX > g.CellsX || (long)box.Z + box.SizeZ > g.CellsZ)
            return "outside the voxel grid";
        IReadOnlyList<PlayerBase>? bases = null;
        if ((options.Flags & BuildFlags.InBases) == 0 || options.BasePermission is not null)
        {
            bases = ReadBases();
            if (bases is null) return "player-base mapping is unavailable; the water edit was refused";
        }
        var low = Water.Corner(box.Min); var high = Water.Corner(box.End);
        if (bases is not null)
        {
            foreach (var b in bases)
            {
                if (high.X < b.Center.X - b.Half.X || low.X > b.Center.X + b.Half.X
                    || high.Y < b.Center.Y - b.Half.Y || low.Y > b.Center.Y + b.Half.Y
                    || high.Z < b.Center.Z - b.Half.Z || low.Z > b.Center.Z + b.Half.Z) continue;
                if ((options.Flags & BuildFlags.InBases) == 0) return "inside a base (pass InBases)";
                if (options.BasePermission is { } mayEdit && !mayEdit(b)) return "the actor may not edit that base";
            }
        }
        if ((options.Flags & BuildFlags.RespectZones) != 0)
        {
            if (!Gameplay.Available) return "protection-zone checks are unavailable; the water edit was refused";
            // Match Build's box check: corners and centre, at most 9 points/axis with 4 m target spacing.
            var nx = Math.Clamp((int)Math.Ceiling((high.X - low.X) / 4), 1, 8);
            var ny = Math.Clamp((int)Math.Ceiling((high.Y - low.Y) / 4), 1, 8);
            var nz = Math.Clamp((int)Math.Ceiling((high.Z - low.Z) / 4), 1, 8);
            for (var x = 0; x <= nx; x++)
            for (var y = 0; y <= ny; y++)
            for (var z = 0; z <= nz; z++)
            {
                var p = new WorldPosition(low.X + (high.X - low.X) * x / nx,
                    low.Y + (high.Y - low.Y) * y / ny, low.Z + (high.Z - low.Z) * z / nz);
                if (Gameplay.IsDenied(options.Actor, p, GameplayActions.Build, out _)
                    || Gameplay.IsDenied(options.Actor, p, GameplayActions.Terraform, out _)) return "a protected zone";
            }
        }
        return "";
    }
    internal static unsafe IReadOnlyList<PlayerBase>? ReadBases()
    {
        // Unlike the shipped Build.Bases convenience view, do not truncate at 64 or mistake an unavailable read for no bases.
        var t = BuildNative.T;
        if (t == null || t->Bases == null) return null;
        nuint count = 0;
        var rc = t->Bases(null, 0, &count);
        if (rc != BuildNative.Ok || count > 4096) return null;
        if (count == 0) return [];
        var data = new BuildNative.Base[(int)count];
        for (var i = 0; i < data.Length; i++) data[i].Size = (uint)sizeof(BuildNative.Base);
        fixed (BuildNative.Base* p = data) rc = t->Bases(p, count, &count);
        if (rc != BuildNative.Ok || count > (nuint)data.Length) return null;
        return data.Take((int)count).Select(b => new PlayerBase(new(b.Altar), b.Center.ToPosition(),
            new((float)b.Half.X, (float)b.Half.Y, (float)b.Half.Z), b.Abandoned != 0)).ToArray();
    }
}

// The only adapter to kw-native's internal Kiln.Queries binding. No game ABI is duplicated in Kiln.Build.
internal sealed class NativeWaterWrites : IWaterWrites
{
    public bool Available => WaterWrites.Available;
    public (WaterStatus Status, int Units) Add(WorldPosition at, int units, double radius, bool sphere) => Map(WaterWrites.Add(at, units, radius, sphere));
    public (WaterStatus Status, int Units) Remove(WorldPosition at, int units, double radius) => Map(WaterWrites.Remove(at, units, radius));
    public (WaterStatus Status, int Units) ClearBox(WorldPosition min, WorldPosition max) => Map(WaterWrites.ClearBox(min, max));
    private static (WaterStatus Status, int Units) Map((WaterWriteStatus Status, int Units) result) => (result.Status switch
    {
        WaterWriteStatus.Ok => WaterStatus.Ok,
        WaterWriteStatus.Off => WaterStatus.Off,
        WaterWriteStatus.WrongThread => WaterStatus.WrongThread,
        WaterWriteStatus.Outside => WaterStatus.OutsideArea,
        WaterWriteStatus.NotLoaded => WaterStatus.ChunkNotLoaded,
        WaterWriteStatus.OutOfMemory => WaterStatus.OutOfMemory,
        WaterWriteStatus.BadArgs => WaterStatus.BadArguments,
        WaterWriteStatus.NotReady => WaterStatus.NotReady,
        _ => WaterStatus.Fault,
    }, result.Units);
}
