// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.CreaturesTests;

// Exercise the native table-size gates and the boundary between worker and fighter steering.
// The assembly disables parallel tests because native service tables are process globals.
public sealed unsafe class VillagerWalkDriverTests
{
    private static readonly List<(ulong Owner, string Call)> Calls = [];
    private static bool _delivered;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Send(ulong owner, uint entity, CreaturesNative.Vec3* post)
    {
        Calls.Add((owner, post == null ? "clear" : $"queue {post->X}"));
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Release(ulong owner)
    {
        Calls.Add((owner, "release"));
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Inspect(uint entity, CreaturesNative.Info* info) => CreaturesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Template(CreaturesNative.GuidBytes* id, CreaturesNative.Template* template) => CreaturesNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Switch(uint entity, uint* enabled) => CreaturesNative.NotFound;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Observing_the_existing_post_neither_queues_nor_clears_a_return(bool replaced)
    {
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = field.GetValue(null);
        var table = new VillagerPostNative.Table();
        var t = (CreaturesNative.Table*)&table;
        t->ReleaseOwner = &Release;
        table.VillagerReturnToPost = &Send;
        Calls.Clear();
        try
        {
            field.SetValue(null, Pointer.Box(t, typeof(CreaturesNative.Table*)));
            *(uint*)t = (uint)sizeof(VillagerPostNative.Table) - 8;
            Assert.False(VillagerWalkDriver.FighterHere);
            *(uint*)t = (uint)sizeof(VillagerPostNative.Table);
            Assert.False(VillagerWalkDriver.FighterHere);
            t->Inspect = &Inspect;
            t->TemplateGet = &Template;
            t->AiSwitchGet = &Switch;
            Assert.True(VillagerWalkDriver.FighterHere);

            var post = new WorldPosition(18, 0, 0);
            var hold = new VillagerFightOrder.Hold(post);
            var controller = new VillagerWalks
            {
                Clock = () => 1, Session = () => 1, OnTickThread = () => true, ServerThread = () => true,
                ServerLive = () => true, Can = _ => true, CurrentMod = () => null,
                PositionOf = _ => new WorldPosition(0, 0, 0), IncarnationOf = _ => 1, NpcOf = _ => 42,
                TeleportsOf = _ => 0, FightOf = _ => new(VillagerCombatMode.Fighting, hold, EntityId.None),
                CanSteer = _ => true, CanPause = (_, _) => true, RequestPath = (_, _, _) => null,
            };
            var v = new Villager(new EntityId(41), 42);
            using var walk = controller.Start(v, post, 1);
            controller.Pump();
            Assert.Equal(VillagerWalkState.Walking, walk.State);
            if (replaced) controller.IncarnationOf = _ => 2;
            walk.Cancel();
            Assert.Equal(replaced ? VillagerWalkState.Gone : VillagerWalkState.Canceled, walk.State);
            Assert.Empty(Calls);
        }
        finally { field.SetValue(null, original); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Enqueue(ulong owner, uint entity, CreaturesNative.Vec3 point)
    {
        Calls.Add((owner, $"queue {entity} {point.X}"));
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Drop(ulong owner, uint entity)
    {
        Calls.Add((owner, $"drop {entity}"));
        if (!_delivered) return CreaturesNative.Ok;
        _delivered = false;
        return CreaturesNative.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Legacy(CreaturesNative.NpcCommand* command)
    {
        Calls.Add((0, $"legacy {command->NpcId} {command->X}"));
        return CreaturesNative.Ok;
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("command")]
    [InlineData("task")]
    [InlineData("retire")]
    [InlineData("stop-command")]
    [InlineData("stop-retry")]
    [InlineData("stop-task")]
    public void Worker_destinations_and_stops_are_withdrawn_by_their_owner(string transition)
    {
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = field.GetValue(null);
        var table = new VillagerAnimStateNative.Table();
        var t = (CreaturesNative.Table*)&table;
        t->SendNpcCommand = &Legacy;
        t->ReleaseOwner = &Release;
        *(nint*)&t->AiSet = *(nint*)&t->AiGet = 1; // presence checks only
        *(nint*)&table.NpcGoTo = (nint)(delegate* unmanaged[Cdecl]<ulong, uint, CreaturesNative.Vec3, int>)&Enqueue;
        *(nint*)&table.NpcGoToDrop = (nint)(delegate* unmanaged[Cdecl]<ulong, uint, int>)&Drop;
        *(uint*)t = (uint)sizeof(VillagerAnimStateNative.Table);
        var mod = new ModContext(new ModInfo("a", "a", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 73 };
        Action? retire = null;
        var state = VillagerState.Idle;
        _delivered = transition.StartsWith("stop-", StringComparison.Ordinal);
        var previous = Villagers.Walks;
        long now = 0;
        var walks = new VillagerWalks
        {
            Clock = () => now, Session = () => 1, OnTickThread = () => true, ServerThread = () => true,
            ServerLive = () => true, Can = _ => true, CurrentMod = () => mod, TryWhenRetired = (_, a) => { retire = a; return true; },
            PositionOf = _ => new WorldPosition(0, 0, 0), IncarnationOf = _ => 1, NpcOf = _ => 42,
            StateOf = _ => state, TeleportsOf = _ => 0, FightOf = _ => null,
            Hold = _ => { }, Unhold = _ => { }, HeldForWalk = _ => true, CanPause = (_, _) => true,
            HomeOf = _ => new WorldPosition(0, 0, 0), LeashOf = _ => 100, CivilianResume = _ => { },
            RequestPath = (_, _, _) => null,
        };
        Calls.Clear();
        try
        {
            field.SetValue(null, Pointer.Box(t, typeof(CreaturesNative.Table*)));
            Villagers.Walks = walks;
            var v = new Villager(new EntityId(41), 42);
            var walk = walks.Start(v, new WorldPosition(10, 0, 0), 1);
            walks.Pump();
            switch (transition)
            {
                case "cancel": walk.Cancel(); break;
                case "command": walks.ChangeOrder(v.Entity, "GoTo", stop: false)?.Dispose(); break;
                case "task": state = VillagerState.Sleep; now++; walks.Pump(); break;
                case "retire": retire!(); break;
                case "stop-command":
                    walk.Cancel();
                    v.GoTo(new WorldPosition(25, 0, 0));
                    break;
                case "stop-retry":
                    now += VillagerWalks.ResendMs;
                    walks.Pump();
                    walk.Cancel();
                    walks.Pump();
                    break;
                case "stop-task":
                    walk.Cancel();
                    state = VillagerState.Sleep;
                    walks.Pump();
                    break;
            }
            Assert.True(walk.Completion.IsCompleted);
            List<(ulong, string)> expected = [(73, "queue 41 10"), (73, "drop 41")];
            if (transition == "stop-retry") expected.AddRange([(73, "queue 41 10"), (73, "drop 41")]);
            if (transition.StartsWith("stop-", StringComparison.Ordinal))
                expected.AddRange([(73, "queue 41 0"), (73, "drop 41")]);
            if (transition == "stop-command") expected.Add((0, "legacy 42 25"));
            Assert.Equal(expected, Calls);
            Assert.True(VillagerWalkDriver.WorkerHere);
            table.NpcGoToDrop = null;
            Assert.False(VillagerWalkDriver.WorkerHere);
            *(uint*)t = (uint)sizeof(CreaturesNative.Table);
            Assert.False(VillagerWalkDriver.WorkerHere);
        }
        finally
        {
            Villagers.Walks = previous;
            field.SetValue(null, original);
        }
    }
}
