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
        var unit = size / Water.UnitsPerCell;
        // Half of Queries.WaterDepth's final halving bracket (0.25 m / 2^8 = 1/1024 m; water_core.h kWaterHalvings = 8).
        var halfBracket = Math.Min(0.25, size - unit) / 512.0;
        for (var y = 0; y < result.Length; y++)
        {
            var p = Water.Corner(new(box.X, box.Y + y, box.Z));
            // Start half a unit above the cell's bottom and stop half a unit below its top so a 1-unit film reads wet,
            // a full 256-unit cell stays inside this cell, and stacked layers never cross cell boundaries.
            var r = Queries.WaterDepth(new(p.X + size / 2, p.Y + unit / 2, p.Z + size / 2), size - unit);
            if (!r.Ok) return (null, r.Reason == "OtherThread" ? "not on the server's water thread" : r.Reason ?? "water could not be sampled");
            result[y] = !r.Wet ? (ushort)0
                : !r.SurfaceFound ? (ushort)Water.UnitsPerCell
                : (ushort)Math.Clamp(Math.Round((r.Depth + unit / 2 + halfBracket) / unit), 1, Water.UnitsPerCell);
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
            const string unavailable = "protection-zone checks are unavailable; the water edit was refused";
            if (!Gameplay.Available) return unavailable;
            uint zone;
            try { zone = Build.ZoneInBox(options.Actor, low, high); }
            catch (KilnUnavailableException) { return unavailable; }
            if (zone == uint.MaxValue)
                return "the protection zones around this water edit are too intricate to check; edit a smaller part of it";
            if (zone != 0) return "a protected zone";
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
