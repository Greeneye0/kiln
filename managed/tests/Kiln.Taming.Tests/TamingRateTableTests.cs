// SPDX-License-Identifier: MIT
// The per-player request rate is kept by PlayerRef, whose session entity changes at every join: each session added an
// entry that stayed until the world changed. Entries whose last second is over are dropped.
using System.Collections;
using System.Reflection;
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

public sealed class TamingRateTableTests
{
    [Fact]
    public void Sessions_long_gone_leave_no_rate_entries()
    {
        var f = new TamingFixture();
        var limited = typeof(TamingEngine).GetMethod("RateLimited", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var rate = (IDictionary)typeof(TamingEngine).GetField("_rate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(f.Engine)!;
        for (var i = 0; i < 5000; i++)
        {
            f.World.Now = 100 + i * 2;  // a new session every two seconds
            var who = new PlayerRef(76561198000000001, Guid.Empty, new EntityRef(new EntityId(10), (ulong)i + 1));
            Assert.False((bool)limited.Invoke(f.Engine, [who])!);
        }
        Assert.True(rate.Count <= TamingEngine.RatePruneAt, $"{rate.Count} entries");
    }
}
