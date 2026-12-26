// SPDX-License-Identifier: MIT
// Token_SkillPoint (4071457557 / 0xf2ad8315) has zero effect in any inventory: the game puts it on an unsaved
// hidden Currency page (or inertly in a Generic slot if forced), and never reads inventories for skill points.
// Items.Give must grant unspent skill points via Progression.GiveSkillPoints for players instead, and
// Items.GiveOrDrop must never drop Token_SkillPoint pickups on the ground.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ItemsTests;

[Collection("items table")]
public sealed unsafe class SkillPointGiveTests : IDisposable
{
    internal const uint SkillPointId = 4071457557u;
    internal static readonly Guid SkillPointGuid = new("eb69891e-5be6-4acb-87ab-0c00311a3d01");
    private const string NoMoreText = "The game has no more skill points to give. A higher level brings more.";

    private readonly KilnHarness _kiln = new();
    private readonly FakeProgression _prog;
    private readonly FakePlayer _ada;
    private readonly ItemId _skillPoint;
    private readonly ItemId _logs;

    public SkillPointGiveTests()
    {
        _prog = new FakeProgression();
        _skillPoint = _kiln.Items.AddItem("Token_SkillPoint", 1000, ItemCategory.Currency, id: SkillPointGuid);
        Assert.Equal(SkillPointId, _skillPoint.Value);
        _logs = _kiln.Items.AddItem("Material_T1_Wood_Logs", 250, ItemCategory.Materials);
        _ada = _kiln.Players.Join("Ada", 76561198000003336, position: new WorldPosition(10, 20, 30));
        _kiln.Step(2);
    }

    public void Dispose()
    {
        _prog.Dispose();
        _kiln.Dispose();
    }

    private ItemsResult StepGive(Func<Task<ItemsResult>> call)
    {
        var task = _kiln.Run(call);
        for (var i = 0; i < 6 && !task.IsCompleted; i++) _kiln.Step();
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString() ?? "give task did not complete");
        return task.Result;
    }

    [Fact]
    public void Give_Token_SkillPoint_grants_unspent_skill_points_instead_of_inventory_items()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1, 1, 1, 1]);
        var events = new List<ItemsGivenEvent>();
        using var sub = _kiln.Run(() => Events.On<ItemsGivenEvent>(events.Add));

        var r = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 3, options: GiveOptions.Notify));

        Assert.Equal(ItemsStatus.Done, r.Status);
        Assert.True(r.Ok);
        Assert.Equal(3, r.Requested);
        Assert.Equal(3, r.Done);
        Assert.Empty(r.Changes);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
        Assert.Equal(1, _prog.SubmitCalls);
        var after = _kiln.Run(() => Progression.Get(_ada.Entity));
        Assert.NotNull(after);
        Assert.Equal(3, after!.SkillPoints);
        Assert.Equal(2, after.GivableSkillPoints);
        Assert.Single(events);
        Assert.Equal(3, events[0].Count);
        Assert.Equal(_skillPoint, events[0].Item);

        // Give by debug name uses the same path
        var r2 = StepGive(() => Items.Give(_ada.Entity, "Token_SkillPoint", 2, options: GiveOptions.Notify));
        Assert.Equal(ItemsStatus.Done, r2.Status);
        Assert.Equal(2, r2.Done);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
        Assert.Equal(5, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);
        Assert.Equal(0, _kiln.Run(() => Progression.Get(_ada.Entity))!.GivableSkillPoints);
    }

    [Fact]
    public void Give_Token_SkillPoint_when_fewer_or_none_remain_reports_plain_reason()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1]);

        var partial = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 5, options: GiveOptions.Notify));
        Assert.Equal(ItemsStatus.Partial, partial.Status);
        Assert.True(partial.Succeeded);
        Assert.False(partial.Ok);
        Assert.Equal(2, partial.Done);
        Assert.Equal(5, partial.Requested);
        Assert.Equal(NoMoreText, partial.Message);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
        Assert.Equal(2, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);

        var none = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 3, options: GiveOptions.Notify));
        Assert.Equal(ItemsStatus.NoRoom, none.Status);
        Assert.False(none.Succeeded);
        Assert.Equal(0, none.Done);
        Assert.Equal(3, none.Requested);
        Assert.Equal(NoMoreText, none.Message);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
    }

    [Fact]
    public void Give_Token_SkillPoint_when_only_larger_rewards_remain_does_not_say_none_left()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [3, 3]);

        var noneFit = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 2));
        Assert.False(noneFit.Succeeded);
        Assert.Equal(0, noneFit.Done);
        Assert.DoesNotContain("no more skill points", noneFit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("larger", noneFit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(6, _kiln.Run(() => Progression.Get(_ada.Entity))!.GivableSkillPoints);

        var partial = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 4));
        Assert.Equal(ItemsStatus.Partial, partial.Status);
        Assert.Equal(3, partial.Done);
        Assert.DoesNotContain("no more skill points", partial.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("larger", partial.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, _kiln.Run(() => Progression.Get(_ada.Entity))!.GivableSkillPoints);
    }

    [Fact]
    public void Give_Token_SkillPoint_works_with_full_backpack_and_ignores_slot()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1, 1]);
        var inv = _kiln.Run(() => Items.Read(_ada.Entity))!;
        _ada.Inventory.Put(_logs, inv.Slots.Count * 250);
        Assert.Equal(0, _kiln.Run(() => Items.Read(_ada.Entity))!.FreeSlots());

        var occupiedSlot = inv.Slots[0].Slot;
        var r = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 3, options: GiveOptions.Notify, slot: occupiedSlot));

        Assert.Equal(ItemsStatus.Done, r.Status);
        Assert.Equal(3, r.Done);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
        Assert.Equal(3, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);
    }

    [Fact]
    public void Give_Token_SkillPoint_twice_does_not_double_grant_and_clamps_above_1000()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1, 1]);

        var (t1, t2) = _kiln.Run(() => (Items.Give(_ada.Entity, _skillPoint, 2), Items.Give(_ada.Entity, _skillPoint, 2)));
        for (var i = 0; i < 6 && (!t1.IsCompleted || !t2.IsCompleted); i++) _kiln.Step();
        Assert.True(t1.IsCompletedSuccessfully && t2.IsCompletedSuccessfully);
        Assert.Equal(3, t1.Result.Done + t2.Result.Done);
        Assert.Equal(3, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);

        // Count above kiln.progression's 1000 cap must not throw ArgumentException
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1]);
        var huge = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 5000));
        Assert.Equal(ItemsStatus.Partial, huge.Status);
        Assert.Equal(2, huge.Done);
        Assert.Equal(5000, huge.Requested);
        Assert.Equal(NoMoreText, huge.Message);
    }

    [Fact]
    public void Give_Token_SkillPoint_refuses_non_player_container_and_player_who_left()
    {
        var chest = _kiln.Entities.Create(new WorldPosition(1, 2, 3));
        var chestInv = _kiln.Items.AddContainer(chest);

        var toChest = StepGive(() => Items.Give(chest, _skillPoint, 3));
        Assert.Equal(ItemsStatus.Refused, toChest.Status);
        Assert.Equal(0, toChest.Done);
        Assert.Contains("player", toChest.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, chestInv.Count(_skillPoint));

        // Player leaves before give
        _ada.Leave();
        _kiln.Step();
        var afterLeave = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 1));
        Assert.Equal(ItemsStatus.NoInventory, afterLeave.Status);
        Assert.Equal(0, afterLeave.Done);
    }

    [Fact]
    public void Give_Token_SkillPoint_when_player_leaves_mid_request_reports_no_grant()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1, 1]);
        _prog.LeaveBeforeApply = true;

        var r = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 2));
        Assert.Equal(ItemsStatus.NoInventory, r.Status);
        Assert.Equal(0, r.Done);
        Assert.Contains("left", r.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Give_Token_SkillPoint_when_progression_unavailable_never_falls_back_to_bag()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1, 1]);
        _prog.SkillKnowledge = false;

        var r = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 2));
        Assert.Equal(ItemsStatus.Unavailable, r.Status);
        Assert.Equal(0, r.Done);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));

        // Entire progression table absent
        _prog.Detach();
        var r2 = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 2));
        Assert.Equal(ItemsStatus.Unavailable, r2.Status);
        Assert.Equal(0, r2.Done);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));
    }

    [Fact]
    public void Give_Token_SkillPoint_respects_DryRun_and_AllOrNothing()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1]);

        var dry = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 5, options: GiveOptions.DryRun));
        Assert.Equal(ItemsStatus.Partial, dry.Status);
        Assert.True(dry.DryRun);
        Assert.Equal(2, dry.Done);
        Assert.Equal(0, _prog.SubmitCalls);
        Assert.Equal(0, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);

        var aon = StepGive(() => Items.Give(_ada.Entity, _skillPoint, 5, options: GiveOptions.AllOrNothing));
        Assert.Equal(ItemsStatus.NoRoom, aon.Status);
        Assert.False(aon.Succeeded);
        Assert.Equal(0, aon.Done);
        Assert.Equal(0, _prog.SubmitCalls);
        Assert.Equal(0, _kiln.Run(() => Progression.Get(_ada.Entity))!.SkillPoints);
    }

    [Fact]
    public void GiveOrDrop_Token_SkillPoint_never_drops_pickup_on_ground()
    {
        _prog.SetPlayer(_ada.Entity, rewards: [1, 1]);
        // Fill backpack too, so a broken implementation would definitely spawn a loose pickup
        var inv = _kiln.Run(() => Items.Read(_ada.Entity))!;
        _ada.Inventory.Put(_logs, inv.Slots.Count * 250);

        var task = _kiln.Run(() => Items.GiveOrDrop(_ada.Entity, _skillPoint, 5));
        for (var i = 0; i < 6 && !task.IsCompleted; i++) _kiln.Step();
        Assert.True(task.IsCompletedSuccessfully);
        var r = task.Result;

        Assert.Equal(0, r.Dropped);
        Assert.Equal(EntityId.None, r.Drop);
        Assert.Equal(2, r.Given.Done);
        Assert.Equal(ItemsStatus.Partial, r.Given.Status);
        Assert.False(r.Ok);
        Assert.Equal(NoMoreText, r.Reason);
        Assert.Equal(0, _ada.Inventory.Count(_skillPoint));

        // Pure helper RestOf also never marks Token_SkillPoint for dropping
        var partialSp = new ItemsResult(ItemsStatus.Partial, _ada.Entity, _skillPoint, 5, 2, [], NoMoreText, 0, 2, false);
        var noneSp = new ItemsResult(ItemsStatus.NoRoom, _ada.Entity, _skillPoint, 5, 0, [], NoMoreText, 0, 0, false);
        Assert.Equal(-1, Items.RestOf(partialSp, 5));
        Assert.Equal(-1, Items.RestOf(noneSp, 5));
    }

    // ---- Real unmanaged kiln.progression v1 table mirror (same ABI sizes Progression.cs verifies) ----
    internal sealed class FakeProgression : IDisposable
    {
        private const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3;
        private const uint HasLevel = 0x01, HasSkills = 0x02, HasPoints = 0x04, HasKnowledge = 0x08;

        private static readonly FieldInfo TableField = typeof(Progression).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo LookedField = typeof(Progression).GetField("_looked", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo WaitingField = typeof(Progression).GetField("Waiting", BindingFlags.Static | BindingFlags.NonPublic)!;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeProg
        {
            public uint Size, Entity, Flags, Level, LevelCap, Experience, ExperienceNeeded, ExperiencePending, PointsTotal,
                PointsFromLevel, PointsFromKnowledge, PointsSpent;
            public int PointsAvailable;
            public uint PointsPerLevel, Nodes, PointsGivable;
            public ulong Step;
            public fixed uint Reserved[4];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeReq
        {
            public uint Size, Op, Entity, Value, Node, Flags, Source, Reserved;
            public nint Callback, User;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRes
        {
            public uint Size, Op;
            public ulong Request;
            public uint Entity;
            public int Status;
            public uint Applied, Steps;
            public NativeProg Before, After;
            public fixed byte Reason[160];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeStat
        {
            public uint Size;
            public byte Level, Skills, Knowledge, Events, Program, World, XpGained, R2;
            public uint TreeNodes, KnowledgeEntries, KnowledgePlus1, LevelCap, PointsPerLevel, Pending;
            public ulong Submitted, Applied, Failed, ProgramUpdates, LastSeq;
            public fixed byte Reason[160];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProgTable
        {
            public uint Size, Version;
            public delegate* unmanaged[Cdecl]<NativeStat*, int> Status;
            public delegate* unmanaged[Cdecl]<uint, NativeProg*, int> Get;
            public nint Nodes, Tree;
            public delegate* unmanaged[Cdecl]<ulong, NativeReq*, ulong*, int> Submit;
            public delegate* unmanaged[Cdecl]<ulong, NativeRes*, int> Result;
            public nint Events, LastSeq, XpForLevel, Simulate, AttrProbe, LabPlayer;
        }

        private sealed class PlayerProg
        {
            public List<int> Rewards = [];
            public int FromKnowledge;
            public bool InGame = true;
            public bool HasKnowledge = true;
        }

        private sealed class PendingReq
        {
            public ulong Id;
            public uint Op, Entity, Value;
            public int PollsLeft = 1;
            public NativeRes? Completed;
        }

        private static FakeProgression? _active;
        private readonly object? _prevTable;
        private readonly bool _prevLooked;
        private readonly ProgTable* _mem;
        private readonly Dictionary<uint, PlayerProg> _players = new();
        private readonly Dictionary<ulong, PendingReq> _pending = new();
        private ulong _nextId = 1;

        public bool SkillKnowledge = true;
        public bool Program = true;
        public bool LeaveBeforeApply;
        public int SubmitCalls;

        public FakeProgression()
        {
            Assert.Equal(88, sizeof(NativeProg));
            Assert.Equal(48, sizeof(NativeReq));
            Assert.Equal(368, sizeof(NativeRes));
            Assert.Equal(240, sizeof(NativeStat));

            _prevTable = TableField.GetValue(null);
            _prevLooked = (bool)LookedField.GetValue(null)!;
            _mem = (ProgTable*)NativeMemory.AllocZeroed((nuint)sizeof(ProgTable));
            _mem->Size = (uint)sizeof(ProgTable);
            _mem->Version = 1;
            _mem->Status = &OnStatus;
            _mem->Get = &OnGet;
            _mem->Submit = &OnSubmit;
            _mem->Result = &OnResult;
            _active = this;
            TableField.SetValue(null, Pointer.Box(_mem, TableField.FieldType));
            LookedField.SetValue(null, true);
        }

        public void Detach()
        {
            TableField.SetValue(null, Pointer.Box((void*)null, TableField.FieldType));
            LookedField.SetValue(null, true);
        }

        public void SetPlayer(EntityId entity, int[] rewards, bool inGame = true, bool hasKnowledge = true)
        {
            _players[entity.Value] = new PlayerProg { Rewards = [.. rewards], InGame = inGame, HasKnowledge = hasKnowledge };
        }

        public void Dispose()
        {
            _active = null;
            ClearWaiting();
            TableField.SetValue(null, _prevTable);
            LookedField.SetValue(null, _prevLooked);
            NativeMemory.Free(_mem);
        }

        private static void ClearWaiting()
        {
            var dict = WaitingField.GetValue(null);
            if (dict is System.Collections.IDictionary d) lock (d) d.Clear();
        }

        private NativeProg Snapshot(uint entity, PlayerProg p) => new()
        {
            Size = (uint)sizeof(NativeProg),
            Entity = entity,
            Flags = HasLevel | HasSkills | HasPoints | (p.HasKnowledge ? HasKnowledge : 0u),
            Level = 1,
            LevelCap = 50,
            PointsTotal = (uint)p.FromKnowledge,
            PointsFromKnowledge = (uint)p.FromKnowledge,
            PointsAvailable = p.FromKnowledge,
            PointsPerLevel = 2,
            PointsGivable = p.HasKnowledge ? (uint)p.Rewards.Sum() : 0u,
            Step = 1,
        };

        private static void WriteReason(byte* dst, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var n = Math.Min(bytes.Length, 159);
            for (var i = 0; i < n; i++) dst[i] = bytes[i];
            dst[n] = 0;
        }

        // Exact subset sum matching native/services/players/knowledge_points.h (largest fitting sum <= target)
        private static List<int> ChooseRewards(List<int> rewards, int target)
        {
            var indexed = rewards.Select((v, i) => (v, i)).OrderByDescending(x => x.v).ToList();
            var picked = new List<int>();
            var rem = target;
            foreach (var (v, i) in indexed)
            {
                if (v <= rem) { picked.Add(i); rem -= v; }
                if (rem == 0) break;
            }
            return picked;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnStatus(NativeStat* s)
        {
            var self = _active;
            if (self is null) return Unavailable;
            *s = default;
            s->Size = (uint)sizeof(NativeStat);
            s->Level = 1;
            s->Skills = 1;
            s->Knowledge = self.SkillKnowledge ? (byte)1 : (byte)0;
            s->Program = self.Program ? (byte)1 : (byte)0;
            s->World = 1;
            s->LevelCap = 50;
            s->PointsPerLevel = 2;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnGet(uint entity, NativeProg* outProg)
        {
            var self = _active;
            if (self is null) return Unavailable;
            if (!self._players.TryGetValue(entity, out var p) || !p.InGame) return NotFound;
            *outProg = self.Snapshot(entity, p);
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnSubmit(ulong owner, NativeReq* rq, ulong* outId)
        {
            var self = _active;
            if (self is null) return Unavailable;
            if (rq->Op != 4 || rq->Value < 1 || rq->Value > 1000) return InvalidArgument;
            if (!self.SkillKnowledge || !self.Program) return Unavailable;
            if (!self._players.TryGetValue(rq->Entity, out var p) || !p.InGame) return NotFound;
            self.SubmitCalls++;
            var id = self._nextId++;
            self._pending[id] = new PendingReq { Id = id, Op = rq->Op, Entity = rq->Entity, Value = rq->Value };
            *outId = id;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnResult(ulong id, NativeRes* outRes)
        {
            var self = _active;
            if (self is null || !self._pending.TryGetValue(id, out var req)) return NotFound;
            if (req.PollsLeft > 0) { req.PollsLeft--; return NotFound; }
            if (req.Completed is null)
            {
                NativeRes res = default;
                res.Size = (uint)sizeof(NativeRes);
                res.Op = req.Op;
                res.Request = req.Id;
                res.Entity = req.Entity;
                res.Steps = 2;
                if (self.LeaveBeforeApply || !self._players.TryGetValue(req.Entity, out var p) || !p.InGame)
                {
                    res.Status = NotFound;
                    WriteReason(res.Reason, "the player left before the change");
                }
                else if (!p.HasKnowledge)
                {
                    res.Status = Unavailable;
                    WriteReason(res.Reason, "this player's knowledge is not loaded");
                }
                else
                {
                    res.Before = self.Snapshot(req.Entity, p);
                    var indices = ChooseRewards(p.Rewards, (int)req.Value);
                    var applied = 0;
                    foreach (var idx in indices.OrderByDescending(i => i))
                    {
                        applied += p.Rewards[idx];
                        p.Rewards.RemoveAt(idx);
                    }
                    p.FromKnowledge += applied;
                    res.Applied = (uint)applied;
                    res.After = self.Snapshot(req.Entity, p);
                    if (applied == 0)
                    {
                        res.Status = Unavailable;
                        WriteReason(res.Reason, "no unowned skill-point reward fits the remaining amount");
                    }
                    else if (applied < req.Value)
                    {
                        res.Status = Ok;
                        WriteReason(res.Reason, $"only {applied} of {req.Value}: no unowned skill-point reward fits the remaining amount");
                    }
                    else
                    {
                        res.Status = Ok;
                    }
                }
                req.Completed = res;
            }
            *outRes = req.Completed.Value;
            return Ok;
        }
    }
}
