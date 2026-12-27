// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>A complete grid used by the client's terrain mesher. Since 1.0.</summary>
public sealed class TerrainChunk
{
    internal TerrainChunk(RenderNative.TerrainHeader h, ushort[] samples)
    {
        Origin = new Vector3(h.X, h.Y, h.Z) * 0.5f;
        (SizeX, SizeY, SizeZ) = (h.SizeX, h.SizeY, h.SizeZ);
        AgeMilliseconds = h.AgeMs;
        Samples = samples;
    }

    /// <summary>World position in metres of the first sample. Neighbours are half a metre apart.</summary>
    public Vector3 Origin { get; }
    /// <summary>Number of samples along X.</summary>
    public int SizeX { get; }
    /// <summary>Number of samples along Y.</summary>
    public int SizeY { get; }
    /// <summary>Number of samples along Z.</summary>
    public int SizeZ { get; }
    /// <summary>Elapsed milliseconds from the worker copy to this snapshot.</summary>
    public ulong AgeMilliseconds { get; }
    /// <summary>Material in the low byte and density in the high byte. Index by x + SizeX * (y + SizeY * z).</summary>
    public ReadOnlyMemory<ushort> Samples { get; }
}

/// <summary>One private copy of a terrain watch, including any skipped reads. Since 1.0.</summary>
public sealed class TerrainSnapshot
{
    internal TerrainSnapshot(string detail) => Detail = detail;
    internal unsafe TerrainSnapshot(RenderNative.TerrainResult state, TerrainChunk[] chunks)
    {
        Revision = state.Revision;
        Minimum = state.Request.Minimum;
        Maximum = state.Request.Maximum;
        CapacityBytes = (int)state.Request.Capacity;
        RefreshRequested = state.Request.Refresh != 0;
        Refreshed = state.Refreshed != 0;
        Omitted = state.Omitted;
        LastOmission = RenderNative.Text(state.Omission, 128);
        Detail = RenderNative.Text(state.Detail, 128);
        Chunks = Array.AsReadOnly(chunks);
    }

    /// <summary>Changes with the requested box or terrain source. Zero for an ended or refused watch.</summary>
    public ulong Revision { get; }
    /// <summary>Requested lower corner in world metres.</summary>
    public Vector3 Minimum { get; }
    /// <summary>Requested upper corner in world metres.</summary>
    public Vector3 Maximum { get; }
    /// <summary>Storage reserved for this watch, including chunk headers and padding.</summary>
    public int CapacityBytes { get; }
    /// <summary>Whether the mod asked the client to remesh this box.</summary>
    public bool RefreshRequested { get; }
    /// <summary>The renderer accepted the refresh for this revision. Workers may still be reading.</summary>
    public bool Refreshed { get; }
    /// <summary>Failed reads, malformed grids and chunks that did not fit in this revision.</summary>
    public ulong Omitted { get; }
    /// <summary>Most recent reason for skipping data, empty when nothing has been skipped.</summary>
    public string LastOmission { get; } = "";
    /// <summary>Why the watch ended, is waiting or can only observe passively. Empty while ready.</summary>
    public string Detail { get; }
    /// <summary>Latest whole grids touching the box. A grid may extend past its edges.</summary>
    public IReadOnlyList<TerrainChunk> Chunks { get; } = [];
}

/// <summary>A client-local watch on the terrain mesher. Ends on disposal, world exit or mod unload. Since 1.0.</summary>
public sealed unsafe class TerrainRegion : IDisposable
{
    private readonly ulong _owner, _handle;
    private readonly string _detail;
    private readonly int _capacity;

    internal TerrainRegion(ulong owner, ulong handle, string name, int capacity, string detail)
        => (_owner, _handle, DisplayName, _capacity, _detail) = (owner, handle, name, capacity, detail);

    /// <summary>The mod's name for this region.</summary>
    public string DisplayName { get; }

    /// <summary>Starts a fresh revision, including when the bounds are unchanged. A refusal leaves the previous revision intact.</summary>
    /// <param name="minimum">Lower corner in world metres.</param>
    /// <param name="maximum">Upper corner in world metres.</param>
    /// <param name="refresh">Ask the renderer to rebuild the box once, or watch only ordinary reads.</param>
    [AnyThread]
    public bool Update(Vector3 minimum, Vector3 maximum, bool refresh = true) =>
        _handle != 0 && UiModCalls.TryOwner("TerrainRegion.Update", out var mod) && UiModCalls.OwnerId(mod) == _owner &&
        Write(_owner, _handle, minimum, maximum, refresh, _capacity, out _) == _handle;

    /// <summary>Copies the current revision without asking the game for more terrain. Returned grids survive later changes.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public TerrainSnapshot Read()
    {
        if (_handle == 0) return new(_detail);
        if (!ModContext.TryReader("TerrainRegion.Read", Assembly.GetCallingAssembly(), out var mod) ||
            UiModCalls.OwnerId(mod) != _owner) return new("This region belongs to another or unloaded mod.");
        var table = RenderNative.Terrain;
        RenderNative.TerrainResult result = new() { Size = (uint)sizeof(RenderNative.TerrainResult) };
        if (table == null || table->TerrainRead(_owner, _handle, &result, null, 0) != 0) return new("The terrain watch has ended.");
        if (result.Bytes == 0) return Decode(result, []);
        if (result.Bytes > (ulong)_capacity) return new("The terrain snapshot exceeds its buffer.");
        // Size and copy can race another publication. The second buffer fits every revision of this handle.
        var data = GC.AllocateUninitializedArray<byte>((int)result.Bytes);
        fixed (byte* p = data)
        {
            var rc = table->TerrainRead(_owner, _handle, &result, p, (nuint)data.Length);
            if (rc == 0) return Decode(result, data);
            if (rc != 5) return new("The terrain watch has ended.");
        }
        data = GC.AllocateUninitializedArray<byte>(_capacity);
        fixed (byte* p = data)
            return table->TerrainRead(_owner, _handle, &result, p, (nuint)data.Length) == 0
                ? Decode(result, data) : new("The terrain watch has ended.");
    }

    internal static TerrainSnapshot Decode(RenderNative.TerrainResult state, ReadOnlySpan<byte> bytes)
    {
        const string malformed = "The terrain snapshot is incomplete.";
        if (state.Bytes > (ulong)bytes.Length || state.Chunks > state.Bytes / (ulong)sizeof(RenderNative.TerrainHeader))
            return new(malformed);
        bytes = bytes[..(int)state.Bytes];
        var chunks = new TerrainChunk[(int)state.Chunks];
        for (int i = 0; i < chunks.Length; i++)
        {
            if (!MemoryMarshal.TryRead<RenderNative.TerrainHeader>(bytes, out var h) ||
                h.SizeX <= 0 || h.SizeY <= 0 || h.SizeZ <= 0) return new(malformed);
            bytes = bytes[sizeof(RenderNative.TerrainHeader)..];
            if (h.SizeX > bytes.Length / 2 / h.SizeY / h.SizeZ) return new(malformed);
            int length = h.SizeX * h.SizeY * h.SizeZ * 2;
            long padded = (length + 7L) & ~7L;
            if (padded > bytes.Length) return new(malformed);
            chunks[i] = new(h, MemoryMarshal.Cast<byte, ushort>(bytes[..length]).ToArray());
            bytes = bytes[(int)padded..];
        }
        return bytes.IsEmpty ? new(state, chunks) : new(malformed);
    }

    /// <summary>Stops watching and releases this mod's storage. Safe to call again.</summary>
    [AnyThread]
    public void Dispose()
    {
        if (_handle == 0 || !UiModCalls.TryOwner("TerrainRegion.Dispose", out var mod) || UiModCalls.OwnerId(mod) != _owner) return;
        var table = RenderNative.Terrain;
        if (table != null) table->TerrainRead(_owner, _handle, null, null, 0);
    }

    internal static ulong Write(ulong owner, ulong id, Vector3 minimum, Vector3 maximum, bool refresh, int capacity, out string detail)
    {
        detail = "Use finite, increasing terrain bounds and a positive buffer size.";
        if (capacity <= 0 || capacity > Array.MaxLength) return 0;
        for (int i = 0; i < 3; i++)
            if (!float.IsFinite(minimum[i]) || !float.IsFinite(maximum[i]) || minimum[i] >= maximum[i]) return 0;
        var table = RenderNative.Terrain;
        detail = "This client has no terrain observer.";
        if (owner == 0 || table == null) return 0;
        RenderNative.TerrainRequest request = new() { Size = (uint)sizeof(RenderNative.TerrainRequest),
            Minimum = minimum, Maximum = maximum, Refresh = refresh ? 1u : 0, Capacity = (ulong)capacity };
        ulong handle = 0;
        int rc = table->TerrainWatch(owner, id, &request, &handle);
        if (rc == 0 && handle != 0) { detail = ""; return handle; }
        detail = rc switch
        {
            6 => UiModCalls.Unloaded,
            7 => "The terrain buffer could not be allocated.",
            _ => "No client world or compatible terrain mesher is available."
        };
        return 0;
    }
}

public static partial class Render
{
    /// <summary>Watches half-metre terrain samples as the client meshes a box. Read the handle for status. Since 1.0.</summary>
    /// <param name="minimum">Lower corner in world metres.</param>
    /// <param name="maximum">Upper corner in world metres.</param>
    /// <param name="refresh">Ask for one refresh per revision. False watches only ordinary reads.</param>
    /// <param name="capacityBytes">Preallocated bytes including chunk headers. Defaults to 8 MiB.</param>
    /// <param name="displayName">Name of this region in the mod's tools.</param>
    [AnyThread]
    public static TerrainRegion WatchTerrain(Vector3 minimum, Vector3 maximum, bool refresh = true,
        int capacityBytes = 8 * 1024 * 1024, string? displayName = null)
    {
        string name = string.IsNullOrWhiteSpace(displayName) ? "Terrain region" : displayName;
        if (!UiModCalls.TryOwner("Render.WatchTerrain", out var mod)) return new(0, 0, name, 0, UiModCalls.Unloaded);
        if (UiCaps.DedicatedServer) return new(0, 0, name, 0, "A dedicated server has no terrain renderer.");
        var owner = UiModCalls.OwnerId(mod);
        var handle = TerrainRegion.Write(owner, 0, minimum, maximum, refresh, capacityBytes, out var detail);
        return new(owner, handle, name, capacityBytes, detail);
    }
}
