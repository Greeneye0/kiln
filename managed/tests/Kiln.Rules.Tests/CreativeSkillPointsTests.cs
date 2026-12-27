// SPDX-License-Identifier: MIT
// Creative mode taking Token_SkillPoint (4071457557 / 0xf2ad8315) grants unspent skill points via
// Progression.GiveSkillPoints instead of putting useless items into a hidden Currency page, works with a full
// backpack, reports partial/exhausted grants in plain words, handles edge cases, updates Creative's texts, and
// hides proven inert non-items discovered in the catalog audit.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class CreativeSkillPointsTests
{
    private const uint SkillPointId = 4071457557u;
    private static readonly Guid SkillPointGuid = new("eb69891e-5be6-4acb-87ab-0c00311a3d01");
    private const string NoMoreText = "The game has no more skill points to give. A higher level brings more.";

    // ---- CreativeTools.GiveReply for Token_SkillPoint ----

    [Fact]
    public void GiveReply_for_SkillPoint_speaks_in_skill_points_and_never_mentions_bag_room()
    {
        var sp = new ItemId(SkillPointId);
        var p = new EntityId(1);

        var full = CreativeTools.GiveReply(new ItemsResult(ItemsStatus.Done, p, sp, 3, 3, [], "", 0, 2, false), "3 x Skill Point");
        Assert.True(full.Ok);
        Assert.Equal("Received 3 skill points.", full.Message);

        var one = CreativeTools.GiveReply(new ItemsResult(ItemsStatus.Done, p, sp, 1, 1, [], "", 0, 2, false), "1 x Skill Point");
        Assert.True(one.Ok);
        Assert.Equal("Received 1 skill point.", one.Message);

        var partial = CreativeTools.GiveReply(new ItemsResult(ItemsStatus.Partial, p, sp, 5, 2, [], NoMoreText, 0, 2, false), "2 x Skill Point");
        Assert.True(partial.Ok);
        Assert.Equal("Received 2 of 5 skill points. " + NoMoreText, partial.Message);

        var none = CreativeTools.GiveReply(new ItemsResult(ItemsStatus.NoRoom, p, sp, 3, 0, [], NoMoreText, 0, 0, false), "0 x Skill Point");
        Assert.False(none.Ok);
        Assert.Equal(NoMoreText, none.Message);
        Assert.DoesNotContain("inventory", none.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refused it:", none.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Creative catalog audit: inert base-game non-items hidden, real and mod items kept ----

    [Theory]
    [InlineData(4071457557u, "Token_SkillPoint", true)]  // kept: taking it now grants real skill points
    [InlineData(0x12ae8515u, "Icon_EyeColor_red", false)]
    [InlineData(0x2011255fu, "Icon_HairColor_white", false)]
    [InlineData(0xdc9da1c6u, "Ability_DoubleJump", false)]
    [InlineData(0x8474f607u, "Ability_Skill_Warrior_WhirlAttack", false)]
    [InlineData(1923097402u, "quest_reward_icon_chest_gold", false)]
    [InlineData(1489186554u, "quest_reward_icon_shroud_root", false)]
    [InlineData(1034438229u, "TestItem_Football1", false)]
    [InlineData(2321674829u, "TestItem_Football2", false)]
    [InlineData(0x9e9d9e1bu, "Consumable_Orb_Health", false)]
    [InlineData(0x6966a3f5u, "Surprise_Enemy_SkeletonSkull", false)]
    [InlineData(0xf10057a3u, "8kLoreText_OpenBook_Item", false)]
    [InlineData(0x770c4c28u, "LoreText_Guidance_BrokenVillage", false)]
    [InlineData(0xda9e5c1bu, "_Weapon_Unarmed_Fists_Hand_lvl00", false)]
    [InlineData(0xbdc840c0u, "_no_blueprint_flag_Blueprint_Terrain_Whitebox_4x4_Cube", false)]
    // real base-game items that share substrings must remain listed
    [InlineData(3298879737u, "NPC_Townsfolk_Female_Villager_04_KaoriConway", true)]
    [InlineData(0x4848d40du, "Consumable_Scroll_Experience", true)]
    [InlineData(0x94eff2f0u, "8kLoreText_scroll_bard_song_01", true)]
    [InlineData(0xfaac460eu, "8kLoreText_mapPiece_communityQuest_2025_01_mae", true)]
    [InlineData(0x41a792dcu, "Material_T1_Token_WeaponUpgrade_Rune01", true)]
    [InlineData(0x9b99eafeu, "Material_T1_OldBooks", true)]
    public void Catalog_hides_proven_inert_base_game_non_items_and_keeps_working_items(uint id, string name, bool listed) =>
        Assert.Equal(listed, CreativeCatalog.Listed(new ItemId(id), name, 0));

    [Theory]
    [InlineData("Ability_Mod_Mine")]
    [InlineData("Icon_Mod_Badge")]
    [InlineData("quest_reward_icon_mod")]
    [InlineData("TestItem_Mod_Ball")]
    [InlineData("_no_blueprint_flag_Mod")]
    [InlineData("Consumable_Orb_Health")]
    [InlineData("8kLoreText_OpenBook_Item")]
    [InlineData("_Weapon_Unarmed_Fists_Hand_lvl00")]
    [InlineData("mymod_glider_test")]
    [InlineData("Ability_Test_Mine")]
    [InlineData("Debug_Lantern")]
    [InlineData("Sword_Template_WIP")]
    [InlineData("Training_Dummy_Straw")]
    [InlineData("Base_Stairs_Secret_Fake")]
    public void Catalog_never_hides_a_mods_item_by_its_name(string name)
    {
        var modItemId = new ItemId(0x01020304u);  // not a base-game id in ItemCatalog.Ships
        Assert.True(CreativeCatalog.Listed(modItemId, name, 0));
        var info = new ItemInfo(modItemId, name, null, 10, ItemCategory.Materials, ItemRarity.Common, false, 0, 0, 0, 0, Guid.Empty);
        Assert.Null(CreativeTools.ValidateGive(info, 1, null, null));
    }

    [Fact]
    public void Catalog_still_hides_the_games_own_test_items()
    {
        var shipped = new ItemId(0x9b99eafeu);  // any id of the game: the name decides
        Assert.True(CreativeCatalog.Listed(shipped, "Material_T1_OldBooks", 0));
        Assert.False(CreativeCatalog.Listed(shipped, "Ability_Test_Mine", 0));
        Assert.False(CreativeCatalog.Listed(shipped, "Base_Stairs_Secret_Fake", 0));
        Assert.False(CreativeCatalog.Listed(new ItemId(0x01020304u), " ", 0));
        Assert.False(CreativeCatalog.Listed("Item_Test_Dummy", 0));
        Assert.False(CreativeCatalog.Listed("Base_Stairs_Secret_Fake", 0));
    }

    // ---- Creative texts ----

    private static string RepoRoot([CallerFilePath] string source = "")
    {
        var dir = Path.GetDirectoryName(source);
        while (dir is not null && !File.Exists(Path.Combine(dir, "VERSION"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Fact]
    public void English_locale_has_skill_point_note_and_says_what_is_true()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoRoot(), "runtime", "locales", "en.json")));
        var items = doc.RootElement.GetProperty("creative").GetProperty("items");
        Assert.True(items.TryGetProperty("skill_point_note", out var note), "creative.items.skill_point_note missing in en.json");
        var text = note.GetString();
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains("skill point", text!, StringComparison.OrdinalIgnoreCase);
    }

    // ---- End-to-end CreativeTools.Give scenarios in an isolated KilnHarness ----

    [Fact]
    public void Creative_Take_SkillPoint_grants_points_with_full_bag_and_handles_edge_cases() =>
        CreativePauseTests.InIsolation(typeof(CreativeSkillPointsScenario), "all");
}

public static unsafe class CreativeSkillPointsScenario
{
    private const uint SkillPointId = 4071457557u;
    private static readonly Guid SkillPointGuid = new("eb69891e-5be6-4acb-87ab-0c00311a3d01");
    private const string NoMoreText = "The game has no more skill points to give. A higher level brings more.";

    public static void Run(string _)
    {
        using var k = new KilnHarness();
        using var prog = new FakeProg();
        var sp = k.Items.AddItem("Token_SkillPoint", 1000, ItemCategory.Currency, id: SkillPointGuid);
        var logs = k.Items.AddItem("Material_T1_Wood_Logs", 250, ItemCategory.Materials);
        var host = k.Players.Join("HostPlayer", rights: PlayerPermissions.KickBan);
        k.Step(2);

        var envType = typeof(UnlimitedFlightScenario).GetNestedType("Environment", BindingFlags.NonPublic)!;
        using var env = (IDisposable)Activator.CreateInstance(envType, [host.Entity, uint.MaxValue, ClientState.Hosting])!;

        // 1. Turning Creative on no longer falsely claims it grants no skill points in chat
        var chatBefore = k.Chat.Sent.Count;
        Assert.True(k.Run(() => Creative.Set(host.Entity, true)).Ok);
        var joinedChat = string.Join(" ", k.Chat.Sent.Skip(chatBefore).Select(m => m.Text));
        Assert.DoesNotContain("no levels, XP, skill points or unlocks", joinedChat, StringComparison.OrdinalIgnoreCase);

        // 2. Full bag + explicit occupied slot: skill points do not need bag space and ignore the slot
        prog.SetPlayer(host.Entity, [1, 1, 1, 1, 1]);
        var inv = k.Run(() => Items.Read(host.Entity))!;
        host.Inventory.Put(logs, inv.Slots.Count * 250);
        Assert.Equal(0, k.Run(() => Items.Read(host.Entity))!.FreeSlots());

        var r1 = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 3, null, null, 0, false, inv.Slots[0].Slot));
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal("Received 3 skill points.", r1.Message);
        Assert.Equal(3, k.Run(() => Progression.Get(host.Entity))!.SkillPoints);
        Assert.Equal(0, host.Inventory.Count(sp));

        // 3. Taking twice immediately: CreativeGiveGate refuses overlapping take
        WaitGate(k);
        var (first, second) = k.Run(() => (
            CreativeTools.Give(host.Entity, sp, 1),
            CreativeTools.Give(host.Entity, sp, 1)));
        Assert.True(second.IsCompleted);
        Assert.False(second.Result.Ok);
        Assert.Contains("Wait for your previous take", second.Result.Message);
        StepUntilDone(k, first);
        Assert.True(first.Result.Ok);
        Assert.Equal("Received 1 skill point.", first.Result.Message);
        Assert.Equal(4, k.Run(() => Progression.Get(host.Entity))!.SkillPoints);

        // 4. Partial (1 left, ask for 4) then exhausted (0 left, ask for 2)
        WaitGate(k);
        var partial = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 4));
        Assert.True(partial.Ok);
        Assert.Equal("Received 1 of 4 skill points. " + NoMoreText, partial.Message);
        Assert.Equal(5, k.Run(() => Progression.Get(host.Entity))!.SkillPoints);

        WaitGate(k);
        var exhausted = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 2));
        Assert.False(exhausted.Ok);
        Assert.Equal(NoMoreText, exhausted.Message);

        // 5. Dead player: Progression still operates while in-game
        WaitGate(k);
        prog.SetPlayer(host.Entity, [1, 1]);
        k.Combat.SetHealth(host.Entity, 0, 100);
        var dead = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 2));
        Assert.True(dead.Ok, dead.Message);
        Assert.Equal("Received 2 skill points.", dead.Message);

        // 6. Creative switched off in between (while in flight) -> finishes cleanly, On is false, next take refused
        WaitGate(k);
        prog.SetPlayer(host.Entity, [1, 1, 1]);
        var inFlight = k.Run(() => CreativeTools.Give(host.Entity, sp, 2));
        Assert.True(k.Run(() => Creative.Set(host.Entity, false)).Ok);
        StepUntilDone(k, inFlight);
        Assert.True(inFlight.Result.Ok);
        Assert.False(inFlight.Result.On);
        var afterOff = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 1));
        Assert.False(afterOff.Ok);
        Assert.False(afterOff.On);
        Assert.Contains("creative mode", afterOff.Message, StringComparison.OrdinalIgnoreCase);

        // 7. Player leaving while request is in flight -> fails cleanly without hanging
        Assert.True(k.Run(() => Creative.Set(host.Entity, true)).Ok);
        WaitGate(k);
        prog.SetPlayer(host.Entity, [1, 1]);
        prog.LeaveBeforeApply = true;
        var leaving = StepCreativeGive(k, () => CreativeTools.Give(host.Entity, sp, 1));
        Assert.False(leaving.Ok);
        Assert.Contains("left", leaving.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void WaitGate(KilnHarness k)
    {
        // CreativeGiveGate enforces a 250 ms cooldown per player; reset its clock table directly in tests so no wall-clock sleep is needed.
        var gate = typeof(CreativeTools).GetField("Gives", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        gate.GetType().GetMethod("Clear")!.Invoke(gate, null);
        k.Step();
    }

    private static CreativeResult StepCreativeGive(KilnHarness k, Func<Task<CreativeResult>> call)
    {
        var task = k.Run(call);
        StepUntilDone(k, task);
        return task.Result;
    }

    private static void StepUntilDone<T>(KilnHarness k, Task<T> task)
    {
        for (var i = 0; i < 6 && !task.IsCompleted; i++) k.Step();
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString() ?? "task did not complete");
    }

    // Minimal kiln.progression v1 table mirror for the isolated ALC
    private sealed class FakeProg : IDisposable
    {
        private const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3;
        private const uint HasLevel = 0x01, HasSkills = 0x02, HasPoints = 0x04, HasKnowledge = 0x08;

        private static readonly FieldInfo TableField = typeof(Progression).GetField("_table", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo LookedField = typeof(Progression).GetField("_looked", BindingFlags.Static | BindingFlags.NonPublic)!;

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

        private sealed class State { public List<int> Rewards = []; public int Points; }
        private sealed class Req { public ulong Id; public uint Entity, Value; public int Polls = 1; public NativeRes? Done; }

        private static FakeProg? _active;
        private readonly ProgTable* _mem;
        private readonly Dictionary<uint, State> _players = new();
        private readonly Dictionary<ulong, Req> _reqs = new();
        private ulong _next = 1;
        public bool LeaveBeforeApply;

        public FakeProg()
        {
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

        public void SetPlayer(EntityId e, int[] rewards) => _players[e.Value] = new State { Rewards = [.. rewards] };

        public void Dispose()
        {
            _active = null;
            TableField.SetValue(null, Pointer.Box((void*)null, TableField.FieldType));
            LookedField.SetValue(null, false);
            NativeMemory.Free(_mem);
        }

        private NativeProg Snap(uint e, State s) => new()
        {
            Size = (uint)sizeof(NativeProg), Entity = e, Flags = HasLevel | HasSkills | HasPoints | HasKnowledge,
            Level = 1, LevelCap = 50, PointsTotal = (uint)s.Points, PointsFromKnowledge = (uint)s.Points,
            PointsAvailable = s.Points, PointsPerLevel = 2, PointsGivable = (uint)s.Rewards.Sum(), Step = 1,
        };

        private static void WriteReason(byte* dst, string text)
        {
            var b = Encoding.UTF8.GetBytes(text);
            var n = Math.Min(b.Length, 159);
            for (var i = 0; i < n; i++) dst[i] = b[i];
            dst[n] = 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnStatus(NativeStat* s)
        {
            *s = default;
            s->Size = (uint)sizeof(NativeStat);
            s->Level = s->Skills = s->Knowledge = s->Program = s->World = 1;
            s->LevelCap = 50; s->PointsPerLevel = 2;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnGet(uint e, NativeProg* p)
        {
            if (_active is null || !_active._players.TryGetValue(e, out var s)) return NotFound;
            *p = _active.Snap(e, s);
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnSubmit(ulong owner, NativeReq* rq, ulong* id)
        {
            var self = _active;
            if (self is null) return Unavailable;
            if (rq->Op != 4 || rq->Value < 1 || rq->Value > 1000) return InvalidArgument;
            if (!self._players.ContainsKey(rq->Entity)) return NotFound;
            var n = self._next++;
            self._reqs[n] = new Req { Id = n, Entity = rq->Entity, Value = rq->Value };
            *id = n;
            return Ok;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnResult(ulong id, NativeRes* outRes)
        {
            var self = _active;
            if (self is null || !self._reqs.TryGetValue(id, out var r)) return NotFound;
            if (r.Polls > 0) { r.Polls--; return NotFound; }
            if (r.Done is null)
            {
                NativeRes res = default;
                res.Size = (uint)sizeof(NativeRes);
                res.Op = 4; res.Request = id; res.Entity = r.Entity; res.Steps = 2;
                if (self.LeaveBeforeApply || !self._players.TryGetValue(r.Entity, out var s))
                {
                    res.Status = NotFound;
                    WriteReason(res.Reason, "the player left before the change");
                }
                else
                {
                    res.Before = self.Snap(r.Entity, s);
                    var applied = 0;
                    var rem = (int)r.Value;
                    for (var i = s.Rewards.Count - 1; i >= 0 && rem > 0; i--)
                        if (s.Rewards[i] <= rem) { applied += s.Rewards[i]; rem -= s.Rewards[i]; s.Rewards.RemoveAt(i); }
                    s.Points += applied;
                    res.Applied = (uint)applied;
                    res.After = self.Snap(r.Entity, s);
                    if (applied == 0) { res.Status = Unavailable; WriteReason(res.Reason, "no unowned skill-point reward fits the remaining amount"); }
                    else if (applied < r.Value) { res.Status = Ok; WriteReason(res.Reason, $"only {applied} of {r.Value}: no unowned skill-point reward fits the remaining amount"); }
                    else res.Status = Ok;
                }
                r.Done = res;
            }
            *outRes = r.Done.Value;
            return Ok;
        }
    }
}
