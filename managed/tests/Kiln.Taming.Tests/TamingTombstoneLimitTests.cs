// SPDX-License-Identifier: MIT
// The closed attempts' ids are kept up to MaxTombstones, the oldest dropped first. A full list must not refuse new
// attempts: the trim kept it at exactly the limit, and Begin refused at the limit, so after 65536 closed attempts a
// long-running server refused every taming until its restart.
using System.Reflection;
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

public sealed class TamingTombstoneLimitTests
{
    [Fact]
    public void A_world_with_as_many_closed_attempts_as_are_kept_still_begins_new_ones()
    {
        var f = new TamingFixture().With(TamingFixture.Def(new WeakenStep(1)));
        var tombs = (HashSet<TameAttemptId>)typeof(TamingEngine).GetField("_tombstones", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(f.Engine)!;
        var order = (Queue<TameAttemptId>)typeof(TamingEngine).GetField("_tombOrder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(f.Engine)!;
        for (var i = 0; i < TamingEngine.MaxTombstones; i++)
        {
            var id = new TameAttemptId(Guid.NewGuid());
            tombs.Add(id);
            order.Enqueue(id);
        }
        f.Tick();  // the trim: as many as are kept
        Assert.Equal(TamingEngine.MaxTombstones, tombs.Count);
        var r = f.Begin();
        Assert.True(r.Ok, r.Reason);
    }
}
