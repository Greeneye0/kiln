// SPDX-License-Identifier: MIT
// A mod's own EntityDestroyedEvent handler reads what it attached to the object that just went (to hand back what a chest
// held, say): Spawn.Destroy takes the object out of the game, kiln.world retires it, and only then is the event posted.
// Kiln drops the attachments last (EventPriority.Lowest), as 0.2.0-dev.33.23 to 33.26 did. The public API over the real
// store.
using System.Reflection;
using Xunit;

namespace Kiln;

[Collection("instance data")]  // the process-wide store
public sealed class EntityDestroyedHandlerTests
{
    private static readonly Guid Chest = Guid.Parse("00000002-0000-0000-0000-000000000002");

    private static EntityDestroyedEvent Destroyed(EntityId e) =>
        (EntityDestroyedEvent)Activator.CreateInstance(typeof(EntityDestroyedEvent), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [e, (Guid?)Chest, "PropChest", (WorldPosition?)new WorldPosition(42, 0, 0), "destroy", "a-mod"], null)!;

    [Fact]
    public void AModsDestroyedHandlerStillReadsWhatTheWorldObjectHeld()
    {
        TestWorld.Reset();
        TestWorld.Templates[Chest] = new(3, 9, "PropChest");
        using var harness = new InstanceHarness("destroyed-handler");
        var table = SavesRuntime.Store.Entities;
        var feed = new EntityRetirementTests.Feed();
        var native = table.ReadRetired;
        table.ReadRetired = feed.Read;
        try
        {
            var chest = new EntityId(0x8000_0064);
            TestWorld.World[chest.Value] = new SpawnLink.Ent(chest, Chest, null, new WorldPosition(42, 0, 0), 0);
            TestMods.As(harness.Mod, () =>
            {
                EntityData.Set(chest, "held", new Note { Text = "gold" });
                return true;
            });
            string? read = null;
            var listed = false;
            using var kilns = Events.On<EntityDestroyedEvent>(e => table.Destroyed(e.Entity), EventPriority.Lowest);
            using var mods = TestMods.As(harness.Mod, () => Events.On<EntityDestroyedEvent>(e =>
            {
                listed = EntityData.Entities.Contains(e.Entity);
                read = EntityData.TryGet<Note>(e.Entity, "held", out var note) ? note.Text : null;
            }));

            feed.Say(chest.Value, RetirementCause.Destroyed);  // what the engine does inside Spawn.Destroy,
            TestWorld.World.Remove(chest.Value);
            Events.Post(Destroyed(chest));                      // and what Spawn.Destroy does after it

            Assert.Equal("gold", read);
            Assert.True(listed);
            Assert.False(TestMods.As(harness.Mod, () => EntityData.Has(chest, "held")));  // Kiln's handler took it
            Assert.Empty(TestMods.As(harness.Mod, () => EntityData.Entities));
        }
        finally
        {
            table.ReadRetired = native;
        }
    }
}
