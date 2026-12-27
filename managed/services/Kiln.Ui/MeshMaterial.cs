// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>An operation on the model's UV coordinates before interpolation. Since 1.0.</summary>
public enum MeshUvOp
{
    /// <summary>Add parameters X and Y.</summary>
    Offset = 1,
    /// <summary>Multiply by parameters Z and W.</summary>
    Scale = 2,
    /// <summary>Exchange U and V.</summary>
    Swap = 3,
    /// <summary>Replace U with one minus U.</summary>
    FlipU = 4,
    /// <summary>Replace V with one minus V.</summary>
    FlipV = 5,
    /// <summary>Replace UV with (1 − V, U).</summary>
    QuarterTurn = 6
}

/// <summary>An operation on linear picture colour times vertex tint. Alpha stays fixed. Since 1.0.</summary>
public enum MeshRgbOp
{
    /// <summary>Multiply RGB by parameters XYZ.</summary>
    Multiply = 16,
    /// <summary>Add parameters XYZ to straight RGB.</summary>
    Add = 17,
    /// <summary>Invert the three channels.</summary>
    Invert = 18,
    /// <summary>Use linear luminance for all channels.</summary>
    Grayscale = 19,
    /// <summary>Interpolate toward parameters XYZ by W, clamped to zero through one.</summary>
    Mix = 20,
    /// <summary>Replace RGB with GBR.</summary>
    Cycle = 21,
    /// <summary>Multiply by the distance to the scene behind the model in view Z times W,
    /// clamped to zero through one. Requires MeshDepth.Test.</summary>
    DepthFade = 22,
    /// <summary>Divide by this frame's exposure before Kiln applies it to the final colour.</summary>
    CancelExposure = 23
}

public sealed unsafe partial class SceneMesh
{
    /// <summary>Cook a vertex and fragment program for just this model. No motion or depth writes.
    /// Pass the same operations again to change parameters without rebuilding the pipeline. Since 1.0.</summary>
    /// <param name="vertex">Up to four UV operations in execution order.</param>
    /// <param name="fragment">Up to four linear colour operations in execution order.</param>
    /// <param name="parameters">Four finite values shared by both stages.</param>
    /// <returns>Null when queued, otherwise the reason. Read the mesh for device errors.</returns>
    [AnyThread]
    public string? SetMaterial(ReadOnlySpan<MeshUvOp> vertex, ReadOnlySpan<MeshRgbOp> fragment, Vector4 parameters)
        => ApplyMaterial(nameof(SetMaterial), 2, vertex, fragment, parameters);

    /// <summary>Project the model's picture onto nearby visible geometry. Requires MeshDepth.Test
    /// and motion off. No shadows or changes to the game's lighting system. Since 1.0.</summary>
    /// <param name="gain">Nonnegative RGB gain multiplied by texture and tint. One doubles that channel at contact.</param>
    /// <param name="reach">Positive distance along view Z at which the gain reaches zero.</param>
    /// <returns>Null when queued, otherwise the reason. Read the mesh for device errors.</returns>
    [AnyThread]
    public string? ProjectLight(Vector3 gain, float reach)
        => ApplyMaterial(nameof(ProjectLight), 1, default, default, new(gain, reach));

    /// <summary>Return to the stock textured model. Returns null when queued or a reason on failure. Since 1.0.</summary>
    [AnyThread]
    public string? ClearMaterial() => ApplyMaterial(nameof(ClearMaterial), 0, default, default, default);

    private string? ApplyMaterial(string method, uint kind, ReadOnlySpan<MeshUvOp> vertex,
        ReadOnlySpan<MeshRgbOp> fragment, Vector4 parameters)
    {
        if (_handle == 0) return _detail;
        if (!UiModCalls.TryOwner("SceneMesh." + method, out var mod) || UiModCalls.OwnerId(mod) != _owner)
            return UiModCalls.Unloaded;
        if (vertex.Length > 4 || fragment.Length > 4) return "Each stage has four instruction slots.";
        if (!float.IsFinite(parameters.X) || !float.IsFinite(parameters.Y) ||
            !float.IsFinite(parameters.Z) || !float.IsFinite(parameters.W)) return "Material parameters must be finite.";
        if (kind == 1 && (parameters.W <= 0 || parameters.X < 0 || parameters.Y < 0 || parameters.Z < 0))
            return "Supply nonnegative light gain and positive reach.";
        var table = RenderNative.Materials;
        if (table == null) return "This client has no mesh material service.";
        RenderNative.Material m = new() { Size = (uint)sizeof(RenderNative.Material), Kind = kind, Parameters = parameters };
        for (int i = 0; i < vertex.Length; ++i)
        {
            if (!Enum.IsDefined(vertex[i])) return "Unknown UV operation.";
            m.Vertex[i] = (uint)vertex[i];
        }
        for (int i = 0; i < fragment.Length; ++i)
        {
            if (!Enum.IsDefined(fragment[i])) return "Unknown colour operation.";
            m.Fragment[i] = (uint)fragment[i];
        }
        int rc = table->MeshMaterial(_owner, _handle, &m);
        if (rc == 0) return null;
        return m.Detail[0] != 0 ? RenderNative.Text(m.Detail, 128) : $"This model could not accept the material (result {rc}).";
    }
}
