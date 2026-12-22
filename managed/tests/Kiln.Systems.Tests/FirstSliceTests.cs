// SPDX-License-Identifier: MIT
// The first slice of a wrap's stage compiles nothing (kiln#369): it runs inside the game's program, on every worker at
// once, and what is compiled there holds all of them up. Each handler shape in a process of its own, as another test of
// this process may have run Kiln's part already; what the runtime compiles is taken from its own JIT events. A wrap made
// while a world runs leaves its slices to the game until another thread has compiled it.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.SystemsTests;

[Collection("kiln.world fake")]
public sealed class FirstSliceTests
{
    private const string Child = "KILN_TEST_FIRST_SLICE";
    private static int s_hits;
    private int _seen;

    // How a mod gives a stage its code. Each handler counts its calls, so a stage that did not run is no pass.
    private static readonly Dictionary<string, Action<FirstSliceTests>> Registrations = new()
    {
        ["lambda"] = _ => Plain().Before((ref Slice s) => s_hits++),
        ["closure"] = _ => { var add = Environment.ProcessId > 0 ? 1 : 2; Plain().After((ref Slice s) => s_hits += add); },
        ["static method"] = _ => Plain().Before(StaticSlice),
        ["instance method"] = t => Plain().Before(t.InstanceSlice),
        ["generic over a value type"] = _ => Plain().Before(GenericSlice<Guid>),
        ["generic over a class"] = _ => Plain().Before(GenericSlice<string>),
        ["Replace"] = _ => Assert.True(Plain().Replace((ref Slice s) => { s_hits++; s.RunOriginal(); }).Ok),
        ["When"] = _ => Plain().When(i => i.Count > 0).Before(StaticSlice),
        ["WhenArchetype"] = _ => Plain().WhenArchetype(["Fuel"]).Before(StaticSlice),
        ["per entity"] = _ => Plain().BeforeEach((EntityId e) => s_hits++),
        ["per entity, instance method"] = t => Plain().AfterEach(t.InstanceEntity),
        ["entity view"] = _ => Plain().BeforeEach((ref EntityView e) => s_hits++),
        ["typed view"] = _ => Typed().BeforeEach((ref FuelView v) => s_hits++),
        ["typed view, static method"] = _ => Typed().AfterEach(StaticTyped),
        ["AroundEach"] = _ => Typed().AroundEach((in FuelView v) => 7L, (ref FuelView v, in long before) => s_hits += before == 7 ? 1 : 0),
        ["multicast"] = _ => Plain().Before(new SliceHandler(StaticSlice) + OtherSlice),
        // what a handler reads through its view is Kiln's code too: the generic accessors in the component's own instantiation
        ["entity view, reads"] = _ => Plain().BeforeEach((ref EntityView e) => s_hits += e.Has("CurrentTransform") && e.Read<long>("CurrentTransform") < 0 ? 2 : 1),
        ["typed view, reads"] = _ => Typed().BeforeEach((ref FuelView v) => s_hits += v.Fuel[0] < 0 || (v.HasCurrentTransform && v.CurrentTransform < 0) ? 2 : 1),
        ["AroundEach, reads"] = _ => Typed().AroundEach((in FuelView v) => v.Fuel[0], (ref FuelView v, in int before) => s_hits += v.Fuel[0] == before ? 1 : 2),
    };

    // Made while no world runs (a mod's load), or in play.
    public static TheoryData<string, bool> Cases
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var shape in Registrations.Keys) cases.Add(shape, false);
            foreach (var shape in new[] { "lambda", "Replace", "entity view", "AroundEach", "typed view, reads" }) cases.Add(shape, true);
            return cases;
        }
    }

    private static ProgramWrap Plain() => Systems.Wrap("fuel_setup").Wrap!;
    private static ProgramWrap<FuelView> Typed() => Systems.Wrap<FuelView>().Wrap!;
    private static void StaticSlice(ref Slice s) => s_hits++;
    private static void OtherSlice(ref Slice s) => s_hits += 2;
    private void InstanceSlice(ref Slice s) => s_hits += ++_seen > 0 ? 1 : 0;
    private void InstanceEntity(EntityId e) => s_hits += ++_seen > 0 ? 1 : 0;
    private static void GenericSlice<T>(ref Slice s) => s_hits += typeof(T).IsValueType ? 1 : 2;
    private static void StaticTyped(ref FuelView v) => s_hits++;

    [Theory, MemberData(nameof(Cases))]
    public void The_first_slice_of_a_stage_compiles_nothing(string shape, bool inPlay)
    {
        var name = $"{shape}, {(inPlay ? "in play" : "at load")}";
        var child = Environment.GetEnvironmentVariable(Child);
        if (child is null) RunAlone(name);
        else if (child == name) FirstSliceOf(shape, inPlay);
    }

    private void FirstSliceOf(string shape, bool inPlay)
    {
        using var jit = new JitLog();
        using var w = new FakeWorld { Session = inPlay ? 1ul : 0 };
        var held = new List<Action>();
        FirstSlice.Elsewhere = held.Add;
        w.LayoutHas.Add(NameHash("keen::ecs::Fuel"));
        w.LayoutHas.Contains(NameHash("keen::ecs::Fuel"));  // the fake's own collections, a hit as in the slice: not the slice's
        w.ArchetypeResults.TryDequeue(out _);
        w.Marks.Add((0, 0, 0));
        w.Marks.Clear();
        Registrations[shape](this);
        Assert.Equal(inPlay ? w.Wraps.Count : 0, held.Count);
        w.Session = 1;
        ProgramWrap.Poll();
        var stages = Systems.Live.Keys.ToList();
        if (inPlay)
        {
            jit.Mark();
            RunSlice(w, shape);
            NothingIn(jit.SinceMark());
            Assert.True(s_hits == 0, "a stage that is not ready leaves the slice to the game");
            Assert.True(shape != "Replace" || w.OriginalRuns == 1, "a Replace that is not ready runs the original");
            Assert.All(stages, s => Assert.Equal(WrapState.Pending, s.State));
            foreach (var work in held) work();
        }
        Assert.All(stages, s => Assert.Equal(WrapState.Active, s.State));
        jit.Mark();
        RunSlice(w, shape);
        NothingIn(jit.SinceMark());
        Assert.True(s_hits > 0, "the stage ran");

        static void NothingIn(List<string> compiled) =>
            Assert.True(compiled.Count == 0, $"{compiled.Count} compiled inside the first slice:\n  {string.Join("\n  ", compiled)}");
    }

    private static void RunSlice(FakeWorld w, string shape)
    {
        w.InRunOriginal = false;
        if (shape == "Replace") w.Call(w.Wraps[0]);
        else w.Dispatch();
    }

    [Fact]
    public void A_stage_made_in_play_is_made_ready_on_another_thread()
    {
        using var w = new FakeWorld();
        FirstSlice.Elsewhere = FirstSlice.InPool;
        var ran = 0;
        var wrap = Systems.Wrap("fuel_setup").Wrap!.Before((ref Slice s) => ran++);
        Assert.True(SpinWait.SpinUntil(() => { ProgramWrap.Poll(); return wrap.State == WrapState.Active; }, 10_000), "it becomes Active");
        w.Call(w.Wraps[0]);
        Assert.Equal(1, ran);
    }

    [Fact]
    public void An_emitted_handler_runs_and_logs_nothing()
    {
        using var w = new FakeWorld();
        var code = new System.Reflection.Emit.DynamicMethod("emitted", null, [typeof(Slice).MakeByRefType()], typeof(FirstSliceTests).Module, skipVisibility: true);
        var il = code.GetILGenerator();
        var hits = typeof(FirstSliceTests).GetField(nameof(s_hits), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, hits);
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        il.Emit(System.Reflection.Emit.OpCodes.Add);
        il.Emit(System.Reflection.Emit.OpCodes.Stsfld, hits);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var before = s_hits;
        Systems.Wrap("fuel_setup").Wrap!.Before(code.CreateDelegate<SliceHandler>());
        w.Call(w.Wraps[0]);
        Assert.Equal(before + 1, s_hits);
        Assert.Empty(FakeWorld.Logs);
    }

    [Fact]
    public void A_handler_the_runtime_will_not_compile_is_said_once_and_its_stage_still_starts()
    {
        using var w = new FakeWorld();
        var code = new System.Reflection.Emit.DynamicMethod("broken", null, [typeof(Slice).MakeByRefType()], typeof(FirstSliceTests).Module);
        var il = code.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Pop);  // nothing to pop: the JIT refuses it
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var disabled = new List<WrapDisabledEvent>();
        var wrap = Systems.Wrap("fuel_setup").Wrap!;
        wrap.Disabled += disabled.Add;
        wrap.Before(code.CreateDelegate<SliceHandler>());
        Assert.Single(FakeWorld.Logs, l => l.Contains("fuel_setup: the stage is compiled in its first slices (InvalidProgramException", StringComparison.Ordinal));
        ProgramWrap.Poll();
        Assert.Equal(WrapState.Active, wrap.State);  // not Pending for good
        w.Call(w.Wraps[0]);
        ProgramWrap.Poll();
        Assert.Contains(disabled, e => e.Reason.Contains("InvalidProgramException", StringComparison.Ordinal));
        Assert.Single(FakeWorld.Logs, l => l.Contains("compiled in its first slices", StringComparison.Ordinal));
    }

    private static uint NameHash(string name)
    {
        var h = 0x811C9DC5u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(name)) h = (h ^ b) * 0x01000193u;
        return h;
    }

    private static void RunAlone(string shape)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "exec", typeof(FirstSliceTests).Assembly.Location, "-method",
            $"{typeof(FirstSliceTests).FullName}.{nameof(The_first_slice_of_a_stage_compiles_nothing)}", "-noLogo" })
            start.ArgumentList.Add(a);
        start.Environment[Child] = shape;
        using var p = Process.Start(start)!;
        var err = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var text = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(60_000), "the child process ends");
        Assert.True(p.ExitCode == 0 && text.Contains($"Total: {Cases.Count},", StringComparison.Ordinal), $"{shape}: exit {p.ExitCode}\n{text}\n{err.Result}");
    }

    /// <summary>The names of the methods the runtime compiles on this thread, from its JIT events. They arrive on another
    /// thread, in order: a method of our own compiled last says that all before it are here.</summary>
    private sealed class JitLog : EventListener
    {
        private readonly ConcurrentQueue<string> _names = new();
        private readonly long _thread = CurrentThread();
        private int _marks;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x10);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("MethodLoadVerbose", StringComparison.Ordinal) != true || e.OSThreadId != _thread) return;
            _names?.Enqueue($"{e.Payload![6]}.{e.Payload[7]}");
        }

        // A method of our own for each mark, as each is compiled only once; the first wait has compiled the waiting itself.
        internal void Mark()
        {
            if (_marks == 0) Wait(Before);
            Wait(_marks++ == 0 ? First : Third);
        }

        // A Debug build of Kiln.Systems calls kiln.world through a stub the runtime makes at a signature's first call; an
        // optimized one, as the game's, has those calls inline (and so no stub to make).
        private static readonly bool Unoptimized =
            typeof(ProgramWrap).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false) is [DebuggableAttribute { IsJITOptimizerDisabled: true }];

        // Without the fake world's own entry points (the game's are native) and what measures here.
        internal List<string> SinceMark()
        {
            var (from, to) = _marks == 1 ? (nameof(First), (Action)Second) : (nameof(Third), Last);
            Wait(to);
            return _names.SkipWhile(n => n != Marker(from)).Skip(1)
                .TakeWhile(n => n != Marker(to.Method.Name))
                .Where(n => !n.StartsWith("Kiln.SystemsTests.FakeWorld", StringComparison.Ordinal) && !n.EndsWith("." + nameof(RunSlice), StringComparison.Ordinal) &&
                    !n.StartsWith($"{typeof(FirstSliceTests).FullName}+{nameof(JitLog)}", StringComparison.Ordinal) &&
                    !(Unoptimized && n == "dynamicClass.IL_STUB_PInvoke"))
                .ToList();
        }

        private void Wait(Action marker)
        {
            marker();
            var end = Marker(marker.Method.Name);
            Assert.True(SpinWait.SpinUntil(() => _names.Any(n => n == end), 10_000), "the runtime's JIT events come");
        }

        // a marker by its whole name: Enumerable.First is a ".First" too
        private static string Marker(string name) => $"{typeof(JitLog).FullName}.{name}";

        [MethodImpl(MethodImplOptions.NoInlining)] private static void Before() { }
        [MethodImpl(MethodImplOptions.NoInlining)] private static void First() { }
        [MethodImpl(MethodImplOptions.NoInlining)] private static void Second() { }
        [MethodImpl(MethodImplOptions.NoInlining)] private static void Third() { }
        [MethodImpl(MethodImplOptions.NoInlining)] private static void Last() { }

        [System.Runtime.InteropServices.DllImport("kernel32")] private static extern uint GetCurrentThreadId();
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "gettid")] private static extern int GetTid();
        [System.Runtime.InteropServices.DllImport("libc")] private static extern int pthread_threadid_np(nint thread, out ulong id);  // macOS has no gettid
        private static long CurrentThread()
        {
            if (OperatingSystem.IsWindows()) return GetCurrentThreadId();
            if (!OperatingSystem.IsMacOS()) return GetTid();
            Assert.Equal(0, pthread_threadid_np(0, out var id));
            return (long)id;
        }
    }
}
