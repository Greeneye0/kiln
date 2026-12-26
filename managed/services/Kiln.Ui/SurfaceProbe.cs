// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>What the depth samples across a proposed picture say. Since 1.0.</summary>
public enum SurfaceProbeState
{
    /// <summary>Waiting for a frame or for its copy to finish.</summary>
    Pending,
    /// <summary>The depth samples give a plane and a depth bias.</summary>
    Hit,
    /// <summary>Only sky across the whole sample grid.</summary>
    Miss,
    /// <summary>No reliable answer. See <see cref="SurfaceReading.Detail"/>.</summary>
    Unknown
}

/// <summary>One frame's reading across the proposed picture. Only a Hit has geometry. Since 1.0.</summary>
public sealed class SurfaceReading
{
    internal SurfaceReading(string detail) => (State, Detail) = (SurfaceProbeState.Unknown, detail);

    internal unsafe SurfaceReading(RenderNative.ProbeResult r)
    {
        State = (SurfaceProbeState)r.State;
        Frame = r.Frame;
        Position = new(r.X, r.Y, r.Z);
        Normal = new(r.Nx, r.Ny, r.Nz);
        Distance = r.Distance;
        Protrusion = r.Protrusion;
        DepthBias = r.Bias;
        Detail = RenderNative.Text(r.Detail, 104);
    }

    /// <summary>Whether the probe is waiting, hit, missed or could not tell.</summary>
    public SurfaceProbeState State { get; }
    /// <summary>The present count at the time of the reading, zero before sampling.</summary>
    public ulong Frame { get; }
    /// <summary>Point on the fitted plane along the ray through the picture's centre, in world metres.</summary>
    public WorldPosition Position { get; }
    /// <summary>Unit normal of the fitted plane toward the viewer.</summary>
    public Vector3 Normal { get; }
    /// <summary>Metres from the camera to Position.</summary>
    public float Distance { get; }
    /// <summary>Metres the highest sample stands out along Normal above the fitted plane.</summary>
    public float Protrusion { get; }
    /// <summary>Largest difference in camera depth in metres where the proposed rectangle falls behind
    /// the scene. Use this for <see cref="SurfacePass.DepthBias"/> on that same rectangle.</summary>
    public float DepthBias { get; }
    /// <summary>Why the state is Unknown, empty otherwise.</summary>
    public string Detail { get; }
    /// <summary>The state in words.</summary>
    public string DisplayName => State switch
    {
        SurfaceProbeState.Pending => "Waiting for the scene",
        SurfaceProbeState.Hit => "Surface found",
        SurfaceProbeState.Miss => "Nothing there",
        _ => "Surface unknown"
    };
}

/// <summary>One request to measure the visible scene under a picture. Dispose it after reading or to cancel.
/// A world change or mod unload ends the request. Since 1.0.</summary>
public sealed unsafe class SurfaceProbe : IDisposable
{
    private readonly object _lock = new();
    private readonly ulong _owner;
    private ulong _handle;
    private readonly string _why;

    internal SurfaceProbe(SceneSurface area, ulong owner, ulong handle, string why)
        => (Area, _owner, _handle, _why) = (area, owner, handle, why);

    /// <summary>The proposed rectangle, unchanged.</summary>
    public SceneSurface Area { get; }
    /// <summary>The picture's name.</summary>
    public string DisplayName => Area.DisplayName;

    /// <summary>Reads without waiting. Ask on a later frame while Pending. Since 1.0.</summary>
    [AnyThread]
    public SurfaceReading Read()
    {
        lock (_lock)
        {
            if (_handle == 0) return new(_why.Length == 0 ? "the probe was released" : _why);
            var table = RenderNative.TP;
            RenderNative.ProbeResult r = new() { Size = (uint)sizeof(RenderNative.ProbeResult) };
            if (table == null || table->ProbeRead(_owner, _handle, &r) != 0)
                return new("the probe ended with its world or mod");
            return new(r);
        }
    }

    /// <summary>Releases the reading or cancels the request. Since 1.0.</summary>
    [AnyThread]
    public void Dispose()
    {
        lock (_lock)
        {
            if (_handle == 0) return;
            var table = RenderNative.TP;
            if (table != null) table->ProbeRead(_owner, _handle, null);
            _handle = 0;
        }
    }
}

public static partial class Render
{
    /// <summary>Measures the visible scene across the proposed picture in a following frame, without drawing
    /// or sampling the texture. The whole rectangle must be in view. Read the returned probe on later frames
    /// and dispose it when done. Client only. Since 1.0.</summary>
    [AnyThread]
    public static unsafe SurfaceProbe ProbeSurface(SceneSurface area)
    {
        ArgumentNullException.ThrowIfNull(area);
        area.Validate(nameof(area));
        if (!UiModCalls.TryOwner("Render.ProbeSurface", out var mod)) return new(area, 0, 0, UiModCalls.Unloaded);
        var table = UiNative.Available ? RenderNative.TP : null;
        if (table == null) return new(area, 0, 0, "surface readings need a Kiln 1.0 client with the overlay");
        var request = area.ToNative(SurfacePass.Default, 0, 0);
        var owner = UiModCalls.OwnerId(mod);
        ulong handle = 0;
        if (table->Probe(owner, &request, &handle) != 0 || handle == 0)
            return new(area, 0, 0, "the overlay or the mod is no longer available");
        return new(area, owner, handle, "");
    }
}
