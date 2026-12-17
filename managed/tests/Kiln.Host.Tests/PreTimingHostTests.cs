// SPDX-License-Identifier: MIT
using Kiln.Host;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>0.2.0-dev.32.17 (freeze-fixes): each mod's Pre is timed like Kiln's service tick handlers. Over 250 ms Kiln's
/// log says "mod &lt;id&gt; took N ms in Pre" once per session; the step's slowest call is what tick-stats' worst step
/// gets. A fake clock in Stopwatch ticks: the mod's Pre "takes" what it adds to it.</summary>
public sealed class PreTimingHostTests : ModsFixture
{
    private long _now = 1_000_000;

    public PreTimingHostTests()
    {
        PreTiming.ResetForTests();
        PreTiming.Clock = () => _now;
    }

    public override void Dispose()
    {
        NotedSlow.Clear();
        PreTiming.ResetForTests();
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* NoTimingTable(KilnStr name, uint version) => null;

    [Fact]
    public unsafe void The_first_slow_step_resolves_its_native_table_without_allocating()
    {
        var api = new KilnApi { Service = &NoTimingTable };
        _ = api.Service(default, 1); // warm the reverse P/Invoke thunk, outside the measurement
        var runtime = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        typeof(HostRuntime).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(runtime, Pointer.Box(&api, typeof(KilnApi*)));
        var note = typeof(HostRuntime).GetMethod("NoteSlowest", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action>(runtime);
        var label = new PreTiming.Label("kiln first note");
        _ = label.Utf8;
        PreTiming.Account(label, PreTiming.TicksOf(60));
        var before = GC.GetAllocatedBytesForCurrentThread();
        note();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void A_mods_timing_label_is_ready_before_its_first_Pre()
    {
        InstallHello();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello")!;
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = mod.PreLabel.Utf8;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void A_slow_mod_Pre_is_named_once_per_session_in_kilns_log()
    {
        InstallHello();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello")!;
        mod.ModContext.Tick.Pre += (in TickInfo t) => { if (t.Step >= 2) _now += PreTiming.TicksOf(320); };
        PreTiming.BeginStep();
        mods.Pre(Tick(1), []);
        Assert.Null(PreTiming.Worst(out _));
        Assert.False(host.Has("took"));
        for (ulong s = 2; s <= 4; s++)
        {
            PreTiming.BeginStep();
            mods.Pre(Tick(s), []);
        }
        Assert.Equal("mod hello", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(320, ms, 3);
        Assert.Single(host.Lines, l => l == "Warn: mod hello took 320 ms in Pre");
        PreTiming.NewSession();
        mods.Pre(Tick(5), []);
        Assert.Equal(2, host.Lines.Count(l => l == "Warn: mod hello took 320 ms in Pre"));
        // the mod's own stats see the same time
        var line = Assert.Single(mods.TakeStats(1), l => l.StartsWith("hello: ", StringComparison.Ordinal));
        Assert.Contains("(pre 320.000", line);
    }

    [Fact]
    public void A_mods_Post_timing_label_is_ready_before_its_first_Post()
    {
        InstallHello();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello")!;
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = mod.PostLabel.Utf8;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FakeTickStatsHostApi
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<byte*, nuint, float, void> NoteSlow;
    }

    private static readonly List<(string Name, float Ms)> NotedSlow = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void RecordNoteSlow(byte* name, nuint len, float ms) =>
        NotedSlow.Add((System.Text.Encoding.UTF8.GetString(name, (int)len), ms));

    [Fact]
    public unsafe void A_slow_mod_Post_is_attributed_in_warnings_worst_held_step_and_tickstats()
    {
        NotedSlow.Clear();
        InstallHello();
        var host = new FakeHost();
        var statsApi = new FakeTickStatsHostApi
        {
            Size = (uint)sizeof(FakeTickStatsHostApi),
            Version = 1,
            NoteSlow = &RecordNoteSlow,
        };
        host.Services["kiln.internal.tickstats.host"] = (nint)(&statsApi);
        using var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello")!;
        string? holdingDuringPost = null;
        mod.ModContext.Tick.Post += (in TickInfo t) =>
        {
            if (t.Step < 2) return;
            _now += PreTiming.TicksOf(120);
            if (t.Step == 2) holdingDuringPost = PreTiming.Holding();
            _now += PreTiming.TicksOf(200);
        };

        // Fast step: no worst, no warning, no tick-stats note.
        PreTiming.BeginStep();
        PreTiming.BeginWork();
        mods.Pre(Tick(1), []);
        PreTiming.EndWork();
        PreTiming.BeginWork();
        mods.Post(Tick(1));
        PreTiming.EndWork();
        Assert.Null(PreTiming.Worst(out _));
        Assert.False(host.Has("took"));
        Assert.Empty(NotedSlow);

        // Slow Post steps: named while holding, warned once per session, recorded as worst & hostSlow.
        for (ulong s = 2; s <= 4; s++)
        {
            PreTiming.BeginStep();
            PreTiming.BeginWork();
            mods.Pre(Tick(s), []);
            PreTiming.EndWork();
            PreTiming.BeginWork();
            mods.Post(Tick(s));
            PreTiming.EndWork();
        }
        Assert.NotNull(holdingDuringPost);
        Assert.Contains("\"mod hello (Post)\" has run for 120 ms", holdingDuringPost);
        Assert.Equal("mod hello (Post)", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(320, ms, 3);
        Assert.Equal("\"mod hello (Post)\" took 320 ms", PreTiming.LastWorst());
        Assert.Single(host.Lines, l => l == "Warn: mod hello took 320 ms in Post");
        Assert.Equal(3, NotedSlow.Count);
        Assert.All(NotedSlow, n =>
        {
            Assert.Equal("mod hello (Post)", n.Name);
            Assert.Equal(320f, n.Ms, 1);
        });

        // New session lets the Post warning fire once more.
        PreTiming.NewSession();
        PreTiming.BeginStep();
        mods.Post(Tick(5));
        Assert.Equal(2, host.Lines.Count(l => l == "Warn: mod hello took 320 ms in Post"));

        // Per-mod stats see the same Post time.
        var line = Assert.Single(mods.TakeStats(1), l => l.StartsWith("hello: ", StringComparison.Ordinal));
        Assert.Contains("/ post 320.000)", line);
    }

    [Fact]
    public unsafe void Pre_and_Post_worst_compete_without_clobbering_and_warn_independently_per_session()
    {
        NotedSlow.Clear();
        InstallHello();
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var mod = mods.Find("hello")!;
        double preMs = 0, postMs = 0;
        mod.ModContext.Tick.Pre += (in TickInfo _) => _now += PreTiming.TicksOf(preMs);
        mod.ModContext.Tick.Post += (in TickInfo _) => _now += PreTiming.TicksOf(postMs);

        // Step 1: 400 ms Pre + 260 ms Post -> Worst keeps 400 ms Pre; both Pre and Post warn once.
        preMs = 400; postMs = 260;
        PreTiming.BeginStep();
        mods.Pre(Tick(1), []);
        mods.Post(Tick(1));
        Assert.Equal("mod hello", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(400, ms, 3);
        Assert.Equal("\"mod hello\" took 400 ms", PreTiming.LastWorst());
        Assert.Single(host.Lines, l => l == "Warn: mod hello took 400 ms in Pre");
        Assert.Single(host.Lines, l => l == "Warn: mod hello took 260 ms in Post");

        // Step 2: 100 ms Pre + 350 ms Post -> Worst reports 350 ms Post; no duplicate warnings in same session.
        preMs = 100; postMs = 350;
        PreTiming.BeginStep();
        mods.Pre(Tick(2), []);
        mods.Post(Tick(2));
        Assert.Equal("mod hello (Post)", PreTiming.Worst(out ms)?.Name);
        Assert.Equal(350, ms, 3);
        Assert.Equal("\"mod hello (Post)\" took 350 ms", PreTiming.LastWorst());
        Assert.Single(host.Lines, l => l.Contains(" in Pre", StringComparison.Ordinal));
        Assert.Single(host.Lines, l => l.Contains(" in Post", StringComparison.Ordinal));

        // NewSession resets both Pre and Post warn-once independently.
        PreTiming.NewSession();
        preMs = 300; postMs = 310;
        PreTiming.BeginStep();
        mods.Pre(Tick(3), []);
        mods.Post(Tick(3));
        Assert.Equal(2, host.Lines.Count(l => l.Contains(" in Pre", StringComparison.Ordinal)));
        Assert.Equal(2, host.Lines.Count(l => l.Contains(" in Post", StringComparison.Ordinal)));
    }

    [Fact]
    public unsafe void Multiple_slow_Post_handlers_report_only_the_slowest_and_throwing_Post_leaves_Holding_clean()
    {
        NotedSlow.Clear();
        InstallHello();
        Install("SampleLib", "sample-lib");
        var host = new FakeHost();
        var statsApi = new FakeTickStatsHostApi
        {
            Size = (uint)sizeof(FakeTickStatsHostApi),
            Version = 1,
            NoteSlow = &RecordNoteSlow,
        };
        host.Services["kiln.internal.tickstats.host"] = (nint)(&statsApi);
        using var mods = NewManager(host);
        mods.LoadAll();
        var hello = mods.Find("hello")!;
        var lib = mods.Find("sample-lib")!;

        hello.ModContext.Tick.Post += (in TickInfo t) =>
        {
            _now += PreTiming.TicksOf(t.Step == 1 ? 100 : 300);
            if (t.Step == 2) throw new InvalidOperationException("post boom");
        };
        lib.ModContext.Tick.Post += (in TickInfo t) =>
        {
            if (t.Step == 1) _now += PreTiming.TicksOf(280);
        };

        // Step 1: two slow Post handlers (100 ms and 280 ms) -> NoteSlow receives only the slowest once.
        PreTiming.BeginStep();
        PreTiming.BeginWork();
        mods.Post(Tick(1));
        PreTiming.EndWork();
        var noted = Assert.Single(NotedSlow);
        Assert.Equal("mod sample-lib (Post)", noted.Name);
        Assert.Equal(280f, noted.Ms, 1);

        // Step 2: throwing slow Post leaves Holding() clean (Leave ran in finally) and still attributes the time.
        NotedSlow.Clear();
        PreTiming.BeginStep();
        PreTiming.BeginWork();
        mods.Post(Tick(2));
        var holdingAfterPost = PreTiming.Holding();
        PreTiming.EndWork();
        Assert.NotNull(holdingAfterPost);
        Assert.DoesNotContain("mod hello (Post)", holdingAfterPost);
        Assert.Null(PreTiming.Holding());
        Assert.Equal("mod hello (Post)", PreTiming.Worst(out var ms)?.Name);
        Assert.Equal(300, ms, 3);
        Assert.Single(host.Lines, l => l == "Warn: mod hello took 300 ms in Post");
        var noted2 = Assert.Single(NotedSlow);
        Assert.Equal("mod hello (Post)", noted2.Name);
        Assert.Equal(300f, noted2.Ms, 1);
    }

    [Fact]
    public unsafe void First_slow_Post_table_lookup_through_HostRuntime_allocates_nothing()
    {
        var api = new KilnApi { Service = &NoTimingTable };
        _ = api.Service(default, 1);
        var runtime = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        typeof(HostRuntime).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(runtime, Pointer.Box(&api, typeof(KilnApi*)));
        _ = runtime.ServiceUtf8("kiln.internal.tickstats.host"u8, 1);
        var before = GC.GetAllocatedBytesForCurrentThread();
        _ = runtime.ServiceUtf8("kiln.internal.tickstats.host"u8, 1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(0, runtime.ServiceUtf8(ReadOnlySpan<byte>.Empty, 1));
        var emptyApi = new KilnApi();
        typeof(HostRuntime).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(runtime, Pointer.Box(&emptyApi, typeof(KilnApi*)));
        Assert.Equal(0, runtime.ServiceUtf8("kiln.internal.tickstats.host"u8, 1));
        var uninit = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        Assert.Equal(0, uninit.ServiceUtf8("kiln.internal.tickstats.host"u8, 1));
    }
}
