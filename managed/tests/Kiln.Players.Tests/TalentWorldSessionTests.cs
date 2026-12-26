// SPDX-License-Identifier: MIT
// The talent effects running per player are the world's: kept into the next world of the same process (a host back to
// the menu, then another world), the host's entity id there counted as already applied (callback effects never ran) and an
// old effect id that another entity has now was never restarted and, at a respec or a leave, destroyed that entity.
using System.Collections;
using System.Reflection;
using Kiln;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("skills runtime")]
public sealed class TalentWorldSessionTests
{
    [Fact]
    public void A_new_world_starts_without_the_last_worlds_talent_effects()
    {
        var active = (IDictionary)typeof(Skills).GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        lock (Skills.Gate)
        {
            Skills.NewWorld(1000);
            active[(1u, "t.test", "n")] = new Skills.ActiveNode { Level = 2 };
            Assert.False(Skills.NewWorld(1000));  // the same world: kept
            Assert.Equal(1, active.Count);
            Assert.True(Skills.NewWorld(1001));   // the next one: nothing of the last is applied there
            Assert.Equal(0, active.Count);
        }
    }
}
