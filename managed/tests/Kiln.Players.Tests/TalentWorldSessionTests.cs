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
    private sealed class TickBackend : IKilnBackend
    {
        public string Version => "1.0.0";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void A_replaced_tree_releases_its_effects_outside_the_registry_lock_only_once()
    {
        var backend = Backend.Current;
        var dir = Path.GetTempPath();
        var active = (IDictionary)typeof(Skills).GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var tree = new TalentTree { Id = "replace.effects" };
        var key = (25u, tree.Id, "n");
        var before = HostAccess.CreateContext(new ModInfo("before", "Before", "1", dir), 9456, dir);
        var after = HostAccess.CreateContext(new ModInfo("after", "After", "1", dir), 9457, dir);
        try
        {
            Backend.Current = new TickBackend();
            SkillsInternals.RunAs(before, () =>
            {
                Skills.NewWorld(Lifecycle.ServerSession);
                Skills.Register(tree);
                bool? underLock = null;
                var node = new Skills.ActiveNode { Level = 1 };
                node.Effects.Add(new Skills.ActiveEffect
                {
                    Effect = new CallbackEffect(_ => { }, _ => underLock = Monitor.IsEntered(Skills.Gate)),
                    Context = new TalentContext(tree, new TalentNode { Id = "n" }, new TalentHolder(0, new EntityId(25)), 1),
                });
                active[key] = node;
                SkillsInternals.RunAs(after, () => Skills.Register(new TalentTree { Id = tree.Id }));
                Assert.False(underLock);
                active[key] = new Skills.ActiveNode { Level = 1 };
                before.Retire();
                Assert.True(active.Contains(key));
            });
        }
        finally
        {
            active.Remove(key);
            before.Retire();
            after.Retire();
            Backend.Current = backend;
        }
    }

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
    public void A_holder_out_of_the_loaded_area_keeps_levels_until_a_different_body_is_seen()
    {
        var e = new Skills.Entry { Tree = new TalentTree { Id = "holder.return" } };
        var holder = new TalentHolder(0, new EntityId(0x7779));
        ulong serial = 7;
        Skills.SerialOverride = _ => serial;
        try
        {
            Skills.StateOf(e, holder).Levels["n"] = 2;
            serial = 0;
            Skills.MaintainEphemeral(e, _ => false);
            serial = 7;
            Assert.Equal(2, Skills.StateOf(e, holder).Levels["n"]);
            serial = 8;
            Skills.MaintainEphemeral(e, _ => true);
            Assert.Empty(Skills.StateOf(e, holder).Levels);
        }
        finally { Skills.SerialOverride = null; }
    }

    [Fact]
    public void A_player_who_gets_the_same_level_in_a_reused_slot_has_their_own_effects()
    {
        var active = (IDictionary)typeof(Skills).GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var e = new Skills.Entry { Tree = new TalentTree { Id = "same.level" } };
        var node = new TalentNode { Id = "n", Effects = [TalentEffect.Callback(_ => { })] };
        var id = new EntityId(3);
        var key = (id.Value, e.Tree.Id, node.Id);
        ulong serial = 7;
        Skills.SerialOverride = _ => serial;
        try
        {
            Skills.ApplyLevel(e, new TalentHolder(101, id), node, 1);
            var first = active[key];
            Assert.NotNull(first);
            serial++;
            Skills.ApplyLevel(e, new TalentHolder(102, id), node, 1);
            Assert.NotNull(active[key]);
            Assert.NotSame(first, active[key]);
        }
        finally
        {
            active.Remove(key);
            Skills.SerialOverride = null;
        }
    }

    [Fact]
    public void Reading_new_holders_levels_before_upkeep_also_expires_the_old_effect_and_keeps_the_new_levels()
    {
        var active = (IDictionary)typeof(Skills).GetField("Active", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var e = new Skills.Entry { Tree = new TalentTree { Id = "ephemeral.effect" } };
        var id = new EntityId(0x7778);
        var holder = new TalentHolder(0, id);
        var key = (id.Value, e.Tree.Id, "n");
        ulong serial = 7;
        Skills.SerialOverride = _ => serial;
        try
        {
            Skills.NewWorld(1003);
            Skills.StateOf(e, holder).Levels["n"] = 1;
            active[key] = new Skills.ActiveNode { Level = 1 };
            serial++;
            var fresh = Skills.StateOf(e, holder);
            Assert.Empty(fresh.Levels);
            Assert.False(active.Contains(key));
            fresh.Levels["n"] = 2;
            Skills.ApplyLevel(e, holder, new TalentNode { Id = "n" }, 2);
            Assert.Equal(2, Skills.StateOf(e, holder).Levels["n"]);
        }
        finally
        {
            active.Remove(key);
            Skills.SerialOverride = null;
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
}
