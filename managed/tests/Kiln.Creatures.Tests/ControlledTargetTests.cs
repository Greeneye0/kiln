// SPDX-License-Identifier: MIT
// CreatureRef.ControlledTarget (since 1.0; the read of CreatureCommands.ControlTarget, API contract section 5) over a fake
// kiln.creatures control_target row that answers as the native one does (native/services/creatures/tests/
// control_target_test.cpp runs the real one): a ControlTarget reads back at once as pending, then as the game's own field;
// a release, a despawned target and a creature without ControlCombatTarget read null, and so do a joined client and the
// late call of a mod that already unloaded. An older kiln.creatures and a build without the field name kiln.creatures.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]  // puts a table of its own in CreaturesNative, as UnreadableValueTests does
public sealed unsafe class ControlledTargetTests
{
    // the fake row's state: the game's ControlCombatTarget.targetId per creature and the commands it has not read yet
    private static readonly Dictionary<uint, uint> Field = new(), Queued = new();
    private static readonly HashSet<uint> NoComponent = [], Despawned = [];
    private static readonly List<(uint Kind, uint Entity, uint Target)> Sent = [];
    private static int _answer, _reads;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSend(CreaturesNative.Command* c)
    {
        Sent.Add((c->Kind, c->Entity, c->Target));
        if (c->Kind == CreaturesNative.CmdControl) Queued[c->Entity] = c->Target;
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeControlTarget(uint e, ControlTargetNative.Out* o)
    {
        _reads++;
        if (_answer != CreaturesNative.Ok) return _answer;
        if (o == null || o->Size < (uint)sizeof(ControlTargetNative.Out)) return CreaturesNative.InvalidArgument;
        o->Target = 0;
        o->Flags = 0;
        if (NoComponent.Contains(e)) return CreaturesNative.Ok;  // the game ignores ControlTarget there: never pending
        o->Flags = ControlTargetNative.Holds;
        o->Target = Field.GetValueOrDefault(e);
        if (Queued.TryGetValue(e, out var q) && q != o->Target)  // pending while the game's field does not name it
        {
            o->Target = q;
            o->Flags |= ControlTargetNative.Pending;
        }
        if (o->Target != 0 && Despawned.Contains(o->Target))
        {
            o->Target = 0;
            o->Flags |= ControlTargetNative.Gone;
        }
        return CreaturesNative.Ok;
    }

    // control_combat_target in the next sim step: the last command of each controller with the component becomes its field
    private static void GameReads()
    {
        foreach (var (e, t) in Queued)
            if (!NoComponent.Contains(e))
                Field[e] = t;
        Queued.Clear();
    }

    private static void WithFakeRow(Action<KilnHarness> run, int answer = CreaturesNative.Ok, bool older = false)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var size = older ? sizeof(TargetForgetNative.Table) : sizeof(ControlTargetNative.Table);
        var table = (ControlTargetNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ControlTargetNative.Table));
        ((uint*)table)[0] = (uint)size;
        ((uint*)table)[1] = 1;
        ((CreaturesNative.Table*)table)->SendCommand = &FakeSend;
        if (!older) table->ControlTarget = &FakeControlTarget;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Field.Clear();
        Queued.Clear();
        NoComponent.Clear();
        Despawned.Clear();
        Sent.Clear();
        _answer = answer;
        _reads = 0;
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            run(kiln);
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
        }
    }

    private static EntityId SpawnOne(KilnHarness kiln, Guid template, float x)
    {
        var spawned = kiln.Run(() => Spawn.Entity(template, new WorldPosition(x, 0, 10)));
        kiln.Step();
        return spawned.Result;
    }

    private static ModContext TestMod(string id) =>
        new(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath());

    [Fact]
    public void A_control_target_reads_back_at_once_as_pending_and_then_as_the_games_field()
    {
        WithFakeRow(kiln =>
        {
            var vukah = kiln.Spawned.AddTemplate("Enemy_Test_Vukah", TemplateKind.Creature, "Vukah");
            var wolf = kiln.Spawned.AddTemplate("Animal_Test_Wolf", TemplateKind.Creature, "Wolf");
            var controller = SpawnOne(kiln, vukah, 10);
            var target = SpawnOne(kiln, wolf, 20);

            Assert.Null(kiln.Run(() => Creatures.Of(controller).ControlledTarget));  // holds nothing yet
            var pending = kiln.Run(() =>
            {
                Creatures.Of(controller).Command.ControlTarget(target);
                return Creatures.Of(controller).ControlledTarget;  // the same tick: before the game read the event
            });
            Assert.Equal((CreaturesNative.CmdControl, controller.Value, target.Value), Assert.Single(Sent));
            Assert.NotNull(pending);
            Assert.Equal(controller, pending.Creature);
            Assert.Equal(target, pending.Target);
            Assert.True(pending.Pending);
            var name = kiln.Run(() => Spawn.Inspect(target)!.DisplayName);
            Assert.Equal(name, pending.DisplayName);
            Assert.False(string.IsNullOrEmpty(pending.DisplayName));
            Assert.Equal(kiln.Run(() => Spawn.Inspect(target)!.DisplayNameSource), pending.DisplayNameSource);

            GameReads();
            var applied = kiln.Run(() => Creatures.Of(controller).ControlledTarget);
            Assert.NotNull(applied);
            Assert.False(applied.Pending);
            Assert.Equal(pending with { Pending = false }, applied);  // the same answer, now from the game's field
        });
    }

    [Fact]
    public void A_command_for_the_target_the_game_already_holds_is_not_pending()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var target = kiln.Entities.Create(new WorldPosition(20, 0, 20));
            Field[e.Value] = target.Value;
            kiln.Run(() => Creatures.Of(e).Command.ControlTarget(target));
            var read = kiln.Run(() => Creatures.Of(e).ControlledTarget);
            Assert.NotNull(read);
            Assert.Equal(target, read.Target);
            Assert.False(read.Pending);  // the game's own field already names it
        });
    }

    [Fact]
    public void The_managed_row_matches_kiln_creatures_h()
    {
        // KilnCreaturesApi.control_target at 432, the table 440 bytes; KilnCreatureControlTarget 16 bytes (static_asserts there)
        Assert.Equal(440, sizeof(ControlTargetNative.Table));
        Assert.Equal(432, (int)Marshal.OffsetOf<ControlTargetNative.Table>(nameof(ControlTargetNative.Table.ControlTarget)));
        Assert.Equal(16, sizeof(ControlTargetNative.Out));
        Assert.Equal(8, (int)Marshal.OffsetOf<ControlTargetNative.Out>(nameof(ControlTargetNative.Out.Flags)));
    }

    [Fact]
    public void A_release_reads_null_pending_or_applied()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var target = kiln.Entities.Create(new WorldPosition(20, 0, 20));
            Field[e.Value] = target.Value;
            Assert.Equal(target, kiln.Run(() => Creatures.Of(e).ControlledTarget)?.Target);
            kiln.Run(() => Creatures.Of(e).Command.ControlTarget(EntityId.None));
            Assert.Null(kiln.Run(() => Creatures.Of(e).ControlledTarget));  // the pending release, not the old target
            GameReads();
            Assert.Null(kiln.Run(() => Creatures.Of(e).ControlledTarget));
        });
    }

    [Fact]
    public void A_despawned_target_reads_null()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            Field[e.Value] = 4242;
            Despawned.Add(4242);  // the game keeps its id until the controller's action changes
            Assert.Null(kiln.Run(() => Creatures.Of(e).ControlledTarget));
        });
    }

    [Fact]
    public void A_creature_without_the_component_takes_the_command_and_reads_null()
    {
        WithFakeRow(kiln =>
        {
            var villager = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var target = kiln.Entities.Create(new WorldPosition(20, 0, 20));
            NoComponent.Add(villager.Value);
            kiln.Run(() => Creatures.Of(villager).Command.ControlTarget(target));  // accepted as before 1.0: no refusal
            Assert.Single(Sent);
            Assert.Null(kiln.Run(() => Creatures.Of(villager).ControlledTarget));
            GameReads();
            Assert.Null(kiln.Run(() => Creatures.Of(villager).ControlledTarget));
        });
    }

    [Fact]
    public void A_target_kiln_spawn_cannot_name_is_named_from_its_id()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            Field[e.Value] = 0x2a;  // exists to the row (a player, say) but not to kiln.spawn here (its ids start at 2000)
            var read = kiln.Run(() => Creatures.Of(e).ControlledTarget);
            Assert.NotNull(read);
            Assert.Equal(new EntityId(0x2a), read.Target);
            Assert.Equal("Entity 0000002a", read.DisplayName);
            Assert.Equal(DisplayNameSource.Derived, read.DisplayNameSource);
            Assert.Equal("Entity 0000002a", (read with { DisplayName = null! }).DisplayName);  // never null or empty
        });
    }

    [Fact]
    public void A_joined_client_or_a_missing_creature_reads_null()
    {
        // no server world here (a joined client, or before a world loads) and no such creature: the row answers NOT_FOUND
        WithFakeRow(kiln => Assert.Null(kiln.Run(() => Creatures.Of(new EntityId(77)).ControlledTarget)), CreaturesNative.NotFound);
    }

    [Fact]
    public void The_late_call_of_an_unloaded_mod_reads_null_and_never_throws()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            Field[e.Value] = 99;
            var gone = TestMod("control-late");
            gone.Retire();
            // on the tick thread: no read of the game at all
            var read = kiln.Run(() =>
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = gone;
                try { return Creatures.Of(e).ControlledTarget; }
                finally { ModContext.CurrentMod = outer; }
            });
            Assert.Null(read);
            Assert.Equal(0, _reads);
            // and off it (an await that resumed on the thread pool after the unload): null, not "not on the tick thread"
            var saved = ModContext.CurrentMod;
            ModContext.CurrentMod = gone;
            try { Assert.Null(Creatures.Of(e).ControlledTarget); }
            finally { ModContext.CurrentMod = saved; }
            Assert.Equal(0, _reads);
        });
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_sends_no_control_target()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var target = kiln.Entities.Create(new WorldPosition(12, 0, 10));
            var mod = TestMod("control-sender");
            // a handle the mod kept while it was loaded (as Creatures.Of made it, without the unload cleanup that would
            // release the owner in a native this fake row does not have), and handles its late code makes
            var kept = new CreatureRef(e, new Creatures.OwnerKey(0x7201, mod, mod.Info.Id));
            kiln.Run(() =>
            {
                LateCalls.LateCall(mod, () => Creatures.Of(e).Command.ControlTarget(target), () => Sent.Count, LateCallShapes.OnTick);
                LateCalls.LateCall(mod, () => kept.Command.ControlTarget(target), () => Sent.Count, LateCallShapes.OnTick);
                LateCalls.LateCall(mod, () => kept.Command.Attack(target), () => Sent.Count, LateCallShapes.OnTick);
            });
            // its thread or timer: not from inside kiln.Run, whose tick thread a call that waits for it would wait on. The retired
            // instance on a worker (Kiln running its code as it unloads) gets 0.2.0-dev.33.23's tick refusal; a thread with no mod
            // on it (its own thread, a timer, an await) gets nothing and no throw
            const string refusal = "Creature command must be called on the tick thread (use Scheduler.Post)";
            LateCalls.LateCall(mod, () => Creatures.Of(e).Command.ControlTarget(target), () => Sent.Count, LateCallShapes.DeadOnWorker,
                refused: static x => x is InvalidOperationException { Message: refusal });
            LateCalls.LateCall(mod, () => kept.Command.ControlTarget(target), () => Sent.Count, LateCallShapes.DeadOnWorker,
                refused: static x => x is InvalidOperationException { Message: refusal });
            Assert.Equal(refusal, Assert.Throws<InvalidOperationException>(() => RetiredInstance.OnWorker(mod, () => kept.Command.ControlTarget(target))).Message);
            LateCalls.LateCall(mod, () => Creatures.Of(e).Command.ControlTarget(target), () => Sent.Count, LateCallShapes.NullUnderFlow, refused: static _ => false);
            LateCalls.LateCall(mod, () => kept.Command.ControlTarget(target), () => Sent.Count, LateCallShapes.NullUnderFlow, refused: static _ => false);
            Assert.Empty(Sent);
            Assert.Null(kiln.Run(() => Creatures.Of(e).ControlledTarget));
        });
    }

    [Fact]
    public void Off_the_tick_thread_a_live_call_is_refused()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var ex = Assert.Throws<InvalidOperationException>(() => Creatures.Of(e).ControlledTarget);
            Assert.Contains("CreatureRef.ControlledTarget", ex.Message);
            Assert.Equal(0, _reads);
        });
    }

    [Fact]
    public void An_older_kiln_creatures_or_a_build_without_the_field_names_kiln_creatures()
    {
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var ex = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.Of(e).ControlledTarget));
            Assert.Equal(CreaturesCaps.Service, ex.Capability);
            Assert.Contains("older", ex.Message);
            // the do it reads is still there on an older core
            kiln.Run(() => Creatures.Of(e).Command.ControlTarget(new EntityId(5)));
            Assert.Single(Sent);
        }, older: true);
        WithFakeRow(kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            var ex = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Creatures.Of(e).ControlledTarget));
            Assert.Equal(CreaturesCaps.Service, ex.Capability);
            Assert.Contains("ControlCombatTarget", ex.Message);
        }, CreaturesNative.Unavailable);
    }
}
