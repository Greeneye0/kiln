// SPDX-License-Identifier: MIT
// The chase leash's component for a creature Kiln spawns. enemy01 reads the leash from the creature's own EnemySettings. The
// game's spawners hand theirs to what they spawn; kiln.spawn's creatures get none, so a variant with a leash is spawned with a
// zeroed one (zero is "nothing set" in each of its fields), which CreatureRef.SetLeash then writes.
namespace Kiln;

internal static class ChaseLeash
{
    internal const string Component = "EnemySettings", Field = "maxTargetDistanceToHomeZone";

    /// <summary>The component to spawn a creature of <paramref name="template"/> with; null when its template brings one, or with
    /// <paramref name="why"/> when there is none to give on this server (the creature spawns all the same, without a leash).</summary>
    internal static SpawnComponent? For(string template, out string? why)
    {
        why = null;
        if (TemplateHas(template)) return null;
        if (!Spawn.SupportsComponents)
        {
            why = "no chase leash: this server's kiln.spawn can't give a creature the EnemySettings the game's AI reads one from (capability spawn.components)";
            return null;
        }
        var size = SizeOf(GameTypes.Find("keen::ecs::" + Component), out why);
        return size == 0 ? null : SpawnComponent.Of(Component, new byte[size]);
    }

    /// <summary>The component's size by the running game's own description of it; 0 with <paramref name="why"/> when it isn't the one
    /// Kiln knows: then none is made up.</summary>
    internal static int SizeOf(GameType? t, out string? why)
    {
        why = null;
        if (t is { Size: > 0 } && t.AllFields.Any(f => f.Name == Field && f.Type.Resolved.Kind == GameTypeKind.F32)) return t.Size;
        why = $"no chase leash: this game build has no {Component}.{Field} Kiln can write";
        return 0;
    }

    // a mod's own template clone may have one, with values that are the mod's: kept as they are
    private static bool TemplateHas(string template)
    {
        try { return Content.Templates.Get(template)?.GetJson(Component) is { } j && j["absent"] is null; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) { return false; }
    }
}
