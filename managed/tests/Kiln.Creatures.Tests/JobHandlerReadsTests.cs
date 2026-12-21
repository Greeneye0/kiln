// SPDX-License-Identifier: MIT
// The read-back of Arsenals.JobHandler (Kiln 1.0, contract section 5, lane do-get L10): Arsenals.FindJobHandler(id) and
// Arsenals.JobHandlers say whose a handler id is, never its function or user, over a fake kiln.creatures table whose
// rules_job_handler, rules_job_handler_get and rules_job_handlers answer as the native ones do (native/services/creatures/
// tests/rules_queue_test.cpp runs the real ones). Another mod reads it too; the owner reads Mine; a native plugin's handler
// is listed as no mod's; it goes at its mod's unload, also before the core's revoke reached native; a late call reads nothing
// on any thread; the reads are any thread's; an older kiln.creatures reads nothing.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]  // puts a table of its own in CreaturesNative, as UnreadableValueTests does
public sealed unsafe class JobHandlerReadsTests : IDisposable
{
    private sealed class TestThreadTicks(int thread) : IKilnBackend
    {
        public bool On = true;
        public string Version => "test";
        public bool IsTickThread => On && Environment.CurrentManagedThreadId == thread;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    // the fake native registry: handler id -> owner, as g_handlers keeps it (rules.cpp)
    private static readonly SortedDictionary<uint, ulong> Held = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeJobHandler(ulong owner, uint id, void* function, void* user)
    {
        lock (Held)
        {
            if (id == 0 || owner == 0) return CreaturesNative.InvalidArgument;
            if (Held.TryGetValue(id, out var o) && o != owner) return function != null ? CreaturesNative.InvalidArgument : CreaturesNative.Ok;
            if (function != null) Held[id] = owner;
            else Held.Remove(id);
            return CreaturesNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint id, JobHandlersNative.Info* o)
    {
        if (id == 0 || o == null || o->Size < (uint)sizeof(JobHandlersNative.Info)) return CreaturesNative.InvalidArgument;
        lock (Held)
        {
            if (!Held.TryGetValue(id, out var owner)) return CreaturesNative.NotFound;
            o->Id = id;
            o->Owner = owner;
            return CreaturesNative.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeList(JobHandlersNative.Info* o, uint capacity, uint* count)
    {
        if (count == null || capacity > 0 && (o == null || o[0].Size < (uint)sizeof(JobHandlersNative.Info))) return CreaturesNative.InvalidArgument;
        lock (Held)
        {
            *count = (uint)Held.Count;
            var stride = capacity > 0 ? o[0].Size : 0;
            var i = 0u;
            foreach (var (id, owner) in Held)
            {
                if (i >= capacity) break;
                var row = (JobHandlersNative.Info*)((byte*)o + i++ * stride);
                row->Size = stride;
                row->Id = id;
                row->Owner = owner;
            }
            return CreaturesNative.Ok;
        }
    }

    // off the tick, kiln.creatures' release_owner only asks for the release: the handlers stay until the core's revoke
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeReleaseOwner(ulong owner) => 0;

    // the core's revoke (owner_retiring: rules_close_owner)
    private static void Revoke(ulong owner)
    {
        lock (Held)
            foreach (var id in Held.Where(kv => kv.Value == owner).Select(kv => kv.Key).ToList())
                Held.Remove(id);
    }

    private static ulong _owner = 0x10a00;
    private readonly IKilnBackend _was = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly TestThreadTicks _ticks = new(Environment.CurrentManagedThreadId);
    private readonly ModContext _ada = TestMod("l10-ada", "Ada's Arsenal");
    private readonly ModContext _bo = TestMod("l10-bo", "");
    private readonly JobHandlersNative.Table* _table;
    private readonly List<(FieldInfo Field, object? Was)> _restore = [];
    private static readonly nint Function = 0x1234;  // never called: the fake keeps only whose it is

    public JobHandlerReadsTests()
    {
        Backend.Current = _ticks;
        _table = (JobHandlersNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(JobHandlersNative.Table));
        var t = (CreaturesNative.Table*)_table;
        ((uint*)t)[0] = (uint)sizeof(JobHandlersNative.Table);
        ((uint*)t)[1] = 1;
        t->RulesJobHandler = &FakeJobHandler;
        t->ReleaseOwner = &FakeReleaseOwner;
        _table->Get = &FakeGet;
        _table->List = &FakeList;
        lock (Held) Held.Clear();
        Swap(typeof(CreaturesNative), "_t", Pointer.Box(_table, typeof(CreaturesNative.Table*)));
    }

    public void Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        for (var i = _restore.Count - 1; i >= 0; i--) _restore[i].Field.SetValue(null, _restore[i].Was);
        NativeMemory.Free(_table);
        ModContext.CurrentMod = _outer;
        Backend.Current = _was;
    }

    private void Swap(Type type, string field, object? value)
    {
        var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
        _restore.Add((f, f.GetValue(null)));
        f.SetValue(null, value);
    }

    // a loaded mod has a native owner
    private static ModContext TestMod(string id, string name) =>
        new(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = Interlocked.Increment(ref _owner) };

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var flow = mod is null ? default : ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            if (mod is not null) ModAttribution.Restore(flow);
        }
    }

    private static void As(ModContext? mod, Action call) => As(mod, () => { call(); return 0; });

    [Fact]
    public void AHandlerReadsBackByIdWithWhoseItIsAndNeverItsFunction()
    {
        As(_ada, () => Arsenals.JobHandler(17, Function, 99));
        As(_bo, () => Arsenals.JobHandler(4, Function));
        lock (Held) Held[9] = 0xfeed;  // a native plugin's, through rules_job_handler itself

        var own = As(_ada, () => Arsenals.FindJobHandler(17))!;
        Assert.Equal((17u, "l10-ada", true, "Ada's Arsenal: job handler 17"), (own.Id, own.Mod, own.Mine, own.DisplayName));
        var seenByBo = As(_bo, () => Arsenals.FindJobHandler(17))!;              // another mod: whose, not its function
        Assert.Equal(("l10-ada", false), (seenByBo.Mod, seenByBo.Mine));
        Assert.False(As(null, () => Arsenals.FindJobHandler(17))!.Mine);         // Kiln's own call
        Assert.Equal(("l10-bo", "l10-bo: job handler 4"), (As(_bo, () => Arsenals.FindJobHandler(4))!.Mod, As(_ada, () => Arsenals.FindJobHandler(4))!.DisplayName));
        var plugin = As(_ada, () => Arsenals.FindJobHandler(9))!;
        Assert.Equal(((string?)null, false, "Native plugin: job handler 9"), (plugin.Mod, plugin.Mine, plugin.DisplayName));
        Assert.Null(As(_ada, () => Arsenals.FindJobHandler(18)));
        Assert.Null(As(_ada, () => Arsenals.FindJobHandler(0)));                  // 0 is no id

        var all = As(_bo, () => Arsenals.JobHandlers);                            // by id, every one's
        Assert.Equal(new uint[] { 4, 9, 17 }, all.Select(h => h.Id));
        Assert.Equal(new[] { true, false, false }, all.Select(h => h.Mine));
        Assert.Equal(new string?[] { "l10-bo", null, "l10-ada" }, all.Select(h => h.Mod));
        Assert.All(all, h => Assert.False(string.IsNullOrEmpty(h.DisplayName)));
        Assert.Equal("job handler 3", new JobHandlerInfo { Id = 3, DisplayName = "" }.DisplayName);  // never empty

        // the record keeps no function, user, context or assembly: only the id, whose and the name
        Assert.Equal(new[] { "DisplayName", "Id", "Mine", "Mod" }, typeof(JobHandlerInfo).GetProperties().Select(p => p.Name).Order());
        Assert.All(typeof(JobHandlerInfo).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
            f => Assert.Contains(f.FieldType, new[] { typeof(uint), typeof(string), typeof(bool) }));
    }

    [Fact]
    public void ARemovedHandlerAndAnUnloadedModsAreNotThere()
    {
        As(_ada, () => Arsenals.JobHandler(17, Function));
        As(_ada, () => Arsenals.JobHandler(17, 0));                               // zero removes it
        Assert.Null(As(_ada, () => Arsenals.FindJobHandler(17)));

        var gone = TestMod("l10-gone", "Gone");
        As(gone, () => Arsenals.JobHandler(21, Function));
        As(_bo, () => Arsenals.JobHandler(22, Function));
        Assert.Equal("l10-gone", As(_bo, () => Arsenals.FindJobHandler(21))!.Mod);

        gone.Retire();                                                            // native still holds it until the revoke
        lock (Held) Assert.True(Held.ContainsKey(21));
        Assert.Null(As(_bo, () => Arsenals.FindJobHandler(21)));                  // never read as native code's
        Assert.DoesNotContain(As(_bo, () => Arsenals.JobHandlers), h => h.Id == 21);
        Revoke(gone.Owner);                                                       // the core's revoke
        Assert.Null(As(_bo, () => Arsenals.FindJobHandler(21)));
        Assert.True(As(_bo, () => Arsenals.FindJobHandler(22))!.Mine);

        As(_ada, () => Arsenals.JobHandler(21, Function));                        // the next mod takes the id
        Assert.True(As(_ada, () => Arsenals.FindJobHandler(21))!.Mine);
    }

    [Fact]
    public void ALateCallReadsNothingOnAnyThread()
    {
        As(_bo, () => Arsenals.JobHandler(30, Function));
        As(_ada, () => Arsenals.JobHandler(31, Function));
        var seen = new List<object?>();
        // on the tick, on a worker and under its flow: nothing, and no throw at all
        LateCalls.LateCall(_ada, () =>
        {
            lock (seen)
            {
                seen.Add(Arsenals.FindJobHandler(30));
                seen.Add(Arsenals.JobHandlers.Count == 0 ? null : "listed");
            }
        }, () => As(_bo, () => string.Join(",", Arsenals.JobHandlers.Select(h => $"{h.Id}:{h.Mod}"))), refused: static _ => false);

        Assert.Equal(3 * 2, seen.Count);
        Assert.All(seen, Assert.Null);
        Assert.True(As(_bo, () => Arsenals.FindJobHandler(30))!.Mine);
    }

    // [AnyThread]: off the tick a live mod reads them (no tick check), and its own thread (no mod on it, nothing flowed)
    // reads its handlers Mine.
    [Fact]
    public void AnyThreadReadsAndAModsOwnThreadReadsItsOwnMine()
    {
        As(_ada, () => Arsenals.JobHandler(40, Function));
        _ticks.On = false;
        try
        {
            Assert.True(As(_ada, () => Arsenals.FindJobHandler(40))!.Mine);
            Assert.Single(As(_ada, () => Arsenals.JobHandlers));
        }
        finally { _ticks.On = true; }

        var alc = new System.Runtime.Loader.AssemblyLoadContext("job-handler-reads-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(JobHandlerBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(JobHandlerBareThreadReads).FullName!)!.GetMethod(nameof(JobHandlerBareThreadReads.Of))!;
            Assert.True(((JobHandlerInfo?)read.Invoke(null, [40u]))!.Mine);
            Assert.False(JobHandlerBareThreadReads.Of(40)!.Mine);                   // the same code in no mod's load context

            _ada.Retire();                                                         // its thread outlives it: a late call
            Revoke(_ada.Owner);
            As(_bo, () => Arsenals.JobHandler(40, Function));
            Assert.Null(read.Invoke(null, [40u]));
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void AnOlderOrMissingKilnCreaturesReadsNothing()
    {
        As(_ada, () => Arsenals.JobHandler(50, Function));
        ((uint*)_table)[0] = (uint)sizeof(ControlTargetNative.Table);              // 1.0's control_target, without the reads
        try
        {
            Assert.Null(As(_ada, () => Arsenals.FindJobHandler(50)));
            Assert.Empty(As(_ada, () => Arsenals.JobHandlers));
        }
        finally { ((uint*)_table)[0] = (uint)sizeof(JobHandlersNative.Table); }
        Assert.Equal(456, sizeof(JobHandlersNative.Table));                       // kiln_creatures.h's static_assert
        Assert.Equal(16, sizeof(JobHandlersNative.Info));
        Assert.Equal(440, (int)((byte*)&_table->Get - (byte*)_table));
        Assert.Equal(448, (int)((byte*)&_table->List - (byte*)_table));
    }

    [Fact]
    public void TheReadsAreNotInlined()
    {
        var find = typeof(Arsenals).GetMethod("FindJobHandler", BindingFlags.Public | BindingFlags.Static)!;
        var list = typeof(Arsenals).GetMethod("get_JobHandlers", BindingFlags.Public | BindingFlags.Static)!;
        Assert.True(find.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining));
        Assert.True(list.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining));
    }
}

/// <summary>Arsenals.FindJobHandler on a thread of its own with nothing flowed to it. <see cref="JobHandlerReadsTests"/> also
/// loads this assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class JobHandlerBareThreadReads
{
    public static JobHandlerInfo? Of(uint id)
    {
        JobHandlerInfo? seen = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Arsenals.FindJobHandler(id));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
