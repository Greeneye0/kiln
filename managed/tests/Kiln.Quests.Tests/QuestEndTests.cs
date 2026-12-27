// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.QuestsTests;

[Collection("Flame service")] // encounter lists, serials and the server phase are process-wide
public sealed class QuestEndTests
{
    [Theory]
    [InlineData(7, 7, 1, false)]
    [InlineData(7, 8, 0, false)]
    [InlineData(7, 0, 0, false)]
    [InlineData(0, 8, 0, false)]
    [InlineData(7, 7, 1, true)]
    [InlineData(7, 8, 0, true)]
    [InlineData(7, 0, 0, true)]
    [InlineData(0, 8, 0, true)]
    public void Ending_an_encounter_removes_only_its_confirmed_creature(int atSpawn, int atEnd, int expected, bool parked)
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
            if (parked)
            {
                QuestPlaces.Removed(q);
                QuestPlaces.SweepParked();
            }
            else QuestPlaces.LeaveStep(q, QuestHolder.World, step);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_world_never_loses_a_matching_creature_to_an_old_encounter(bool parked)
    {
        var q = new QuestDefinition { Id = "wolves", ModId = "test" };
        var step = new QuestStep { Id = "pack", Spawns = [new() { Template = "Wolf" }] };
        var phase = Lifecycle.Phase;
        var removed = 0;
        try
        {
            QuestObjectives.SerialOverride = _ => 7;
            QuestPlaces.RemoveForTests = _ => { removed++; return true; };
            QuestPlaces.AddEncounterForTests(q, step, 0, QuestHolder.World, new() { StepId = step.Id }, new EntityId(92615));
            if (parked) QuestPlaces.Removed(q);
            Lifecycle.Phase = ServerPhase.Booting; // before the new world's WorldStarted clears the lists
            if (parked) QuestPlaces.SweepParked();
            else QuestPlaces.LeaveStep(q, QuestHolder.World, step);
            Assert.Equal(0, removed);
        }
        finally
        {
            Lifecycle.Phase = phase;
            QuestPlaces.RemoveForTests = null;
            QuestObjectives.SerialOverride = null;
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
}
