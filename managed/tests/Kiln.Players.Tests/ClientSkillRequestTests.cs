// SPDX-License-Identifier: MIT
// ClientSkills.Unlock / Unlearn / ResetAll (Kiln.Skills, ClientSkillRequests.cs) against a fake kiln.client.skill_input v1
// table: the binding is kiln_client_skill_input.h byte for byte; each call sends the request the header says with the
// calling mod's owner; the native answers become the documented results and exceptions; a request reads its state, version,
// messages and host confirmation and cancels through the table; the public surface is the settled one. The producer itself
// is native and host-tested (native/core/tests/test-client-skill-input.sh).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

[Collection("client-skill-input-table")]
public sealed unsafe class ClientSkillRequestTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly ModContext? _previousMod = ModContext.CurrentMod;
    private readonly ClientSkillInputNative.Table* _table;
    private readonly ModContext _mod;
    private static ClientSkillRequestTests _current = null!;
    private bool _row = true, _serve = true;
    private int _submitRc;
    private ulong _owner, _session;
    private ClientSkillInputNative.Request _sent;
    private ClientSkillInputNative.Status _status;
    private uint _cancelled, _statusId, _cancelId;

    private sealed class FakeBackend(ClientSkillRequestTests test) : IKilnBackend
    {
        public string Version => "0.2.0-dev.32.9";
        public bool IsTickThread => false;
        public bool HasFeature(string name) => test._row && name == ClientSkills.RequestCapability;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => test._serve && name == "kiln.client.skill_input" ? (nint)test._table : 0;
    }

    public ClientSkillRequestTests()
    {
        _current = this;
        _table = (ClientSkillInputNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ClientSkillInputNative.Table));
        _table->Header.Size = (uint)sizeof(ClientSkillInputNative.Table);
        _table->Header.Version = 1;
        _table->Submit = &Submit;
        _table->GetStatus = &Status;
        _table->CancelFn = &Cancel;
        Backend.Current = new FakeBackend(this);
        Capabilities.Reset();
        _mod = HostAccess.CreateContext(new ModInfo("loadout", "Loadout", "1", Path.GetTempPath()), 4242, Path.GetTempPath());
        ModContext.CurrentMod = _mod;
    }

    public void Dispose()
    {
        _mod.Retire();
        ModContext.CurrentMod = _previousMod;
        Backend.Current = _previousBackend;
        Capabilities.Reset();
        NativeMemory.Free(_table);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Submit(ulong owner, ulong session, ClientSkillInputNative.Request* q, uint* id)
    {
        var t = _current;
        t._owner = owner;
        t._session = session;
        t._sent = *q;
        *id = t._submitRc == 0 ? 9u : 0u;
        return t._submitRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(ulong owner, uint id, ClientSkillInputNative.Status* s)
    {
        var t = _current;
        t._statusId = id;
        if (s->Size < 40 || owner != 4242) return 1;
        *s = t._status;
        s->Size = 40;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong owner, uint id, uint* cancelled)
    {
        var t = _current;
        t._cancelId = id;
        *cancelled = owner == 4242 ? t._cancelled : 0;
        return 0;
    }

    private static int Offset<T>(T* start, void* field) where T : unmanaged => (int)((byte*)field - (byte*)start);

    [Fact]
    public void The_binding_is_kiln_client_skill_input_h_byte_for_byte()
    {
        Assert.Equal(16, sizeof(ClientSkillInputNative.Request));
        Assert.Equal(40, sizeof(ClientSkillInputNative.Status));
        Assert.Equal(32, sizeof(ClientSkillInputNative.Table));
        var q = default(ClientSkillInputNative.Request);
        Assert.Equal((4, 8, 12), (Offset(&q, &q.Op), Offset(&q, &q.Node), Offset(&q, &q.Reserved)));
        var s = default(ClientSkillInputNative.Status);
        Assert.Equal(new[] { 4, 8, 12, 16, 20, 24, 28, 32 },
            new[] { Offset(&s, &s.State), Offset(&s, &s.Op), Offset(&s, &s.Node), Offset(&s, &s.Player), Offset(&s, &s.Version),
                Offset(&s, &s.Flags), Offset(&s, &s.Steps), Offset(&s, &s.AgeMs) });
        var t = default(ClientSkillInputNative.Table);
        Assert.Equal((8, 16, 24), (Offset(&t, &t.Submit), Offset(&t, &t.GetStatus), Offset(&t, &t.CancelFn)));
        // KILN_SKILL_INPUT_UNLOCK / _UNLEARN / _RESET and the states, as the header numbers them
        Assert.Equal(new uint[] { 0, 1, 2 }, Enum.GetValues<ClientSkillAction>().Select(a => (uint)a));
        Assert.Equal(new[] { "Unknown", "Queued", "Sent", "Consumed", "Applied", "Delivered", "Superseded", "TimedOut", "Cancelled" },
            Enum.GetValues<ClientSkillRequestState>().OrderBy(v => (uint)v).Select(v => v.ToString()));
        Assert.Equal((60, 10000), (ClientSkills.RequestHoldMessages, ClientSkills.RequestQueueMilliseconds));
    }

    [Fact]
    public void Each_call_sends_the_headers_request_with_the_calling_mods_owner()
    {
        Assert.True(ClientSkills.CanRequest);
        var r = ClientSkills.Unlock(0xc01ee111);
        Assert.True(r.Ok);
        Assert.Equal(ClientSkillRefusal.None, r.Refusal);
        Assert.Equal((16u, 0u, 0xc01ee111u, 0u), (_sent.Size, _sent.Op, _sent.Node, _sent.Reserved));
        Assert.Equal((4242ul, 0ul), (_owner, _session));
        Assert.Equal((9u, ClientSkillAction.Unlock, 0xc01ee111u), (r.Request!.Id, r.Request.Action, r.Request.Node));
        Assert.True(ClientSkills.Unlearn(0x1234).Ok);
        Assert.Equal((1u, 0x1234u), (_sent.Op, _sent.Node));
        Assert.True(ClientSkills.ResetAll().Ok);
        Assert.Equal((2u, 0u), (_sent.Op, _sent.Node));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientSkills.Unlock(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientSkills.Unlearn(0));
    }

    [Fact]
    public void A_request_reads_its_state_and_cancels_through_the_table()
    {
        var req = ClientSkills.Unlock(77).Request!;
        _status = new ClientSkillInputNative.Status { State = 2, Op = 0, Node = 77, Player = 72, Version = 106, Flags = 1, Steps = 3 };
        Assert.Equal(ClientSkillRequestState.Sent, req.State);
        Assert.Equal(9u, _statusId);
        Assert.False(req.IsFinal);
        Assert.Equal((106u, 3, false), (req.Version, req.Messages, req.ConfirmedByHost));
        _status.State = 3;
        Assert.Equal(ClientSkillRequestState.Consumed, req.State);
        Assert.True(req.IsFinal);
        Assert.True(req.ConfirmedByHost);
        _status.State = 6;
        Assert.False(req.ConfirmedByHost);  // a superseded request can have run, including on a host
        _status.State = 5;
        _status.Flags = 3;
        Assert.False(req.ConfirmedByHost);  // HOST is a source flag, not confirmation of this request
        _status.State = 42;  // a newer native state this Kiln.Skills does not know
        Assert.Equal(ClientSkillRequestState.Unknown, req.State);
        _cancelled = 1;
        Assert.True(req.Cancel());
        Assert.Equal(9u, _cancelId);
        _cancelled = 0;
        Assert.False(req.Cancel());
        Assert.Equal("skill request 9 (Unlock 0x0000004d)", req.ToString());
        _serve = false;  // reads never throw
        Backend.Current = new FakeBackend(this);  // a new backend: the table is looked up again, and is not there
        Assert.Equal(ClientSkillRequestState.Unknown, req.State);
        Assert.False(req.Cancel());
    }

    [Fact]
    public void The_native_answers_become_the_documented_results()
    {
        _submitRc = 200;
        Assert.Equal(ClientSkillRefusal.Busy, ClientSkills.Unlock(5).Refusal);
        _submitRc = 201;
        var stale = ClientSkills.Unlock(5);
        Assert.False(stale.Ok);
        Assert.Equal(ClientSkillRefusal.Stale, stale.Refusal);
        Assert.Null(stale.Request);
        Assert.NotNull(stale.Reason);
        _submitRc = 6;
        Assert.Equal(ClientSkillRefusal.ModUnloaded, ClientSkills.Unlock(5).Refusal);
        _submitRc = 1;
        Assert.Equal(ClientSkillRefusal.Rejected, ClientSkills.Unlock(5).Refusal);
        _submitRc = 3;
        Assert.Throws<KilnUnavailableException>(() => ClientSkills.Unlock(5));
    }

    [Fact]
    public void Off_without_the_table_the_row_or_mod_code()
    {
        _row = false;
        Capabilities.Reset();
        Assert.False(ClientSkills.CanRequest);
        Assert.Throws<KilnUnavailableException>(() => ClientSkills.Unlock(5));
        _row = true;
        Capabilities.Reset();
        ModContext.CurrentMod = null;
        Assert.Throws<InvalidOperationException>(() => ClientSkills.ResetAll());
        ModContext.CurrentMod = _mod;
        _serve = false;
        Backend.Current = new FakeBackend(this);  // a new backend: the table is looked up again
        Assert.False(ClientSkills.CanRequest);
        Assert.Throws<KilnUnavailableException>(() => ClientSkills.Unlearn(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_table_missing_a_required_callback_is_unavailable(bool missingStatus)
    {
        if (missingStatus) _table->GetStatus = null;
        else _table->CancelFn = null;
        Assert.False(ClientSkills.CanRequest);
        Assert.Throws<KilnUnavailableException>(() => ClientSkills.Unlock(5));
    }

    [Fact]
    public void The_public_surface_is_the_settled_one()
    {
        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        var names = typeof(ClientSkills).GetMembers(flags).Where(m => m is not System.Reflection.MethodInfo { IsSpecialName: true })
            .Select(m => m.Name).ToHashSet();
        Assert.Subset(names, new HashSet<string> { "CanRequest", "RequestCapability", "RequestHoldMessages", "RequestQueueMilliseconds",
            "Unlock", "Unlearn", "ResetAll" });
        Assert.Equal(new[] { "Action", "ConfirmedByHost", "Id", "IsFinal", "Messages", "Node", "State", "Version" },
            typeof(ClientSkillRequest).GetProperties().Select(p => p.Name).Order());
        Assert.Equal("client.skill_input", ClientSkills.RequestCapability);
    }

    // 1.0: a late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) asks
    // the server nothing, as the gone mod or as Kiln's own, and answers ModUnloaded without a throw
    [Fact]
    public void A_late_call_of_an_unloaded_mod_asks_nothing_and_answers_ModUnloaded()
    {
        var old = HostAccess.CreateContext(new ModInfo("late-loadout", "Late", "1", Path.GetTempPath()), 4343, Path.GetTempPath());
        var answers = new System.Collections.Concurrent.ConcurrentQueue<(bool, ClientSkillRefusal)>();
        var sent = () => (_owner, _sent.Op, _sent.Node);
        Kiln.TestKit.LateCalls.LateCall(old, () => { var r = ClientSkills.Unlock(0xa002); answers.Enqueue((r.Ok, r.Refusal)); }, sent);
        Kiln.TestKit.LateCalls.LateCall(old, () => { var r = ClientSkills.Unlearn(0xa002); answers.Enqueue((r.Ok, r.Refusal)); }, sent);
        Kiln.TestKit.LateCalls.LateCall(old, () => { var r = ClientSkills.ResetAll(); answers.Enqueue((r.Ok, r.Refusal)); }, sent);
        Assert.Equal(9, answers.Count);
        Assert.All(answers, a => Assert.Equal((false, ClientSkillRefusal.ModUnloaded), a));
        Assert.Equal(0ul, _owner);
    }
}
