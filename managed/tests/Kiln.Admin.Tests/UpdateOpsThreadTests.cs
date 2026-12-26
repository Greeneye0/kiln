// SPDX-License-Identifier: MIT
// The update ops work on kiln/staged off the tick thread: a cancel deletes a staged update's whole folder (a Kiln update is
// thousands of files) and a rollback opens packages and hashes the receipt. On the tick thread the server would stall.
using System.Collections;
using System.Reflection;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class UpdateOpsThreadTests : AdminTest
{
    [Fact]
    public void Every_update_op_that_touches_the_disk_is_async()
    {
        var bridge = new Bridge(Dir, Log);
        typeof(Ops).GetMethod("RegisterUpdates", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [bridge, Log]);
        var async = (IDictionary)typeof(Bridge).GetField("_async", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bridge)!;
        foreach (var op in new[] { "update_list", "update_stage", "update_remove", "update_cancel", "update_rollback" })
            Assert.True(async.Contains(op), $"{op} runs on the tick thread");
    }
}
