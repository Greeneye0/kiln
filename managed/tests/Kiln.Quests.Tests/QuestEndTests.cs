// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.QuestsTests;

public sealed class QuestEndTests
{
    [Theory]
    [InlineData(7, 7, 1)]
    [InlineData(7, 8, 0)]
    [InlineData(7, 0, 0)]
    [InlineData(0, 8, 0)]
    public void Ending_an_encounter_removes_only_its_confirmed_creature(int atSpawn, int atEnd, int expected)
    {
        var q = new QuestDefinition { Id = "wolves", ModId = "test" };
        var step = new QuestStep { Id = "pack", NoMarker = true, Site = new() { At = new WorldPosition(1, 2, 3), Exact = true },
            Spawns = [new() { Template = "Wolf" }] };
        var spawned = 0;
        var removed = new List<EntityId>();
        var id = new EntityId(92613);
        try
        {
            QuestObjectives.SerialOverride = _ => (ulong)atSpawn;
            QuestPlaces.SpawnForTests = _ => { spawned++; return Task.FromResult(id); };
            QuestPlaces.RemoveForTests = e => { removed.Add(e); return true; };
            QuestPlaces.EnterStep(q, QuestHolder.World, new() { StepId = step.Id }, step);
            Assert.Equal(1, spawned);
            QuestObjectives.SerialOverride = _ => (ulong)atEnd;
            QuestPlaces.LeaveStep(q, QuestHolder.World, step);
            Assert.Equal(expected, removed.Count);
            Assert.All(removed, e => Assert.Equal(id, e));
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            QuestPlaces.RemoveForTests = null;
            QuestObjectives.SerialOverride = null;
            QuestPlaces.WorldStarted();
        }
    }

    [Fact]
    public void An_encounter_whose_world_ended_during_ground_lookup_spawns_nothing()
    {
        var q = new QuestDefinition { Id = "wolves", ModId = "test" };
        var step = new QuestStep { Id = "pack", NoMarker = true, Site = new() { At = new WorldPosition(1, 2, 3), Exact = true },
            Spawns = [new() { Template = "Wolf" }] };
        var looked = false;
        var spawned = 0;
        try
        {
            QuestPlaces.GroundForTests = () =>
            {
                looked = true;
                QuestPlaces.WorldStarted();
                return Task.FromResult<WorldPosition?>(null);
            };
            QuestPlaces.SpawnForTests = _ => { spawned++; return Task.FromResult(new EntityId(92614)); };
            QuestPlaces.EnterStep(q, QuestHolder.World, new() { StepId = step.Id }, step);
            Assert.True(looked);
            Assert.Equal(0, spawned);
        }
        finally
        {
            QuestPlaces.GroundForTests = null;
            QuestPlaces.SpawnForTests = null;
            QuestPlaces.WorldStarted();
        }
    }

    [Fact]
    public void A_second_spawn_cannot_start_after_the_first_one_changes_worlds()
    {
        var q = new QuestDefinition { Id = "wolves", ModId = "test" };
        var step = new QuestStep { Id = "pack", NoMarker = true, Site = new() { At = new WorldPosition(1, 2, 3), Exact = true },
            Spawns = [new() { Template = "Wolf" }, new() { Template = "Bear" }] };
        var phase = Lifecycle.Phase;
        var spawned = new List<string>();
        try
        {
            QuestPlaces.SpawnForTests = template =>
            {
                spawned.Add(template);
                Lifecycle.Phase = ServerPhase.Booting;
                QuestPlaces.WorldStarted();
                return Task.FromResult(new EntityId(92617));
            };
            QuestPlaces.EnterStep(q, QuestHolder.World, new() { StepId = step.Id }, step);
            Assert.Equal(["Wolf"], spawned);
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            Lifecycle.Phase = phase;
            QuestPlaces.WorldStarted();
        }
    }

    [Fact]
    public void Each_creature_counts_once_even_if_a_body_is_removed_before_a_late_death()
    {
        ulong serial = 7;
        QuestObjectives.SerialOverride = _ => serial;
        try
        {
            var id = new EntityId(92601);
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
            Assert.False(QuestObjectives.FirstEnd(id, destroy: false));
            serial++;
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
            Assert.False(QuestObjectives.FirstEnd(id, destroy: true));
            Assert.False(QuestObjectives.FirstEnd(id, destroy: false));
            serial++;
            Assert.True(QuestObjectives.FirstEnd(id, destroy: true));
            Assert.False(QuestObjectives.FirstEnd(id, destroy: false));
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
        }
    }

    [Fact]
    public void A_new_world_has_neither_the_last_worlds_deaths_nor_its_counted_kills()
    {
        QuestObjectives.SerialOverride = _ => 0;
        try
        {
            var id = new EntityId(92611);
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
            QuestPlaces.NoteDeathForTests(id);
            QuestPlaces.WorldStarted();
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
            Assert.False(QuestPlaces.KnownDead(id));
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
            QuestPlaces.WorldStarted();
        }
    }

    [Fact]
    public void A_creature_that_took_another_ones_id_is_not_the_encounters()
    {
        ulong serial = 7;
        QuestObjectives.SerialOverride = _ => serial;
        try
        {
            var saved = QuestObjectives.Capture(new EntityId(92612));
            Assert.False(QuestObjectives.Replaced(saved));
            serial++;
            Assert.True(QuestObjectives.Replaced(saved));
            serial = 0;  // nothing to tell them apart by: taken as the same, as before
            Assert.False(QuestObjectives.Replaced(saved));
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
        }
    }
}
