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
    public void Unload_during_a_rollback_check_keeps_the_next_start_as_it_was()
    {
        var kept = Path.Combine(Dir, "staged", "previous", "mods", "m");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "kept.json"), """{"format":1,"unit":"mod.m","version":"1","replacedBy":"2"}""");
        var request = Path.Combine(Dir, "staged", "rollback", "mod.m.json");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "rollback") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.Rollback(Dir, "mod.m", "test", stop.Token));
            Assert.False(File.Exists(request));
        }
        finally { Staging.TestStep = null; }
    }

    [Fact]
    public void Unload_during_cancel_keeps_the_change_until_the_rename()
    {
        var folder = Path.Combine(Dir, "staged", "mods", "m");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "staged.json"), "{}");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "cancel") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.Cancel(Dir, "mod.m", stop.Token));
            Assert.True(File.Exists(Path.Combine(folder, "staged.json")));
        }
        finally { Staging.TestStep = null; }
    }

    [Fact]
    public void Unload_after_preparing_a_removal_does_not_publish_it()
    {
        var folder = Path.Combine(Dir, "mods", "m");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "kiln.mod.json"), """{"id":"m","version":"1.0.0"}""");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "commit") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.StageRemove(Dir, "m", null, null, "test", stop.Token));
            Assert.False(Directory.Exists(Path.Combine(Dir, "staged", "mods", "m")));
        }
        finally { Staging.TestStep = null; }
    }

    [Fact]
    public void Unload_during_a_rollback_check_keeps_the_next_start_as_it_was()
    {
        var kept = Path.Combine(Dir, "staged", "previous", "mods", "m");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "kept.json"), """{"format":1,"unit":"mod.m","version":"1","replacedBy":"2"}""");
        var request = Path.Combine(Dir, "staged", "rollback", "mod.m.json");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "rollback") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.Rollback(Dir, "mod.m", "test", stop.Token));
            Assert.False(File.Exists(request));
        }
        finally { Staging.TestStep = null; }
    }

    [Fact]
    public void Unload_during_cancel_keeps_the_change_until_the_rename()
    {
        var folder = Path.Combine(Dir, "staged", "mods", "m");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "staged.json"), "{}");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "cancel") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.Cancel(Dir, "mod.m", stop.Token));
            Assert.True(File.Exists(Path.Combine(folder, "staged.json")));
        }
        finally { Staging.TestStep = null; }
    }

    [Fact]
    public void Unload_after_preparing_a_removal_does_not_publish_it()
    {
        var folder = Path.Combine(Dir, "mods", "m");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "kiln.mod.json"), """{"id":"m","version":"1.0.0"}""");
        using var stop = new CancellationTokenSource();
        Staging.TestStep = step => { if (step == "commit") stop.Cancel(); };
        try
        {
            Assert.Throws<OperationCanceledException>(() => Staging.StageRemove(Dir, "m", null, null, "test", stop.Token));
            Assert.False(Directory.Exists(Path.Combine(Dir, "staged", "mods", "m")));
        }
        finally { Staging.TestStep = null; }
    }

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
