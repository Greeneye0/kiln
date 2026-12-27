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

    [Fact]
    public void A_holder_without_ids_whose_id_another_entity_got_starts_with_no_levels()
    {
        // talent state of a holder kiln.players does not know is kept by its entity id for the session: the next entity
        // given that id inherited the levels
        var e = new Skills.Entry { Tree = new TalentTree { Id = "ephemeral.test" } };
        var holder = new TalentHolder(0, new EntityId(0x7777));
        ulong serial = 7;
        Skills.SerialOverride = _ => serial;
        try
        {
            lock (Skills.Gate)
            {
                Skills.StateOf(e, holder).Levels["n"] = 2;
                Assert.Equal(2, Skills.StateOf(e, holder).Levels["n"]);  // the same entity: kept
                serial = 8;                                                // another one has the id now
                Assert.Empty(Skills.StateOf(e, holder).Levels);
            }
        }
        finally
        {
            Skills.SerialOverride = null;
        }
    }

    [Fact]
    public void The_first_read_of_a_world_and_a_reused_holder_drop_the_previous_effects()
    {
        var active = (IDictionary)typeof(Skills).GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var e = new Skills.Entry { Tree = new TalentTree { Id = "ephemeral.reused" } };
        var holder = new TalentHolder(0, new EntityId(0x7788));
        var key = (holder.Entity.Value, e.Tree.Id, "n");
        ulong serial = 7;
        lock (Skills.Gate)
        {
            Skills.SerialOverride = _ => serial;
            try
            {
                Skills.NewWorld(Lifecycle.ServerSession + 1);
                active[key] = new Skills.ActiveNode { Level = 1 };
                var state = Skills.StateOf(e, holder);
                Assert.False(active.Contains(key));
                active[key] = new Skills.ActiveNode { Level = 1 };
                Assert.Same(state, Skills.StateOf(e, holder));
                Assert.True(active.Contains(key));
                serial++;
                Assert.NotSame(state, Skills.StateOf(e, holder));
                Assert.False(active.Contains(key));
            }
            finally
            {
                Skills.SerialOverride = null;
                active.Remove(key);
                Skills.NewWorld(Lifecycle.ServerSession);
            }
        }
    }
}
