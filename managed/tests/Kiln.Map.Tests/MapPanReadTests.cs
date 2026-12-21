// SPDX-License-Identifier: MIT
// The read-back of Map.LimitPan (Kiln 1.0, contract section 5; lane do-get L10): Map.PanLimitOf(limit) asks kiln.map for that
// one limit every time (pan_limit_info), over the fake kiln.map of MapCanvasTests (FakeMapV5; the real row is tested in
// native/core/tests/ui_map_canvas_test.inc). A limit reads its own bounds (not the intersection) while kiln.map holds it;
// one kiln.map ended alone (another world, its owner's retirement) reads null although the mod never disposed it; a disposed
// limit, an unloaded mod's, a late call, a server and an older kiln-core read null; whoever holds the limit reads it (another
// mod it was handed to, Kiln's own code), and so does a mod's own thread.
using System.Reflection;
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

public sealed unsafe class MapPanReadTests : MapTestBase, IDisposable
{
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("l10-ada", "Ada's Island", 10781);
    private readonly ModContext _bo = NewLoad("l10-bo", "", 10782);
    private static readonly MapWorldBounds Island = new(1000, 1000, 4000, 3000);
    private static readonly MapWorldBounds East = new(2000, 0, 9000, 9000);

    public MapPanReadTests()
    {
        FakeMapV5.Install();
        MapRuntime.IsClientOverride = () => true;
    }

    void IDisposable.Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        MapRuntime.IsClientOverride = null;
        FakeMapV5.Uninstall();
        Dispose();
    }

    private static ModContext NewLoad(string id, string name, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static ulong HandleOf(IDisposable limit) => ((MapPanLimit)limit).Handle;

    [Fact]
    public void ALimitReadsBackItsOwnBoundsAsKilnMapHoldsThem()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        var east = As(_ada, () => Map.LimitPan(East));
        Assert.Equal(Island, As(_ada, () => Map.PanLimitOf(island)));
        Assert.Equal(East, As(_ada, () => Map.PanLimitOf(east)));                // its own bounds, not the intersection
        Assert.Equal(new MapWorldBounds(2000, 1000, 4000, 3000), Map.PanBounds);   // the intersection stays PanBounds

        FakeMapV5.LimitFlags = MapPanRead.NextWorld;                                 // set with no world: it acts from the next
        Assert.Equal(Island, As(_ada, () => Map.PanLimitOf(island)));
        Assert.Equal(sizeof(MapPanRead.Table), (int)FakeMapV5.Table->Header.Size);
        Assert.Equal(224, sizeof(MapPanRead.Table));                                 // kiln_map.h: KILN_MAP_V6_SIZE
        Assert.Equal(48, sizeof(MapPanRead.Info));
    }

    [Fact]
    public void ALimitKilnMapEndedOrTheModDisposedReadsNull()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        var east = As(_ada, () => Map.LimitPan(East));
        FakeMapV5.LiveLimits.Remove(HandleOf(island));                               // another world: kiln.map alone ended it
        Assert.Null(As(_ada, () => Map.PanLimitOf(island)));                         // the managed side was never told
        Assert.Equal(East, As(_ada, () => Map.PanLimitOf(east)));

        east.Dispose();
        Assert.Null(As(_ada, () => Map.PanLimitOf(east)));
    }

    // The answer is the key (review rules-l10, P3: no refusal without a constraint): another mod or Kiln's own code that holds
    // it reads the same bounds; it only ever gives bounds, which Map.PanBounds' intersection already shows anyone.
    [Fact]
    public void WhoeverHoldsTheLimitReadsIt()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        Assert.Equal(Island, As(_bo, () => Map.PanLimitOf(island)));                 // a mod it was handed to
        Assert.Equal(Island, As(null, () => Map.PanLimitOf(island)));                // Kiln's own code: no mod
        Assert.Null(As(_ada, () => Map.PanLimitOf(new MemoryStream())));             // not a LimitPan answer
        Assert.Throws<ArgumentNullException>(() => Map.PanLimitOf(null!));
        FakeMapV5.LimitOwners[HandleOf(island)] = 4242;                              // a handle kiln.map holds for another owner
        Assert.Null(As(_ada, () => Map.PanLimitOf(island)));
    }

    [Fact]
    public void AnUnloadedModsLimitAndALateCallReadNull()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        var kept = As(_bo, () => Map.LimitPan(East));
        var seen = new List<object?>();
        // on the tick, on a worker and under its flow: nothing, and no throw at all
        LateCalls.LateCall(_ada, () => { lock (seen) seen.Add(Map.PanLimitOf(island)); },
            () => string.Join(",", FakeMapV5.LiveLimits.Keys), refused: static _ => false);
        Assert.Equal(3, seen.Count);
        Assert.All(seen, Assert.Null);
        Assert.False(FakeMapV5.LiveLimits.ContainsKey(HandleOf(island)));          // the unload ended it
        Assert.Equal(East, As(_bo, () => Map.PanLimitOf(kept)));
    }

    [Fact]
    public void AnOlderKilnCoreOrAServerReadsNull()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        FakeMapV5.Table->Header.Size = 216;                                          // kiln.map v5 without pan_limit_info
        Assert.Null(As(_ada, () => Map.PanLimitOf(island)));
        FakeMapV5.Table->Header.Size = (uint)sizeof(MapPanRead.Table);
        Assert.Equal(Island, As(_ada, () => Map.PanLimitOf(island)));
        MapRuntime.IsClientOverride = () => false;                                   // a dedicated server: pan limits do not act
        var inert = As(_ada, () => Map.LimitPan(Island));                           // returned, and does nothing
        Assert.Null(As(_ada, () => Map.PanLimitOf(inert)));
    }

    // [AnyThread]: a mod's own code on a thread of its own (no mod on it, nothing flowed) reads its own limit.
    [Fact]
    public void AModsOwnThreadReadsItsOwnLimit()
    {
        var island = As(_ada, () => Map.LimitPan(Island));
        var alc = new System.Runtime.Loader.AssemblyLoadContext("map-pan-read-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(MapPanBareThreadReads).Assembly.Location);
            ModContext.Remember(code, _ada);
            var read = code.GetType(typeof(MapPanBareThreadReads).FullName!)!.GetMethod(nameof(MapPanBareThreadReads.Of))!;
            Assert.Equal(Island, (MapWorldBounds?)read.Invoke(null, [island]));
            Assert.Equal(Island, MapPanBareThreadReads.Of(island));                  // the same code in no mod's load context

            _ada.Retire();                                                           // its thread outlives it: a late call
            Assert.Null(read.Invoke(null, [island]));
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void TheReadIsNotInlined() =>
        Assert.True(typeof(Map).GetMethod(nameof(Map.PanLimitOf), BindingFlags.Public | BindingFlags.Static)!
            .MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining));
}

/// <summary>Map.PanLimitOf on a thread of its own with nothing flowed to it. <see cref="MapPanReadTests"/> also loads this
/// assembly again in a collectible load context that names a mod, and calls it there.</summary>
public static class MapPanBareThreadReads
{
    public static MapWorldBounds? Of(IDisposable limit)
    {
        MapWorldBounds? seen = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Map.PanLimitOf(limit));
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
