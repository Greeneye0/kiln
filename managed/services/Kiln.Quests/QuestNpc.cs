// SPDX-License-Identifier: MIT
// The NPC a condition or an action is about (QuestContext.NpcTemplate, since 0.2.0-dev.31.33): one predicate or action
// for every villager that shares a dialogue (Living Legends #27). An option the player picks names the NPC's entity;
// the game's menu asks the engine ahead, per NPC of a dialogue, so there the NPC is the manifest's npcs entry
// (native/services/quests/questpack.cpp: a shared dialogue's conditions are kept per NPC), and its entity is the bound
// one or the template's entity nearest the player.
namespace Kiln;

internal static unsafe class QuestNpc
{
    /// <summary>The template of an NPC entity (a clone's own GUID); Empty when it has none or kiln.spawn cannot say.</summary>
    internal static Guid TemplateOf(EntityId npc)
    {
        if (npc.IsNone) return Guid.Empty;
        try
        {
            return Spawn.Available && Spawn.Inspect(npc)?.Template is { } g ? g : Guid.Empty;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or SpawnException)
        {
            return Guid.Empty;
        }
    }

    /// <summary>The condition context with the NPC entity and its template filled in.</summary>
    internal static QuestContext About(QuestContext c, EntityId npc) => c with { Npc = npc, NpcTemplate = TemplateOf(npc) };

    /// <summary>The action context with the NPC entity and its template filled in.</summary>
    internal static QuestActionContext About(QuestActionContext c, EntityId npc) => c with { Npc = npc, NpcTemplate = TemplateOf(npc) };

    // ---- the game's menu: an npcs entry of the manifest -> its entity near the holder ------------------------------

    // The menu's conditions are asked each second for each player, so an NPC's entities are kept a while: a survivor's
    // (the roster, cheap) for CacheMs, any other NPC's for SpawnCacheMs, since Spawn.Find lists every entity of the world.
    internal const long CacheMs = 1000, SpawnCacheMs = 10_000;
    private static readonly Dictionary<Guid, (long Until, IReadOnlyList<EntityId> Entities)> ByTemplate = [];

    /// <summary>Forgets what was found (a new world).</summary>
    internal static void Forget() => ByTemplate.Clear();

    // A removed copy must not remain the nearest NPC until the scan cache expires.
    internal static void Forget(Guid template) => ByTemplate.Remove(template);

    /// <summary>The condition context for an NPC of the boot build (<see cref="NativeNpcInfo"/>) and a holder: its
    /// template, and its entity (the bound one, else the one nearest the holder; None when none is in the world).</summary>
    internal static QuestContext About(QuestContext c, NativeNpcInfo npc, QuestHolder holder)
    {
        var entity = Dialogues.BoundEntity(npc.FullId);
        if (npc.IsClone && !entity.IsNone && TemplateOf(entity) != npc.Guid) entity = EntityId.None;
        if (entity.IsNone)
        {
            entity = Nearest(EntitiesOf(ByTemplate, npc.Guid, Environment.TickCount64, Roster, Scan), QuestObjectives.PositionOf(holder), Position);
            if (npc.IsClone && !entity.IsNone && TemplateOf(entity) != npc.Guid)
            {
                Forget(npc.Guid);
                entity = EntityId.None;
            }
        }
        return c with { Npc = entity, NpcTemplate = npc.Guid };
    }

    /// <summary>The entities of a template, from <paramref name="cache"/> while it holds them: a survivor's from the
    /// roster (<paramref name="roster"/>: null when the template is no survivor), else <paramref name="scan"/>'s.</summary>
    internal static IReadOnlyList<EntityId> EntitiesOf(Dictionary<Guid, (long Until, IReadOnlyList<EntityId> Entities)> cache, Guid template,
        long now, Func<Guid, IReadOnlyList<EntityId>?> roster, Func<Guid, IReadOnlyList<EntityId>> scan)
    {
        if (cache.TryGetValue(template, out var hit) && now < hit.Until) return hit.Entities;
        var found = roster(template);
        var keep = CacheMs;
        if (found is null)
        {
            found = scan(template);
            keep = SpawnCacheMs;
        }
        cache[template] = (now + keep, found);
        return found;
    }

    // A survivor's entity from kiln.survivors' roster ([] when he is not in the world); null when the template is no
    // survivor or the roster cannot be read.
    private static IReadOnlyList<EntityId>? Roster(Guid template)
    {
        var t = SurvivorsNative.T;
        if (t == null || !Capabilities.Is(Survivors.ReadCapability)) return null;
        SurvivorsNative.State s = default;
        s.Size = (uint)sizeof(SurvivorsNative.State);
        if (t->Get(NativeIds.Fnv(template), &s) != SurvivorsNative.Ok) return null;
        return (s.Flags & SurvivorsNative.StateInWorld) != 0 && s.Entity != 0 ? [new EntityId(s.Entity)] : [];
    }

    private static IReadOnlyList<EntityId> Scan(Guid template)
    {
        try
        {
            return Spawn.Available ? Spawn.Find(template, max: 8) : [];
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or SpawnException)
        {
            return [];
        }
    }

    private static WorldPosition? Position(EntityId e) => World.Available && World.TryGetPosition(e, out var p) ? p : null;

    /// <summary>The entity nearest <paramref name="to"/>; the first one when the place is unknown; None when there are none.</summary>
    internal static EntityId Nearest(IReadOnlyList<EntityId> entities, WorldPosition? to, Func<EntityId, WorldPosition?> positionOf)
    {
        if (entities.Count == 0) return EntityId.None;
        if (entities.Count == 1 || to is not { } at) return entities[0];
        var best = entities[0];
        var bestD = double.MaxValue;
        foreach (var e in entities)
        {
            if (positionOf(e) is not { } p) continue;
            var d = p.DistanceTo(at);
            if (d < bestD)
            {
                best = e;
                bestD = d;
            }
        }
        return best;
    }
}
