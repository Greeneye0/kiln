// SPDX-License-Identifier: MIT
// Kiln's own ear on entities that come and go, beside the mods' EntityJoinLevelEvent / EntityLeaveLevelEvent: the same hooks (every path that
// creates one, the save's own load too), told without an event object, and without changing which categories a mod's events have. With nobody
// listening it asks for nothing: no hook, no record.
namespace Kiln;

internal static class EntitySeen
{
    private sealed class Ear(string name, Func<EntityCategories> wants, Action<EntityId, Guid?> joined, Action<EntityId> left) : IDisposable
    {
        public string Name => name;
        public EntityCategories Wants => wants();
        public void Joined(EntityId entity, Guid? template) => joined(entity, template);
        public void Left(EntityId entity) => left(entity);
        public void Dispose()
        {
            lock (Gate) _ears = [.. _ears.Where(e => e != this)];
        }
    }

    private static readonly object Gate = new();
    private static Ear[] _ears = [];

    /// <summary>Listens until disposed. <paramref name="wants"/> is asked once a step, so it may change; none is nothing at all.
    /// Both calls come on the tick thread, in the Post of the step that made or removed the entity.</summary>
    internal static IDisposable Listen(string name, Func<EntityCategories> wants, Action<EntityId, Guid?> joined, Action<EntityId> left)
    {
        var ear = new Ear(name, wants, joined, left);
        lock (Gate) _ears = [.. _ears, ear];
        return ear;
    }

    /// <summary>The categories somebody wants now.</summary>
    internal static EntityCategories Wanted
    {
        get
        {
            var all = EntityCategories.None;
            foreach (var ear in _ears) all |= ear.Wants;
            return all & EntityCategories.All;
        }
    }

    /// <summary>Whether every entity of <paramref name="categories"/> made from now on is told (true), will be in a few steps (null: the
    /// hooks go in at the next safe step), or never on this game build (false).</summary>
    internal static unsafe bool? Hears(EntityCategories categories)
    {
        if (!Gameplay.Enable() || GameplayNative.EntityFilter(GameplayNative.T) == null || Gameplay.PrepareHookEvents(16) != null) return false;
        return Gameplay.Status is { EntityHooks: true } s && (s.EntityCategories & categories) == categories ? true : null;
    }

    internal static void Tell(bool joined, EntityId entity, Guid? template, EntityCategories category)
    {
        foreach (var ear in _ears)
        {
            try
            {
                if ((ear.Wants & category) == 0) continue;
                if (joined) ear.Joined(entity, template);
                else ear.Left(entity);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Gameplay: {ear.Name}, told of entity {entity}: {e}");
            }
        }
    }

    internal static void Reset()
    {
        lock (Gate) _ears = [];
    }
}
