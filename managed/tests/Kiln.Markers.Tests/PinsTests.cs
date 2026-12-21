// SPDX-License-Identifier: MIT
// Markers.Pins (kiln.pins v1, EMBER #15 step 4) on a fake kiln.pins: the ABI mirror, the signed 32.32 conversions both ways,
// the copied records and DisplayName, the error rule (refusals as completed results, misuse as exceptions), the waiting
// tasks and a mod's unload (they complete Cancelled: native drops a revoked owner's callbacks), the events' delivery and a
// throwing handler, and a dedicated server or a missing service.
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace MarkersTests;

public sealed class PinsAbiTests
{
    [Fact]
    public unsafe void The_mirror_has_kiln_pins_h_v1_layouts()
    {
        Assert.Equal(176, sizeof(PinsNative.Pin));
        Assert.Equal(368, sizeof(PinsNative.Event));
        Assert.Equal(288, sizeof(PinsNative.Status));
        Assert.Equal(456, sizeof(PinsNative.Result));
        Assert.Equal(56, sizeof(PinsNative.Table));
        Assert.Equal(8, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.Id)));
        Assert.Equal(16, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.X)));
        Assert.Equal(40, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.Type)));
        Assert.Equal(44, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.Colour)));
        Assert.Equal(45, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.NameLen)));
        Assert.Equal(48, (int)Marshal.OffsetOf<PinsNative.Pin>(nameof(PinsNative.Pin.Name)));
        Assert.Equal(16, (int)Marshal.OffsetOf<PinsNative.Event>(nameof(PinsNative.Event.Before)));
        Assert.Equal(192, (int)Marshal.OffsetOf<PinsNative.Event>(nameof(PinsNative.Event.After)));
        Assert.Equal(24, (int)Marshal.OffsetOf<PinsNative.Status>(nameof(PinsNative.Status.Sequence)));
        Assert.Equal(32, (int)Marshal.OffsetOf<PinsNative.Status>(nameof(PinsNative.Status.Detail)));
        Assert.Equal(16, (int)Marshal.OffsetOf<PinsNative.Result>(nameof(PinsNative.Result.NativeResult)));
        Assert.Equal(24, (int)Marshal.OffsetOf<PinsNative.Result>(nameof(PinsNative.Result.Pin)));
        Assert.Equal(200, (int)Marshal.OffsetOf<PinsNative.Result>(nameof(PinsNative.Result.Reason)));
        Assert.Equal(40, (int)Marshal.OffsetOf<PinsNative.Table>(nameof(PinsNative.Table.Create)));
        Assert.Equal(48, (int)Marshal.OffsetOf<PinsNative.Table>(nameof(PinsNative.Table.Remove)));
    }
}

public sealed class PinsTests : MarkersFixture
{
    private const double Ulp = 1.0 / 4294967296.0;  // 2^-32 m

    public PinsTests() => FakePins.Install();

    // a call whose Task is not the point (it throws before any Task exists)
    private static Action Call<T>(Func<T> f) => () => f();

    private static PinSpec Spec(string name = "camp", double x = 1, double y = 2, double z = 3) => new(new WorldPosition(x, y, z), 0x51, PinColour.Green, name);

    [Fact]
    public void A_snapshot_is_a_copy_of_the_records_in_metres_with_counted_names()
    {
        FakePins.Pins.Add(FakePins.Record(0x100000001, 1L << 32, -(1L << 32), 3L << 31, 0xffe5e444, 4, Encoding.UTF8.GetBytes("Zoë — 東京")));
        FakePins.Pins.Add(FakePins.Record(0x100000002, 1, -1, 0, 7, 0, "a\0b"u8.ToArray()));
        FakePins.Pins.Add(FakePins.Record(0x100000003, long.MinValue, 0x7FFFFFFFFFFFF800, long.MaxValue, 7, 7, []));
        var pins = Markers.Pins.Snapshot();
        Assert.Equal(3, pins.Count);
        var a = pins[0];
        Assert.Equal((new PinId(0x100000001), new WorldPosition(1, -1, 1.5), 0xffe5e444u, PinColour.Yellow, "Zoë — 東京"),
            (a.Id, a.Position, a.Type, a.Colour, a.Name));
        Assert.Equal("Zoë — 東京", a.DisplayName);
        // the smallest steps, both signs: exact
        Assert.Equal(new WorldPosition(Ulp, -Ulp, 0), pins[1].Position);
        Assert.Equal("a\0b", pins[1].Name);  // name_len bytes, an embedded zero kept
        // the extremes: -2^31 exactly, the largest double below 2^63 raw exactly, int64's max to its nearest double
        Assert.Equal(new WorldPosition(-2147483648.0, 2147483648.0 - Math.Pow(2, -21), 2147483648.0), pins[2].Position);
        Assert.Equal("", pins[2].Name);
        Assert.Equal("Map pin", pins[2].DisplayName);
        // a copy: later changes never show in it, and it cannot be changed
        FakePins.Pins.Clear();
        Assert.Equal(3, pins.Count);
        Assert.True(((ICollection<Pin>)pins).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((IList<Pin>)pins)[0] = a);
        Assert.Empty(Markers.Pins.Snapshot());
    }

    [Fact]
    public void A_snapshot_that_grew_between_count_and_copy_is_read_again()
    {
        for (var i = 1; i <= 3; i++) FakePins.Pins.Add(FakePins.Record(0x100000000ul + (ulong)i, $"p{i}"));
        FakePins.BetweenCountAndCopy = () =>
        {
            for (var i = 4; i <= 40; i++) FakePins.Pins.Add(FakePins.Record(0x100000000ul + (ulong)i, $"p{i}"));
        };
        var pins = Markers.Pins.Snapshot();
        Assert.Equal(40, pins.Count);
        Assert.Equal("p40", pins[39].Name);
        Assert.Equal(["snapshot 0", "snapshot 11", "snapshot 1024"], FakePins.Calls);
    }

    [Fact]
    public void DisplayName_is_the_name_or_Map_pin_never_empty()
    {
        Assert.Equal("Map pin", new Pin(new PinId(1), default, 1, PinColour.White, "").DisplayName);
        Assert.Equal("Map pin", new Pin(new PinId(1), default, 1, PinColour.White, " \t").DisplayName);
        Assert.Equal("Iron vein", new Pin(new PinId(1), default, 1, PinColour.White, "Iron vein").DisplayName);
        Assert.Equal("0x100000005", new PinId(0x100000005).ToString());
        Assert.Equal(new PinId(7), new PinId(7));
        Assert.NotEqual(new PinId(7), new PinId(8));
    }

    [Fact]
    public async Task Create_converts_metres_to_32_32_exactly_and_completes_with_the_game_record()
    {
        var mod = Mod("pins.mod", 77);
        var task = As(mod, () => Markers.Pins.CreateAsync(new PinSpec(new WorldPosition(1.5, -2.25, -2147483648.0), 0xffe5e444, PinColour.Purple,
            new string('x', 128))));
        Assert.False(task.IsCompleted);  // queued: it runs at a later client Pre
        Assert.True(task.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously));
        var q = FakePins.Queue.Single();
        Assert.Equal((77ul, 6442450944L, -9663676416L, long.MinValue, 0xffe5e444u, (byte)5, (byte)128), (q.Owner, q.Spec.X, q.Spec.Y, q.Spec.Z,
            q.Spec.Type, q.Spec.Colour, q.Spec.NameLen));
        Assert.Equal((0ul, 0u, (ushort)0, 176u), (q.Spec.Id, q.Spec.Reserved, q.Spec.Reserved2, q.Spec.Size));
        FakePins.Accept(q.Ticket, 0x300000009);
        var r = await task;
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.False(r.OutcomeUncertain);
        Assert.Equal((new PinId(0x300000009), new WorldPosition(1.5, -2.25, -2147483648.0), PinColour.Purple), (r.Pin!.Id, r.Pin.Position, r.Pin.Colour));
        Assert.Equal(0, PinRequests.WaitingCount);
        // the smallest step and the nearest 2^-32 below it (ties to even)
        _ = As(mod, () => Markers.Pins.CreateAsync(Spec(x: Ulp, y: -Ulp, z: 1.5 * Ulp)));
        _ = As(mod, () => Markers.Pins.CreateAsync(Spec(x: 2147483648.0 - Math.Pow(2, -21), y: 0.4 * Ulp, z: 2.5 * Ulp)));
        Assert.Equal((1L, -1L, 2L), (FakePins.Queue[0].Spec.X, FakePins.Queue[0].Spec.Y, FakePins.Queue[0].Spec.Z));
        Assert.Equal((0x7FFFFFFFFFFFF800L, 0L, 2L), (FakePins.Queue[1].Spec.X, FakePins.Queue[1].Spec.Y, FakePins.Queue[1].Spec.Z));
    }

    [Fact]
    public async Task A_spec_outside_the_rules_is_refused_Invalid_before_any_native_call()
    {
        var mod = Mod("bad.mod", 77);
        var bad = new[]
        {
            Spec(x: double.NaN), Spec(y: double.PositiveInfinity), Spec(z: double.NegativeInfinity), Spec(x: 2147483648.0),
            Spec(z: -2147483648.0 - Math.Pow(2, -21)), Spec(new string('é', 65)), Spec("\ud800"),
            Spec() with { Colour = (PinColour)8 }, Spec() with { Colour = (PinColour)(-1) },
        };
        foreach (var spec in bad)
        {
            var task = As(mod, () => Markers.Pins.CreateAsync(spec));
            Assert.True(task.IsCompletedSuccessfully);
            var r = await task;
            Assert.Equal(PinResultStatus.Invalid, r.Status);
            Assert.False(r.Ok);
            Assert.StartsWith("Invalid: ", r.Reason);
        }
        Assert.Contains("130 bytes", (await As(mod, () => Markers.Pins.CreateAsync(Spec(new string('é', 65))))).Reason);
        Assert.Empty(FakePins.Calls);
        Assert.Equal(0, PinRequests.WaitingCount);
        // 128 bytes of UTF-8 is the limit, not 128 characters: 64 two-byte letters pass
        _ = As(mod, () => Markers.Pins.CreateAsync(Spec(new string('é', 64))));
        Assert.Equal(128, FakePins.Queue.Single().Spec.NameLen);
    }

    [Fact]
    public async Task Refusals_are_completed_results_and_misuse_throws()
    {
        var mod = Mod("rule.mod", 77);
        // at admission: the queue is full, the service cannot, a stale id, the owner revoked, the type unknown
        FakePins.NextAdmission = 5;
        var full = await As(mod, () => Markers.Pins.CreateAsync(Spec()));
        Assert.Equal(PinResultStatus.QueueFull, full.Status);
        Assert.StartsWith("QueueFull: ", full.Reason);
        FakePins.NextAdmission = 3;
        FakePins.Detail = "create/remove need qualified write sites and client Pre";
        var off = await As(mod, () => Markers.Pins.CreateAsync(Spec()));
        Assert.Equal(new PinResult(PinResultStatus.Unavailable, null, "Unavailable: create/remove need qualified write sites and client Pre", 0), off);
        var stale = await As(mod, () => Markers.Pins.RemoveAsync(new PinId(0x200000001)));
        Assert.Equal(PinResultStatus.NotFound, stale.Status);
        Assert.StartsWith("NotFound: no live pin 0x200000001", stale.Reason);
        FakePins.NextAdmission = 6;
        Assert.Equal(PinResultStatus.Cancelled, (await As(mod, () => Markers.Pins.CreateAsync(Spec()))).Status);
        FakePins.NextAdmission = 1;
        var type = await As(mod, () => Markers.Pins.CreateAsync(Spec()));
        Assert.Equal(PinResultStatus.Invalid, type.Status);
        Assert.Contains("type", type.Reason);
        Assert.Equal(0, PinRequests.WaitingCount);  // no callback follows a refusal at admission: nothing is kept for one
        // at completion: each native status with its reason, the native result kept, a fault's outcome uncertain
        FakePins.Pins.Add(FakePins.Record(0x100000001, "old"));
        var answers = new (uint Status, string Reason, uint Native, PinResultStatus Expect)[]
        {
            (1, "the pin id is stale or its native slot was reused", 0, PinResultStatus.NotFound),
            (2, "the game's pin list is full (1024)", 0x27, PinResultStatus.Full),
            (3, "", 0, PinResultStatus.NotReady),
            (4, "the pin request's character/session is no longer current", 0, PinResultStatus.Cancelled),
            (5, "native pin creation faulted; outcome may be unknown", uint.MaxValue, PinResultStatus.GameRefused),
            (9, "something new", 0, PinResultStatus.GameRefused),
        };
        foreach (var (status, reason, native, expect) in answers)
        {
            var task = As(mod, () => Markers.Pins.RemoveAsync(new PinId(0x100000001)));
            FakePins.Complete(FakePins.Queue.Single().Ticket, status, reason, native);
            var r = await task;
            Assert.Equal((expect, native, false), (r.Status, r.NativeResult, r.Ok));
            Assert.Null(r.Pin);
            Assert.StartsWith(expect + ": ", r.Reason);
            Assert.True(r.Reason!.Length > expect.ToString().Length + 2);  // never empty: the native text, or the status number
            Assert.Equal(native == uint.MaxValue, r.OutcomeUncertain);
            if (reason.Length > 0) Assert.EndsWith(reason, r.Reason);
        }
        var removed = As(mod, () => Markers.Pins.RemoveAsync(new PinId(0x100000001)));
        FakePins.Accept(FakePins.Queue.Single().Ticket, 0);
        Assert.Equal(("old", PinResultStatus.Accepted), ((await removed).Pin!.Name, (await removed).Status));
        Assert.Equal(7, FakePins.Calls.Count(c => c == "remove 77 0x100000001"));
        // misuse: null arguments, an id of none, outside a mod (thrown at the call, before any task)
        Assert.Throws<ArgumentNullException>(Call(() => As(mod, () => Markers.Pins.CreateAsync(null!))));
        Assert.Throws<ArgumentNullException>(Call(() => As(mod, () => Markers.Pins.CreateAsync(Spec() with { Name = null! }))));
        Assert.Throws<ArgumentException>(Call(() => As(mod, () => Markers.Pins.RemoveAsync(default))));
        Assert.Throws<InvalidOperationException>(Call(() => As(null, () => Markers.Pins.CreateAsync(Spec()))));
        // code Kiln runs for a mod as it unloads (the retired instance on the thread) keeps 0.2.0-dev.33.23's throw (R6, A9)
        var gone = Mod("gone.mod", 78);
        gone.Retire();
        Assert.Contains("the mod gone.mod is unloading",
            Assert.Throws<InvalidOperationException>(Call(() => As(gone, () => Markers.Pins.RemoveAsync(new PinId(1))))).Message);
        Assert.IsAssignableFrom<IKilnResult>(full);
    }

    [Fact]
    public async Task Unloading_a_mod_completes_its_waiting_tasks_Cancelled_and_keeps_nothing()
    {
        var mod = Mod("leaving.mod", 77);
        var other = Mod("staying.mod", 78);
        var mine = new[] { As(mod, () => Markers.Pins.CreateAsync(Spec("a"))), As(mod, () => Markers.Pins.CreateAsync(Spec("b"))) };
        var theirs = As(other, () => Markers.Pins.CreateAsync(Spec("c")));
        Assert.Equal(3, PinRequests.WaitingCount);
        FakePins.Revoked.Add(77);  // the core revokes the owner: native drops its work and never calls it back
        mod.Retire();
        foreach (var t in mine)
        {
            var r = await t;
            Assert.Equal(PinResultStatus.Cancelled, r.Status);
            Assert.Contains("leaving.mod unloaded", r.Reason);
        }
        Assert.False(theirs.IsCompleted);
        Assert.Equal(1, PinRequests.WaitingCount);
        // a stray late answer for the unloaded mod's key is ignored (its task completed once)
        FakePins.Complete(FakePins.Queue[0].Ticket, PinsNative.Accepted, always: true);
        Assert.Equal(PinResultStatus.Cancelled, (await mine[0]).Status);
        FakePins.Accept(FakePins.Queue.Single(q => q.Owner == 78).Ticket, 0x100000001);
        Assert.True((await theirs).Ok);
        Assert.Equal(0, PinRequests.WaitingCount);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_queues_no_pin_request_not_even_as_Kiln()
    {
        // code of a mod that already unloaded (its thread, a timer, an await: no mod on the thread): nothing reaches kiln.pins,
        // nothing waits, nothing is watched, nothing throws, and it is logged once. The retired instance's own call (on the
        // tick or a worker) keeps 0.2.0-dev.33.23's "the mod is unloading" throw at the call, before any task (R6, A9).
        var mod = Mod("late.pins", 77);
        var answers = new List<PinResult>();
        Kiln.TestKit.LateCalls.LateCall(mod, () =>
        {
            answers.Add(Markers.Pins.CreateAsync(Spec()).Result);
            answers.Add(Markers.Pins.RemoveAsync(new PinId(0x100000001)).Result);
        }, () => (PinRequests.WaitingCount, FakePins.Calls.Count(c => c.StartsWith("create ", StringComparison.Ordinal) || c.StartsWith("remove ", StringComparison.Ordinal))),
            refused: Kiln.TestKit.LateCalls.IsUnloadingRefusal);
        Assert.Equal(2, answers.Count);  // the no-mod shape only: the other two threw at their first call
        Assert.All(answers, a =>
        {
            Assert.Equal(PinResultStatus.Cancelled, a.Status);
            Assert.Contains("a late call", a.Reason);
        });
        Assert.Single(Backend.Lines, l => l.Contains("Markers.Pins.CreateAsync", StringComparison.Ordinal) && l.Contains("late.pins", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_live_mods_own_thread_creates_and_removes_its_pins_as_the_mod()
    {
        // R6, decision 3: a loaded mod's own thread, timer or await (no mod on the thread, the mod's flow) is the mod's: the
        // request is queued under its owner and unloading it cancels what is still waiting. Before: "must be called from a
        // mod's code". Kiln's own call off the tick (no mod, no flow) still throws that.
        var mod = Mod("threaded.pins", 77);
        Backend.TickThreadId = Environment.CurrentManagedThreadId;
        Task<PinResult>? created = null, removed = null;
        Exception? kiln = null;
        OnBareThread(mod, () =>
        {
            created = Markers.Pins.CreateAsync(Spec("mine"));
            removed = Markers.Pins.RemoveAsync(new PinId(0x100000001));
        });
        OnBareThread(null, () =>
        {
            try { Markers.Pins.CreateAsync(Spec("kiln's")); }
            catch (Exception e) { kiln = e; }
        });
        Assert.Contains("must be called from a mod's code", Assert.IsType<InvalidOperationException>(kiln).Message);
        Assert.Equal(["create 77 mine", "remove 77 0x100000001"], FakePins.Calls.Where(c => c.StartsWith("create ", StringComparison.Ordinal) || c.StartsWith("remove ", StringComparison.Ordinal)));
        Assert.Equal(PinResultStatus.NotFound, (await removed!).Status);  // this fake has no such pin; asked as the mod all the same
        Assert.Equal(1, PinRequests.WaitingCount);
        mod.Retire();
        Assert.Equal(PinResultStatus.Cancelled, (await created!).Status);
        Assert.Equal(0, PinRequests.WaitingCount);
    }

    // A thread of its own with no mod on it, started under the mod's flow (null: no flow), as a mod's own thread is.
    private static void OnBareThread(ModContext? flow, Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        var previous = flow is null ? ModAttribution.Enter(null) : ModAttribution.Enter(flow);
        try { thread.Start(); }
        finally { ModAttribution.Restore(previous); }
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) throw new Xunit.Sdk.XunitException("the thread threw: " + error);
    }

    [Fact]
    public async Task Retirement_between_caller_check_and_request_registration_cancels_without_queuing()
    {
        var mod = Mod("racing.mod", 77);
        Backend.DuringService = name =>
        {
            if (name != PinsNative.Service) return;
            Backend.DuringService = null;
            mod.Retire();
        };
        var task = As(mod, () => Markers.Pins.CreateAsync(Spec()));
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(PinResultStatus.Cancelled, (await task).Status);
        Assert.Equal(0, PinRequests.WaitingCount);
        Assert.DoesNotContain(FakePins.Calls, c => c.StartsWith("create ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_subscription_added_after_retirement_does_not_retain_the_mods_handler()
    {
        var mod = Mod("late.watch", 77);
        mod.Retire();
        using var sub = As(mod, () => Markers.Pins.Subscribe(_ => { }));
        Assert.Equal(0, PinEvents.Handlers.Count);
    }

    [Fact]
    public void Events_are_copied_and_raised_as_the_subscribing_mods_code()
    {
        var mod = Mod("watch.mod", 77);
        var seen = new List<(PinEvent Event, ModContext? Mod)>();
        using var sub = As(mod, () => Markers.Pins.Subscribe(e => seen.Add((e, HostAccess.Current))));
        Assert.Equal((1, 4242ul), (FakePins.Subscribes, FakePins.SubscribedOwner));  // one native subscription, Kiln's own owner
        var pin = FakePins.Record(0x100000001, "camp");
        FakePins.Raise(PinsNative.Reset, 1);
        FakePins.Raise(PinsNative.Added, 2, after: pin);
        FakePins.Raise(PinsNative.Removed, 3, before: pin);
        Assert.Equal([PinEventKind.Reset, PinEventKind.Added, PinEventKind.Removed], seen.Select(s => s.Event.Kind));
        Assert.Equal([1ul, 2ul, 3ul], seen.Select(s => s.Event.Sequence));
        Assert.Null(seen[0].Event.Before);
        Assert.Null(seen[0].Event.After);
        Assert.Null(seen[1].Event.Before);
        Assert.Equal((new PinId(0x100000001), "camp", new WorldPosition(1, 2, 3)), (seen[1].Event.After!.Id, seen[1].Event.After!.Name, seen[1].Event.After!.Position));
        Assert.Equal("camp", seen[2].Event.Before!.Name);
        Assert.Null(seen[2].Event.After);
        Assert.All(seen, s => Assert.Same(mod, s.Mod));
        sub.Dispose();
        FakePins.Raise(PinsNative.Reset, 4);
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public void A_throwing_handler_is_logged_and_removed_the_others_still_run_and_unload_drops_handlers()
    {
        var noisy = Mod("noisy.mod", 77);
        var quiet = Mod("quiet.mod", 78);
        var calls = 0;
        var throws = 0;
        As(noisy, () => Markers.Pins.Subscribe(_ =>
        {
            throws++;
            throw new InvalidOperationException("boom");
        }));
        As(quiet, () => Markers.Pins.Subscribe(_ => calls++));
        for (ulong s = 1; s <= 3; s++) FakePins.Raise(PinsNative.Reset, s);
        Assert.Equal((1, 3), (throws, calls));
        Assert.Single(Backend.Lines, l => l.Contains("Markers.Pins handler threw and was removed", StringComparison.Ordinal));
        quiet.Retire();
        FakePins.Raise(PinsNative.Reset, 4);
        Assert.Equal(3, calls);
        Assert.Equal(1, FakePins.Subscribes);
    }

    [Fact]
    public async Task A_dedicated_server_reads_nothing_and_requests_come_back_Unavailable()
    {
        var mod = Mod("server.mod", 77);
        FakePins.StatusRc = 3;
        FakePins.SnapshotRc = 3;
        FakePins.SubscribeRc = 3;
        FakePins.NextAdmission = 3;
        FakePins.Detail = "personal pins are client only; ";
        var status = Markers.Pins.Status;
        Assert.Equal(new PinsStatus(PinCapabilities.None, 0, 0, 0, "personal pins are client only"), status);
        Assert.Empty(Markers.Pins.Snapshot());
        var r = await As(mod, () => Markers.Pins.CreateAsync(Spec()));
        Assert.Equal(new PinResult(PinResultStatus.Unavailable, null, "Unavailable: personal pins are client only", 0), r);
        FakePins.NextAdmission = 3;
        Assert.Equal(r, await As(mod, () => Markers.Pins.RemoveAsync(new PinId(1))));
        As(mod, () => Markers.Pins.Subscribe(_ => { }));  // kept, not subscribed natively: no throw
        Assert.Equal(0ul, FakePins.SubscribedOwner);
        // all on: the four capabilities, the epoch, the count and the last sequence
        FakePins.StatusRc = 0;
        FakePins.Detail = "";
        FakePins.Sequence = 12;
        FakePins.Pins.Add(FakePins.Record(0x300000001, "x"));
        Assert.Equal(new PinsStatus(PinCapabilities.Read | PinCapabilities.Events | PinCapabilities.Create | PinCapabilities.Remove, 3, 1, 12, ""),
            Markers.Pins.Status);
    }
}

public sealed class PinsWithoutTheServiceTests() : MarkersFixture(table: false)
{
    [Fact]
    public async Task Without_kiln_pins_nothing_throws_and_requests_come_back_Unavailable()
    {
        var mod = Mod("no.pins", 77);
        var status = Markers.Pins.Status;
        Assert.Equal(PinCapabilities.None, status.Capabilities);
        Assert.Contains("kiln.pins is not loaded", status.Detail);
        Assert.Empty(Markers.Pins.Snapshot());
        var r = await As(mod, () => Markers.Pins.CreateAsync(new PinSpec(default, 1)));
        Assert.Equal(PinResultStatus.Unavailable, r.Status);
        Assert.Equal("Unavailable: kiln.pins is not loaded (kiln-markers.dll)", r.Reason);
        Assert.Equal(PinResultStatus.Unavailable, (await As(mod, () => Markers.Pins.RemoveAsync(new PinId(5)))).Status);
        using var sub = As(mod, () => Markers.Pins.Subscribe(_ => { }));
        Assert.Equal(0, PinRequests.WaitingCount);
    }
}
