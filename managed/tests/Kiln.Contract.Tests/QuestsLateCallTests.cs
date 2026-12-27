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

    private static void As(ModContext mod, Action call)
    {
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { call(); }
        finally { HostAccess.Current = outer; }
    }

    // The mod's own thread (a timer, the rest of an await): no mod on it, the flow of the mod that started it.
    private static void OnItsOwnThread(ModContext mod, Action call)
    {
        Exception? error = null;
        var flow = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() => error = Record.Exception(call)) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally { ModAttribution.Restore(flow); }
        Assert.Null(error);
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

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 C18): the retired instance's own Dialogues.Define (Kiln running the mod's
    // code as it unloads: the instance on the thread) checks the definition as 33.23 did and throws as there, then registers
    // nothing, logged once. 33.23 registered it, and nothing removed it. Code of the gone mod with no mod on the thread (its
    // own thread, a timer, an await) makes no check: it does nothing.
    [Fact]
    public void The_retired_instances_dialogue_gets_33_23s_check_and_then_registers_nothing()
    {
        var mod = NewMod("retired-talk", 937);
        var broken = new DialogueDefinition { Id = "retired-broken", Nodes = { ["start"] = new DialogueNode { Text = "Hi", Goto = "nowhere" } } };
        var thrown = new List<string>();
        LateCalls.LateCall(mod, () =>
        {
            try { Dialogues.Define(broken); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.Message); }
        }, () => Kept(Quests.DialogueRegistry, "retired-broken"), LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Equal(2, thrown.Count);
        Assert.All(thrown, m => Assert.Contains("goes to unknown node \"nowhere\"", m));
        LateCalls.LateCall(mod, () => Dialogues.Define(broken), () => Kept(Quests.DialogueRegistry, "retired-broken"), LateCallShapes.NullUnderFlow);
        var fine = new DialogueDefinition { Id = "retired-fine", Nodes = { ["start"] = new DialogueNode { Text = "Hi" } } };
        LateCalls.LateCall(mod, () => Dialogues.Define(fine), () => Kept(Quests.DialogueRegistry, "retired-fine"));
        lock (Backend.Lines)
            Assert.Single(Backend.Lines, l => l.Contains("retired-talk: Dialogues.Define was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
    }

    // R6 (the late-call plan's decision 3): a LIVE mod's RegisterAction and RegisterPredicate from its own thread (no mod on the
    // thread, off the tick) are the mod's, by the delegate it hands over or its flow: its unload removes them. Before, they
    // were Kiln's own and stayed for good, running the gone mod's code.
    [Fact]
    public void A_live_mods_named_action_and_predicate_from_its_own_thread_are_its_own()
    {
        Backend.TickThread = false;
        var mod = NewMod("thread-named", 938);
        var flow = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                Quests.RegisterAction("thread-named.reward", _ => Task.CompletedTask);
                Quests.RegisterPredicate("thread-named.ready", _ => true);
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally { ModAttribution.Restore(flow); }
        Assert.NotNull(Quests.NamedAction("thread-named.reward"));
        Assert.NotNull(Quests.NamedPredicate("thread-named.ready"));
        mod.Retire();
        Assert.Null(Quests.NamedAction("thread-named.reward"));
        Assert.Null(Quests.NamedPredicate("thread-named.ready"));
    }

    // 33.x gave a definition from a mod's own thread (often the rest of an await in OnLoad) its plain id: players' progress is
    // saved under it, and the baked journal entry and other mods name it. It keeps that id; what changed in 1.0 is that it is
    // the mod's and goes with it.
    [Fact]
    public void A_live_mods_definitions_from_its_own_thread_keep_their_33x_ids_and_go_when_it_unloads()
    {
        Backend.TickThread = false;
        var mod = NewMod("thread-quests", 941);
        QuestDefinition quest = Errand("own-errand"), ticked = Errand("tick-errand");
        var npc = new QuestNpcDefinition { Id = "own-hugo" };
        var dialogue = new DialogueDefinition { Id = "own-talk", Nodes = { ["start"] = new DialogueNode { Text = "Hello" } } };
        OnItsOwnThread(mod, () =>
        {
            Quests.Define(quest);
            Quests.DefineNpc(npc);
            Dialogues.Define(dialogue);
        });
        Backend.TickThread = true;
        As(mod, () => Quests.Define(ticked));
        Assert.Equal(["own-errand", "own-hugo", "own-talk", "thread-quests:tick-errand"], [quest.FullId, npc.FullId, dialogue.FullId, ticked.FullId]);
        lock (Quests.Gate)
        {
            Assert.Same(mod, Quests.Registry["own-errand"].Owner);
            Assert.Same(mod, Quests.NpcRegistry["own-hugo"].Owner);
            Assert.Same(mod, Quests.DialogueRegistry["own-talk"].Owner);
        }
        mod.Retire();
        Assert.Equal(0, Kept(Quests.Registry, "own-errand") + Kept(Quests.NpcRegistry, "own-hugo") + Kept(Quests.DialogueRegistry, "own-talk") +
                        Kept(Quests.Registry, "tick-errand"));
    }

    // Those plain ids are shared by every mod that defines from its own thread, and the later definition replaces the
    // earlier one. The earlier mod's unload must not take the later one's with it.
    [Fact]
    public void A_mods_unload_leaves_another_mods_definition_of_the_same_plain_id()
    {
        Backend.TickThread = false;
        var first = NewMod("same-first", 942);
        var second = NewMod("same-second", 943);
        foreach (var mod in new[] { first, second })
            OnItsOwnThread(mod, () =>
            {
                Quests.Define(Errand("same-errand"));
                Quests.DefineNpc(new QuestNpcDefinition { Id = "same-hugo" });
                Dialogues.Define(new DialogueDefinition { Id = "same-talk", Nodes = { ["start"] = new DialogueNode { Text = "Hello" } } });
            });
        Backend.TickThread = true;
        first.Retire();
        lock (Quests.Gate)
        {
            Assert.Same(second, Quests.Registry["same-errand"].Owner);
            Assert.Same(second, Quests.NpcRegistry["same-hugo"].Owner);
            Assert.Same(second, Quests.DialogueRegistry["same-talk"].Owner);
        }
        second.Retire();
        Assert.Equal(0, Kept(Quests.Registry, "same-errand") + Kept(Quests.NpcRegistry, "same-hugo") + Kept(Quests.DialogueRegistry, "same-talk"));
    }

    // R6: a named predicate of a mod that is gone but whose registrations stay (a boot author after its OnBoot) is not run: a
    // condition naming it reads as one nothing registered, logged once, as a named action of a gone mod already was
    // (CallAs). Before, its code ran.
    [Fact]
    public void A_gone_boot_authors_named_predicate_is_not_run()
    {
        var boot = NewMod("boot-pred", 939);
        var ran = 0;
        HostAccess.Current = boot;
        try { Quests.RegisterPredicate("boot-pred.ready", _ => { ran++; return true; }); }
        finally { HostAccess.Current = null; }
        Assert.NotNull(Quests.NamedPredicate("boot-pred.ready"));
        boot.EndBoot();
        Assert.Null(Quests.NamedPredicate("boot-pred.ready"));
        Assert.Null(Quests.NamedPredicate("boot-pred.ready"));
        Assert.Equal(0, ran);
        lock (Backend.Lines)
            Assert.Single(Backend.Lines, l => l.Contains("boot-pred: its Quests.RegisterPredicate was skipped", StringComparison.Ordinal));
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

    private static QuestDefinition Hunt(string id, string creature = "kiln-test-wolf") => new()
    {
        Id = id,
        Scope = QuestScope.World,
        Steps =
        {
            new QuestStep
            {
                Id = "only", Objectives = { new QuestObjective { Kind = QuestObjectiveKind.Custom } },
                Spawns = { new QuestSpawn { Template = creature, Count = 2 } },
            },
        },
    };

    // Defines quest as mod's, as its OnLoad does.
    private static void DefineAs(ModContext mod, QuestDefinition quest)
    {
        HostAccess.Current = mod;
        try { Quests.Define(quest); }
        finally { HostAccess.Current = null; }
    }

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

    // R3a second review: the creature a step's spawn was still making when its quest was removed (Fill awaits the game's spawn)
    // went into the removed encounter, which nothing lists or ends: it stayed in the world with no quest, and the next
    // definition's encounter, missing it, spawned another. 33.23 kept that encounter going, so the creature was its. It goes to
    // the encounter that took the step over now, and that encounter checks its creatures once the spawn is done.
    [Fact]
    public void A_new_world_has_neither_the_last_worlds_deaths_nor_its_counted_kills()
    {
        var id = new EntityId(92611);
        QuestObjectives.SerialOverride = _ => 0;
        try
        {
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
    public void A_parked_encounter_never_removes_the_next_creature_in_the_slot()
    {
        var first = NewMod("park-reuse", 936);
        var quest = Hunt("park-reuse-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var old = new EntityId(93601);
        var removed = new List<EntityId>();
        QuestPlaces.RemoveForTests = id => { removed.Add(id); return true; };
        ulong serial = 7;
        QuestObjectives.SerialOverride = _ => serial;
        try
        {
            QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, old);
            first.Retire();
            serial++;
            var second = NewMod("park-reuse", 937);
            var again = Hunt("park-reuse-hunt");
            DefineAs(second, again);
            QuestPlaces.AddEncounterForTests(again, again.Steps[0], 0, QuestHolder.World, record, new EntityId(93602));
            second.Retire();
            Assert.DoesNotContain(old, removed);
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
            QuestPlaces.RemoveForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
            QuestPlaces.SweepParked();
        }
    }

    [Fact]
    public void A_creature_an_encounter_spawns_under_the_id_of_one_that_died_is_not_taken_as_dead()
    {
        // every creature death was kept by id (up to 4096): the encounter's next creature given a dead one's id counted as
        // died at its first check, another was spawned, and the live one was left behind with nothing to remove it
        var quest = Hunt("reused-id-hunt");
        DefineAs(NewMod("reused-id", 925), quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var reused = new EntityId(92501);
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, new EntityId(92502));  // owes 2, holds 1
        QuestPlaces.NoteDeathForTests(reused);                       // a creature with that id died before
        QuestPlaces.SpawnForTests = _ => Task.FromResult(reused);
        try
        {
            var fill = QuestPlaces.FillForTests(quest, QuestHolder.World);
            QuestTick.Drain();
            Assert.True(fill.IsCompletedSuccessfully);
            Assert.Contains(reused, QuestPlaces.AliveOf(quest.FullId, "only", QuestHolder.World.Key));
            Assert.False(QuestPlaces.KnownDead(reused));
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    [Fact]
    public void A_kill_of_a_creature_under_the_id_of_one_counted_before_counts()
    {
        // a kill counted once per entity id (up to 4096): the next creature given that id counted nothing when killed
        ulong serial = 7;
        QuestObjectives.SerialOverride = _ => serial;
        try
        {
            var id = new EntityId(92601);
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
            Assert.False(QuestObjectives.FirstEnd(id, destroy: false));   // the same death reported twice
            Assert.False(QuestObjectives.FirstEnd(id, destroy: true));    // and its body going: counted already
            Assert.False(QuestObjectives.FirstEnd(id, destroy: false));   // a late duplicate of the same death
            serial = 8;                                                   // another creature got the id
            Assert.True(QuestObjectives.FirstEnd(id, destroy: false));
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
        }
    }

    [Fact]
    public void A_spawn_still_running_when_its_quest_is_removed_hands_its_creature_to_the_next_definition()
    {
        var first = NewMod("reload-filling", 923);
        var quest = Hunt("reload-filling-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var wolf = new EntityId(92301);
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, wolf);   // owes 2, holds 1
        var spawning = new TaskCompletionSource<EntityId>();
        QuestPlaces.SpawnForTests = _ => spawning.Task;
        try
        {
            var fill = QuestPlaces.FillForTests(quest, QuestHolder.World);  // the second wolf: still spawning
            first.Retire();                                                  // a hot reload: the unload, then the next load
            var again = Hunt("reload-filling-hunt");
            DefineAs(NewMod("reload-filling", 924), again);
            QuestPlaces.SweepParked();                                       // the next tick: taken over while it spawns
            Assert.Equal(new[] { wolf }, QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            var late = new EntityId(92302);
            spawning.SetResult(late);
            QuestTick.Drain();                                               // the spawn's continuation, on the tick
            Assert.True(fill.IsCompletedSuccessfully);
            Assert.Equal(new[] { wolf, late }, QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            Assert.False(QuestPlaces.Holds(quest));
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a third review: a second hot reload while that spawn still ran parked the encounter that had taken the step over, and
    // the third definition's took it over in turn, still waiting for the spawn. The spawn's end looked one takeover deep: it
    // dropped the creature (the second encounter was no longer listed) and never told the third one, which then neither checked
    // nor filled again for the rest of the session (33.23 kept the one encounter going). The creature follows every takeover
    // now, and the encounter holding the step checks again.
    [Fact]
    public void A_spawn_running_across_two_hot_reloads_hands_its_creature_to_the_last_definition()
    {
        var first = NewMod("reload-twice", 929);
        var quest = Hunt("reload-twice-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var wolf = new EntityId(92901);
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, wolf);   // owes 2, holds 1
        var spawning = new TaskCompletionSource<EntityId>();
        QuestPlaces.SpawnForTests = _ => spawning.Task;
        try
        {
            var fill = QuestPlaces.FillForTests(quest, QuestHolder.World);  // the second wolf: still spawning
            first.Retire();                                                  // a hot reload
            var second = NewMod("reload-twice", 930);
            var again = Hunt("reload-twice-hunt");
            DefineAs(second, again);
            QuestPlaces.SweepParked();                                       // taken over while it spawns
            second.Retire();                                                 // and another, before the spawn is done
            var third = Hunt("reload-twice-hunt");
            var last = NewMod("reload-twice", 931);
            DefineAs(last, third);
            QuestPlaces.SweepParked();
            Assert.Equal(new[] { wolf }, QuestPlaces.AliveOf(third.FullId, "only", QuestHolder.World.Key));
            Assert.True(QuestPlaces.FillingFor(third, QuestHolder.World));  // it waits for the spawn
            var late = new EntityId(92902);
            spawning.SetResult(late);
            QuestTick.Drain();                                               // the spawn's continuation, on the tick
            Assert.True(fill.IsCompletedSuccessfully);
            Assert.Equal(new[] { wolf, late }, QuestPlaces.AliveOf(third.FullId, "only", QuestHolder.World.Key));
            Assert.False(QuestPlaces.FillingFor(third, QuestHolder.World));  // and checks its creatures again
            Assert.False(QuestPlaces.Holds(quest));
            Assert.False(QuestPlaces.Holds(again));
            last.Retire();
            QuestPlaces.SweepParked();
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R6 (the R3a review 4 note on Fill's catch): a spawn that fails after a hot reload took its step over counted the
    // attempt on the gone encounter only, so the taker could retry once more than the spawn's Retries. 33.23 counted it on its
    // one encounter; so does the taker now.
    [Fact]
    public void A_spawn_that_fails_after_a_hot_reload_counts_its_attempt_on_the_encounter_that_took_it_over()
    {
        var first = NewMod("reload-fails", 932);
        var quest = Hunt("reload-fails-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, new EntityId(93201));  // owes 2, holds 1
        var spawning = new TaskCompletionSource<EntityId>();
        QuestPlaces.SpawnForTests = _ => spawning.Task;
        try
        {
            var fill = QuestPlaces.FillForTests(quest, QuestHolder.World);
            first.Retire();
            var second = NewMod("reload-fails", 933);
            var again = Hunt("reload-fails-hunt");
            DefineAs(second, again);
            QuestPlaces.SweepParked();                                       // taken over while it spawns
            Assert.Equal(0, QuestPlaces.AttemptsOf(again, QuestHolder.World));
            spawning.SetException(new InvalidOperationException("no room for it here"));
            QuestTick.Drain();
            Assert.True(fill.IsCompletedSuccessfully);
            Assert.Equal(1, QuestPlaces.AttemptsOf(again, QuestHolder.World));
            Assert.False(QuestPlaces.FillingFor(again, QuestHolder.World));
            second.Retire();
            QuestPlaces.SweepParked();
        }
        finally
        {
            QuestPlaces.SpawnForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R6 (the R3a review 3 note on Park's de-duplication): a step parked twice before the next quests tick (an unload, a load
    // whose definition holds an encounter again, and another unload) dropped the first parked entry with its creatures still
    // in the world, which nothing removed. The replaced entry's creatures are removed now; the newer entry keeps its own.
    [Fact]
    public void A_step_parked_twice_in_one_tick_removes_the_replaced_entrys_creatures()
    {
        var first = NewMod("park-twice", 934);
        var quest = Hunt("park-twice-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var old = new[] { new EntityId(93401), new EntityId(93402) };
        var removed = new List<EntityId>();
        QuestPlaces.RemoveForTests = id => { removed.Add(id); return true; };
        QuestObjectives.SerialOverride = id => id.Value;
        try
        {
            QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, old);
            first.Retire();                                                  // parked, with its two creatures
            var second = NewMod("park-twice", 935);
            var again = Hunt("park-twice-hunt");
            DefineAs(second, again);                                         // no quests tick in between
            var fresh = new EntityId(93403);
            QuestPlaces.AddEncounterForTests(again, again.Steps[0], 0, QuestHolder.World, record, fresh);
            second.Retire();                                                 // parked again, the same quest, step and spawn
            Assert.Equal(old, removed);
            Assert.Equal([(QuestHolder.World.Key, "only", 0, 1)], QuestPlaces.ParkedOf(quest.FullId));
            QuestPlaces.SweepParked();
        }
        finally
        {
            QuestObjectives.SerialOverride = null;
            QuestPlaces.RemoveForTests = null;
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a second review: a step of the removed definition shown afterwards (an action sequence of the gone mod still running
    // moves the step on, or a Show that was looking for the place resumes) started waiting or an encounter with that definition,
    // holding it (and the mod's code) again. It is parked instead, for the next definition to show.
    [Fact]
    public void A_step_of_a_removed_quest_shown_afterwards_is_parked_and_holds_nothing_of_it()
    {
        var first = NewMod("reload-shown", 925);
        var quest = Hunt("reload-shown-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        try
        {
            first.Retire();
            QuestPlaces.EnterStep(quest, QuestHolder.World, record, quest.Steps[0]);
            for (var i = 0; i < 3; i++) QuestTick.Drain();
            Assert.False(QuestPlaces.Holds(quest));
            Assert.Contains(QuestPlaces.ParkedOf(quest.FullId), p => p is { Holder: "world", Step: "only", Spawn: -1 });
        }
        finally
        {
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a third review: Define marked its definition as shown again (QuestPlaces.Defined) before it asked whether the mod was
    // still there. A Define of the same definition object that its mod's unload had let go of, refused because the mod went
    // in between (TryCaller passed, the unload came, Register found the mod gone), took the mark away: a step of it shown
    // afterwards held the definition (and the gone mod's code) again. Only a definition that is added is marked shown now.
    [Fact]
    public void A_definition_refused_because_its_mod_went_stays_let_go_of()
    {
        var mod = NewMod("refused-shown", 932);
        var quest = Hunt("refused-shown-hunt");
        DefineAs(mod, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        try
        {
            mod.Retire();
            // Define's add as it runs after TryCaller passed and the unload came: Register refuses (the mod is gone)
            var add = typeof(Quests).GetMethod("Add", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            Assert.Same(quest, add.Invoke(null, [quest, mod, false]));
            Assert.Null(Quests.Find(quest.FullId));
            QuestPlaces.EnterStep(quest, QuestHolder.World, record, quest.Steps[0]);
            for (var i = 0; i < 3; i++) QuestTick.Drain();
            Assert.False(QuestPlaces.Holds(quest));
        }
        finally
        {
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a fourth review: the other half of that. A definition object its mod's unload let go of, defined again by a mod that
    // is loaded (the same object, kept by a library or a static that outlived the unload), is shown as any other: the mark
    // goes when the definition is added, so its step waits for its place instead of being parked for a next definition.
    [Fact]
    public void A_definition_let_go_of_and_defined_again_by_a_loaded_mod_is_shown_again()
    {
        var first = NewMod("redefined-shown", 933);
        var quest = Hunt("redefined-shown-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        var next = NewMod("redefined-shown", 934);
        try
        {
            first.Retire();          // its unload lets go of the definition
            DefineAs(next, quest);   // the next load defines the same object again
            Assert.Same(quest, Quests.Find(quest.FullId));
            QuestPlaces.EnterStep(quest, QuestHolder.World, record, quest.Steps[0]);
            for (var i = 0; i < 3; i++) QuestTick.Drain();
            Assert.True(QuestPlaces.Holds(quest));   // it waits for its place (no player to search around here)
            Assert.Empty(QuestPlaces.ParkedOf(quest.FullId));
        }
        finally
        {
            next.Retire();
            QuestPlaces.SweepParked();
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a second review: a hot reload whose step now spawns another creature took the old creatures over as the new spawn's.
    // The encounter starts over with the new creature instead (the old ones are removed).
    [Fact]
    public void A_hot_reload_that_changes_a_spawns_creature_starts_its_encounter_over()
    {
        var first = NewMod("reload-creature", 926);
        var quest = Hunt("reload-creature-hunt");
        DefineAs(first, quest);
        var book = Quests.BookOf(QuestHolder.World);
        var record = new QuestRecord { StepId = "only" };
        book.Quests[quest.FullId] = record;
        QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, record, new EntityId(92601));
        try
        {
            first.Retire();
            var again = Hunt("reload-creature-hunt", "kiln-test-bear");
            DefineAs(NewMod("reload-creature", 927), again);
            QuestPlaces.SweepParked();
            Assert.Equal(0, QuestPlaces.EncountersOf(again));
            Assert.Empty(QuestPlaces.AliveOf(again.FullId, "only", QuestHolder.World.Key));
            Assert.Empty(QuestPlaces.ParkedOf(again.FullId));
        }
        finally
        {
            book.Quests.Remove(quest.FullId);
            HostAccess.Current = null;
        }
    }

    // R3a second review: TryRegister's undo (the mod went while its definition was added) runs on the caller's thread, which
    // can be the mod's own worker while the tick runs its unload. Letting go of the places there read and changed the tick's
    // lists from that thread (a "collection was modified" throw on it, or a torn list). The undo leaves them to the next tick.
    [Fact]
    public void A_definition_undone_on_the_callers_thread_lets_go_of_its_places_at_the_next_tick()
    {
        Quests.EnsureStarted();
        var mod = NewMod("undo-quests", 928);
        var quest = Hunt("undo-hunt");
        QuestDefinition? answer = null;
        Exception? threw = null;
        var worker = new Thread(() =>
        {
            HostAccess.Current = mod;
            try { answer = Quests.Define(quest); }
            catch (Exception e) { threw = e; }
            finally { HostAccess.Current = null; }
        });
        lock (Quests.Gate)  // the add waits here, once Define subscribed its cleanup
        {
            worker.Start();
            Assert.True(SpinWait.SpinUntil(() => mod.RetiringHandlers > 0, 10_000));
            mod.Retire();   // the unload: its cleanup finds nothing added yet
            // an encounter of the definition the tick made meanwhile: only the undo can let go of it
            QuestPlaces.AddEncounterForTests(quest, quest.Steps[0], 0, QuestHolder.World, new QuestRecord { StepId = "only" }, new EntityId(92801));
        }
        Assert.True(worker.Join(10_000));
        Assert.Null(threw);
        Assert.Same(quest, answer);
        Assert.Null(Quests.Find(quest.FullId));
        Assert.Equal(1, QuestPlaces.EncountersOf(quest));  // the worker left the tick's lists alone
        QuestTick.Drain();                                  // the next tick
        Assert.Equal(0, QuestPlaces.EncountersOf(quest));
        QuestPlaces.SweepParked();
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
