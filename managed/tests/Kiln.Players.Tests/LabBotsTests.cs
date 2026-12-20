// SPDX-License-Identifier: MIT
#pragma warning disable KILNX001  // LabBots is lab-only API
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.PlayerTests;

/// <summary>Kiln.LabBots without a game: the wrapper over kiln.labbot's table (kiln_labbot.h) on a fake table: the
/// request it sends, the info it reads back, and how each answer becomes a result or an exception. The bots themselves
/// run in a lab (mods/tests/labbot-test, tools/labbot).</summary>
[Collection("labbot-table")]
public sealed unsafe class LabBotsTests : IDisposable
{
    // ---- the fake table ----
    private static int _rc;
    private static string _name = "";
    private static uint _group, _groupIndex, _flags, _leaveId, _leaveFlags;
    private static ulong _owner;
    private static uint _inputId;
    private static int _live = 7;
    private static bool _savesOff;  // FakeJoin: kiln.labbot here keeps no saves (KILN_ERR_UNAVAILABLE for a keeping join)
    private static int _oldStarted;  // FakeOldJoin: joins it started  // FakeList: how many of its bots after the newest (Failed) are in game; the rest left
    private static LabBotNative.InputData _input;
    private static readonly LabBotNative.Table* Table = MakeTable(withInput: true);
    private static readonly LabBotNative.Table* OldTable = MakeTable(withInput: false);  // kiln.labbot before input()

    private static LabBotNative.Table* MakeTable(bool withInput)
    {
        var size = withInput ? sizeof(LabBotNative.TableV2) : sizeof(LabBotNative.Table);
        var t = (LabBotNative.Table*)NativeMemory.AllocZeroed((nuint)size);
        ((uint*)t)[0] = (uint)size;  // KilnServiceHeader {size, version}
        ((uint*)t)[1] = 1;
        t->StatusFn = &FakeStatus;
        t->Join = &FakeJoin;
        t->Leave = &FakeLeave;
        t->InfoFn = &FakeInfo;
        t->List = &FakeList;
        if (withInput) ((LabBotNative.TableV2*)t)->InputFn = &FakeInput;
        return t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInput(uint id, LabBotNative.InputData* i)
    {
        _inputId = id;
        _input = *i;
        if (i->Size != 56) return 1;
        return _rc;
    }

    private static void Put(byte* dst, int cap, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        var n = Math.Min(b.Length, cap - 1);
        for (var i = 0; i < n; i++) dst[i] = b[i];
        dst[n] = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(LabBotNative.Status* s)
    {
        if (s->Size < 224) return 1;
        s->Available = _rc == 3 ? 0u : 1u;
        s->Bots = 2;
        s->Groups = 4;
        s->Publishes = 77;
        Put(s->Why, 200, _rc == 3 ? "lab servers only: needs kiln.json policy \"any\"" : "");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeJoin(ulong owner, LabBotNative.JoinRequest* rq, uint* id)
    {
        _owner = owner;
        var name = *(byte**)((byte*)rq + 8);  // KilnLabBotJoin.name {ptr, len}
        var len = *(nuint*)((byte*)rq + 16);
        _name = Encoding.UTF8.GetString(name, (int)len);
        _group = rq->Group;
        _groupIndex = rq->GroupIndex;
        _flags = rq->Flags;
        if (rq->Size != 56) return 1;
        if (_savesOff && (rq->Flags & 2) != 0) return 3;
        *id = 5;
        return _rc;
    }

    // every kiln.labbot before 1.0.0 (labbot.cpp since its first version): flags other than KILN_CLIENT are refused
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeOldJoin(ulong owner, LabBotNative.JoinRequest* rq, uint* id)
    {
        _flags = rq->Flags;
        if (rq->Size != 56 || (rq->Flags & ~1u) != 0) return 1;
        _oldStarted++;
        *id = 5;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeLeave(uint id, uint flags)
    {
        _leaveId = id;
        _leaveFlags = flags;
        return _rc;
    }

    private static void Fill(LabBotNative.Info* i, uint id, uint phase, string name)
    {
        i->Id = id;
        i->Phase = phase;
        i->Slot = 15;
        i->Machine = 0x55 << 7 | 16;
        i->Player = 0x55 << 6 | 15;
        i->Entity = phase == 5 ? 16u : 0u;
        i->RecordState = 3;
        i->Permissions = 0x3f;
        i->Group = 0x1234;
        i->SavesAcked = 2;
        i->Account = 0x1122334455667788;
        for (var k = 0; k < 16; k++) i->CharacterId[k] = (byte)(0xa0 + k);
        i->JoinedStep = 100;
        i->InGameStep = phase == 5 ? 140u : 0u;
        Put(i->Name, 40, name);
        Put(i->Reason, 200, phase == 8 ? "the game found no spawn position (record state 6)" : "in game");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInfo(uint id, LabBotNative.Info* i)
    {
        if (i->Size < 328) return 1;
        if (id != 5) return 2;
        Fill(i, 5, 5, "Bot Alder");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeList(LabBotNative.Info* o, uint cap, uint* count)
    {
        *count = 10;  // more than the wrapper's buffer: it reads what fits
        for (uint k = 0; k < cap; k++)
        {
            if (o[k].Size < 328) return 1;
            Fill(&o[k], 10 - k, k == 0 ? 8u : k <= _live ? 5u : 7u, $"bot {10 - k}");
        }
        return 0;
    }

    public LabBotsTests()
    {
        _rc = 0;
        _live = 7;
        _savesOff = false;
        _oldStarted = 0;
        LabBotNative.UseTable(Table);
    }

    public void Dispose() => LabBotNative.UseTable(null);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeDrive(uint id, float x, float y, uint held, uint* command)
    {
        if (id != 5 || x != -0.5f || y != 1 || held != 9) return 1;
        *command = 12;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSample(uint entity, uint connection, LabBotNative.Sample* sample)
    {
        if (entity != 16 || connection != ((0x55u << 6) | 15) || sample->Size != 24) return 1;
        sample->Command = 12;
        sample->ProducerStep = 64;
        sample->CommandStep = 42;
        return 0;
    }

    [Fact]
    public void SyntheticDriveChecksTheAppendedCallbacksBeforeUsingTheTable()
    {
        Assert.Throws<KilnUnavailableException>(() => LabBots.SetDriveInput(5, 0, 0));
        Assert.Throws<KilnUnavailableException>(() => LabBots.DriveSample(5));
        var table = new LabBotNative.TableV3 { Base = *(LabBotNative.TableV2*)Table };
        *(uint*)&table = (uint)sizeof(LabBotNative.TableV3);
        LabBotNative.UseTable(&table.Base.Base);
        try
        {
            // No such bot. The incomplete table must be refused before the info lookup.
            Assert.Throws<KilnUnavailableException>(() => LabBots.DriveSample(99));
            table.DriveSample = &FakeSample;
            Assert.Throws<KilnUnavailableException>(() => LabBots.DriveSample(99));
            table.DriveSample = null;
            table.Drive = &FakeDrive;
            Assert.Throws<KilnUnavailableException>(() => LabBots.DriveSample(99));
            table.DriveSample = &FakeSample;
            Assert.Equal(12u, LabBots.SetDriveInput(5, -0.5f, 1, jump: true, glider: true));
            Assert.Equal((12u, 64UL, 42UL), LabBots.DriveSample(5));
            Assert.Null(LabBots.DriveSample(99));
        }
        finally { LabBotNative.UseTable(Table); }
    }

    [Fact]
    public void TheLayoutsAreTheHeaders()
    {
        Assert.Equal(56, sizeof(LabBotNative.JoinRequest));
        Assert.Equal(328, sizeof(LabBotNative.Info));
        Assert.Equal(224, sizeof(LabBotNative.Status));
        Assert.Equal(48, sizeof(LabBotNative.Table));
        Assert.Equal(40, (int)Marshal.OffsetOf<LabBotNative.JoinRequest>(nameof(LabBotNative.JoinRequest.Account)));
        Assert.Equal(48, (int)Marshal.OffsetOf<LabBotNative.Info>(nameof(LabBotNative.Info.Account)));
        Assert.Equal(72, (int)Marshal.OffsetOf<LabBotNative.Info>(nameof(LabBotNative.Info.JoinedStep)));
        Assert.Equal(16, (int)Marshal.OffsetOf<LabBotNative.Status>(nameof(LabBotNative.Status.Publishes)));
    }

    [Fact]
    public void JoinSendsTheNameAndGroupAndReturnsTheId()
    {
        Assert.Equal(5, LabBots.Join("Bot Alder", LabBotGroup.Index, 2));
        Assert.Equal("Bot Alder", _name);
        Assert.Equal(2u, _group);
        Assert.Equal(2u, _groupIndex);
        Assert.Equal(0u, _flags);
        Assert.Equal(0ul, _owner);  // no mod calling: the core's owner
        Assert.Equal(5, LabBots.Join("Bot Ä"));
        Assert.Equal("Bot Ä", _name);
        Assert.Equal(0u, _group);  // admin by default
    }

    [Fact]
    public void JoinRefusalsBecomeExceptions()
    {
        _rc = 1;
        Assert.Throws<ArgumentException>(() => LabBots.Join("x/y"));
        _rc = 2;
        _live = 1;
        var room = Assert.Throws<InvalidOperationException>(() => LabBots.Join("Bot Birch")).Message;
        Assert.Contains("no room", room);
        // each bot needs a machine index no bot held in this server session (lab p1): a restart gives them back
        Assert.Contains("restart the lab", room);
        _rc = 3;
        var e = Assert.Throws<KilnUnavailableException>(() => LabBots.Join("Bot Birch"));
        Assert.Equal(LabBots.Capability, e.Capability);
        Assert.Contains("policy", e.Message);
        Assert.Throws<ArgumentNullException>(() => LabBots.Join(null!));
    }

    [Fact]
    public void JoinKeepingSavesSendsTheKeepFlagsAndJoinNone()
    {
        Assert.Equal(5, LabBots.JoinKeepingSaves("Bot Alder"));
        Assert.Equal(2u, _flags);  // KILN_LABBOT_JOIN_KEEP_SAVES: a new character whose saves are kept
        Assert.Equal("Bot Alder", _name);
        Assert.Equal(0u, _group);
        Assert.Equal(5, LabBots.JoinKeepingSaves("Bot Alder", savedCharacter: true, LabBotGroup.Index, 3));
        Assert.Equal(6u, _flags);  // + SAVED_CHARACTER
        Assert.Equal(2u, _group);
        Assert.Equal(3u, _groupIndex);
        Assert.Equal(5, LabBots.Join("Bot Alder"));
        Assert.Equal(0u, _flags);  // the shipped Join: a new character, nothing kept, as before
        Assert.Throws<ArgumentNullException>(() => LabBots.JoinKeepingSaves(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => LabBots.JoinKeepingSaves("Bot Alder", true, (LabBotGroup)7));
    }

    [Fact]
    public void AnOlderKilnLabbotRefusesASavedRejoinRatherThanStartANewCharacter()
    {
        var old = *Table;
        old.Join = &FakeOldJoin;
        LabBotNative.UseTable(&old);
        try
        {
            var e = Assert.Throws<InvalidOperationException>(() => LabBots.JoinKeepingSaves("Bot Alder", savedCharacter: true));
            Assert.Contains("older than 1.0.0", e.Message);
            Assert.Equal(6u, _flags);
            Assert.Throws<InvalidOperationException>(() => LabBots.JoinKeepingSaves("Bot Alder"));
            Assert.Equal(0, _oldStarted);  // no join started: no new character stood in for the saved one
            // the name rules still answer first; the plain join still works there
            Assert.Contains("letters, digits", Assert.Throws<ArgumentException>(() => LabBots.JoinKeepingSaves("x/y", true)).Message);
            Assert.Equal(5, LabBots.Join("Bot Alder"));
            Assert.Equal(1, _oldStarted);
        }
        finally { LabBotNative.UseTable(Table); }
    }

    [Fact]
    public void AServerThatKeepsNoSavesSaysSoForAKeepingJoinOnly()
    {
        _savesOff = true;
        var e = Assert.Throws<KilnUnavailableException>(() => LabBots.JoinKeepingSaves("Bot Alder", savedCharacter: true));
        Assert.Equal(LabBots.Capability, e.Capability);
        Assert.Contains("keeps no saves", e.Message);
        Assert.Contains("saved rejoins off", e.Message);
        Assert.Equal(5, LabBots.Join("Bot Alder"));  // ordinary joins are not affected
        _savesOff = false;
        _rc = 3;  // bots unavailable altogether: the status's reason, as for Join
        Assert.Contains("policy", Assert.Throws<KilnUnavailableException>(() => LabBots.JoinKeepingSaves("Bot Alder")).Message);
        _rc = 1;  // a live bot has the name: the name's rule, not the version
        Assert.Contains("a live bot", Assert.Throws<ArgumentException>(() => LabBots.JoinKeepingSaves("bot 9", true)).Message);
    }

    [Fact]
    public void AnInvalidArgumentSaysWhichRuleTheJoinBroke()
    {
        _rc = 1;  // kiln.labbot answers KILN_ERR_INVALID_ARGUMENT for each of these
        Assert.Contains("letters, digits", Assert.Throws<ArgumentException>(() => LabBots.Join("x/y")).Message);
        Assert.Contains("either end", Assert.Throws<ArgumentException>(() => LabBots.Join(" Bot")).Message);
        Assert.Contains("1 to 32", Assert.Throws<ArgumentException>(() => LabBots.Join(new string('a', 33))).Message);
        // FakeList: "bot 9" is in game
        Assert.Contains("a live bot", Assert.Throws<ArgumentException>(() => LabBots.Join("bot 9")).Message);
        // a valid name no live bot has: the same name may join again (lab p1: the hang after a bot left was its machine
        // index, not its character), so no rule of this wrapper's knows why: kiln.log does
        var e = Assert.Throws<ArgumentException>(() => LabBots.Join("Bot Alder"));
        Assert.Contains("kiln.log", e.Message);
        Assert.DoesNotContain("logged in earlier", e.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => LabBots.Join("Bot Alder", (LabBotGroup)7));
    }

    [Fact]
    public void ANoRoomRefusalSaysWhichLimitTheJoinMet()
    {
        _rc = 2;  // kiln.labbot answers KILN_ERR_NOT_FOUND for each of these (kiln.log says which)
        _live = 4;
        var full = Assert.Throws<InvalidOperationException>(() => LabBots.Join("Bot Birch")).Message;
        Assert.Contains($"{LabBots.Max} bots are live", full);
        Assert.DoesNotContain("restart the lab", full);
        _live = 1;
        // Each bot needs a fresh machine index the build's voxel store can use (27054986 excludes index 16).
        var spent = Assert.Throws<InvalidOperationException>(() => LabBots.Join("Bot Birch")).Message;
        Assert.Contains("no machine index is left", spent);
        Assert.Contains("depends on the server build", spent);
        Assert.Contains("connected players", spent);
        Assert.DoesNotContain("about 15 joins", spent);
        Assert.Contains("restart the lab", spent);
        Assert.DoesNotContain("bots are live", spent);
        Assert.DoesNotContain("user group", spent);
        // FakeStatus: 4 user groups
        var group = Assert.Throws<InvalidOperationException>(() => LabBots.Join("Bot Birch", LabBotGroup.Index, 9)).Message;
        Assert.Contains("no user group 9 (it has 4)", group);
        Assert.DoesNotContain("restart the lab", group);
    }

    [Fact]
    public void LeaveSendsTheDropFlag()
    {
        LabBots.Leave(5);
        Assert.Equal((5u, 0u), (_leaveId, _leaveFlags));
        LabBots.Leave(5, drop: true);
        Assert.Equal(1u, _leaveFlags);
        _rc = 2;
        Assert.Throws<ArgumentException>(() => LabBots.Leave(9));
    }

    [Fact]
    public void InfoReadsEveryField()
    {
        var b = LabBots.Info(5)!;
        Assert.Equal(5, b.Id);
        Assert.Equal(LabBotPhase.InGame, b.Phase);
        Assert.True(b.InGame);
        Assert.False(b.Ended);
        Assert.Equal("Bot Alder", b.Name);
        Assert.Equal(15, b.Slot);
        Assert.Equal((uint)(0x55 << 7 | 16), b.Machine);
        Assert.Equal((uint)(0x55 << 6 | 15), b.Connection);
        Assert.Equal(new EntityId(16), b.Entity);
        Assert.Equal(3, b.RecordState);
        Assert.Equal(0x3fu, b.Permissions);
        Assert.Equal(0x1234u, b.Group);
        Assert.Equal(2, b.SavesAcked);
        Assert.Equal(0x1122334455667788ul, b.Account);
        Assert.Equal(new Guid([0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xab, 0xac, 0xad, 0xae, 0xaf]), b.CharacterId);
        Assert.Equal((100ul, 140ul), (b.JoinedStep, b.InGameStep));
        Assert.Equal("in game", b.Reason);
        Assert.Null(LabBots.Info(6));
    }

    [Fact]
    public void AllReadsWhatFitsNewestFirst()
    {
        var all = LabBots.All();
        Assert.Equal(LabBots.Max * 2, all.Count);
        Assert.Equal(10, all[0].Id);
        Assert.Equal(LabBotPhase.Failed, all[0].Phase);
        Assert.True(all[0].Ended);
        Assert.Contains("spawn position", all[0].Reason);
        Assert.Equal("bot 9", all[1].Name);
    }

    [Fact]
    public void StatusSaysWhy()
    {
        var s = LabBots.Status();
        Assert.True(s.Available);
        Assert.Equal((2, 4, 77ul, ""), (s.Bots, s.Groups, s.Publishes, s.Why));
        _rc = 3;
        Assert.Contains("policy", LabBots.Status().Why);
    }

    [Fact]
    public void SetCameraSendsTheCameraAsTheGameHoldsIt()
    {
        var at = new WorldPosition(3841.5, 837.25, -12.5);
        var q = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0.3f, 0);
        LabBots.SetCamera(5, at, q, 2.5f);
        Assert.Equal(5u, _inputId);
        Assert.Equal(56u, _input.Size);
        Assert.Equal(1u, _input.Flags);  // KILN_LABBOT_INPUT_CAMERA only: the readiness stays as it was
        Assert.Equal(3841L << 32 | 0x80000000L, _input.X);  // keen::WorldPosition: 32.32 fixed point metres
        Assert.Equal(837L << 32 | 0x40000000L, _input.Y);
        Assert.Equal(-(12L << 32 | 0x80000000L), _input.Z);
        // normalised on the way (a unit quaternion stays one, give or take a float's last bit)
        Assert.Equal(q.X, _input.Qx, 6);
        Assert.Equal(q.Y, _input.Qy, 6);
        Assert.Equal(q.Z, _input.Qz, 6);
        Assert.Equal(q.W, _input.Qw, 6);
        Assert.Equal(2.5f, _input.Distance);
        LabBots.SetCamera(5, at, new Quaternion(0, 0, 0, 2));  // not unit: sent as the unit rotation it is
        Assert.Equal((0f, 0f, 0f, 1f), (_input.Qx, _input.Qy, _input.Qz, _input.Qw));
        Assert.Equal(0f, _input.Distance);  // the default boom
    }

    [Fact]
    public void SetReadySendsTheReadinessAlone()
    {
        LabBots.SetReady(5);
        Assert.Equal((5u, 2u, 1u), (_inputId, _input.Flags, _input.Ready));  // KILN_LABBOT_INPUT_READY only
        LabBots.SetReady(5, ready: false);
        Assert.Equal((2u, 0u), (_input.Flags, _input.Ready));
    }

    [Fact]
    public void InputRefusalsBecomeExceptions()
    {
        // checked before kiln.labbot is asked: a rotation that is none, a negative or endless boom
        _inputId = 0;
        Assert.Throws<ArgumentException>(() => LabBots.SetCamera(5, new WorldPosition(1, 2, 3), new Quaternion(0, 0, 0, 0)));
        Assert.Throws<ArgumentException>(() => LabBots.SetCamera(5, new WorldPosition(1, 2, 3), new Quaternion(float.NaN, 0, 0, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => LabBots.SetCamera(5, new WorldPosition(1, 2, 3), Quaternion.Identity, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LabBots.SetCamera(5, new WorldPosition(1, 2, 3), Quaternion.Identity, float.PositiveInfinity));
        Assert.Equal(0u, _inputId);
        _rc = 2;
        Assert.Contains("no live bot", Assert.Throws<ArgumentException>(() => LabBots.SetReady(9)).Message);
        _rc = 1;
        Assert.Throws<ArgumentException>(() => LabBots.SetCamera(5, new WorldPosition(1, 2, 3), Quaternion.Identity));
        _rc = 3;
        var e = Assert.Throws<KilnUnavailableException>(() => LabBots.SetReady(5));
        Assert.Equal(LabBots.Capability, e.Capability);
    }

    [Fact]
    public void AnOlderKilnLabbotHasNoInput()
    {
        LabBotNative.UseTable(OldTable);
        var e = Assert.Throws<KilnUnavailableException>(() => LabBots.SetReady(5));
        Assert.Equal(LabBots.Capability, e.Capability);
        Assert.Contains("newer kiln.labbot", e.Message);
        Assert.Equal(5, LabBots.Join("Bot Alder"));  // the rest of it still works
    }

    [Fact]
    public void TheInputLayoutIsTheHeaders()
    {
        Assert.Equal(56, sizeof(LabBotNative.InputData));
        Assert.Equal(56, sizeof(LabBotNative.TableV2));
        Assert.Equal(8, (int)Marshal.OffsetOf<LabBotNative.InputData>(nameof(LabBotNative.InputData.X)));
        Assert.Equal(32, (int)Marshal.OffsetOf<LabBotNative.InputData>(nameof(LabBotNative.InputData.Qx)));
        Assert.Equal(48, (int)Marshal.OffsetOf<LabBotNative.InputData>(nameof(LabBotNative.InputData.Distance)));
        Assert.Equal(52, (int)Marshal.OffsetOf<LabBotNative.InputData>(nameof(LabBotNative.InputData.Ready)));
    }

    [Fact]
    public void WithoutKilnLabbotEveryMemberThrowsKilnUnavailable()
    {
        LabBotNative.UseTable(null);
        Assert.Equal("kiln.labbot", Assert.Throws<KilnUnavailableException>(() => LabBots.Status()).Capability);
        Assert.Throws<KilnUnavailableException>(() => LabBots.Join("Bot Alder"));
        Assert.Throws<KilnUnavailableException>(() => LabBots.Info(1));
        Assert.Throws<KilnUnavailableException>(() => LabBots.All());
        Assert.Throws<KilnUnavailableException>(() => LabBots.SetReady(1));
    }
}
