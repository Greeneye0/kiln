// SPDX-License-Identifier: MIT
// The file bridge with its disk work on its own thread: requests still run once each on the caller's (tick) thread,
// results and state.json are written by the I/O thread, a slow disk never holds up Poll or WriteStateText.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class BridgeTests : AdminTest
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);  // a wait that only a hang runs out

    private Bridge NewBridge()
    {
        var b = new Bridge(Dir, Log);
        b.EnsureDirectories();
        b.Register("echo", req => new JsonObject { ["x"] = req["x"]?.DeepClone(), ["thread"] = Environment.CurrentManagedThreadId });
        return b;
    }

    private string Requests => Path.Combine(Dir, "requests");
    private string Results => Path.Combine(Dir, "results");

    private static JsonObject? ReadJson(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    [Fact]
    public void A_request_file_runs_once_on_the_polling_thread_and_gets_its_result_file()
    {
        using var b = NewBridge();
        File.WriteAllText(Path.Combine(Requests, "a1.json"), "{\"op\":\"echo\",\"x\":7}");
        File.WriteAllText(Path.Combine(Requests, "b2.json"), "{not json");
        File.WriteAllText(Path.Combine(Requests, "c3.json"), "{\"op\":\"nope\"}");
        var ran = 0;
        Assert.True(Eventually(() => (ran += b.Poll()) >= 3), $"polled {ran}");
        var a = Path.Combine(Results, "a1.json");
        Assert.True(Eventually(() => ReadJson(a) is not null));
        var r = ReadJson(a)!;
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(7, r["data"]!["x"]!.GetValue<int>());
        Assert.Equal(Environment.CurrentManagedThreadId, r["data"]!["thread"]!.GetValue<int>());
        Assert.True(Eventually(() => ReadJson(Path.Combine(Results, "b2.json")) is not null));
        Assert.StartsWith("bad request", ReadJson(Path.Combine(Results, "b2.json"))!["error"]!.GetValue<string>());
        Assert.True(Eventually(() => ReadJson(Path.Combine(Results, "c3.json")) is not null));
        Assert.Equal("unknown op nope", ReadJson(Path.Combine(Results, "c3.json"))!["error"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(Requests));
        Assert.Equal(0, b.Poll());  // each ran once
    }

    [Fact]
    public void Poll_and_state_never_wait_for_a_slow_disk()
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var gaveUp = false;
        using var b = NewBridge();
        var written = new List<string>();
        b.WriteFile = (path, text) =>
        {
            entered.Set();
            if (!gate.Wait(Hang))
            {
                gaveUp = true;  // the tick thread waited for this write: let everything go and say so
                gate.Set();
            }
            lock (written) written.Add(Path.GetFileName(path) + " " + text);
            Bridge.WriteAtomic(path, text);
        };
        b.WriteStateText("{\"n\":0}");
        Assert.True(entered.Wait(Hang), "the I/O thread never wrote the first state");  // and is stuck in that write
        for (var i = 1; i < 100; i++)
        {
            Assert.Equal(0, b.Poll());
            b.WriteStateText($"{{\"n\":{i}}}");
            if (i == 50) File.WriteAllText(Path.Combine(Requests, "r1.json"), "{\"op\":\"echo\",\"x\":1}");
        }
        Assert.False(Volatile.Read(ref gaveUp), "a Poll or WriteStateText waited for the stuck disk");
        lock (written) Assert.Empty(written);
        gate.Set();
        // the disk answers: the request runs, its result and the newest state are written; most states never were
        var ran = 0;
        Assert.True(Eventually(() => (ran += b.Poll()) == 1));
        // (the newest state once the pace after that slow write is over: Bridge.StatePace)
        Assert.True(Eventually(() => ReadJson(Path.Combine(Dir, "state.json"))?["n"]?.GetValue<int>() == 99));
        Assert.True(Eventually(() => ReadJson(Path.Combine(Results, "r1.json")) is not null));
        lock (written) Assert.True(written.Count(w => w.StartsWith("state.json", StringComparison.Ordinal)) <= 3, string.Join("\n", written));
        Assert.True(b.StatesSkipped > 90);
    }

    // ---- 0.2.0-dev.32.37: fewer state.json writes on a slow disk and on a hosted world nobody's tool reads ----

    [Fact]
    public void The_pace_after_a_state_write_grows_with_a_slow_disk()
    {
        Assert.Equal(0, Bridge.StatePace(0));
        Assert.Equal(0, Bridge.StatePace(Bridge.SlowStateMs - 1));
        Assert.Equal(4 * Bridge.SlowStateMs, Bridge.StatePace(Bridge.SlowStateMs));
        Assert.Equal(2000, Bridge.StatePace(500));
        Assert.Equal(3000, Bridge.StatePace(1360));  // the owner's "writing state.json took 1359 ms": at most 3 s, so Emberwatch (6 s) and
        Assert.Equal(3000, Bridge.StatePace(2265));  // the launcher (10 s) still take the bridge as served
    }

    [Fact]
    public void A_hosted_world_writes_state_json_every_8_s_unless_a_tool_uses_the_bridge()
    {
        const long now = 1_000_000;
        Assert.True(AdminMod.StateFileDue(hosted: false, now, lastFileState: now - 1000, lastRequest: long.MinValue / 2), "a dedicated server: every second");
        Assert.False(AdminMod.StateFileDue(hosted: true, now, lastFileState: now - 1000, lastRequest: long.MinValue / 2), "hosted, no tool: not after 1 s");
        Assert.False(AdminMod.StateFileDue(hosted: true, now, lastFileState: now - 7999, lastRequest: long.MinValue / 2));
        Assert.True(AdminMod.StateFileDue(hosted: true, now, lastFileState: now - 8000, lastRequest: long.MinValue / 2), "hosted, no tool: every 8 s");
        Assert.True(AdminMod.StateFileDue(hosted: true, now, lastFileState: now - 1000, lastRequest: now - 89_000), "a tool sent a request within 90 s (Emberwatch: once a minute): every second");
        Assert.False(AdminMod.StateFileDue(hosted: true, now, lastFileState: now - 1000, lastRequest: now - 91_000));
        Assert.True(AdminMod.StateFileDue(hosted: true, now, lastFileState: long.MinValue / 2, lastRequest: long.MinValue / 2), "the first state is written at once");
    }

    [Fact]
    public void A_slow_state_write_spaces_the_next_and_a_request_s_result_is_not_held()
    {
        using var b = NewBridge();
        var time = 1_000_000L;  // the bridge's clock: only the slow write and the test turn it
        b.Clock = () => Interlocked.Read(ref time);
        var states = new List<string>();
        var slow = true;
        b.WriteFile = (path, text) =>
        {
            if (Path.GetFileName(path) == "state.json")
            {
                if (Volatile.Read(ref slow)) Interlocked.Add(ref time, 300);
                lock (states) states.Add(text);
            }
            Bridge.WriteAtomic(path, text);
        };
        Assert.True(b.LastRequestAt < 0, "no request yet");
        b.WriteStateText("{\"n\":1}");
        Assert.True(Eventually(() => { lock (states) return states.Count == 1; }), "the first state");
        Volatile.Write(ref slow, false);
        b.WriteStateText("{\"n\":2}");
        b.WriteStateText("{\"n\":3}");
        // a request during the pace: its result goes at once, and the bridge knows a tool uses it
        var asked = Environment.TickCount64;
        Request(b, "p1");
        Assert.True(b.LastRequestAt >= asked);
        // 4 x 300 ms after the slow write ended, and 1 ms short of that: not yet. A result of a later round of the I/O
        // thread is written, so the round before it has looked at the state with the clock as it stands.
        Interlocked.Add(ref time, 4 * 300 - 1);
        Request(b, "p2");
        Request(b, "p3");
        lock (states) Assert.Single(states);
        Interlocked.Add(ref time, 1);
        Assert.True(Eventually(() => { lock (states) return states.Count == 2; }), "the paced state");
        lock (states) Assert.Equal("{\"n\":3}", states[1]);  // the newest; n 2 was replaced while it waited
    }

    /// <summary>One request through the bridge: run here, its result on disk.</summary>
    private void Request(Bridge b, string id)
    {
        File.WriteAllText(Path.Combine(Requests, id + ".json"), "{\"op\":\"echo\",\"x\":1}");
        var ran = 0;
        Assert.True(Eventually(() => (ran += b.Poll()) == 1), "the request was not read");
        Assert.True(Eventually(() => ReadJson(Path.Combine(Results, id + ".json")) is not null), "the result waited for the state's pace");
    }

    [Fact]
    public void Dispose_writes_the_last_state_and_waits_for_a_stuck_disk_only_briefly()
    {
        var b = NewBridge();
        b.WriteStateText("{\"n\":1}");
        b.Dispose();
        Assert.True(b.StopIo((int)Hang.TotalMilliseconds));  // a busy machine: Dispose's short wait may be over first
        Assert.Equal(1, ReadJson(Path.Combine(Dir, "state.json"))!["n"]!.GetValue<int>());

        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var gaveUp = false;
        var stuck = new Bridge(Path.Combine(Dir, "other"), Log);
        stuck.EnsureDirectories();
        stuck.WriteFile = (path, text) =>
        {
            entered.Set();
            if (!gate.Wait(Hang)) gaveUp = true;
        };
        stuck.WriteStateText("{\"n\":2}");
        Assert.True(entered.Wait(Hang), "the I/O thread never wrote the state");
        Assert.False(stuck.StopIo(300));
        Assert.False(Volatile.Read(ref gaveUp), "the stop waited until the disk answered");
        Assert.True(Backend.Logged("still waiting for the disk"));
        gate.Set();
        Assert.True(stuck.StopIo((int)Hang.TotalMilliseconds));
    }

    [Fact]
    public void A_request_read_but_never_run_gets_a_failed_result_at_the_stop()
    {
        var b = NewBridge();
        var request = Path.Combine(Requests, "u1.json");
        File.WriteAllText(request, "{\"op\":\"echo\",\"x\":1}");
        b.WriteStateText("{\"n\":0}");  // starts the I/O thread, which reads the request; the tick thread never polls again
        Assert.True(Eventually(() => !File.Exists(request)), "the I/O thread did not take the request");
        b.Dispose();
        Assert.True(b.StopIo((int)Hang.TotalMilliseconds), "the I/O thread did not end");
        var r = ReadJson(Path.Combine(Results, "u1.json"));
        Assert.NotNull(r);
        Assert.False(r!["ok"]!.GetValue<bool>());
        Assert.Equal("echo", r["op"]!.GetValue<string>());
        Assert.Contains("unloaded before it ran", r["error"]!.GetValue<string>(), StringComparison.Ordinal);
        // after the stop nothing reads the folder: a request for the next Kiln.Admin stays where it is
        var next = Path.Combine(Requests, "n2.json");
        File.WriteAllText(next, "{\"op\":\"echo\",\"x\":2}");
        Assert.True(File.Exists(next));
    }

    [Fact]
    public void A_stop_during_a_stuck_write_takes_no_request_after_it()
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var b = NewBridge();
        b.WriteFile = (path, text) =>
        {
            entered.Set();
            gate.Wait(Hang);
            Bridge.WriteAtomic(path, text);
        };
        b.WriteStateText("{\"n\":1}");
        Assert.True(entered.Wait(Hang), "the I/O thread never wrote the state");  // it is stuck in that write
        var late = Path.Combine(Requests, "late.json");
        File.WriteAllText(late, "{\"op\":\"echo\",\"x\":3}");
        Assert.False(b.StopIo(200));  // the unload goes on without it
        gate.Set();
        Assert.True(b.StopIo((int)Hang.TotalMilliseconds), "the I/O thread did not end after its write");
        Assert.True(File.Exists(late), "a request meant for the next Kiln.Admin was taken by the stopped one");
        Assert.False(File.Exists(Path.Combine(Results, "late.json")));
    }

    [Fact]
    public void A_slow_write_is_logged_once()
    {
        using var b = NewBridge();
        var time = 1_000_000L;  // the bridge's clock: each write takes 1.1 s of it
        var writes = 0;
        b.Clock = () => Interlocked.Read(ref time);
        b.WriteFile = (path, text) =>
        {
            Interlocked.Add(ref time, 1100);
            Interlocked.Increment(ref writes);
        };
        b.WriteStateText("{\"n\":1}");
        Assert.True(Eventually(() => Backend.Logged("writing state.json took")));
        b.WriteStateText("{\"n\":2}");
        Assert.True(b.StopIo((int)Hang.TotalMilliseconds));  // the second slow write: the stop writes it whatever the pace
        Assert.Equal(2, Volatile.Read(ref writes));
        lock (Backend.Lines) Assert.Single(Backend.Lines, l => l.Contains("took", StringComparison.Ordinal));
    }
}
