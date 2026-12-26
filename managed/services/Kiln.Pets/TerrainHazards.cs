// SPDX-License-Identifier: MIT
// Which terrain material cell ids (1..127) hurt or hold a creature (tar, lava, deadly fog ground, toxic goo, and modded
// terrain materials copied from them via `like` in native/services/worldtables/terrain.cpp): read once per backend from the
// served keen::TerraformingEfficiencyRegistryResource through kiln.assets + kiln.types reflection. Internal, no public API.
//
// Verified against all 116 game terrain configs (client 27410447):
//  - conditionalBuffTypes (copied for `like` in terrain.cpp) is set on Tar (51) and DeadlyFog (16);
//  - isDangerous is true on Tar (51), DeadlyFog (16), Lava (34), Toxic Goo (49), and sliding ice/cliff (57, 15);
//  - Roads (8 cells) carry a positive buffReference ("On the Road") with isDangerous=false and no conditionalBuffTypes,
//    so checking (isDangerous || conditionalBuffTypes.count > 0) catches tar, lava, deadly fog and modded hazardous terrain
//    without pushing pets off roads.

namespace Kiln;

/// <summary>128-bit mask of terrain cell ids (1..127) whose config marks them hazardous.</summary>
internal readonly record struct TerrainHazardMask(ulong Low, ulong High)
{
    public static readonly TerrainHazardMask Empty = default;

    public bool Contains(int cellId) => cellId switch
    {
        > 0 and < 64 => (Low & (1UL << cellId)) != 0,
        >= 64 and < 128 => (High & (1UL << (cellId - 64))) != 0,
        _ => false,
    };

    public TerrainHazardMask With(int cellId) => cellId switch
    {
        > 0 and < 64 => new(Low | (1UL << cellId), High),
        >= 64 and < 128 => new(Low, High | (1UL << (cellId - 64))),
        _ => this,
    };
}

/// <summary>Reflected offsets in <c>keen::TerraformingEfficiencyRegistryResource</c> and
/// <c>keen::TerrainTerraformingConfig</c> for reading terrain hazard flags.</summary>
internal sealed record TerrainHazardLayout(
    int TerrainConfigs, int TerrainStride, int TerrainId, int ConditionalBuffs, int IsDangerous, int ConditionalStride)
{
    public bool Valid =>
        TerrainConfigs >= 0 && TerrainStride > 0 &&
        TerrainId >= 0 && TerrainId < TerrainStride &&
        (ConditionalBuffs >= 0 || IsDangerous >= 0) &&
        (ConditionalBuffs < 0 || ConditionalBuffs + 8 <= TerrainStride) &&
        (IsDangerous < 0 || IsDangerous < TerrainStride);

    public static TerrainHazardLayout? Reflected()
    {
        if (!GameTypes.Available) return null;
        static int F(string type, string field) => GameTypes.Find(type)?.Field(field)?.Offset ?? -1;
        static int S(string type) => GameTypes.Find(type)?.Size ?? -1;
        const string R = "keen::TerraformingEfficiencyRegistryResource", T = "keen::TerrainTerraformingConfig";
        var condStride = S("keen::ConditionalVoxelMaterialBuffType");
        var l = new TerrainHazardLayout(
            F(R, "terrainConfigs"), S(T), F(T, "terrainMaterial"),
            F(T, "conditionalBuffTypes"), F(T, "isDangerous"),
            condStride > 0 ? condStride : 1);
        return l.Valid ? l : null;
    }
}

/// <summary>Process-cached terrain hazard lookup over the served terraforming registry.</summary>
internal static class TerrainHazards
{
    private static readonly object Gate = new();
    private static IKilnBackend? _backend;
    private static TerrainHazardMask? _cached;
    private static long _failedAt;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _backend = null;
            _cached = null;
            _failedAt = 0;
        }
    }

    /// <summary>Whether terrain material cell id <paramref name="cellId"/> (the low byte of a voxel cell, 1..127) hurts or
    /// holds a creature. Returns false for air (0), building blocks (128..255), or when the registry is unavailable.</summary>
    internal static bool IsHazardous(int cellId)
    {
        if (cellId is <= 0 or >= 128) return false;
        var backend = Backend.Current;
        lock (Gate)
        {
            if (ReferenceEquals(_backend, backend) && _cached is { } mask) return mask.Contains(cellId);
        }
        return Load(backend).Contains(cellId);
    }

    /// <summary>Parses a <c>keen::TerraformingEfficiencyRegistryResource</c>'s terrain configs into a hazard mask. Returns
    /// null when the layout is invalid or the resource bytes do not fit its reflected layout.</summary>
    internal static TerrainHazardMask? Parse(ReadOnlySpan<byte> registry, TerrainHazardLayout l)
    {
        if (!l.Valid) return null;
        if (!GameTextData.BlobArray(registry, l.TerrainConfigs, l.TerrainStride, out var start, out var count)) return null;
        var mask = TerrainHazardMask.Empty;
        var condStride = Math.Max(l.ConditionalStride, 1);
        ulong seenLow = 0, seenHigh = 0;
        for (var i = 0; i < count; i++)
        {
            var rowAt = start + i * l.TerrainStride;
            var row = registry.Slice(rowAt, l.TerrainStride);
            var id = row[l.TerrainId];
            if (id is 0 or >= 128) continue;
            // the first row of an id is the one the game finds
            if (id < 64)
            {
                var bit = 1UL << id;
                if ((seenLow & bit) != 0) continue;
                seenLow |= bit;
            }
            else
            {
                var bit = 1UL << (id - 64);
                if ((seenHigh & bit) != 0) continue;
                seenHigh |= bit;
            }
            var dangerous = l.IsDangerous >= 0 && row[l.IsDangerous] != 0;
            var hasConditional = l.ConditionalBuffs >= 0 &&
                GameTextData.BlobArray(registry, rowAt + l.ConditionalBuffs, condStride, out _, out var condCount) &&
                condCount > 0;
            if (dangerous || hasConditional) mask = mask.With(id);
        }
        return mask;
    }

    private static TerrainHazardMask Load(IKilnBackend backend)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_backend, backend))
            {
                _backend = backend;
                _cached = null;
                _failedAt = 0;
            }
            else if (_cached is { } m)
            {
                return m;
            }
            else if (_failedAt != 0 && Environment.TickCount64 - _failedAt < 5_000)
            {
                return TerrainHazardMask.Empty;
            }
            var read = ReadFromGame();
            if (read is { } ok)
            {
                _cached = ok;
                _failedAt = 0;
                return ok;
            }
            _failedAt = Environment.TickCount64;
            return TerrainHazardMask.Empty;
        }
    }

    private static TerrainHazardMask? ReadFromGame()
    {
        try
        {
            if (!ResourceStore.Available || !GameTypes.Available) return null;
            if (TerrainHazardLayout.Reflected() is not { } layout) return null;
            if (GameTypes.Find("keen::TerraformingEfficiencyRegistryResource") is not { } rt) return null;
            byte[]? registry = null;
            foreach (var id in ResourceStore.List(rt.Hash))
                if (id.Part == 0 && (registry = ResourceStore.Read(id)) is not null) break;
            if (registry is null) return null;
            return Parse(registry, layout);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
