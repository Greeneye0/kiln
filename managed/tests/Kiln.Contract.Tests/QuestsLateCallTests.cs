// SPDX-License-Identifier: MIT
// Late calls into Kiln.Quests (Kiln 1.0, the late-call plan's R2 and R4): its caller helper (QuestsInternals.TryCaller and
// Register, behind Quests.Define, DefineNpc, RegisterAction, RegisterPredicate and Dialogues.Define) and the dispatcher that
// runs a mod's quest code (QuestsInternals.CallAs). A late call is code of a mod that already unloaded (its thread, a timer,
// an await) that still calls Kiln: it defines nothing, keeps nothing of the mod and subscribes nothing on the retired mod.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class QuestsLateCallTests : ContractTest
{
    public QuestsLateCallTests() => ModAttribution.ForgetLogged();

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "/mods/" + id), owner, ".");

    // the entries a registration left under the id, as the mod's ("mod:id") or as Kiln's own ("id")
    private static int Kept<T>(Dictionary<string, T> registry, string id)
    {
        lock (Quests.Gate) return registry.Keys.Count(k => k == id || k.EndsWith(":" + id, StringComparison.Ordinal));
    }

    private static QuestDefinition Errand(string id) => new()
    {
        Id = id,
        Scope = QuestScope.World,
        Steps = { new QuestStep { Id = "only", Objectives = { new QuestObjective { Kind = QuestObjectiveKind.Custom } } } },
    };

    [Fact]
    public void A_late_call_of_an_unloaded_mod_defines_no_quest_npc_or_dialogue()
    {
        var mod = NewMod("late-quests", 911);
        var quest = Errand("late-errand");
        var npc = new QuestNpcDefinition { Id = "late-hugo" };
        var dialogue = new DialogueDefinition { Id = "late-talk", Nodes = { ["start"] = new DialogueNode { Text = "Hello" } } };
        // each used to stay for good (the subscription that would remove it lands on the retired mod, or there is none for
        // Kiln's own) and to replace the next load's definition of the same id
        LateCalls.LateCall(mod, () => Quests.Define(quest), () => Kept(Quests.Registry, "late-errand"));
        LateCalls.LateCall(mod, () => Quests.DefineNpc(npc), () => Kept(Quests.NpcRegistry, "late-hugo"));
        LateCalls.LateCall(mod, () => Dialogues.Define(dialogue), () => Kept(Quests.DialogueRegistry, "late-talk"));
        Assert.Equal(0, Kept(Quests.Registry, "late-errand") + Kept(Quests.NpcRegistry, "late-hugo") + Kept(Quests.DialogueRegistry, "late-talk"));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_quest_action_or_predicate()
    {
        var mod = NewMod("late-named", 912);
        // by name and global: a late one used to replace the next load's, and the action ran as the dead mod
        LateCalls.LateCall(mod, () => Quests.RegisterAction("late-named.reward", _ => Task.CompletedTask),
            () => Quests.NamedAction("late-named.reward") is null ? 0 : 1);
        LateCalls.LateCall(mod, () => Quests.RegisterPredicate("late-named.ready", _ => true),
            () => Quests.NamedPredicate("late-named.ready") is null ? 0 : 1);
        Assert.Null(Quests.NamedAction("late-named.reward"));
        Assert.Null(Quests.NamedPredicate("late-named.ready"));
    }

    // Not a late call as such, but a leak that blocks the unload (the R2 review's note F1): an encounter (the creatures a
    // step spawns) held its quest's definition, with the mod's code in it, until the step moved on, which a removed quest's
    // step never does. The mod's unload now ends its quests' encounters; another quest's stay.
    [Fact]
    public void A_removed_quests_encounters_end_with_it_and_another_quests_stay()
    {
        var mod = NewMod("encounter-quests", 915);
        var other = NewMod("encounter-other", 916);
        var quest = Errand("encounter-errand");
        var kept = Errand("encounter-kept");
        HostAccess.Current = mod;
        Quests.Define(quest);
        HostAccess.Current = other;
        Quests.Define(kept);
        HostAccess.Current = null;
        var spec = new QuestSpawn { Template = "kiln-test-wolf" };
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], spec, QuestHolder.World, new QuestRecord { StepId = "only" });
        QuestPlaces.AddEncounterForTests(kept, kept.Steps[0], spec, QuestHolder.World, new QuestRecord { StepId = "only" });
        try
        {
            mod.Retire();
            Assert.Equal(0, QuestPlaces.EncountersOf(quest));
            Assert.Equal(1, QuestPlaces.EncountersOf(kept));
        }
        finally
        {
            other.Retire();
            Assert.Equal(0, QuestPlaces.EncountersOf(kept));
        }
    }

    private static QuestDefinition Hunt(string id) => new()
    {
        Id = id,
        Scope = QuestScope.World,
        Steps =
        {
            new QuestStep
            {
                Id = "only", Objectives = { new QuestObjective { Kind = QuestObjectiveKind.Custom } },
                Spawns = { new QuestSpawn { Template = "kiln-test-wolf", Count = 2 } },
            },
        },
    };

    // R3a review: a hot reload of a quest mod (its unload, then its next load's Define of the same quest) ended the step's
    // encounters with the definition, removing their creatures, and nothing showed the step again until the player came
    // back; 33.23 kept them going (holding the gone mod's code). The next load's definition takes them over now, with their
    // creatures. With no new definition by the next tick the creatures go, and the step stays parked (data only) until the
    // quest is defined again.
    [Fact]
    public void A_hot_reload_hands_a_quests_encounters_with_their_creatures_to_its_next_definition()
    {
        var first = NewMod("reload-quests", 917);
        var quest = Hunt("reload-hunt");
        HostAccess.Current = first;
        Quests.Define(quest);
        HostAccess.Current = null;
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var wolves = new[] { new EntityId(91701), new EntityId(91702) };
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, wolves);
        try
        {
            first.Retire();
            Assert.Equal(0, QuestPlaces.EncountersOf(quest));             // it holds the gone definition (and code) no more
            var next = NewMod("reload-quests", 918);
            var again = Hunt("reload-hunt");
            HostAccess.Current = next;
            Quests.Define(again);
            HostAccess.Current = null;
            Assert.Equal(quest.FullId, again.FullId);
            QuestPlaces.SweepParked();                                      // the next tick
            Assert.Equal(1, QuestPlaces.EncountersOf(again));
            Assert.Equal(wolves, QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            Assert.Empty(QuestPlaces.ParkedOf(again.FullId));

            next.Retire();                                                  // an unload with no next load
            QuestPlaces.SweepParked();
            Assert.Equal(0, QuestPlaces.EncountersOf(again));
            Assert.Empty(QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            var parked = QuestPlaces.ParkedOf(again.FullId);
            Assert.Contains(parked, p => p is { Holder: "world", Step: "only" });
            Assert.All(parked, p => Assert.Equal(0, p.Alive));              // removed (as far as the game had them)

            var later = NewMod("reload-quests", 919);                       // a later load: the encounter starts over (its
            HostAccess.Current = later;                                     // step shows again and fills it), never one
            Quests.Define(Hunt("reload-hunt"));                             // taken over with no creatures, which nothing
            HostAccess.Current = null;                                      // would fill again
            QuestPlaces.SweepParked();
            Assert.Equal(0, QuestPlaces.EncountersOf(Quests.Find(quest.FullId)!));
            Assert.Empty(QuestPlaces.ParkedOf(quest.FullId));
            later.Retire();
        }
        finally
        {
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // An encounter whose creatures had all died is taken over as it was: nothing the players killed comes back.
    [Fact]
    public void A_hot_reload_hands_an_encounter_whose_creatures_all_died_to_its_next_definition_as_it_was()
    {
        var first = NewMod("reload-dead", 920);
        var quest = Hunt("reload-dead-hunt");
        HostAccess.Current = first;
        Quests.Define(quest);
        HostAccess.Current = null;
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record);
        try
        {
            first.Retire();
            var next = NewMod("reload-dead", 921);
            var again = Hunt("reload-dead-hunt");
            HostAccess.Current = next;
            Quests.Define(again);
            HostAccess.Current = null;
            QuestPlaces.SweepParked();
            Assert.Equal(1, QuestPlaces.EncountersOf(again));
            Assert.Empty(QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            next.Retire();
            QuestPlaces.SweepParked();
        }
        finally
        {
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    [Fact]
    public void A_quest_action_of_an_unloaded_mod_runs_none_of_its_code_not_even_as_kiln()
    {
        var mod = NewMod("late-run", 913);
        var quest = Errand("late-run-errand");
        HostAccess.Current = mod;
        Quests.Define(quest);
        HostAccess.Current = null;
        mod.Retire();   // its quest goes; a sequence of its actions already running goes on (an await in one of them)
        var ran = 0;
        // what QuestActions runs for the sequence's next Code action: the quest's owner, then the dispatcher
        var run = QuestsInternals.CallAs(Quests.OwnerOf(quest), () => { ran++; return Task.CompletedTask; });
        Assert.Equal(0, ran);
        Assert.True(run.IsFaulted);   // the action fails as one whose mod is gone: its sequence notes it and goes on
        Assert.Contains("late-run has unloaded", run.Exception!.InnerException!.Message);
    }

    [Fact]
    public void A_quest_action_of_a_loaded_mod_still_runs_as_that_mod()
    {
        var mod = NewMod("live-run", 914);
        var quest = Errand("live-run-errand");
        HostAccess.Current = mod;
        Quests.Define(quest);
        HostAccess.Current = null;
        ModContext? seen = null;
        var run = QuestsInternals.CallAs(Quests.OwnerOf(quest), () => { seen = ModContext.CurrentMod; return Task.CompletedTask; });
        Assert.True(run.IsCompletedSuccessfully);
        Assert.Same(mod, seen);
        mod.Retire();
    }
}
