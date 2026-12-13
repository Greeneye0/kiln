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
}
