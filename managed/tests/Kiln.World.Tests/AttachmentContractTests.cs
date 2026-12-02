// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.WorldTests;

public sealed class AttachmentContractTests
{
    [Fact]
    public void ManagedMirrorsNativeAttachmentTable()
    {
        Assert.Equal(24, Marshal.SizeOf<AttachmentNative.Key>());
        Assert.Equal(28, Marshal.SizeOf<AttachmentOffset>());
        Assert.Equal(96, Marshal.SizeOf<AttachmentNative.Request>());
        Assert.Equal(128, Marshal.SizeOf<AttachmentNative.State>());
        Assert.Equal(64, Marshal.SizeOf<AttachmentNative.Table>());
        Assert.Equal(72, Marshal.SizeOf<AttachmentNative.ForceTable>());
        Assert.Equal(64, Marshal.OffsetOf<AttachmentNative.Request>(nameof(AttachmentNative.Request.Offset)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<AttachmentNative.State>(nameof(AttachmentNative.State.Request)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<AttachmentNative.Table>(nameof(AttachmentNative.Table.Unwatch)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<AttachmentNative.ForceTable>(nameof(AttachmentNative.ForceTable.ForceEnd)).ToInt32());
    }

    [Fact]
    public void RelationRoundTripRetainsWorldGenerationAndPlayerSession()
    {
        var parent = new AttachmentEntity(new() { Entity = 1040, Generation = 5, World = 110 });
        var child = new AttachmentEntity(new() { Entity = 16, Generation = 10, World = 110, PlayerSession = 42 });
        var offset = new AttachmentOffset(new Vector3(1, 2, 3), Quaternion.Identity);
        var relation = new AttachmentRelation(parent, child, AttachmentTarget.Root, offset, true);
        var request = AttachmentNative.Request.From(relation);
        Assert.Equal(1u, request.Target);
        Assert.Equal(0u, request.Point);
        Assert.Equal(1u, request.Flags);
        Assert.Equal(10u, request.Child.Generation);
        Assert.Equal(42ul, request.Child.PlayerSession);
        Assert.Equal(relation, request.Public());
    }
}
