// SPDX-License-Identifier: MIT
// The update ops work on kiln/staged off the tick thread: a cancel deletes a staged update's whole folder (a Kiln update is
// thousands of files) and a rollback opens packages and hashes the receipt. On the tick thread the server would stall.
using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class UpdateOpsThreadTests : AdminTest
{
    private readonly Action<string>? _warn = Staging.Warn;

    public override void Dispose()
    {
        Staging.Warn = _warn;
        base.Dispose();
    }

    [Theory]
    [InlineData("update_cancel")]
    [InlineData("update_rollback")]
    public void The_staging_operation_runs_on_another_thread(string op)
    {
        using var bridge = new Bridge(Dir, Log);
        typeof(Ops).GetMethod("RegisterUpdates", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [bridge, Log]);
        var gate = typeof(Staging).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        using var cancel = new CancellationTokenSource();
        var previous = (Ops.UpdatesCancel, SynchronizationContext.Current);
        try
        {
            Ops.UpdatesCancel = cancel;
            SynchronizationContext.SetSynchronizationContext(null);
            // Turn.Now re-enters this monitor on the calling thread. Only another thread gets the busy answer.
            // An invalid unit also prevents any change on the synchronous path.
            lock (gate)
            {
                JsonObject? answer = null;
                bridge.Execute(new JsonObject { ["op"] = op, ["unit"] = "invalid" }, r => answer = r);
                Assert.True(Eventually(() => { bridge.FinishPending(); return answer != null; }));
                Assert.Contains("being staged right now", answer!["error"]!.GetValue<string>());
            }
        }
        finally
        {
            Ops.UpdatesCancel = previous.UpdatesCancel;
            SynchronizationContext.SetSynchronizationContext(previous.Current);
        }
    }

    [Fact]
    public void Every_update_op_that_touches_the_disk_is_async()
    {
        using var bridge = new Bridge(Dir, Log);
        typeof(Ops).GetMethod("RegisterUpdates", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [bridge, Log]);
        var async = (IDictionary)typeof(Bridge).GetField("_async", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bridge)!;
        foreach (var op in new[] { "update_list", "update_stage", "update_remove", "update_cancel", "update_rollback" })
            Assert.True(async.Contains(op), $"{op} runs on the tick thread");
    }
}
