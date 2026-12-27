// SPDX-License-Identifier: MIT
// The kit's fake kiln.camera (Fakes/Camera/) on its raw table, without Kiln.Camera: the lease rules it answers by must
// stay the native service's (native/services/camera/tests/state_test.cpp).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed unsafe class CameraFakeTests
{
    private static CameraAbi.Table* T => (CameraAbi.Table*)KitBackend.Instance.Service(CameraAbi.Service, 1);

    // what the callbacks saw, tagged by the test's user pointer (the fake's subscribers are process-wide)
    private static readonly object Seen = new();
    private static readonly List<(nint Tag, string What)> Log = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(CameraAbi.Result* r, void* user)
    {
        lock (Seen) Log.Add(((nint)user, $"done {r->Lease} ok={r->Ok} reason={r->ReasonCode} flags={r->Flags} rev={r->Revision}"));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnChange(CameraAbi.Change* c, void* user)
    {
        lock (Seen) Log.Add(((nint)user, $"change {c->Lease} kind={c->Kind} end={c->EndReason} rev={c->Revision}"));
    }

    private static string[] Take(nint tag)
    {
        lock (Seen)
        {
            var mine = Log.Where(e => e.Tag == tag).Select(e => e.What).ToArray();
            Log.RemoveAll(e => e.Tag == tag);
            return mine;
        }
    }

    private static CameraAbi.Request Mode(uint player, int priority) => new()
    {
        Size = (uint)sizeof(CameraAbi.Request), Parts = CameraAbi.PartMode, Endpoint = CameraAbi.ServerMode, Player = player,
        InputPolicy = 1, DurationMs = 5000, Priority = priority, CameraId = 34,
    };

    [Fact]
    public void TheTableIsTheHeadersV1()
    {
        Assert.Equal(504, sizeof(CameraAbi.Request));
        Assert.Equal(72, sizeof(CameraAbi.Result));
        Assert.Equal(72, sizeof(CameraAbi.Change));
        Assert.Equal(560, sizeof(CameraAbi.LeaseInfo));
        Assert.Equal((112, 24), (sizeof(CameraAbi.Table), sizeof(CameraAbi.Push)));
        Assert.True(T != null);
        Assert.Equal((uint)sizeof(CameraAbi.Table), ((uint*)T)[0]);  // header: size, version
        Assert.Equal(1u, ((uint*)T)[1]);
        Assert.Contains(Coverage.All, r => r.Capabilities.Contains("kiln.camera") && r.Kind == CoverageKind.RecordingFake);
    }

    [Fact]
    public void ClipIsLocalAndTheLeaseReadRespectsThePreviousHeader()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        var mem = (byte*)NativeMemory.AllocZeroed(2048);
        try
        {
            var req = (CameraAbi.Request*)mem;
            var lease = (ulong*)(mem + 512);
            var info = (CameraAbi.LeaseInfo*)(mem + 1024);
            *req = new CameraAbi.Request
            {
                Size = (uint)sizeof(CameraAbi.Request), Parts = CameraAbi.PartClip, Endpoint = CameraAbi.Remote,
                Player = 7, DurationMs = 2000, NearPlane = 0.02f, FarPlane = 500,
            };
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->Endpoint = CameraAbi.Local;
            req->Parts = CameraAbi.PartSlope;
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->Parts |= CameraAbi.PartCut;
            req->CutPointZ = double.NaN;
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->CutPointZ = 0;
            req->CutRiseX = float.PositiveInfinity;
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->Parts = CameraAbi.PartClip;
            req->Size = 440;
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->Size = 448;
            req->Parts |= CameraAbi.PartCut;
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            req->Parts = CameraAbi.PartClip;
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            kiln.Step();
            info->Size = 496;
            info->Request.NearPlane = -1;
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(*lease, info, null, 0));
            Assert.Equal((440u, -1f), (info->Request.Size, info->Request.NearPlane));
            info->Size = 504;
            info->Request.CutAbove = -42;
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(*lease, info, null, 0));
            Assert.Equal((448u, 500f, -42f), (info->Request.Size, info->Request.FarPlane, info->Request.CutAbove));
            info->Size = (uint)sizeof(CameraAbi.LeaseInfo);
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(*lease, info, null, 0));
            Assert.Equal((0.02f, 500f), (info->Request.NearPlane, info->Request.FarPlane));
            Assert.Equal(0, info->Request.CutRiseX);
        }
        finally { NativeMemory.Free(mem); }
    }

    [Fact]
    public void TheLeaseReadAnswersAsTheServices()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { WallDeltaMs = 50 });
        kiln.Boot();
        kiln.Step(2);
        var mem = (byte*)NativeMemory.AllocZeroed(8192);
        var req = (CameraAbi.Request*)mem;
        var lease = (ulong*)(mem + 512);
        var ids = (ulong*)(mem + 544);
        var count = (uint*)(mem + 576);
        var info = (CameraAbi.LeaseInfo*)(mem + 1024);
        var keys = (CameraAbi.Key*)(mem + 2048);
        var path = (CameraAbi.Key*)(mem + 2560);
        try
        {
            *req = Mode(7, 10);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(1, req, lease, null, null)));
            var holder = *lease;
            info->Size = (uint)sizeof(CameraAbi.LeaseInfo);
            // any thread; Pending until the answer, with the request asked and no revision or clock
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(holder, info, null, 0));
            Assert.Equal((CameraAbi.LeasePending, 0ul, 0u, (byte)34, 1ul), (info->State, info->Revision, info->ElapsedMs, info->Request.CameraId, info->Owner));
            kiln.Step();
            kiln.Step(2);
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(holder, info, null, 0));
            Assert.Equal((CameraAbi.LeaseActive, 1ul, 100u, CameraAbi.ServerMode, 7u, holder), (info->State, info->Revision, info->ElapsedMs, info->Endpoint, info->Player, info->Lease));
            Assert.Equal((uint)sizeof(CameraAbi.LeaseInfo), info->Size);

            // an update that waits: the request in force is still the old one
            *req = Mode(7, 20);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Update(1, holder, 1, req, null, null)));
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(holder, info, null, 0));
            Assert.Equal((CameraAbi.LeaseUpdatePending, 1ul, 10), (info->Flags, info->Revision, info->Request.Priority));
            kiln.Step();
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(holder, info, null, 0));
            Assert.Equal((0u, 2ul, 20, 0u), (info->Flags, info->Revision, info->Request.Priority, info->ElapsedMs));   // RESTART: the clock starts again

            // a higher priority of another owner waits behind it: the one in force first, then the candidate
            *req = Mode(7, 21);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(2, req, lease, null, null)));
            var candidate = *lease;
            Assert.Equal(FakeTables.Ok, T->LeasesOf(CameraAbi.ServerMode, 7, ids, 4, count));
            Assert.Equal([holder, candidate], new ReadOnlySpan<ulong>(ids, (int)*count).ToArray());
            Assert.Equal(FakeTables.Ok, T->LeasesOf(CameraAbi.ServerMode, 7, ids, 1, count));   // the whole count, whatever fits
            Assert.Equal((2u, holder), (*count, ids[0]));
            Assert.Equal(FakeTables.Ok, T->LeasesOf(CameraAbi.ServerMode, 7, null, 0, count));
            Assert.Equal(2u, *count);
            kiln.Step();
            Assert.Equal(FakeTables.NotFound, T->LeaseInfo(holder, info, null, 0));   // superseded
            Assert.Equal(FakeTables.Ok, T->LeasesOf(CameraAbi.ServerMode, 7, ids, 4, count));
            Assert.Equal((1u, candidate), (*count, ids[0]));

            // a local path: its keys need room (BUFFER_TOO_SMALL with the count), and what no part reads is zero in the copy
            for (var i = 0; i < 3; i++) path[i] = new CameraAbi.Key { AtMs = (uint)(i * 500), Pose = new CameraAbi.Pose { X = i, Qw = 1 } };
            *req = new CameraAbi.Request
            {
                Size = (uint)sizeof(CameraAbi.Request), Parts = CameraAbi.PartPath, Endpoint = CameraAbi.Local, DurationMs = 2000, CameraId = 9,
                Shake = new CameraAbi.Shake { Amplitude = 3 }, KeyCount = 3, Keys = path,
            };
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, null, null)));
            var local = *lease;
            path[0].Pose.X = 42;   // the fake kept its own copy
            kiln.Step();
            Assert.Equal(FakeTables.BufferTooSmall, T->LeaseInfo(local, info, keys, 2));
            Assert.Equal((3u, true), (info->Request.KeyCount, info->Request.Keys == null));
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(local, info, keys, 3));
            Assert.True(info->Request.Keys == keys);
            Assert.Equal([0.0, 1, 2], new ReadOnlySpan<CameraAbi.Key>(keys, 3).ToArray().Select(k => k.Pose.X));
            Assert.Equal(((byte)0, 0f, 1f, 52u), (info->Request.CameraId, info->Request.Shake.Amplitude, info->Request.Profile.Qw, info->Request.Profile.Size));
            Assert.Equal(FakeTables.Ok, T->LeasesOf(CameraAbi.Local, 0, ids, 4, count));
            Assert.Equal((1u, local), (*count, ids[0]));

            // the arguments, as the service checks them; a larger struct keeps its size
            Assert.Equal(FakeTables.InvalidArgument, T->LeaseInfo(local, null, null, 0));
            info->Size = (uint)sizeof(CameraAbi.LeaseInfo) - 1;
            Assert.Equal(FakeTables.InvalidArgument, T->LeaseInfo(local, info, null, 0));
            info->Size = (uint)sizeof(CameraAbi.LeaseInfo) + 16;
            Assert.Equal(FakeTables.InvalidArgument, T->LeaseInfo(local, info, null, 3));
            Assert.Equal(FakeTables.Ok, T->LeaseInfo(local, info, keys, 3));
            Assert.Equal((uint)sizeof(CameraAbi.LeaseInfo) + 16, info->Size);
            Assert.Equal(FakeTables.NotFound, T->LeaseInfo(999_999, info, null, 0));
            Assert.Equal(FakeTables.InvalidArgument, T->LeasesOf(CameraAbi.ServerMode, 0, ids, 4, count));
            Assert.Equal(FakeTables.InvalidArgument, T->LeasesOf(4, 7, ids, 4, count));
            Assert.Equal(FakeTables.InvalidArgument, T->LeasesOf(CameraAbi.ServerMode, 7, null, 4, count));
            Assert.Equal(FakeTables.InvalidArgument, T->LeasesOf(CameraAbi.ServerMode, 7, ids, 4, null));
        }
        finally
        {
            NativeMemory.Free(mem);
        }
    }

    // review of L8: where 1.0's fake follows kiln.camera (state.cpp) more closely than 33.22's (the release note's three cases)
    [Fact]
    public void AHolderStaysUntilItsSuccessorAppliesAndALeaseEndedBeforeItsAnswerIsCancelled()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        nint tag = 0x3c02;
        var mem = (byte*)NativeMemory.AllocZeroed(2048);
        var req = (CameraAbi.Request*)mem;
        var lease = (ulong*)(mem + 1024);
        var handle = (ulong*)(mem + 1088);
        try
        {
            Assert.Equal(FakeTables.Ok, T->Subscribe(0, &OnChange, (void*)tag, handle));
            *req = Mode(7, 10);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(1, req, lease, &OnDone, (void*)tag)));
            var holder = *lease;
            kiln.Step();
            Take(tag);

            // (a) a higher priority of another owner waits: the holder stays in force until the step its successor applies
            *req = Mode(7, 20);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(2, req, lease, &OnDone, (void*)tag)));
            var successor = *lease;
            Assert.Equal([holder, successor], kiln.Camera.Leases);
            // (c) the holder's update while its successor waits: Busy (one apply or update in flight), not UnknownLease
            *req = Mode(7, 10);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Update(1, holder, 0, req, &OnDone, (void*)tag)));
            kiln.Step();
            var seen = Take(tag);
            Assert.Contains($"done {holder} ok=0 reason={CameraAbi.Busy} flags=0 rev=1", seen);
            // the holder ends superseded just before its successor's answer and APPLIED (the fake answers in the order of the calls)
            Assert.Equal([$"change {holder} kind=3 end={CameraAbi.EndSuperseded} rev=1", $"done {successor} ok=1 reason=0 flags=0 rev=1",
                $"change {successor} kind=1 end=0 rev=1"], seen.Where(s => !s.StartsWith($"done {holder} ", StringComparison.Ordinal)).ToArray());
            Assert.Equal([successor], kiln.Camera.Leases);

            // (b) a lease its owner ends before its answer: the apply is answered Cancelled (24), the lease ends
            // CancelledBeforeApply and never applies; the service's order: the apply's answer, the end's, then the change
            *req = Mode(8, 1);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, &OnDone, (void*)tag)));
            var early = *lease;
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->End(3, early, &OnDone, (void*)tag)));
            Assert.DoesNotContain(early, kiln.Camera.Leases);
            kiln.Step();
            Assert.Equal([$"done {early} ok=0 reason=24 flags=0 rev=0", $"done {early} ok=1 reason=0 flags=0 rev=0",
                $"change {early} kind=3 end={CameraAbi.EndCancelledBeforeApply} rev=0"], Take(tag));
            kiln.Step();
            Assert.Empty(Take(tag));
            Assert.Equal([successor], kiln.Camera.Leases);
        }
        finally
        {
            T->Unsubscribe(*handle);
            NativeMemory.Free(mem);
        }
    }

    [Fact]
    public void LeasesAnswerTheStepAfterTheCallInTheServicesOrder()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(2);
        nint tag = 0x3c01;
        // records the fake reads in native memory: a lambda run on the tick thread may not take a local's address
        var mem = (byte*)NativeMemory.AllocZeroed(2048);
        var req = (CameraAbi.Request*)mem;
        var lease = (ulong*)(mem + 1024);
        var handle = (ulong*)(mem + 1088);
        var mask = (ulong*)(mem + 1152);
        try
        {
            Assert.Equal(FakeTables.Ok, T->Subscribe(0, &OnChange, (void*)tag, handle));
            *req = Mode(7, 10);
            Assert.Equal(FakeTables.WrongThread, T->Apply(1, req, lease, &OnDone, (void*)tag));  // not the tick thread
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(1, req, lease, &OnDone, (void*)tag)));
            var first = *lease;
            Assert.NotEqual(0ul, first);
            Assert.Empty(Take(tag));  // nothing before the next step
            kiln.Step();
            Assert.Equal([$"done {first} ok=1 reason=0 flags=0 rev=1", $"change {first} kind=1 end=0 rev=1"], Take(tag));

            // the same owner again: AlreadyOwned; another owner at the same priority: Busy (each still gets a lease id)
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(1, req, lease, &OnDone, (void*)tag)));
            var again = *lease;
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(2, req, lease, &OnDone, (void*)tag)));
            var busy = *lease;
            kiln.Step();
            Assert.Equal([$"done {again} ok=0 reason={CameraAbi.AlreadyOwned} flags=0 rev=0", $"done {busy} ok=0 reason={CameraAbi.Busy} flags=0 rev=0"], Take(tag));

            // a higher priority wins: the old lease ends superseded before the new one is applied
            *req = Mode(7, 11);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(2, req, lease, &OnDone, (void*)tag)));
            var second = *lease;
            kiln.Step();
            Assert.Equal([$"change {first} kind=3 end={CameraAbi.EndSuperseded} rev=1", $"done {second} ok=1 reason=0 flags=0 rev=1",
                $"change {second} kind=1 end=0 rev=1"], Take(tag));
            Assert.Equal([second], kiln.Camera.Leases);

            // update: a foreign owner is refused; the owner's update raises the revision; while it waits, the slot is busy
            *req = Mode(7, 50);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Update(1, second, 0, req, &OnDone, (void*)tag)));
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Update(2, second, 0, req, &OnDone, (void*)tag)));
            *req = Mode(7, 60);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, &OnDone, (void*)tag)));
            var waiting = *lease;
            kiln.Step();
            Assert.Equal([$"done {second} ok=0 reason={CameraAbi.ForeignOwner} flags=0 rev=0", $"done {second} ok=1 reason=0 flags=0 rev=2",
                $"change {second} kind=2 end=0 rev=2", $"done {waiting} ok=0 reason={CameraAbi.Busy} flags=0 rev=0"], Take(tag));

            // the updated priority (50) holds from the answer on
            *req = Mode(7, 50);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, &OnDone, (void*)tag)));
            var low = *lease;
            *req = Mode(7, 51);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(3, req, lease, &OnDone, (void*)tag)));
            var third = *lease;
            kiln.Step();
            Assert.Equal([$"done {low} ok=0 reason={CameraAbi.Busy} flags=0 rev=0", $"change {second} kind=3 end={CameraAbi.EndSuperseded} rev=2",
                $"done {third} ok=1 reason=0 flags=0 rev=1", $"change {third} kind=1 end=0 rev=1"], Take(tag));

            // end is idempotent for its owner, refused for another, unknown for a number never given
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->End(3, third, &OnDone, (void*)tag)));
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->End(3, third, &OnDone, (void*)tag)));
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->End(4, third, &OnDone, (void*)tag)));
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->End(3, 999_999, &OnDone, (void*)tag)));
            kiln.Step();
            Assert.Equal([$"done {third} ok=1 reason=0 flags=0 rev=1", $"change {third} kind=3 end={CameraAbi.EndReleased} rev=1",
                $"done {third} ok=1 reason=0 flags={CameraAbi.FlagAlreadyEnded} rev=0", $"done {third} ok=0 reason={CameraAbi.ForeignOwner} flags=0 rev=0",
                $"done 999999 ok=0 reason={CameraAbi.UnknownLease} flags=0 rev=0"], Take(tag));
            Assert.Empty(kiln.Camera.Leases);

            // a push is answered in the call: only an applied visual lease of the caller takes one (this one is over)
            var push = (CameraAbi.Push*)(mem + 1600);
            var reason = (uint*)(mem + 1664);
            *push = new CameraAbi.Push { Size = (uint)sizeof(CameraAbi.Push), Y = 0.1f, FallMs = 200 };
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Kick(3, third, push, reason)));
            Assert.Equal(CameraAbi.UnknownLease, *reason);
            Assert.Equal(FakeTables.InvalidArgument, kiln.Run(() => T->Kick(3, third, null, reason)));

            // a lease the test lets run out ends expired at the next step
            *req = Mode(8, 1);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Apply(5, req, lease, &OnDone, (void*)tag)));
            var fourth = *lease;
            kiln.Step();
            Take(tag);
            Assert.Equal(FakeTables.Ok, kiln.Run(() => T->Kick(5, fourth, push, reason)));
            Assert.Equal(CameraAbi.LeaseKind, *reason);
            Assert.True(kiln.Camera.Expire(fourth));
            Assert.False(kiln.Camera.Expire(fourth));
            kiln.Step();
            Assert.Equal([$"change {fourth} kind=3 end={CameraAbi.EndExpired} rev=1"], Take(tag));
            Assert.Equal("AAAAUUAAAEEEEKAK", string.Concat(kiln.Camera.Calls.Select(c => c.Kind.ToString()[0])));
            Assert.Equal([0u, CameraAbi.AlreadyOwned, CameraAbi.Busy, 0u, CameraAbi.ForeignOwner, 0u, CameraAbi.Busy, CameraAbi.Busy, 0u],
                kiln.Camera.Calls.Take(9).Select(c => c.Refusal));

            // capabilities follow the rows; a row switched off turns the request away at once
            Assert.Equal(FakeTables.Ok, T->Capabilities(CameraAbi.ServerMode, 7, mask));
            Assert.Equal(1ul, *mask);
            Assert.Equal(FakeTables.Ok, T->Capabilities(CameraAbi.Local, 0, mask));
            Assert.Equal(2ul | 4 | 8 | 16 | CameraAbi.CapLocalAim | CameraAbi.LocalCloser | CameraAbi.LocalMotion | CameraAbi.LocalKick | CameraAbi.LocalTilt | CameraAbi.LocalCut | CameraAbi.LocalDetail, *mask);
            kiln.Capabilities.Override(CameraFake.ModeRow, false, "switched off by the test");
            Assert.Equal(FakeTables.Ok, T->Capabilities(CameraAbi.ServerMode, 7, mask));
            Assert.Equal(0ul, *mask);
            var calls = kiln.Camera.Calls.Count;
            Assert.Equal(FakeTables.Unavailable, kiln.Run(() => T->Apply(6, req, lease, &OnDone, (void*)tag)));
            Assert.Equal(calls, kiln.Camera.Calls.Count);
            kiln.Capabilities.ClearOverride(CameraFake.ModeRow);
            Assert.Equal(FakeTables.Unavailable, T->GetVisual(mem + 1216, (uint*)(mem + 1536)));  // not modelled
            Assert.Equal(FakeTables.Ok, T->Unsubscribe(*handle));
            Assert.Equal(FakeTables.NotFound, T->Unsubscribe(*handle));
        }
        finally
        {
            T->Unsubscribe(*handle);
            NativeMemory.Free(mem);
        }
    }
}
