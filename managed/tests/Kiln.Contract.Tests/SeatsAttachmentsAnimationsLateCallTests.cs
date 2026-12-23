// SPDX-License-Identifier: MIT
// 1.0 late calls (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) of
// RideSeats, Attachments and ActorAnimations: they board, attach, watch, request and release nothing, neither under the
// gone mod nor as Kiln's own, and answer the API's refusal (RideReason.OwnerUnloaded, AttachmentReason.OwnerUnloaded, an
// AnimationRequest without a lease, false, a watch of nothing) instead of a throw. The retired instance's own call (Kiln
// running the mod's code as it unloads) keeps its 0.2.0-dev.33.23 answer, throws included. A boot-time author's code after its OnBoot
// is late as well: Attachments.Watch and Attach acted for it in 33.23, so it gets the same answers, never a new throw.
using System.Numerics;
using Kiln.Contract.Tests;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ContractTests;

public sealed class SeatsAttachmentsAnimationsLateCallTests : ContractTest
{
    private static ModContext Old(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    // Each shape with its exact answer. The late shapes (W: no mod on a worker under the gone mod's flow; Wt: the same on the
    // tick; a boot author's code after its OnBoot) board, read and end no ride and answer Refused OwnerUnloaded. The retired
    // instance's own call (T on the tick, Tw on a worker) keeps its 0.2.0-dev.33.23 answer (R6, For R6 A1-A3; R3 had given it
    // the late answer): the tick check, then "Seat sessions require a live Kiln mod.".
    [Fact]
    public void A_late_call_of_an_unloaded_mod_boards_reads_and_ends_no_ride_and_answers_OwnerUnloaded()
    {
        var old = Old("late-rider", 81);
        var id = new RideSessionId(9, new EntityId(4096), 7, 1UL << 40);
        var seat = new RideSeat(default, new AttachmentOffset(Vector3.Zero, Quaternion.Identity), 3, InheritScale: true);
        const string live = "InvalidOperationException: Seat sessions require a live Kiln mod.";
        const string tick = "InvalidOperationException: RideSeats must be called on the tick thread (use Scheduler.Post)";
        const string late = "Refused OwnerUnloaded";
        static string Answer(RideSnapshot r) => $"{r.Status} {r.Reason}";
        Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);  // the tick is this thread only, as on a server
        try
        {
            Assert.Equal([live, tick, late, late], Shapes(old, () => Answer(RideSeats.Board(seat, new EntityId(1)))));
            Assert.Equal([live, tick, late, late], Shapes(old, () => Answer(RideSeats.Inspect(id))));
            Assert.Equal([live, tick, late, late], Shapes(old, () => Answer(RideSeats.End(id))));
            var boot = Old("boot-rider", 85);
            boot.EndBoot();
            Assert.Equal(late, Under(boot, boot, () => Answer(RideSeats.Board(seat, new EntityId(1)))));
            Assert.Equal(late, OnWorker(boot, () => Answer(RideSeats.End(id))));
            Assert.Equal(live, Under(null, null, () => Answer(RideSeats.Inspect(id))));  // Kiln's own call: as in 33.23
        }
        finally { Kiln.Backend.Current = Backend; }
    }

    // Each shape with its exact answer (out/v1-late-r3c-review/REVIEW.md): no mod on the thread under the gone mod's flow (W on
    // a worker, Wt on the tick) gets the refusals above and a watch of nothing. The retired instance's own call (Kiln running
    // the mod's code as it unloads: T on the tick, Tw on a worker) keeps its 33.23 answer (DECISIONS 1.0, 12-21 1:53 PM): the
    // tick check, then "requires a live Kiln mod context". Kiln's own call (no mod, no gone flow) gets that throw too, as before.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_captures_and_attaches_nothing_and_answers_OwnerUnloaded()
    {
        var old = Old("late-attacher", 82);
        var handle = new AttachmentHandle(82, 5);
        static string Live(string op) => $"InvalidOperationException: {op} requires a live Kiln mod context";
        static string Tick(string op) => $"InvalidOperationException: {op} must be called on the tick thread (use Scheduler.Post)";
        Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);  // the tick is this thread only, as on a server
        try
        {
            Assert.Equal([Live("Capture"), Tick("Capture"), "capture True", "capture True"],
                Shapes(old, () => $"capture {Attachments.Capture(default) is null}"));
            Assert.Equal([Live("Attach"), Tick("Attach"), "attach False Refused OwnerUnloaded", "attach False Refused OwnerUnloaded"], Shapes(old, () =>
            {
                var r = Attachments.Attach(default);
                return $"attach {r.Ok} {r.Snapshot.Status} {r.Snapshot.Reason}";
            }));
            foreach (var (op, call) in new (string, Func<string>)[]
                     {
                         ("current", () => $"current {handle.Current.Reason}"),
                         ("update", () => $"update {handle.Update(new AttachmentOffset(Vector3.One, Quaternion.Identity)).Reason}"),
                         ("end", () => $"end {handle.End().Reason}"),
                         ("force", () => $"force {handle.ForceEnd().Reason}"),
                     })
                Assert.Equal([Live("AttachmentHandle"), Tick("AttachmentHandle"), $"{op} OwnerUnloaded", $"{op} OwnerUnloaded"], Shapes(old, call));

            // Watch: a watch of nothing for W and Wt (it never calls, and disposing it does nothing); the 33.23 throws for T, Tw
            var watches = Watches();
            Assert.Equal([Live("Watch"), Tick("Watch"), "watched", "watched"], Shapes(old, () => { Attachments.Watch(_ => true).Dispose(); return "watched"; }, Watches));
            Assert.Equal(watches, Watches());
            Assert.Equal(Live("Watch"), Under(null, null, () => { Attachments.Watch(_ => true).Dispose(); return "watched"; }));  // Kiln's own
        }
        finally { Kiln.Backend.Current = Backend; }
    }

    private sealed class TickOnly(IKilnBackend inner, Thread tick) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool OnServerWorldThread => IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
    }

    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>The answers of T, Tw and W (each through the kit's check: nothing changed, nothing subscribed on the retired
    /// mod) and of Wt (no mod on the tick under the retired mod's flow), in that order.</summary>
    private static List<string> Shapes(ModContext old, Func<string> call, Func<int>? state = null)
    {
        state ??= static () => 0;
        var answers = new List<string>();
        foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker, LateCallShapes.NullUnderFlow })
        {
            string? answer = null;
            LateCalls.LateCall(old, () => answer = Try(call), state, shape);
            answers.Add(answer!);
        }
        var before = state();
        answers.Add(Under(old, null, call));
        Assert.Equal(before, state());
        return answers;
    }

    /// <summary>The call with <paramref name="mod"/> on this thread (null: none) and <paramref name="flow"/>'s flow.</summary>
    private static string Under(ModContext? flow, ModContext? mod, Func<string> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(flow);
        ModContext.CurrentMod = mod;
        try { return Try(call); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    /// <summary>The call on a worker thread of its own, with <paramref name="mod"/> on it (null: none) and its flow.</summary>
    private static string OnWorker(ModContext? mod, Func<string> call)
    {
        string? answer = null;
        var worker = new Thread(() => answer = Under(mod, mod, call));
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        return answer!;
    }

    private static int Watches() => ((System.Collections.ICollection)typeof(Attachments)
        .GetField("Watches", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!).Count;

    [Fact]
    public void A_boot_authors_call_after_its_OnBoot_watches_and_attaches_nothing_and_throws_nothing()
    {
        var boot = Old("boot-attacher", 84);
        boot.EndBoot();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = boot;
        try
        {
            var watches = Watches();
            using (var watch = Attachments.Watch(_ => true)) Assert.NotNull(watch);
            Assert.Equal(watches, Watches());
            Assert.Null(Attachments.Capture(default));
            var r = Attachments.Attach(default);
            Assert.Equal((false, AttachmentStatus.Refused, AttachmentReason.OwnerUnloaded), (r.Ok, r.Snapshot.Status, r.Snapshot.Reason));
            // the same on a worker (Bw): no tick check comes first, so no throw either
            Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);
            try
            {
                Assert.Equal("watched", OnWorker(boot, () => { Attachments.Watch(_ => true).Dispose(); return "watched"; }));
                Assert.Equal("capture True", OnWorker(boot, () => $"capture {Attachments.Capture(default) is null}"));
                Assert.Equal("attach Refused OwnerUnloaded", OnWorker(boot, () => { var a = Attachments.Attach(default); return $"attach {a.Snapshot.Status} {a.Snapshot.Reason}"; }));
            }
            finally { Kiln.Backend.Current = Backend; }
            Assert.Equal(watches, Watches());
            Assert.Equal(0, boot.RetiringHandlers);
        }
        finally { ModContext.CurrentMod = outer; }
    }

    // The late shapes request, set and release nothing (a refused AnimationRequest, false). The retired instance's own call
    // keeps its 0.2.0-dev.33.23 answer (R6, For R6 A4-A8 and B14): on a worker the tick assertion; on the tick, outside an
    // authoritative server tick (as here) "ActorAnimations requires the authoritative server tick" for a request or a set, and
    // Release's lookup (false: its requests ended when its unload began).
    [Fact]
    public void A_late_call_of_an_unloaded_mod_requests_and_releases_no_animation()
    {
        var old = Old("late-animator", 83);
        var lease = (AnimationLease)Activator.CreateInstance(typeof(AnimationLease), nonPublic: true)!;
        var actor = new EntityId(2048);
        const string server = "InvalidOperationException: ActorAnimations requires the authoritative server tick";
        const string tick = "InvalidOperationException: This must run on the tick thread; use Scheduler.Post.";
        const string refused = "request False the mod has unloaded";
        static string Request(AnimationRequest r) => $"request {r.Ok} {r.Reason}";
        Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);
        try
        {
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(ActorAnimations.OverrideLocomotion(actor, Guid.NewGuid(), null))));
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(ActorAnimations.OverrideLocomotionStates(actor, 1, 2))));
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(ActorAnimations.Play(actor, "wave"))));
            Assert.Equal([server, tick, "set False", "set False"], Shapes(old, () => $"set {ActorAnimations.SetLocomotion(lease, null, null)}"));
            Assert.Equal([server, tick, "set False", "set False"], Shapes(old, () => $"set {ActorAnimations.SetLocomotionStates(lease, 1, null)}"));
            Assert.Equal(["release False", tick, "release False", "release False"], Shapes(old, () => $"release {ActorAnimations.Release(lease)}"));
            // PlayerAnimStates.RequestPose shares the caller check (33.23: Caller(), as the requests above)
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(PlayerAnimStates.RequestPose(new EntityId(16), "sit"))));
            // the graph's numbers and Restart share it too
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(ActorAnimations.HoldGraphInput(actor, 7, 1f))));
            Assert.Equal([server, tick, "set False", "set False"], Shapes(old, () => $"set {ActorAnimations.SetGraphInput(lease, 1f)}"));
            Assert.Equal([server, tick, "restart False", "restart False"], Shapes(old, () => $"restart {ActorAnimations.Restart(actor)}"));
            // a pose's inputs and the starts on the server's clock share it as well
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(PlayerAnimStates.RequestPoseFrom(new EntityId(16), "sit", default))));
            Assert.Equal([server, tick, refused, refused], Shapes(old, () => Request(ActorAnimations.PlayFrom(actor, "wave", default))));
            Assert.Equal([server, tick, "set False", "set False"], Shapes(old, () => $"set {PlayerAnimStates.SetPoseInput(lease, "lean", 1f)}"));
            Assert.Equal([server, tick, "input ", "input "], Shapes(old, () => $"input {PlayerAnimStates.PoseInputOf(lease, "lean")}"));
            Assert.Equal([server, tick, "set False", "set False"], Shapes(old, () => $"set {ActorAnimations.SetStart(lease, default)}"));
            Assert.Equal([server, tick, "start ", "start "], Shapes(old, () => $"start {ActorAnimations.StartOf(lease)}"));
            Assert.Equal([server, tick, "at ", "at "], Shapes(old, () => $"at {AnimationStart.Now.At}"));
            Assert.Equal([server, tick, "at ", "at "], Shapes(old, () => $"at {AnimationStart.In(TimeSpan.FromSeconds(1)).At}"));
            Assert.Equal([server, tick, "at ", "at "], Shapes(old, () => $"at {AnimationStart.Ago(TimeSpan.FromSeconds(1)).At}"));
            // a client's calls on its own screen have no tick to check: false, and nothing read or watched
            Assert.Equal(["show False", "show False", "show False", "show False"], Shapes(old, () => $"show {ActorAnimations.ShowGraphInput(actor, 7, 1f)}"));
            Assert.Equal(["hide False", "hide False", "hide False", "hide False"], Shapes(old, () => $"hide {ActorAnimations.HideGraphInput(actor)}"));
            Assert.Equal(["screen ", "screen ", "screen ", "screen "], Shapes(old, () => $"screen {ActorAnimations.ScreenGraphOf(actor)}"));
            var boot = Old("boot-animator", 86);
            boot.EndBoot();
            Assert.Equal(refused, Under(boot, boot, () => Request(ActorAnimations.Play(actor, "wave"))));
            Assert.Equal("release False", OnWorker(boot, () => $"release {ActorAnimations.Release(lease)}"));
        }
        finally { Kiln.Backend.Current = Backend; }
        Assert.Contains(Backend.Lines, l => l.Contains("late-animator: ActorAnimations.ShowGraphInput was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
        Assert.Contains(Backend.Lines, l => l.Contains("late-animator: PlayerAnimStates.RequestPoseFrom was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
        Assert.Contains(Backend.Lines, l => l.Contains("late-animator: ActorAnimations.Release was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
    }
}
