// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Kiln;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class RegistryAbiTests
{
    [Fact]
    public void ManagedMirrorsMatchTheFixedNativeTables()
    {
        Assert.Equal(88, Marshal.SizeOf<RegistryStageTable>());
        Assert.Equal(56, Marshal.SizeOf<RegistryLiveTable>());
        Assert.Equal(40, Marshal.SizeOf<RegistryStageStatus>());
        Assert.Equal(24, Marshal.SizeOf<RegistryStageInfo>());
        Assert.Equal(24, Marshal.SizeOf<RegistryReadyInfo>());
        Assert.Equal(16, Marshal.SizeOf<RegistrySubmitInfo>());
        Assert.Equal(32, Marshal.SizeOf<RegistryLiveStatus>());
        Assert.Equal(232, Marshal.SizeOf<RegistryLiveReply>());
        Assert.Equal(40, (int)Marshal.OffsetOf<RegistryLiveReply>(nameof(RegistryLiveReply.Reason)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RegistryLiveTable>(nameof(RegistryLiveTable.Status)));
        Assert.Equal(80, (int)Marshal.OffsetOf<RegistryStageTable>(nameof(RegistryStageTable.Unsubscribe)));
    }
    [Theory]
    [InlineData(0u, 0u, 0u, 0u, 0ul)]
    [InlineData(0u, 1u, 0u, 0u, 42ul)]
    [InlineData(1u, 1u, 0u, 0u, 42ul)]
    [InlineData(8u, 1u, 0u, 0u, 42ul)]
    [InlineData(6u, 0u, 0u, 0u, 42ul)]
    [InlineData(0u, 0u, 1u, 0u, 42ul)]
    [InlineData(0u, 0u, 0u, 1u, 42ul)]
    public unsafe void SuccessfulEmptyLiveRepliesDoNotRetainHandles(uint outcome, uint accepted, uint refused, uint skipped, ulong expected)
    {
        var reply = new RegistryLiveReply { Outcome = outcome, Accepted = accepted, Refused = refused, Skipped = skipped };
        var result = reply.Copy(42);
        Assert.Equal(expected, result.Handle);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(accepted, result.Accepted);
    }
    [Theory]
    [InlineData(RegistryEntryPoint.ModLoad, 1u)]
    [InlineData(RegistryEntryPoint.WorldLoad, 2u)]
    [InlineData(RegistryEntryPoint.HotReload, 3u)]
    [InlineData(RegistryEntryPoint.Manual, 4u)]
    public void EveryLaterPointUsesItsNativeTag(RegistryEntryPoint point, uint tag) => Assert.Equal(tag, RegistryNative.Tag(point));
}
