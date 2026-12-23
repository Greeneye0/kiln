// SPDX-License-Identifier: MIT
// AttachmentHandle.EndAs (0.2.0-dev.33.28): a ride ends in a chosen way. The exits reach the service with their own numbers, a
// refusal comes back as it is, a service without the entry ends nothing, and neither does another mod or a late call.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.WorldTests;

[Collection("kiln.world backend")]
public sealed unsafe class AttachmentExitTests
{
    private const ulong Owner = 0x7401, Relation = 500;

    private static readonly AttachmentNative.Request Seat = new()
    {
        Size = (uint)sizeof(AttachmentNative.Request), Target = 1, Flags = 1,
        Parent = new() { Entity = 4096, Generation = 7, World = 99 },
        Child = new() { Entity = 1, Generation = 7, World = 99, PlayerSession = 42 },
        Offset = new AttachmentOffset(new Vector3(0, 2, 0), Quaternion.Identity),
    };

    private static readonly List<(ulong Owner, ulong Handle, uint Exit)> Exits = [];
    private static int _ends, _rc;
    private static (AttachmentStatus Status, AttachmentReason Reason) _answer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EndAs(ulong owner, ulong handle, uint exit, AttachmentNative.State* state)
    {
        Exits.Add((owner, handle, exit));
        if (_rc != 0) return _rc;
        if (state->Size != sizeof(AttachmentNative.State)) return 5;
        state->Status = (uint)_answer.Status;
        state->Reason = (uint)_answer.Reason;
        if (_answer.Status == AttachmentStatus.Refused) return 0;  // a refusal names no relation
        state->Handle = handle;
        state->Owner = owner;
        state->Request = Seat;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int End(ulong owner, ulong handle, AttachmentNative.State* state)
    {
        _ends++;
        return 0;
    }

    private sealed class Tables(nint attachments) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread { get; set; } = true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => name == AttachmentNative.Service ? attachments : 0;
    }

    private static void WithService(Action<Tables> body, int size = 80)
    {
        Assert.Equal(80, sizeof(AttachmentNative.EndAsTable));
        var table = (AttachmentNative.EndAsTable*)NativeMemory.AllocZeroed((nuint)sizeof(AttachmentNative.EndAsTable));
        table->Force.Prefix.Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        table->Force.Prefix.End = &End;
        table->EndAs = &EndAs;
        Exits.Clear();
        (_ends, _rc, _answer) = (0, 0, (AttachmentStatus.Ending, AttachmentReason.Voluntary));
        var (old, mod) = (Backend.Current, HostAccess.Current);
        var service = new Tables((nint)table);
        Backend.Current = service;
        try { body(service); }
        finally
        {
            HostAccess.Current = mod;
            Backend.Current = old;
            NativeMemory.Free(table);
        }
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", AppContext.BaseDirectory), owner, AppContext.BaseDirectory);

    private static AttachmentHandle Handle => new(Owner, Relation);

    [Theory]
    [InlineData(0u)]  // normal, as End
    [InlineData(1u)]  // safe fall
    [InlineData(2u)]  // let go
    public void Each_exit_reaches_the_service_with_its_number_and_the_answer_comes_back(uint exit) => WithService(_ =>
    {
        HostAccess.Current = NewMod("exits", Owner);
        var ending = Handle.EndAs(exit);
        Assert.Equal([(Owner, Relation, exit)], Exits);
        Assert.Equal((Relation, AttachmentStatus.Ending, AttachmentReason.Voluntary), (ending.Id, ending.Status, ending.Reason));
        Assert.Equal(Seat.Public(), ending.Relation);
        Assert.Equal(0, _ends);
    });

    [Theory]
    [InlineData(AttachmentReason.Busy)]              // a move is on its way
    [InlineData(AttachmentReason.Vetoed)]            // a watch said no
    [InlineData(AttachmentReason.GuardUnavailable)]  // the rider's protection can't take this exit
    [InlineData(AttachmentReason.Stale)]             // ended long ago
    public void A_refusal_comes_back_with_its_reason(AttachmentReason reason) => WithService(_ =>
    {
        HostAccess.Current = NewMod("exits", Owner);
        _answer = (AttachmentStatus.Refused, reason);
        var refused = Handle.EndAs(1);
        Assert.Equal((AttachmentStatus.Refused, reason), (refused.Status, refused.Reason));
        Assert.Single(Exits);
    });

    [Theory]
    [InlineData(72, 0)]  // the table of 33.26: end_as is not there, and nothing may read past its end
    [InlineData(80, 5)]  // an error is no answer
    public void A_service_that_cannot_take_the_exit_ends_nothing(int size, int rc) => WithService(_ =>
    {
        HostAccess.Current = NewMod("exits", Owner);
        _rc = rc;
        var refused = Handle.EndAs(2);
        Assert.Equal((AttachmentStatus.Refused, AttachmentReason.CapabilityLost), (refused.Status, refused.Reason));
        Assert.Equal((rc == 0 ? 0 : 1, 0), (Exits.Count, _ends));  // never the normal end instead
    }, size);

    [Fact]
    public void Another_mod_a_late_call_and_a_wrong_thread_end_nothing() => WithService(service =>
    {
        HostAccess.Current = NewMod("exits-other", Owner + 1);
        Assert.Equal((AttachmentStatus.Refused, AttachmentReason.NotOwner), (Handle.EndAs(1).Status, Handle.EndAs(1).Reason));

        HostAccess.Current = NewMod("exits", Owner);
        service.IsTickThread = false;
        Assert.Throws<InvalidOperationException>(() => Handle.EndAs(1));
        service.IsTickThread = true;

        var gone = NewMod("exits-late", Owner);
        var answers = new List<AttachmentSnapshot>();
        LateCalls.LateCall(gone, () => answers.Add(Handle.EndAs(1)), () => Exits.Count, LateCallShapes.NullUnderFlow);
        Assert.Equal((AttachmentStatus.Refused, AttachmentReason.OwnerUnloaded), (Assert.Single(answers).Status, answers[0].Reason));
        // the unloading instance's own call keeps the throw every attachment call has there
        LateCalls.LateCall(gone, () => Handle.EndAs(1), () => Exits.Count, LateCallShapes.OnTick,
            e => e is InvalidOperationException && e.Message == "AttachmentHandle requires a live Kiln mod context");
        Assert.Empty(Exits);
    });
}
