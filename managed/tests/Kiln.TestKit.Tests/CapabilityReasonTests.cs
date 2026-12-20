// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class CapabilityReasonTests
{
    [Fact]
    public void AnUnreadFieldStaysUnavailableAndKeepsTheNativeCode()
    {
        var rows = new OfflineCapabilities();
        const string name = "registry.items.fuel.burnTime";
        rows.Report("content", name, CapState.Unavailable, CapReason.NotApplicable, "No reader", "testkit");
        Assert.Equal((int)CapabilityReason.NotApplicable, (int)rows.Get(name).Reason);
        Assert.Contains("not-applicable", rows.Why(name));
        foreach (var state in new[] { CapState.Available, CapState.Pending })
            Assert.Throws<ArgumentException>(() => rows.Report("content", name, state, CapReason.NotApplicable, "No reader", "testkit"));
        Assert.False(rows.Get(name).IsAvailable);
        Assert.False(rows.Get(name).SessionDependent);
    }

    [Fact]
    public void AFeatureNotInThisVersionStaysUnavailableAndKeepsTheNativeCode()
    {
        var rows = new OfflineCapabilities();
        const string name = "terrain.baked";
        rows.Report("terrain", name, CapState.Unavailable, CapReason.Reserved, "Not built in this version", "testkit");
        Assert.Equal((int)CapabilityReason.Reserved, (int)rows.Get(name).Reason);
        Assert.Equal(13, (int)CapReason.Reserved);
        Assert.Contains("(reserved)", rows.Why(name));
        foreach (var state in new[] { CapState.Available, CapState.Pending })
            Assert.Throws<ArgumentException>(() => rows.Report("terrain", "terrain.other", state, CapReason.Reserved, "Not built", "testkit"));
        Assert.False(rows.Is(name));
        Assert.False(rows.Get(name).SessionDependent);
    }
}
