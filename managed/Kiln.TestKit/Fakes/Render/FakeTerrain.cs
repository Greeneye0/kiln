// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Copies a level-six sample grid to each intersecting terrain watch. Replaces a previous grid at this origin. Since 1.0.</summary>
    /// <param name="x">First X coordinate in half-metre cells.</param>
    /// <param name="y">First Y coordinate in half-metre cells.</param>
    /// <param name="z">First Z coordinate in half-metre cells.</param>
    /// <param name="sizeX">Sample count along X.</param>
    /// <param name="sizeY">Sample count along Y.</param>
    /// <param name="sizeZ">Sample count along Z.</param>
    /// <param name="samples">One packed material and density per cell, X fastest.</param>
    public void SupplyTerrainChunk(int x, int y, int z, int sizeX, int sizeY, int sizeZ, ReadOnlySpan<ushort> samples)
    {
        if (sizeX < 1 || sizeY < 1 || sizeZ < 1 || sizeX > samples.Length / sizeY / sizeZ ||
            samples.Length != sizeX * sizeY * sizeZ) throw new ArgumentException("Expected a complete grid.", nameof(samples));
        var state = KitFakes.State<RenderFakeState>(this);
        lock (state.Lock)
            foreach (var watch in state.Regions.Values)
                watch.Supply(x, y, z, sizeX, sizeY, sizeZ, samples, VirtualMs);
    }
}

internal sealed unsafe class FakeTerrain
{
    internal const string Observer = "render.terrain_region", Refresh = "render.terrain_refresh";
    private ulong _owner;
    private RenderNative.TerrainResult _state;
    private readonly Dictionary<(int, int, int), (byte[] Data, long Stamp)> _chunks = [];

    internal void Supply(int x, int y, int z, int nx, int ny, int nz, ReadOnlySpan<ushort> samples, long now)
    {
        var min = _state.Request.Minimum;
        var max = _state.Request.Maximum;
        if (x * .5 > max.X || y * .5 > max.Y || z * .5 > max.Z ||
            ((long)x + nx - 1) * .5 < min.X || ((long)y + ny - 1) * .5 < min.Y || ((long)z + nz - 1) * .5 < min.Z) return;
        var key = (x, y, z);
        if (_chunks.Remove(key, out var old)) _state.Bytes -= (ulong)old.Data.Length;
        var bytes = (sizeof(RenderNative.TerrainHeader) + samples.Length * 2L + 7) & ~7L;
        if ((ulong)bytes > _state.Request.Capacity - _state.Bytes)
        {
            ++_state.Omitted;
            fixed (byte* p = _state.Omission) "The terrain buffer is full. Increase capacityBytes."u8.CopyTo(new Span<byte>(p, 128));
            return;
        }
        byte[] data = new byte[bytes];
        RenderNative.TerrainHeader header = new() { X = x, Y = y, Z = z, SizeX = nx, SizeY = ny, SizeZ = nz };
        MemoryMarshal.Write(data, in header);
        MemoryMarshal.AsBytes(samples).CopyTo(data.AsSpan(sizeof(RenderNative.TerrainHeader)));
        _state.Bytes += (ulong)bytes;
        _chunks[key] = (data, now);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int Watch(ulong owner, ulong id, RenderNative.TerrainRequest* request, ulong* handle)
    {
        try
        {
            if (RenderFake.State is not { } st || FakeTables.Off(Observer)) return FakeTables.Unavailable;
            if (request == null || handle == null || request->Size < sizeof(RenderNative.TerrainRequest) || owner == 0)
                return FakeTables.InvalidArgument;
            lock (st.Lock)
            {
                ulong revision = 1;
                if (id == 0) id = st.NextHandle++;
                else if (st.Regions.TryGetValue(id, out var prev) && prev._owner == owner) revision = prev._state.Revision + 1;
                else return FakeTables.NotFound;
                var watch = new FakeTerrain { _owner = owner };
                watch._state = new() { Size = (uint)sizeof(RenderNative.TerrainResult), Request = *request, Revision = revision };
                if (!FakeTables.Off(Refresh)) watch._state.Refreshed = request->Refresh;
                else if (request->Refresh != 0)
                    fixed (byte* p = watch._state.Detail) "Refresh unavailable. Reading passively."u8.CopyTo(new Span<byte>(p, 128));
                st.Regions[id] = watch;
                *handle = id;
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int Read(ulong owner, ulong id, RenderNative.TerrainResult* result, byte* dest, nuint capacity)
    {
        try
        {
            if (RenderFake.State is not { } st || KitBackend.Instance.Harness is not { } harness) return FakeTables.NotFound;
            lock (st.Lock)
            {
                if (!st.Regions.TryGetValue(id, out var watch) || watch._owner != owner) return FakeTables.NotFound;
                if (result == null) { st.Regions.Remove(id); return FakeTables.Ok; }
                if (result->Size < sizeof(RenderNative.TerrainResult)) return FakeTables.InvalidArgument;
                *result = watch._state;
                result->Chunks = (ulong)watch._chunks.Count;
                if (dest == null) return FakeTables.Ok;
                if (capacity < result->Bytes) return FakeTables.BufferTooSmall;
                foreach (var (data, stamp) in watch._chunks.Values)
                {
                    data.CopyTo(new Span<byte>(dest, data.Length));
                    ((RenderNative.TerrainHeader*)dest)->AgeMs = (ulong)(harness.VirtualMs - stamp);
                    dest += data.Length;
                }
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.Internal; }
    }
}
