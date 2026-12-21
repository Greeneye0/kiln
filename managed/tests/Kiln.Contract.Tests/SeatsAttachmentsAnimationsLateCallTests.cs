// SPDX-License-Identifier: MIT
// 1.0 late calls (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) of
// RideSeats, Attachments and ActorAnimations: they board, attach, watch, request and release nothing, neither under the
// gone mod nor as Kiln's own, and answer the API's refusal (RideReason.OwnerUnloaded, AttachmentReason.OwnerUnloaded, an
// AnimationRequest without a lease, false, a watch of nothing) instead of a throw. A boot-time author's code after its OnBoot
// is late as well: Attachments.Watch and Attach acted for it in 33.23, so it gets the same answers, never a new throw.
using System.Collections.Concurrent;
using System.Numerics;
using Kiln.Contract.Tests;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ContractTests;

public sealed class SeatsAttachmentsAnimationsLateCallTests : ContractTest
{
    private static ModContext Old(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    [Fact]
    public void A_late_call_of_an_unloaded_mod_boards_reads_and_ends_no_ride_and_answers_OwnerUnloaded()
    {
        var old = Old("late-rider", 81);
        var id = new RideSessionId(9, new EntityId(4096), 7, 1UL << 40);
        var seat = new RideSeat(default, new AttachmentOffset(Vector3.Zero, Quaternion.Identity), 3, InheritScale: true);
        var answers = new ConcurrentQueue<(RideStatus, RideReason)>();
        LateCalls.LateCall(old, () => { var r = RideSeats.Board(seat, new EntityId(1)); answers.Enqueue((r.Status, r.Reason)); });
        LateCalls.LateCall(old, () => { var r = RideSeats.Inspect(id); answers.Enqueue((r.Status, r.Reason)); });
        LateCalls.LateCall(old, () => { var r = RideSeats.End(id); answers.Enqueue((r.Status, r.Reason)); });
        Assert.Equal(9, answers.Count);
        Assert.All(answers, a => Assert.Equal((RideStatus.Refused, RideReason.OwnerUnloaded), a));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_captures_and_attaches_nothing_and_answers_OwnerUnloaded()
    {
        var old = Old("late-attacher", 82);
        var handle = new AttachmentHandle(82, 5);
        var answers = new ConcurrentQueue<string>();
        LateCalls.LateCall(old, () => answers.Enqueue($"capture {Attachments.Capture(default) is null}"));
        LateCalls.LateCall(old, () =>
        {
            var r = Attachments.Attach(default);
            answers.Enqueue($"attach {r.Ok} {r.Snapshot.Status} {r.Snapshot.Reason}");
        });
        LateCalls.LateCall(old, () => answers.Enqueue($"current {handle.Current.Reason}"));
        LateCalls.LateCall(old, () => answers.Enqueue($"update {handle.Update(new AttachmentOffset(Vector3.One, Quaternion.Identity)).Reason}"));
        LateCalls.LateCall(old, () => answers.Enqueue($"end {handle.End().Reason}"));
        LateCalls.LateCall(old, () => answers.Enqueue($"force {handle.ForceEnd().Reason}"));
        Assert.Equal(18, answers.Count);
        Assert.Equal(3, answers.Count(a => a == "capture True"));
        Assert.Equal(3, answers.Count(a => a == "attach False Refused OwnerUnloaded"));
        foreach (var op in new[] { "current", "update", "end", "force" })
            Assert.Equal(3, answers.Count(a => a == $"{op} OwnerUnloaded"));

        // Watch answers a watch of nothing (no throw): it never calls, and disposing it does nothing
        var watches = Watches();
        LateCalls.LateCall(old, () => Attachments.Watch(_ => true).Dispose(), () => Watches(), refused: _ => false);
        Assert.Equal(watches, Watches());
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
            Assert.Equal(0, boot.RetiringHandlers);
        }
        finally { ModContext.CurrentMod = outer; }
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_requests_and_releases_no_animation()
    {
        var old = Old("late-animator", 83);
        var lease = (AnimationLease)Activator.CreateInstance(typeof(AnimationLease), nonPublic: true)!;
        var answers = new ConcurrentQueue<string>();
        var actor = new EntityId(2048);
        LateCalls.LateCall(old, () => { var r = ActorAnimations.OverrideLocomotion(actor, Guid.NewGuid(), null); answers.Enqueue($"request {r.Ok} {r.Reason}"); });
        LateCalls.LateCall(old, () => { var r = ActorAnimations.OverrideLocomotionStates(actor, 1, 2); answers.Enqueue($"request {r.Ok} {r.Reason}"); });
        LateCalls.LateCall(old, () => { var r = ActorAnimations.Play(actor, "wave"); answers.Enqueue($"request {r.Ok} {r.Reason}"); });
        LateCalls.LateCall(old, () => { var r = PlayerAnimStates.RequestPose(new EntityId(16), "sit"); answers.Enqueue($"request {r.Ok} {r.Reason}"); });
        LateCalls.LateCall(old, () => answers.Enqueue($"set {ActorAnimations.SetLocomotion(lease, null, null)}"));
        LateCalls.LateCall(old, () => answers.Enqueue($"set {ActorAnimations.SetLocomotionStates(lease, 1, null)}"));
        LateCalls.LateCall(old, () => answers.Enqueue($"release {ActorAnimations.Release(lease)}"));
        Assert.Equal(21, answers.Count);
        Assert.Equal(12, answers.Count(a => a == "request False the mod has unloaded"));
        Assert.Equal(6, answers.Count(a => a == "set False"));
        Assert.Equal(3, answers.Count(a => a == "release False"));
    }
}
