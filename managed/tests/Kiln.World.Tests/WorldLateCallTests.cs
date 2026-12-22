// SPDX-License-Identifier: MIT
// Late calls into Kiln.World (Kiln 1.0): code of a mod that already unloaded must not write, teleport, watch or keep an
// area, and what a live mod does from its own await is still its own, so it goes at its unload.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.WorldTests;

public sealed class LateWorldFixture : Mod;

// A mod's own component: the kit has no layout for it, so only Kiln.Game's first-use check is turned off for the calls.
public struct LateWorldValue : IGameComponent<LateWorldValue>
{
    public int Value;
    public static uint Hash => 1;
    public static string Name => "LateWorldValue";
    public static string QualifiedName => "keen::ecs::LateWorldValue";
    public static int Size => 4;
    public static ulong Layout => 0;
}

// What a live mod's await calls when it comes back on the tick: run from a copy of this assembly that is the mod's.
internal static class LateWorldCalls
{
    internal static KeepAreaResult Keep() => World.KeepAreaLoaded(new WorldPosition(100, 0, 100), 32);
    internal static ComponentWatchResult Watch(ComponentWatchRequest request) => ComponentChanges.Watch(request);
}

[Collection("kiln.world backend")]
public sealed unsafe class WorldLateCallTests : IDisposable
{
    // The kit's type table turns rows on that stay on in this process: the next class starts from none again.
    public void Dispose() { WorldNative.Reset(); WorldWrites.Reset(); WorldCapabilities.Reset(); Capabilities.Reset(); }

    // OnTick and the mod's own thread: these members are tick-only, so the dead instance on a worker gets 33.23's tick throw.
    private const LateCallShapes Shapes = LateCallShapes.OnTick | LateCallShapes.NullUnderFlow;
    private const string Gone = "the calling mod has unloaded";

    // A live mod's await that came back on the tick: no mod on the thread, only the calling code names it.
    private static T FromModsOwnCode<T>(ModContext mod, string method, params object[] args)
    {
        var context = new AssemblyLoadContext("live call of " + mod.Info.Id, isCollectible: true);
        try
        {
            var copy = context.LoadFromAssemblyPath(typeof(LateWorldCalls).Assembly.Location);
            ModContext.Remember(copy, mod);
            var call = copy.GetType(typeof(LateWorldCalls).FullName!, throwOnError: true)!
                .GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!;
            return (T)call.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null)!;
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void Late_writes_do_nothing()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<LateWorldFixture>(new ModManifest("late-writes").Writes("ScaleComponent", "CurrentTransform"));
        kiln.Step(2);
        var mod = handle.Context;
        var e = kiln.Entities.Create(new WorldPosition(1, 2, 3));
        kiln.Entities.Set(e, new Ecs.ScaleComponent { uniformScale = 1f });
        kiln.Entities.SetBytes(e, "CurrentTransform", new byte[56]);
        var tracked = new List<(bool Done, string? Reason)>();
        var raw = new List<bool>();
        var scales = new List<(bool Done, string? Reason)>();
        void Take(Task<WorldWriteResult> t) => tracked.Add((t.IsCompletedSuccessfully, t.IsCompletedSuccessfully ? t.Result.Reason : null));
        string State() => Convert.ToHexString(kiln.Entities.GetBytes(e, "ScaleComponent")!);

        var layoutCheck = WorldWrites.LayoutWhyNot;
        WorldWrites.LayoutWhyNot = null;
        try
        {
            kiln.Run(() => LateCalls.LateCall(mod, () =>
            {
                Take(World.Write(e, new LateWorldValue()));
                Take(World.Update<LateWorldValue>(e, (ref LateWorldValue v) => v.Value = 2));
                Take(World.WriteAt(e, "ScaleComponent", 0, 5f));
                Take(World.WriteField(e, "ScaleComponent", "uniformScale", 5f));
                raw.Add(World.WriteRaw(e, "ScaleComponent", 0, 5f));
#pragma warning disable CS0618  // the obsolete raw store mods still call
                raw.Add(World.TryWrite(e, "ScaleComponent", 0, 5f));
#pragma warning restore CS0618
                var scale = World.SetTransformScale(e, Scale3.Uniform(2f));
                scales.Add((scale.IsCompletedSuccessfully, scale.IsCompletedSuccessfully ? scale.Result.Reason : null));
            }, State, Shapes));
        }
        finally { WorldWrites.LayoutWhyNot = layoutCheck; }

        Assert.Equal(8, tracked.Count);
        Assert.All(tracked, t => Assert.Equal((true, Gone), t));
        Assert.Equal([false, false, false, false], raw);
        Assert.Equal([(true, Gone), (true, Gone)], scales);
        Assert.True(kiln.HasLog("World.WriteRaw was called after the mod unloaded"), kiln.DumpLogs());
    }

    [Fact]
    public void A_late_watch_is_never_made_and_a_live_mods_own_is_released_at_its_unload()
    {
        using var kiln = new KilnHarness();
        var first = kiln.Load<LateWorldFixture>(new ModManifest("late-watch"));
        kiln.Step(2);
        var e = kiln.Entities.Create(new WorldPosition(1, 2, 3));
        kiln.Entities.SetBytes(e, "Health", new byte[40]);
        var request = new ComponentWatchRequest(ComponentWatchScope.Entities, [e], ObservedComponents.Health);

        var mine = kiln.Run(() => FromModsOwnCode<ComponentWatchResult>(first.Context, nameof(LateWorldCalls.Watch), request));
        Assert.True(mine.Ok, mine.Reason);
        Assert.Equal(1, kiln.ComponentChanges.Watches);
        var mod = first.Context;
        kiln.Unload(first, checkCollected: false);
        Assert.Equal(0, kiln.ComponentChanges.Watches);

        var answers = new List<ComponentWatchResult>();
        void Late(LateCallShapes shape) => kiln.Run(() => LateCalls.LateCall(mod, () =>
        {
            var answer = ComponentChanges.Watch(request);
            answers.Add(answer);
            answers.Add(ComponentChanges.Resume(answer.Watch!));  // the ended watch answers from every member, on every thread
        }, () => kiln.ComponentChanges.Watches, shape));
        // the retired instance's call first: only its own path can have logged the line by now
        Late(LateCallShapes.OnTick);
        Assert.True(kiln.HasLog("ComponentChanges.Watch was called after the mod unloaded"), kiln.DumpLogs());
        Late(LateCallShapes.NullUnderFlow);

        Assert.Equal(4, answers.Count);
        Assert.All(answers, a => Assert.Equal((false, Gone, ComponentWatchState.Disposed), (a.Ok, a.Reason, a.Watch!.State)));
        answers[0].Watch!.Dispose();  // nothing to stop: no throw
    }

    // Kiln's services write from their own ticks and cleanups, which can run under a gone mod's flow: never refused.
    [Fact]
    public void A_services_own_write_under_a_gone_mods_flow_goes_through()
    {
        using var kiln = new KilnHarness();
        var handle = kiln.Load<LateWorldFixture>(new ModManifest("late-service"));
        kiln.Step(2);
        var mod = handle.Context;
        kiln.Unload(handle, checkCollected: false);
        var station = kiln.Entities.Create();
        kiln.Entities.SetBytes(station, "FactoryStation", new byte[104]);

        Assert.True(kiln.Run(() =>
        {
            var flow = ModAttribution.Enter(mod);
            try { return Stations.Start(station, 7); }  // two raw stores of Kiln.Blocks
            finally { ModAttribution.Restore(flow); }
        }));
    }

    // ---- teleport and keep-area: fake tables, the harness has neither ----

    private sealed class Tables(nint world, nint area, List<string> lines) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => name == AreaNative.Capability;
        public void Log(ulong owner, LogLevel level, string text) { lock (lines) lines.Add(text); }
        public nint Service(string name, uint minVersion) =>
            name == WorldNative.Name ? world : name == AreaNative.Service ? area : 0;
    }

    private static int _teleports, _keeps;
    private static ulong _keptFor;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Teleported(ulong owner, WorldNative.TeleportRequest* request, ulong* id)
    {
        _teleports++;
        *id = (ulong)_teleports;
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TeleportCancel(ulong id) => WorldNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PositionOf(uint entity, WorldNative.Vec3* position)
    {
        *position = new WorldNative.Vec3 { X = 1, Y = 2, Z = 3 };
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Keep(ulong owner, AreaNative.Request* request, AreaNative.Reply* reply)
    {
        _keeps++;
        _keptFor = owner;
        reply->Ok = 1;
        reply->Lease = (ulong)_keeps;
        return AreaNative.Ok;
    }

    private static void WithTables(Action<List<string>> body)
    {
        var world = (WorldNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WorldNative.Table));
        world->Header = new ServiceHeader { Size = (uint)sizeof(WorldNative.Table), Version = WorldNative.Version };
        world->Teleport = &Teleported;
        world->TeleportCancel = &TeleportCancel;
        world->GetPosition = &PositionOf;
        var area = (AreaNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(AreaNative.Table));
        area->Header = new ServiceHeader { Size = (uint)sizeof(AreaNative.Table), Version = AreaNative.Version };
        area->Keep = &Keep;
        var lines = new List<string>();
        var old = Backend.Current;
        Backend.Current = new Tables((nint)world, (nint)area, lines);
        WorldNative.Reset();
        AreaNative.Forget();
        _teleports = _keeps = 0;
        _keptFor = 0;
        try { body(lines); }
        finally
        {
            Backend.Current = old;
            WorldNative.Reset();
            AreaNative.Forget();
        }
    }

    private static ModContext NewMod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", AppContext.BaseDirectory), owner, AppContext.BaseDirectory);

    [Fact]
    public void A_late_teleport_moves_nobody() => WithTables(_ =>
    {
        var mod = NewMod("late-teleport", 0x7301);
        var answers = new List<(bool Done, TeleportStatus Status, string? Reason)>();
        void Take(Task<TeleportResult> t) => answers.Add(t.IsCompletedSuccessfully ? (true, t.Result.Status, t.Result.Reason) : (false, default, null));

        LateCalls.LateCall(mod, () =>
        {
            Take(Teleport.To(new EntityId(7), new WorldPosition(1, 2, 3)));
            Take(Teleport.ToSpawnPoint(new EntityId(7), new EntityId(8)));
            Take(Teleport.ToEntity(new EntityId(7), new EntityId(9)));
        }, () => _teleports, Shapes);

        Assert.Equal(6, answers.Count);
        Assert.All(answers, a => Assert.Equal((true, TeleportStatus.Failed, Gone), a));
    });

    [Fact]
    public void A_late_call_keeps_no_area_and_a_live_mods_own_is_its_own() => WithTables(_ =>
    {
        var mod = NewMod("late-area", 0x7302);
        var at = new WorldPosition(100, 0, 100);
        Assert.True(FromModsOwnCode<KeepAreaResult>(mod, nameof(LateWorldCalls.Keep)).Ok);
        Assert.Equal((1, mod.Owner), (_keeps, _keptFor));

        var answers = new List<KeepAreaResult>();
        LateCalls.LateCall(mod, () => answers.Add(World.KeepAreaLoaded(at, 32)), () => _keeps, Shapes);

        Assert.Equal(2, answers.Count);
        Assert.All(answers, a => Assert.Equal((false, Gone, (AreaLease?)null), (a.Ok, a.Reason, a.Lease)));
    });
}
