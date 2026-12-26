// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What the installed mods will use, as Kiln.Host read it from their assemblies before the first world, so that a
/// service can do its first-time work while the server starts instead of in the step that first needs it.</summary>
internal static class FirstUse
{
    /// <summary>An admitted mod calls Terrain.Damage.</summary>
    internal static volatile bool TerrainDamage;
}
