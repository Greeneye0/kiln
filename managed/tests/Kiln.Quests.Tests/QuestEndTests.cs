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
}
