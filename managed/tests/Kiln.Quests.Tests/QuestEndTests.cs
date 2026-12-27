// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.QuestsTests;

public sealed class QuestEndTests
{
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
