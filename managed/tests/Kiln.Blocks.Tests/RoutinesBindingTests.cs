// SPDX-License-Identifier: MIT
// Routines (Npc/Routines.cs) over a table this test serves in place of kiln.routines: what goes to the service, what a
// mod gets back, which events are posted, and what throws. The service's own rules (the queue, owners, revisions) are
// the native tests' and the kit's fake's; here the answers are scripted, so each is one the service can give
// (kiln_routines.h).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.BlockTests;

public sealed unsafe class RoutinesBindingTests : IDisposable
{
    private const string ModId = "routine-test";
    private const ulong ModOwner = 31;

    // ---- the table this test serves ------------------------------------------------------------------------------

    private sealed class Backend_ : IKilnBackend
    {
        public bool Tick = true, Feature = true, Table = true;
        public string Version => "test";
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => Feature && name == "routines.decisions";
        public nint Service(string name, uint minVersion) => Table && name == "kiln.routines" ? (nint)Served : 0;
        public void Log(ulong owner, LogLevel level, string text) => Logged.Add(text);
        public readonly List<string> Logged = [];
    }

    private sealed record Call(string Function, ulong Owner, uint NpcId, string? Plan, nint Done, nint User);

    private static readonly RoutineNative.Table* Served = MakeTable();
    private static readonly List<Call> Calls = [];
    private static int _answer;
    private static int _travelRestoreAnswer;
    private static ulong _tickets;
    private static string? _snapshot;
    private static nint _eventFn, _eventUser;
    private static readonly List<ulong> Revoked = [];

    private static RoutineNative.Table* MakeTable()
    {
        var t = (RoutineNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RoutineNative.Table));  // process lifetime
        t->Header = new ServiceHeader { Size = (uint)sizeof(RoutineNative.Table), Version = 1 };
        t->Assign = &Assign;
        t->Remove = &Remove;
        t->Resume = &Resume;
        t->Inspect = &Inspect;
        t->RevokeOwner = &RevokeOwner;
        t->SubscribeEvents = &Subscribe;
        t->UnsubscribeEvents = &Unsubscribe;
        t->Restore = &Restore;
        t->SetRevisionFloor = &SetFloor;
        t->ClaimMod = &ClaimMod;
        return t;
    }

    private static readonly List<(ulong Owner, string Mod)> Claims = [];
    private static int _restoresWhenQueued = -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClaimMod(ulong owner, NativeStr mod)
    {
        Claims.Add((owner, mod.ToString()));
        return RoutineNative.Ok;
    }

    private sealed record Restored(ulong Owner, uint NpcId, string Plan, ulong Revision, uint Flags, string Reason);
    private static readonly List<Restored> Restores = [];
    private static readonly List<ulong> Floors = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Restore(ulong owner, uint npc, NativeStr plan, ulong revision, uint flags, NativeStr reason,
        delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void> done, void* user, ulong* ticket)
    {
        if (npc == 8 && _travelRestoreAnswer != RoutineNative.Ok) return _travelRestoreAnswer;
        Restores.Add(new Restored(owner, npc, plan.ToString(), revision, flags, reason.ToString()));
        *ticket = ++_tickets;
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetFloor(ulong floor)
    {
        Floors.Add(floor);
        return RoutineNative.Ok;
    }

    private static int Queue(string function, ulong owner, uint npc, string? plan, void* done, void* user, ulong* ticket)
    {
        Calls.Add(new Call(function, owner, npc, plan, (nint)done, (nint)user));
        _restoresWhenQueued = Restores.Count;
        *ticket = 0;
        if (_answer != RoutineNative.Ok) return _answer;
        *ticket = ++_tickets;
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Assign(ulong owner, uint npc, NativeStr plan, delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void> done, void* user,
        ulong* ticket) => Queue("assign", owner, npc, plan.ToString(), done, user, ticket);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Remove(ulong owner, uint npc, delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void> done, void* user, ulong* ticket) =>
        Queue("remove", owner, npc, null, done, user, ticket);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Resume(ulong owner, uint npc, delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void> done, void* user, ulong* ticket) =>
        Queue("resume", owner, npc, null, done, user, ticket);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Inspect(uint npc, byte* json, nuint cap, nuint* length)
    {
        Calls.Add(new Call("inspect", 0, npc, null, 0, 0));
        *length = 0;
        if (_snapshot is null) return RoutineNative.NotFound;
        var bytes = Encoding.UTF8.GetBytes(_snapshot);
        *length = (nuint)bytes.Length;
        if ((nuint)bytes.Length > cap) return RoutineNative.BufferTooSmall;
        bytes.CopyTo(new Span<byte>(json, bytes.Length));
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RevokeOwner(ulong owner) => Revoked.Add(owner);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<NativeStr, void*, void> fn, void* user, ulong* handle)
    {
        (_eventFn, _eventUser) = ((nint)fn, (nint)user);
        *handle = 1;
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong handle) => RoutineNative.Ok;

    /// <summary>The service completes call <paramref name="index"/> (as on its Post).</summary>
    private static void Complete(int index, bool ok, ulong revision, string reason = "")
    {
        // the n-th queued call (Resume reads the routine first: an inspect is not queued)
        var c = Calls.Where(x => x.Function != "inspect").ElementAt(index);
        var bytes = Encoding.UTF8.GetBytes(reason);
        fixed (byte* p = bytes)
        {
            var r = new RoutineNative.Result
            {
                Size = (uint)sizeof(RoutineNative.Result), Ok = ok ? 1u : 0u, Ticket = 1, Revision = revision, NpcId = c.NpcId,
                Reason = new NativeStr { Ptr = bytes.Length == 0 ? null : p, Len = (nuint)bytes.Length },
            };
            ((delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void>)c.Done)(&r, (void*)c.User);
        }
    }

    /// <summary>The service sends an event document.</summary>
    private static void Send(string json)
    {
        Assert.NotEqual(0, _eventFn);
        var bytes = Encoding.UTF8.GetBytes(json);
        fixed (byte* p = bytes)
            ((delegate* unmanaged[Cdecl]<NativeStr, void*, void>)_eventFn)(new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, (void*)_eventUser);
    }

    // ---- setup ------------------------------------------------------------------------------------------------------

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly Backend_ _backend = new();
    private readonly ModContext _mod;
    private readonly List<KilnEvent> _events = [];
    private readonly EventSubscription _onAssignment, _onTask;
    private readonly BlockHandle<RoutineBlock> _day;
    private readonly Villager _villager = new(new EntityId(4242), 7);

    public RoutinesBindingTests()
    {
        RoutineRegistry.Forget(ModId);
        Calls.Clear();
        Revoked.Clear();
        Restores.Clear();
        _travelRestoreAnswer = RoutineNative.Ok;
        Floors.Clear();
        Claims.Clear();
        _restoresWhenQueued = -1;
        (_answer, _snapshot, _eventFn, _eventUser) = (RoutineNative.Ok, null, 0, 0);
        Backend.Current = _backend;
        Capabilities.Reset();
        Routines.ResetForTests();
        _mod = HostAccess.CreateContext(new ModInfo(ModId, ModId, "1", ""), ModOwner, "");
        HostAccess.Current = _mod;
        _day = Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        _onAssignment = Events.On<RoutineAssignmentChangedEvent>(_events.Add);
        _onTask = Events.On<RoutineTaskChangedEvent>(_events.Add);
    }

    public void Dispose()
    {
        _onAssignment.Dispose();
        _onTask.Dispose();
        Routines.ResetForTests();
        RoutineRegistry.Forget(ModId);
        RoutineRegistry.Forget("routine-other");
        HostAccess.Current = _caller;
        Backend.Current = _previous;
        Capabilities.Reset();
    }

    private static BlockHandle<RoutineBlock> Define(ModBlocks mod, string name, RoutineBlock b)
    {
        var (handle, low, _) = Compiler.Lower(mod, name, b);
        low.Commit();
        mod.Handles[name] = handle;
        return (BlockHandle<RoutineBlock>)handle;
    }

    private const string Snapshot =
        """{"npcId":7,"owner":"routine-test","key":"routine-test:day","planVersion":2,"revision":1,"assignment":"Assigned","windowIndex":0,"invocation":3,"task":"inspect","taskState":"Started","nativeState":5,"lastReason":null,"paused":false}""";

    // ---- the plan's S3 proofs -----------------------------------------------------------------------------------------

    [Fact]
    public void Assign_sends_the_plans_wire_document_and_completes_Ok_when_the_service_says_the_assignment_changed()
    {
        var task = Routines.Assign(_villager, _day);
        var call = Assert.Single(Calls, c => c.Function == "assign");
        Assert.Equal((ModOwner, 7u, RoutineTests.GoldenWire), (call.Owner, call.NpcId, call.Plan));
        Assert.False(task.IsCompleted);                                     // until the service's Post
        // the villager is paused and no window is active: still Ok, the assignment changed (kiln_routines.h)
        Complete(0, ok: true, revision: 1);
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(new RoutineResult(true, null, 7, 1), task.Result);
        Assert.NotEqual(0, _eventFn);                                       // the events are subscribed with the first call
    }

    [Fact]
    public void A_later_task_refusal_reaches_only_the_task_event()
    {
        var task = Routines.Assign(_villager, _day);
        Complete(0, ok: true, revision: 1);
        Send($$"""{"type":"assignment","before":null,"after":{{Snapshot}},"reason":"Assigned","teardown":false}""");
        Send("""{"type":"task","npcId":7,"key":"routine-test:day","planVersion":2,"revision":1,"invocation":3,"windowIndex":1,"task":"sleep","from":"Chosen","to":"Refused","reason":"NativeSleepNotCurrentlyAllowed","teardown":false}""");
        Assert.Equal(new RoutineResult(true, null, 7, 1), task.Result);     // the answer stays the assignment's
        var assigned = Assert.IsType<RoutineAssignmentChangedEvent>(_events[0]);
        Assert.Null(assigned.Before);
        Assert.Equal(("Assigned", false, RoutineAssignmentState.Assigned, "routine-test", 3ul, VillagerState.FindTarget),
            (assigned.Reason, assigned.Teardown, assigned.After.Assignment, assigned.After.Owner, assigned.After.Invocation, assigned.After.NativeState));
        Assert.Equal(new InspectTask(), assigned.After.Task);
        var refused = Assert.IsType<RoutineTaskChangedEvent>(_events[1]);
        Assert.Equal((7u, "routine-test:day", 2u, 1ul, 3ul, RoutineTaskState.Chosen, RoutineTaskState.Refused, "NativeSleepNotCurrentlyAllowed", false),
            (refused.NpcId, refused.Key, refused.PlanVersion, refused.Revision, refused.Invocation, refused.From, refused.To, refused.Reason, refused.Teardown));
        Assert.Equal(new SleepTask(), refused.Task);
        Assert.Equal(2, _events.Count);
    }

    [Fact]
    public void An_already_effective_Remove_or_Resume_is_Ok_with_no_revision_and_no_event()
    {
        var remove = Routines.Remove(_villager);
        var resume = Routines.Resume(_villager);
        Assert.Equal(["remove", "inspect", "resume"], Calls.Select(c => c.Function));  // Resume reads whose routine it is first
        Assert.All(Calls, c => Assert.Equal(7u, c.NpcId));
        Complete(0, ok: true, revision: 0);                                   // nothing to remove
        Complete(1, ok: true, revision: 4);                                   // not suspended: the old revision
        Assert.Equal(new RoutineResult(true, null, 7, 0), remove.Result);
        Assert.Equal(new RoutineResult(true, null, 7, 4), resume.Result);
        Assert.Empty(_events);
    }

    // ---- refusals, and what throws ----------------------------------------------------------------------------------

    [Fact]
    public void A_refusal_on_Post_is_Ok_false_with_the_services_reason()
    {
        var other = Routines.Assign(_villager, _day);
        var resume = Routines.Resume(_villager);
        Complete(0, ok: false, revision: 5, "OwnedBy:other-mod");
        Complete(1, ok: false, revision: 0, "NotAssigned");
        Assert.Equal(new RoutineResult(false, "OwnedBy:other-mod", 7, 5), other.Result);
        Assert.Equal(new RoutineResult(false, "NotAssigned", 7, 0), resume.Result);
    }

    [Fact]
    public void A_full_queue_is_QueueFull_at_once_and_no_world_is_WorldStopped()
    {
        _answer = RoutineNative.BufferTooSmall;
        var full = Routines.Assign(_villager, _day);
        Assert.Equal(new RoutineResult(false, "QueueFull", 7, 0), full.Result);
        _answer = RoutineNative.Unavailable;                                  // the row reads on: the service has no world
        var stopped = Routines.Remove(_villager);
        Assert.Equal(new RoutineResult(false, "WorldStopped", 7, 0), stopped.Result);
        _answer = RoutineNative.Ok;
        // nothing waits for the refused calls: a late callback with their ids finds nothing
        var later = Routines.Resume(_villager);
        Complete(2, ok: true, revision: 1);
        Assert.Equal(new RoutineResult(true, null, 7, 1), later.Result);
    }

    [Fact]
    public void A_bad_argument_the_service_finds_throws_ArgumentException_and_a_wrong_thread_answer_InvalidOperationException()
    {
        _answer = RoutineNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => { _ = Routines.Assign(_villager, _day); });
        _answer = RoutineNative.WrongThread;
        Assert.Throws<InvalidOperationException>(() => { _ = Routines.Remove(_villager); });
        Assert.Equal(2, Calls.Count);
    }

    [Fact]
    public void The_capability_off_or_the_service_missing_throws_KilnUnavailableException_naming_routines_decisions()
    {
        _backend.Feature = false;
        Capabilities.Reset();
        var off = Assert.Throws<KilnUnavailableException>(() => { _ = Routines.Assign(_villager, _day); });
        Assert.Contains("routines.decisions", off.Message, StringComparison.Ordinal);
        Assert.Throws<KilnUnavailableException>(() => { _ = Routines.Remove(_villager); });
        Assert.Throws<KilnUnavailableException>(() => { _ = Routines.Resume(_villager); });
        Assert.Throws<KilnUnavailableException>(() => Routines.Inspect(_villager));
        Assert.Empty(Calls);
        // the row reads on again: decided at the call, not from an earlier read
        _backend.Feature = true;
        Capabilities.Reset();
        _ = Routines.Remove(_villager);
        Assert.Single(Calls);
        // no table: off, with the reason
        _backend.Table = false;
        Routines.ResetForTests();
        var missing = Assert.Throws<KilnUnavailableException>(() => { _ = Routines.Remove(_villager); });
        Assert.Contains("routines.decisions", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_foreign_or_undefined_plan_throws_ArgumentException_and_nothing_is_sent()
    {
        HostAccess.Current = null;
        var foreign = Define(new ModBlocks("routine-other", 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        HostAccess.Current = _mod;
        Assert.Throws<ArgumentException>(() => { _ = Routines.Assign(_villager, foreign); });
        RoutineRegistry.Forget(ModId);                                        // the mod's plan is no longer defined
        var gone = Assert.Throws<ArgumentException>(() => { _ = Routines.Assign(_villager, _day); });
        Assert.Contains("not defined now", gone.Message, StringComparison.Ordinal);
        Assert.Empty(Calls);
    }

    [Fact]
    public void Off_the_tick_thread_or_outside_mod_code_throws_InvalidOperationException()
    {
        _backend.Tick = false;
        Assert.Throws<InvalidOperationException>(() => { _ = Routines.Assign(_villager, _day); });
        Assert.Throws<InvalidOperationException>(() => Routines.Inspect(_villager));
        _backend.Tick = true;
        HostAccess.Current = null;
        Assert.Throws<InvalidOperationException>(() => { _ = Routines.Remove(_villager); });
        Assert.Empty(Calls);
    }

    // ---- Inspect, the mod's unload, the teardown --------------------------------------------------------------------

    [Fact]
    public void Inspect_reads_the_services_snapshot_also_when_it_is_longer_than_the_first_buffer()
    {
        Assert.Null(Routines.Inspect(_villager));
        _snapshot = Snapshot;
        var s = Routines.Inspect(_villager)!;
        Assert.Equal(new RoutineSnapshot(7, "routine-test", "routine-test:day", 2, 1, RoutineAssignmentState.Assigned, 0, 3, new InspectTask(),
            RoutineTaskState.Started, VillagerState.FindTarget, null), s);
        _snapshot = Snapshot.Replace("\"lastReason\":null", "\"lastReason\":\"" + new string('x', 2000) + "\"");
        Assert.Equal(2000, Routines.Inspect(_villager)!.LastReason!.Length);
        Assert.Equal(4, Calls.Count(c => c.Function == "inspect"));          // the long one asked twice
    }

    [Fact]
    public void A_mod_that_unloads_revokes_its_owner_and_its_waiting_answers_are_canceled()
    {
        var task = Routines.Assign(_villager, _day);
        _mod.Retire();
        Assert.Equal([ModOwner], Revoked);
        Assert.True(task.IsCanceled);
        Complete(0, ok: false, revision: 0, "Revoked");                     // the service's late answer finds nothing
        Assert.True(task.IsCanceled);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_claims_nothing_and_answers_Revoked_at_once()
    {
        // the mod unloads; an await of that load resumes later, with CurrentMod still that load
        _mod.Retire();
        var claims = Claims.Count;
        _snapshot = Snapshot;                                                 // its routine still reads on the villager
        var assign = Routines.Assign(_villager, _day);
        var remove = Routines.Remove(_villager);
        var resume = Routines.Resume(_villager);
        foreach (var task in new[] { assign, remove, resume })
        {
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Equal(new RoutineResult(false, "Revoked", 7, 0), task.Result);
        }
        Assert.Equal(claims, Claims.Count);                                   // its gone owner was not named for the mod again
        Assert.DoesNotContain(Calls, c => c.Function is "assign" or "remove" or "resume");
    }

    // Every shape of a late call (the load's own await, its thread, a continuation with no mod on the thread whose flow is
    // the gone load's) answers Revoked with nothing sent or claimed; the last one used to throw "must be called from mod code".
    [Fact]
    public void A_late_call_of_an_unloaded_mod_in_any_shape_answers_Revoked_and_sends_nothing()
    {
        _snapshot = Snapshot;
        var results = new System.Collections.Concurrent.ConcurrentQueue<RoutineResult>();
        int State() => Calls.Count(c => c.Function is "assign" or "remove" or "resume") + 100 * Claims.Count;
        Kiln.TestKit.LateCalls.LateCall(_mod, () =>
        {
            foreach (var task in new[] { Routines.Assign(_villager, _day), Routines.Remove(_villager), Routines.Resume(_villager) })
                results.Enqueue(task.Result);
        }, State);
        Assert.Equal(9, results.Count);
        Assert.All(results, r => Assert.Equal(new RoutineResult(false, "Revoked", 7, 0), r));
    }

    [Fact]
    public void A_late_Assign_of_an_unloaded_mod_answers_Revoked_also_once_its_plans_went_with_it()
    {
        // the unload resets the mod's blocks (ModBlocks.Reset -> RoutineRegistry.Forget), so the handle a late call holds
        // is no longer defined: a late call (no mod on the thread, the gone load's flow: its thread, a timer, an await) still
        // answers Revoked, as routines.md says, and does not throw
        _mod.Retire();
        RoutineRegistry.Forget(ModId);
        var claims = Claims.Count;
        var results = new System.Collections.Concurrent.ConcurrentQueue<RoutineResult>();
        Kiln.TestKit.LateCalls.LateCall(_mod, () => results.Enqueue(Routines.Assign(_villager, _day).Result),
            () => Claims.Count, Kiln.TestKit.LateCallShapes.NullUnderFlow);
        Assert.Equal([new RoutineResult(false, "Revoked", 7, 0)], results);
        Assert.Equal(claims, Claims.Count);
        Assert.DoesNotContain(Calls, c => c.Function == "assign");
    }

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread): 0.2.0-dev.33.23
    // checked the plan first (another mod's, one not defined now: ArgumentException) and then assigned it (its owner is
    // revoked after its Retiring handlers); 1.0 makes the same checks, each throwing as there, and then assigns nothing:
    // Revoked, logged once (DECISIONS "Late calls R6", rule (b)). On a worker too: Assign has no tick check of its own.
    [Fact]
    public void The_retired_instances_Assign_gets_33_23s_plan_checks_and_then_answers_Revoked_with_nothing_sent()
    {
        const string NotDefined = "the routine {0} is not defined now (was its mod reloaded? Define it again and use the new handle) (Parameter 'plan')";
        var other = new BlockHandle<RoutineBlock>("other.mod", "day", Guid.NewGuid(), "other_day", _day.Block);
        var answers = new List<string>();
        void Answer(Func<Task<RoutineResult>> call)
        {
            try { answers.Add(call().Result.ToString()); }
            catch (Exception e) { answers.Add($"{e.GetType().Name}: {e.Message}"); }
        }
        void OnWorker(Action body)
        {
            var t = new Thread(() => { HostAccess.Current = _mod; body(); });
            t.Start();
            t.Join();
        }
        _mod.Retire();                                                       // HostAccess.Current is still _mod: the instance
        var claims = Claims.Count;
        Answer(() => Routines.Assign(_villager, other));
        Answer(() => Routines.Assign(_villager, _day));
        OnWorker(() => Answer(() => Routines.Assign(_villager, _day)));
        RoutineRegistry.Forget(ModId);                                       // the unload's ModBlocks.Reset
        Answer(() => Routines.Assign(_villager, _day));
        OnWorker(() => Answer(() => Routines.Assign(_villager, _day)));
        Assert.Equal(
        [
            $"ArgumentException: the routine {other} is a plan of mod other.mod: a mod assigns the plans it defined itself (Parameter 'plan')",
            new RoutineResult(false, "Revoked", 7, 0).ToString(),
            new RoutineResult(false, "Revoked", 7, 0).ToString(),
            "ArgumentException: " + string.Format(NotDefined, _day),
            "ArgumentException: " + string.Format(NotDefined, _day),
        ], answers);
        Assert.Equal(claims, Claims.Count);
        Assert.DoesNotContain(Calls, c => c.Function == "assign");
        Assert.Single(_backend.Logged, l => l.Contains("Routines.Assign was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
    }

    [Fact]
    public void A_teardown_event_is_posted_with_Teardown_set_and_an_unreadable_event_is_logged_not_thrown()
    {
        _ = Routines.Remove(_villager);                                       // subscribes
        Send($$"""{"type":"assignment","before":{{Snapshot}},"after":{{Snapshot.Replace("\"Assigned\"", "\"PendingSpawn\"")}},"reason":"WorldStopped","teardown":true}""");
        var e = Assert.IsType<RoutineAssignmentChangedEvent>(Assert.Single(_events));
        Assert.Equal((true, RoutineAssignmentState.Assigned, RoutineAssignmentState.PendingSpawn), (e.Teardown, e.Before!.Assignment, e.After.Assignment));
        Send("""{"type":"something","teardown":false,"reason":null}""");
        Send("""{"type":"task","npcId":7}""");
        Assert.Single(_events);
        Assert.Equal(2, _backend.Logged.Count(l => l.Contains("an event was not posted", StringComparison.Ordinal)));
    }

    // ---- across a restart (S5): the saved book follows the events, and a world start binds it again ---------------

    private RoutineBook UseBook(string world = "world-1")
    {
        var book = new RoutineBook();
        RoutineSaves.TestBook = book;
        RoutineSaves.TestWorld = world;
        RoutineSaves.OwnerLoaded = id => id == ModId;
        RoutineSaves.OwnerOf = id => id == ModId ? ModOwner : 0;
        return book;
    }

    private static string Event(string after, string reason, bool teardown = false) =>
        $$"""{"type":"assignment","before":null,"after":{{after}},"reason":"{{reason}}","teardown":{{(teardown ? "true" : "false")}}}""";

    [Fact]
    public void The_saved_book_follows_every_assignment_event_and_a_teardown_leaves_it_alone()
    {
        var book = UseBook();
        Routines.Assign(_villager, _day);                                       // subscribes the events
        Send(Event(Snapshot, "Assigned"));
        var row = Assert.Single(book.Assignments);
        var plan = RoutineRegistry.Find(_day)!.Plan;
        Assert.Equal((7u, ModId, "routine-test:day", 2u, plan.ContentHash, false, 1ul),
            (row.NpcId, row.Owner, row.Key, row.PlanVersion, row.ContentHash, row.ManualSuspended, row.Revision));
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":2").Replace("\"Assigned\"", "\"ManualSuspended\""), "ManualSuspended"));
        Assert.True(Assert.Single(book.Assignments).ManualSuspended);
        // the world stops: the book is what the next start binds again
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":2").Replace("\"Assigned\"", "\"PendingSpawn\""), "WorldStopped", teardown: true));
        Assert.True(Assert.Single(book.Assignments).ManualSuspended);
        // the owner unloads (a server stop unloads every mod before its last save): the saved row stays for the next start
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":3").Replace("\"Assigned\"", "\"Removed\""), "OwnerUnloaded"));
        Assert.True(Assert.Single(book.Assignments).ManualSuspended);
        Assert.Equal(3ul, book.LastRevision);
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":4").Replace("\"Assigned\"", "\"Removed\""), "Removed"));
        Assert.Empty(book.Assignments);
        Assert.Equal(4ul, book.LastRevision);
    }

    [Fact]
    public void A_world_start_binds_the_saved_rows_again_at_their_revisions_and_keeps_the_others()
    {
        var book = UseBook();
        var plan = RoutineRegistry.Find(_day)!.Plan;
        book.World = "world-1";
        book.LastRevision = 9;
        book.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = plan.ContentHash, ManualSuspended = true, Revision = 5 });
        book.Assignments.Add(new SavedRoutine { NpcId = 8, Owner = ModId, Key = "routine-test:gone", PlanVersion = 1, ContentHash = "x", Revision = 6 });
        book.Assignments.Add(new SavedRoutine { NpcId = 9, Owner = "routine-other", Key = "routine-other:day", PlanVersion = 1, ContentHash = "y", Revision = 7 });
        RoutineSaves.Tick();
        var r = Assert.Single(Restores);
        Assert.Equal(new Restored(ModOwner, 7, RoutineTests.GoldenWire, 5, RoutineNative.RestoreSuspended, ""), r);
        Assert.Equal([9ul], Floors);
        Assert.Equal([(7u, 5ul), (8u, 6ul), (9u, 7ul)], book.Assignments.Select(a => (a.NpcId, a.Revision)));
        // the plan that is not defined is refused, with its event; the mod that is not loaded is waited for, without one
        var refused = Assert.IsType<RoutineAssignmentChangedEvent>(Assert.Single(_events));
        Assert.Equal((8u, "DefinitionMissing", RoutineAssignmentState.VersionMismatch), (refused.After.NpcId, refused.Reason, refused.After.Assignment));
        Assert.Contains(_backend.Logged, l => l.Contains("1 saved routine(s) wait for a mod that is not loaded and stay in the save: routine-other (1)", StringComparison.Ordinal));
        // once per world: the next tick binds nothing again
        RoutineSaves.Tick();
        Assert.Single(Restores);
        // a raised version migrates: a new revision, and the service says Migrated
        Restores.Clear();
        var next = UseBook("world-2");
        next.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version - 1, ContentHash = "old", Revision = 4 });
        next.LastRevision = 4;
        RoutineSaves.Tick();
        Assert.Equal(new Restored(ModOwner, 7, RoutineTests.GoldenWire, 5, 0, "Migrated"), Assert.Single(Restores));
    }

    [Fact]
    public void Destruction_in_mod_Pre_invalidates_the_captured_place_before_other_mod_handlers()
    {
        static EntityDestroyedEvent Destroyed(EntityId id) => (EntityDestroyedEvent)Activator.CreateInstance(
            typeof(EntityDestroyedEvent), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, [id, null, null, null, "destroy", ModId], null)!;
        var target = new EntityId(77);
        var notices = new List<uint>();
        var observed = new List<uint>();
        using var earlier = Events.On<EntityDestroyedEvent>(_ => observed.Add(notices.Last()), EventPriority.Highest);
        var book = UseBook();
        RoutineTravelDriver.Book = () => book;
        RoutineTravelDriver.Capture = (_, id) => (new EntityRef(id, 123), 1, 2);
        RoutineTravelDriver.PositionOf = _ => new WorldPosition(1, 2, 3);
        RoutineTravelDriver.Place = (_, _, _, _, why) => { notices.Add(why); return RoutineNative.Ok; };
        RoutineTravelDriver.Follow(_mod, _villager, "market", target);
        Assert.Same(_mod, HostAccess.Current);
        Events.Post(Destroyed(new EntityId(78)));
        Events.Post(Destroyed(target));
        Assert.Equal([RoutineNative.WhyNone, RoutineNative.WhyTargetGone], notices);
        Assert.Equal(notices, observed);
        RoutineTravelDriver.Unfollow(ModId, 7, "market");
    }

    [Theory]
    [InlineData(RoutineNative.Unavailable)]
    [InlineData(RoutineNative.BufferTooSmall)]
    public void Saved_travel_retries_a_transient_native_refusal_without_rebinding_legacy_rows(int refusal)
    {
        var book = UseBook();
        var legacy = RoutineRegistry.Find(_day)!.Plan;
        var handle = Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "travel", new RoutineBlock
        {
            Windows = [new(0, 0, new JobTask { Station = "mill", Radius = 2, Height = 1, Minutes = 0 }, AllDay: true)],
        });
        var plan = RoutineRegistry.Find(handle)!.Plan;
        book.Record(7, ModId, legacy, false, 5);
        book.Record(8, ModId, plan, true, 6);
        RoutineTravelDriver.Flags = () => 0;
        _travelRestoreAnswer = refusal;
        RoutineSaves.Tick();
        Assert.Equal(7u, Assert.Single(Restores).NpcId);
        _travelRestoreAnswer = RoutineNative.Ok;
        RoutineSaves.Tick();
        Assert.True(RoutineSaves.WaitingForTravel(8));
        RoutineTravelDriver.Flags = () => RoutineNative.TravelJob;
        RoutineSaves.Tick();
        Assert.False(RoutineSaves.WaitingForTravel(8));
        RoutineSaves.Tick();
        Assert.Equal([7u, 8u], Restores.Select(r => r.NpcId));
        Assert.Equal(new Restored(ModOwner, 8, plan.Wire, 6, RoutineNative.RestoreSuspended, ""), Restores[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deferred_migration_announces_once_or_stays_removed_by_its_owner(bool remove)
    {
        var book = UseBook();
        var handle = Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "journey", new RoutineBlock
        {
            Version = 2,
            Windows = [new(0, 0, new GoToTask { Place = "mill", Radius = 2, Height = 1 }, AllDay: true)],
        });
        var plan = RoutineRegistry.Find(handle)!.Plan;
        book.Record(8, ModId, plan, false, 5);
        book.Find(8)!.PlanVersion = 1;
        RoutineTravelDriver.Flags = () => 0;
        _travelRestoreAnswer = RoutineNative.Unavailable;
        RoutineSaves.Tick();
        Assert.Equal(6ul, book.LastRevision);
        Assert.Equal(0ul, RoutineSaves.RemoveMismatch(8, "routine-other"));
        if (remove)
        {
            var result = Routines.Remove(new Villager(new EntityId(4243), 8));
            Assert.True(result.IsCompletedSuccessfully);
            Assert.Empty(book.Assignments);
            Assert.Equal(book.LastRevision, Floors.Last());
        }
        _travelRestoreAnswer = RoutineNative.Ok;
        RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo;
        RoutineSaves.Tick();
        RoutineSaves.Tick();
        if (remove) Assert.Empty(Restores);
        else Assert.Equal(new Restored(ModOwner, 8, plan.Wire, 6, 0, "Migrated"), Assert.Single(Restores));
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("remove")]
    [InlineData("replace")]
    [InlineData("full")]
    public void First_NPC_block_travel_binding_retries_only_while_still_wanted(string action)
    {
        var book = UseBook();
        var handle = Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "travel", new RoutineBlock
        {
            Windows = [new(0, 0, new GoToTask { Place = "mill", Radius = 2, Height = 1 }, AllDay: true)],
        });
        RoutineRegistry.BindNpc(ModId, "fisher", RoutineRegistry.Find(handle)!.Key, 7);
        RoutineTravelDriver.Flags = () => 0;
        _answer = RoutineNative.Unavailable;
        RoutineSaves.Tick();
        Assert.Equal("assign", Assert.Single(Calls).Function);
        Assert.Empty(book.Assignments);
        _answer = RoutineNative.Ok;
        Calls.Clear();
        if (action == "remove") _ = Routines.Remove(_villager);
        if (action == "replace") _ = Routines.Assign(_villager, _day);
        if (action == "full")
        {
            _answer = RoutineNative.BufferTooSmall;
            Assert.True(Routines.Remove(_villager).IsCompletedSuccessfully);
            _answer = RoutineNative.Ok;
            Calls.Clear();
        }
        RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo;
        RoutineSaves.Tick();
        RoutineSaves.Tick();
        var call = Assert.Single(Calls);
        Assert.Equal(action == "remove" ? "remove" : "assign", call.Function);
        if (action == "replace") Assert.Equal(RoutineTests.GoldenWire, call.Plan);
        Assert.Equal(action == "remove", book.RemovedByOwner.Contains(7u));
    }

    [Fact]
    public void A_call_before_the_restore_runs_the_restore_first_with_the_mods_own_owner()
    {
        // review 1 and 2: the restore binds under the owner the mod's own calls use (claimed first), and a Routines call
        // made before the world's restore ran waits for it (else its revision would sit under the saved floor, or a Remove
        // would be undone by the restore)
        var book = UseBook();
        var plan = RoutineRegistry.Find(_day)!.Plan;
        book.LastRevision = 6;
        book.Assignments.Add(new SavedRoutine { NpcId = 9, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = plan.ContentHash, Revision = 6 });
        Routines.Assign(_villager, _day);
        Assert.Equal(1, _restoresWhenQueued);                                     // the restore was queued before the assign
        Assert.Equal([6ul], Floors);
        Assert.Equal(new Restored(ModOwner, 9, RoutineTests.GoldenWire, 6, 0, ""), Assert.Single(Restores));
        Assert.All(Claims, c => Assert.Equal((ModOwner, ModId), c));             // one owner for the mod: the restore's and the call's
        Assert.NotEmpty(Claims);
        Assert.Equal(ModOwner, Assert.Single(Calls, c => c.Function == "assign").Owner);
        // the next call does not restore again
        Routines.Remove(_villager);
        Assert.Single(Restores);
    }

    [Fact]
    public void Remove_clears_a_saved_routine_the_restart_refused()
    {
        // review 8: a VersionMismatch row is not in kiln.routines; the owner's Remove drops it from the save
        var book = UseBook();
        var plan = RoutineRegistry.Find(_day)!.Plan;
        book.LastRevision = 3;
        book.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = "changed", Revision = 3 });
        RoutineSaves.Tick();
        Assert.Empty(Restores);
        Assert.Equal(RoutineAssignmentState.VersionMismatch, Assert.IsType<RoutineAssignmentChangedEvent>(Assert.Single(_events)).After.Assignment);
        var removed = Routines.Remove(_villager);
        Assert.Equal(new RoutineResult(true, null, 7, 4), removed.Result);
        Assert.Empty(book.Assignments);
        Assert.DoesNotContain(Calls, c => c.Function == "remove");                // nothing in kiln.routines to remove
        var e = Assert.IsType<RoutineAssignmentChangedEvent>(_events[^1]);
        Assert.Equal(("Removed", RoutineAssignmentState.Removed, 4ul), (e.Reason, e.After.Assignment, e.After.Revision));
    }

    // What Kiln still runs of a mod as it takes it down (the retired instance on the tick) drops a saved routine of the mod
    // that waits to be bound again, as on 33.23. Nothing is claimed or queued for the leaving owner: kiln.routines drops an
    // unloading owner's queued changes, and takes its routines off the villagers when the owner is revoked. Once a reload of
    // the mod runs, the row is that instance's and the old one changes nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mods_own_clean_up_still_drops_a_saved_routine_the_restart_refused(bool reloaded)
    {
        // a mod id of its own: the other tests' instances of routine-test stay loaded, and would count as a reload
        var id = reloaded ? "routine-reloaded" : "routine-cleanup";
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", ""), ModOwner, "");
        HostAccess.Current = mod;
        try
        {
            var day = Define(new ModBlocks(id, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
            var book = UseBook();
            RoutineSaves.OwnerLoaded = m => m == id;
            RoutineSaves.OwnerOf = m => m == id ? ModOwner : 0;
            var plan = RoutineRegistry.Find(day)!.Plan;
            book.LastRevision = 3;
            book.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = id, Key = plan.Key, PlanVersion = plan.Version, ContentHash = "changed", Revision = 3 });
            RoutineSaves.Tick();
            mod.Retire();                                                    // HostAccess.Current is still the instance
            var claims = Claims.Count;
            if (reloaded) HostAccess.CreateContext(new ModInfo(id, id, "1", ""), ModOwner + 1, "");
            var removed = Routines.Remove(_villager);
            Assert.True(removed.IsCompletedSuccessfully);
            Assert.Equal(reloaded ? new RoutineResult(false, "Revoked", 7, 0) : new RoutineResult(true, null, 7, 4), removed.Result);
            Assert.Equal(reloaded ? 1 : 0, book.Assignments.Count);
            Assert.Equal(claims, Claims.Count);
            Assert.DoesNotContain(Calls, c => c.Function == "remove");
            // with nothing saved to drop, it answers Revoked as before
            Assert.Equal(new RoutineResult(false, "Revoked", 7, 0), Routines.Remove(_villager).Result);
        }
        finally
        {
            RoutineRegistry.Forget(id);
        }
    }

    [Fact]
    public void An_owners_removal_of_an_NPC_blocks_routine_sticks_across_a_restart()
    {
        var book = UseBook();
        RoutineRegistry.BindNpc(ModId, "fisher", RoutineRegistry.Find(_day)!.Key, 7);
        Routines.Assign(_villager, _day);
        Send(Event(Snapshot, "Assigned"));
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":2").Replace("\"Assigned\"", "\"Removed\""), "Removed"));
        Assert.Equal([7u], book.RemovedByOwner);
        Calls.Clear();
        UseBook("world-2");
        RoutineSaves.TestBook!.RemovedByOwner.Add(7);
        RoutineSaves.Tick();
        Assert.DoesNotContain(Calls, c => c.Function == "assign");
        // without the removal the NPC block's routine is given at the world start
        UseBook("world-3");
        RoutineSaves.Tick();
        Assert.Equal(7u, Assert.Single(Calls, c => c.Function == "assign").NpcId);
    }

    [Fact]
    public void A_mod_reloaded_while_the_world_runs_gets_its_saved_routines_bound_again_under_its_new_owner()
    {
        // review: hot-reload rebinding. The reload revokes the old owner (kiln.routines removes the running routine,
        // reason OwnerUnloaded); the saved row stays, and once the mod is back with its plan it is bound again.
        var book = UseBook();
        var plan = RoutineRegistry.Find(_day)!.Plan;
        book.LastRevision = 5;
        book.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = plan.ContentHash, Revision = 5 });
        Routines.Assign(_villager, _day);                                         // the world's restore, and the events subscribed
        Assert.Single(Restores);
        Restores.Clear();
        Claims.Clear();
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":6").Replace("\"Assigned\"", "\"Removed\""), "OwnerUnloaded"));
        Assert.Single(book.Assignments);                                         // the save keeps it
        // the mod is not back yet: nothing is bound
        RoutineSaves.OwnerLoaded = _ => false;
        RoutineSaves.Tick();
        Assert.Empty(Restores);
        // back, with a new owner: bound again at its saved revision under that owner, which is claimed first
        RoutineSaves.OwnerLoaded = id => id == ModId;
        RoutineSaves.OwnerOf = id => id == ModId ? 99ul : 0;
        RoutineSaves.Tick();
        Assert.Equal(new Restored(99, 7, RoutineTests.GoldenWire, 5, 0, ""), Assert.Single(Restores));
        Assert.Contains((99ul, ModId), Claims);
        // once: the next tick binds nothing again
        RoutineSaves.Tick();
        Assert.Single(Restores);
    }

    // ---- a mod or a plan that is missing once -------------------------------------------------------------------------

    private const string Missing = "routine-other";

    /// <summary>The world's book with one row of a mod that is not loaded, on villager 7; kiln.routines' events subscribed.</summary>
    private RoutineBook WaitingBook()
    {
        var book = UseBook();
        book.LastRevision = 6;
        book.Assignments.Add(new SavedRoutine
        {
            NpcId = 7, Owner = Missing, Key = Missing + ":day", PlanVersion = 2, ContentHash = RoutineRegistry.Find(_day)!.Plan.ContentHash, ManualSuspended = true, Revision = 6,
        });
        RoutineSaves.OwnerLoaded = id => id == ModId;
        RoutineSaves.OwnerOf = id => id == ModId ? ModOwner : 0;
        return book;
    }

    [Theory]
    [InlineData(false)]  // at a later world start
    [InlineData(true)]   // loaded into the running world
    public void A_mod_that_was_missing_gets_its_routines_back_as_they_were(bool running)
    {
        var book = WaitingBook();
        RoutineSaves.Tick();
        RoutineSaves.Tick();
        Assert.Empty(Restores);
        Assert.Empty(_events);
        var row = Assert.Single(book.Assignments);
        Assert.Equal((7u, Missing, 2u, true, 6ul), (row.NpcId, row.Owner, row.PlanVersion, row.ManualSuspended, row.Revision));
        Assert.Equal(6ul, book.LastRevision);
        Define(new ModBlocks(Missing, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        if (!running)
        {
            var again = UseBook("world-1 again");  // the same rows, read again
            again.Assignments.AddRange(book.Assignments);
            again.LastRevision = book.LastRevision;
        }
        RoutineSaves.OwnerLoaded = _ => true;
        RoutineSaves.OwnerOf = id => id == Missing ? 77ul : ModOwner;
        RoutineSaves.Tick();
        Assert.Equal(new Restored(77, 7, RoutineTests.GoldenWire.Replace("routine-test:day", Missing + ":day"), 6, RoutineNative.RestoreSuspended, ""), Assert.Single(Restores));
        RoutineSaves.Tick();
        Assert.Single(Restores);
    }

    [Fact]
    public void Another_mods_routine_takes_the_place_of_one_that_waits()
    {
        var book = WaitingBook();
        _ = Routines.Assign(_villager, _day);
        Assert.Equal("assign", Assert.Single(Calls).Function);
        Send(Event(Snapshot.Replace("\"revision\":1", "\"revision\":7"), "Assigned"));
        var row = Assert.Single(book.Assignments);
        Assert.Equal((7u, ModId, "routine-test:day", 7ul), (row.NpcId, row.Owner, row.Key, row.Revision));
        // the mod is back: nothing of it is left to bind over the new one
        Define(new ModBlocks(Missing, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        RoutineSaves.OwnerLoaded = _ => true;
        RoutineSaves.OwnerOf = id => id == Missing ? 77ul : ModOwner;
        RoutineSaves.Tick();
        Assert.Empty(Restores);
    }

    [Theory]
    [InlineData(true)]   // the saved routine is of a mod that is not loaded
    [InlineData(false)]  // it is the block's own mod's, whose plan is not defined under that key any more
    public void A_saved_routine_that_cannot_run_does_not_keep_an_NPC_blocks_routine_away(bool otherMod)
    {
        var book = WaitingBook();
        if (!otherMod) (book.Assignments[0].Owner, book.Assignments[0].Key) = (ModId, ModId + ":gone");
        RoutineRegistry.BindNpc(ModId, "fisher", RoutineRegistry.Find(_day)!.Key, 7);
        RoutineSaves.Tick();
        var call = Assert.Single(Calls);
        Assert.Equal(("assign", ModOwner, 7u, RoutineTests.GoldenWire), (call.Function, call.Owner, call.NpcId, call.Plan));
        Assert.Single(book.Assignments);  // until the service says the block's routine is on him
        var saved = otherMod ? $"{Missing}:day of {Missing}" : $"{ModId}:gone of {ModId}";
        Assert.Contains(_backend.Logged, l => l.Contains($"its saved routine {saved} cannot run now", StringComparison.Ordinal));
        _ = Routines.Remove(_villager);   // what is in kiln.routines is taken off there
        Assert.Equal(["assign", "remove"], Calls.Select(c => c.Function));
    }

    [Fact]
    public void A_travel_routine_of_an_NPC_block_is_tried_again_over_a_routine_that_waits()
    {
        WaitingBook();
        var handle = Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "travel", new RoutineBlock
        {
            Windows = [new(0, 0, new GoToTask { Place = "mill", Radius = 2, Height = 1 }, AllDay: true)],
        });
        RoutineRegistry.BindNpc(ModId, "fisher", RoutineRegistry.Find(handle)!.Key, 7);
        RoutineTravelDriver.Flags = () => 0;
        _answer = RoutineNative.Unavailable;
        RoutineSaves.Tick();
        (_answer, RoutineTravelDriver.Flags) = (RoutineNative.Ok, () => RoutineNative.TravelGoTo);
        RoutineSaves.Tick();
        RoutineSaves.Tick();
        Assert.Equal(["assign", "assign"], Calls.Select(c => c.Function));
    }

    [Fact]
    public void A_plan_that_was_not_defined_once_is_bound_again_when_it_is_back_and_its_owner_can_clear_it()
    {
        var plan = RoutineRegistry.Find(_day)!.Plan;
        SavedRoutine Row() => new() { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = plan.ContentHash, Revision = 3 };
        RoutineRegistry.Forget(ModId);  // its data file could not be read at this start
        var book = UseBook();
        book.LastRevision = 3;
        book.Assignments.Add(Row());
        RoutineSaves.Tick();
        Assert.Equal(3ul, Assert.Single(book.Assignments).Revision);
        // the next start has it
        Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        var next = UseBook("world-1 again");
        next.LastRevision = 3;
        next.Assignments.Add(book.Assignments[0]);
        RoutineSaves.Tick();
        Assert.Equal(new Restored(ModOwner, 7, RoutineTests.GoldenWire, 3, 0, ""), Assert.Single(Restores));
        // or the owner takes it out of the save
        RoutineRegistry.Forget(ModId);
        var last = UseBook("world-1 at last");
        last.LastRevision = 3;
        last.Assignments.Add(Row());
        RoutineSaves.Tick();
        Assert.Equal(new RoutineResult(true, null, 7, 4), Routines.Remove(_villager).Result);
        Assert.Empty(last.Assignments);
    }

    [Fact]
    public void Removing_a_routine_that_was_refused_and_then_bound_after_a_reload_takes_it_off_the_villager()
    {
        var plan = RoutineRegistry.Find(_day)!.Plan;
        RoutineRegistry.Forget(ModId);  // the plan is not there at the world's start
        var book = UseBook();
        book.LastRevision = 3;
        book.Assignments.Add(new SavedRoutine { NpcId = 7, Owner = ModId, Key = plan.Key, PlanVersion = plan.Version, ContentHash = plan.ContentHash, Revision = 3 });
        _ = Routines.Resume(_villager);  // the world's restore, and the events subscribed
        Assert.Empty(Restores);
        Calls.Clear();
        // the mod reloads with the plan; another villager of it was at work, so kiln.routines tells of the unload
        Send(Event(Snapshot.Replace("\"npcId\":7", "\"npcId\":8").Replace("\"Assigned\"", "\"Removed\""), "OwnerUnloaded"));
        Define(new ModBlocks(ModId, 1) { ManifestClients = "none" }, "day", RoutineTests.Day);
        RoutineSaves.Tick();
        Assert.Equal(7u, Assert.Single(Restores).NpcId);  // it runs now; a plain rebind sends no event
        _ = Routines.Remove(_villager);
        Assert.Equal("remove", Assert.Single(Calls).Function);
        Assert.Single(book.Assignments);  // goes with the event of the removal
    }
}
