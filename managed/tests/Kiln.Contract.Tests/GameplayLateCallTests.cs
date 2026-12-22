// SPDX-License-Identifier: MIT
// 1.0 late calls of Kiln.Gameplay: code of a mod that already unloaded (its own thread, a timer or an await that resumed after it) protects zones and objects, watches entities, replaces
// natural spawns and puts up upgrade stations: nothing happens, nothing is kept for the gone mod and nothing throws. The
// retired instance's own call makes 0.2.0-dev.33.23's checks and throws, then does nothing. A live mod's call from its own
// thread is that mod's (decision 3) and goes when it unloads. Offers and hammer materials: Kiln.Api.Tests.
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Contract.Tests;
using Kiln.TestKit;
using Xunit;

namespace Kiln.ContractTests;

[Collection("gameplay protect")]
public sealed unsafe class GameplayLateCallTests : FakeTableTest
{
    private static readonly List<string> Calls = [];
    private static uint _nextId;

    private static void Call(string what)
    {
        lock (Calls) Calls.Add(what);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, uint mask, delegate* unmanaged[Cdecl]<GameplayNative.Event*, void*, uint> fn, void* user, ulong* handle)
    {
        *handle = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZoneAdd(ulong owner, GameplayNative.Zone* z, uint* id)
    {
        *id = ++_nextId;
        Call($"zone {owner}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZoneUpdate(uint id, GameplayNative.Zone* z)
    {
        Call("zone update");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZoneRemove(uint id)
    {
        Call("zone remove");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeStatus(GameplayNative.Status* s) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EntityFilter(uint categories) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SpawnReplace(ulong owner, byte* from, byte* to, float chance)
    {
        Call($"spawn {owner} {chance}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SpawnReplaceClear(ulong owner, uint* n)
    {
        Call($"spawn clear {owner}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ObjectAdd(ulong owner, ProtectNative.Object* o, uint* id)
    {
        *id = ++_nextId;
        Call($"object {owner}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ObjectUpdate(uint id, ProtectNative.Object* o)
    {
        Call("object update");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ObjectRemove(uint id)
    {
        Call("object remove");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ObjectActive(uint id) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ProtectStatus(ProtectNative.Status* s)
    {
        s->Transfer = s->ContainerOps = s->AltarActions = s->Kinds = 1;
        s->Objects = 1;
        return 0;
    }

    private static readonly BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Guid From = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid To = new("22222222-2222-2222-2222-222222222222");
    private static readonly EntityId Chest = new(4000);

    public GameplayLateCallTests()
    {
        lock (Calls) Calls.Clear();
        _nextId = 700;
        // the appended rows too: entity_filter, spawn_replace, spawn_replace_clear
        var bytes = (byte*)NativeMemory.AllocZeroed((nuint)(sizeof(GameplayNative.Table) + 3 * sizeof(nint)));
        var g = (GameplayNative.Table*)bytes;
        g->Header = new ServiceHeader { Size = (uint)(sizeof(GameplayNative.Table) + 3 * sizeof(nint)), Version = 1 };
        g->Subscribe = &Subscribe;
        g->ZoneAdd = &ZoneAdd;
        g->ZoneUpdate = &ZoneUpdate;
        g->ZoneRemove = &ZoneRemove;
        g->Status = &NativeStatus;
        var extra = (nint*)(bytes + sizeof(GameplayNative.Table));
        extra[0] = (nint)(delegate* unmanaged[Cdecl]<uint, int>)&EntityFilter;
        extra[1] = (nint)(delegate* unmanaged[Cdecl]<ulong, byte*, byte*, float, int>)&SpawnReplace;
        extra[2] = (nint)(delegate* unmanaged[Cdecl]<ulong, uint*, int>)&SpawnReplaceClear;
        Serve("kiln.gameplay", g, typeof(GameplayNative), "_table");
        var p = Alloc<ProtectNative.Table>();
        p->Header = new ServiceHeader { Size = (uint)sizeof(ProtectNative.Table), Version = 1 };
        p->ObjectAdd = &ObjectAdd;
        p->ObjectUpdate = &ObjectUpdate;
        p->ObjectRemove = &ObjectRemove;
        p->ObjectActive = &ObjectActive;
        p->GetStatus = &ProtectStatus;
        Serve("kiln.gameplay.protect", p, typeof(ProtectNative), "_t");
        Swap(typeof(Gameplay), "_listening", 0);
        HostAccess.Current = null;
    }

    public override void Dispose()
    {
        foreach (var h in Gameplay.ProtectedObjects) h.Dispose();
        foreach (var h in Gameplay.Zones.ToArray()) h.Dispose();
        base.Dispose();
    }

    private static ModContext Old(string id, ulong owner) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    private static int Count(string field)
    {
        var value = typeof(Gameplay).GetField(field, Statics)!.GetValue(null)!;
        return (int)value.GetType().GetProperty("Count")!.GetValue(value)!;
    }

    private static (int Zones, int Objects, int Watches, int Watched) Kept() =>
        (Count("ZonesById"), Count("ObjectsById"), Count("EntityWatches"), Count("Watched"));

    // What the calls could change: what reached kiln.gameplay, and what the service keeps.
    private static string State()
    {
        lock (Calls) return $"{string.Join(";", Calls)} | {Kept()}";
    }

    private static ProtectionZone Zone() => new()
    {
        Shape = ZoneShape.Sphere, Center = new WorldPosition(1, 2, 3), Radius = 5, Deny = GameplayActions.Interact,
    };

    private static ProtectedObject Object() => new() { Entity = Chest, Deny = GameplayActions.Interact };

    private static string Protect()
    {
        var h = Gameplay.Protect(Zone());
        h.Update(Zone());
        h.Dispose();
        return $"zone {h.Active}";
    }

    private static string ProtectObject()
    {
        var h = Gameplay.ProtectObject(Object());
        h.Update(Object());
        h.Dispose();
        return "object ok";
    }

    private static string Watch()
    {
        Gameplay.WatchEntities(EntityCategories.Creature).Dispose();
        return "watch ok";
    }

    private static string Replace()
    {
        Gameplay.ReplaceNaturalSpawns(From, To).Dispose();
        return "spawn ok";
    }

    private const string Thrown = "throws tick thread";

    private static string Try(Func<string> call)
    {
        try { return call(); }
        catch (InvalidOperationException e) when (e.Message.Contains("tick thread", StringComparison.Ordinal)) { return Thrown; }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    private static string Under(ModContext? flow, ModContext? mod, Func<string> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(flow);
        ModContext.CurrentMod = mod;
        try { return Try(call); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    /// <summary>The answers of T (dead instance on the tick), Tw (on a worker), W (no mod on a worker under its flow) and Wt
    /// (the same on the tick), each leaving the state as it was.</summary>
    private static List<string> Shapes(ModContext old, Func<string> call)
    {
        old.Retire();
        var answers = new List<string>();
        foreach (var shape in new[] { LateCallShapes.OnTick, LateCallShapes.DeadOnWorker, LateCallShapes.NullUnderFlow })
        {
            string? answer = null;
            LateCalls.LateCall(old, () => answer = Try(call), State, shape);
            answers.Add(answer!);
        }
        var before = State();
        answers.Add(Under(old, null, call));
        Assert.Equal(before, State());
        return answers;
    }

    private IDisposable TickOnlyHere()
    {
        Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);
        return new Restore(() => Kiln.Backend.Current = Backend);
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class TickOnly(IKilnBackend inner, Thread tick) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => Thread.CurrentThread == tick;
        public bool OnServerWorldThread => IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
    }

    [Fact]
    public void A_late_zone_or_object_protection_registers_nothing_and_answers_an_inert_handle()
    {
        using var tick = TickOnlyHere();
        Assert.Equal(["zone False", Thrown, "zone False", "zone False"], Shapes(Old("late-zone", 91), Protect));
        Assert.Equal(["object ok", Thrown, "object ok", "object ok"], Shapes(Old("late-object", 92), ProtectObject));
    }

    [Fact]
    public void The_retired_protection_keeps_its_argument_checks()
    {
        var mod = Old("retired-zone", 93);
        mod.Retire();
        Assert.StartsWith("ArgumentException: Gameplay.Protect: a zone that denies nothing",
            Under(mod, mod, () => Gameplay.Protect(Zone() with { Deny = GameplayActions.None }).ToString()!));
        Assert.StartsWith("ArgumentException: Gameplay.ProtectObject:",
            Under(mod, mod, () => Gameplay.ProtectObject(Object() with { Entity = EntityId.None }).ToString()!));
        Assert.StartsWith("ArgumentOutOfRangeException", Under(mod, mod, () => Gameplay.ReplaceNaturalSpawns(From, To, 2).ToString()!));
    }

    [Fact]
    public void A_late_entity_watch_or_spawn_replacement_keeps_nothing()
    {
        using var tick = TickOnlyHere();
        Assert.Equal(["watch ok", "watch ok", "watch ok", "watch ok"], Shapes(Old("late-watch", 94), Watch));
        Assert.Equal(["spawn ok", "spawn ok", "spawn ok", "spawn ok"], Shapes(Old("late-spawn", 95), Replace));
    }

    // A live mod's call with no mod on the thread is the mod's: off the tick by the mod this thread descends from; on the
    // tick (an await resumed there) by the calling code, which is a copy of this assembly in the mod's load context.
    [Fact]
    public void A_live_mods_own_thread_calls_are_the_mods_and_go_with_it()
    {
        var mod = Old("own-gameplay", 96);
        var (zones, objects, watches, watched) = Kept();  // other tests of the collection may have left their own
        using var tick = TickOnlyHere();
        Exception? failed = null;
        var previous = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                try
                {
                    _ = Gameplay.WatchEntities(EntityCategories.Creature);
                    _ = Gameplay.ReplaceNaturalSpawns(From, To);
                }
                catch (Exception e) { failed = e; }
            });
            worker.Start();
            worker.Join();
        }
        finally { ModAttribution.Restore(previous); }
        Assert.Null(failed);
        var context = new System.Runtime.Loader.AssemblyLoadContext("live " + mod.Info.Id, isCollectible: true);
        try
        {
            var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
            ModContext.Remember(copy, mod);
            copy.GetType(typeof(ModCode).FullName!)!.GetMethod(nameof(ModCode.Protect), Statics)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, null, null);
        }
        finally { context.Unload(); }
        Assert.Contains("spawn 96 1", State());
        Assert.Contains("zone 96", State());
        Assert.Contains("object 96", State());
        Assert.Equal((zones + 1, objects + 1, watches + 1, watched + 1), Kept());
        mod.Retire();
        Assert.Contains("spawn clear 96", State());
        Assert.Equal((zones, objects, watches, watched), Kept());
    }

    // A member called from a method of its own service's module, so that its calling assembly is a Kiln service's.
    private static object? AsKilns(Type service, string member, params object?[] args)
    {
        var method = service.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == member && m.GetParameters().Length == args.Length);
        var call = new DynamicMethod("kiln" + member, typeof(object), [typeof(object[])], service.Module, skipVisibility: true);
        var il = call.GetILGenerator();
        var parameters = method.GetParameters();
        for (var i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Unbox_Any, parameters[i].ParameterType);  // for a reference type: a cast
        }
        il.Emit(OpCodes.Call, method);
        if (method.ReturnType.IsValueType) il.Emit(OpCodes.Box, method.ReturnType);
        il.Emit(OpCodes.Ret);
        return call.CreateDelegate<Func<object?[], object?>>()(args);
    }

    // Kiln's own call with no mod on the thread stays Kiln's, also under a gone mod's flow.
    [Fact]
    public void A_kiln_services_call_under_a_gone_mods_flow_is_kilns()
    {
        var gone = Old("late-trap", 97);
        gone.Retire();
        var before = Kept();
        var made = new List<IDisposable>();
        foreach (var (member, args) in new (string, object?[])[]
                 {
                     (nameof(Gameplay.Protect), [Zone()]), (nameof(Gameplay.ProtectObject), [Object()]),
                     (nameof(Gameplay.WatchEntities), [EntityCategories.Creature]),
                     (nameof(Gameplay.ReplaceNaturalSpawns), [From, To, 1.0]),
                 })
            Assert.Equal((member, "ok"), (member, Under(gone, null, () =>
            {
                made.Add((IDisposable)AsKilns(typeof(Gameplay), member, args)!);
                return "ok";
            })));
        Assert.Equal((before.Zones + 1, before.Objects + 1, before.Watches + 1, before.Watched), Kept());
        Assert.Contains("zone 0", State());
        Assert.Contains("object 0", State());
        Assert.Contains("spawn 0 1", State());
        foreach (var handle in made) handle.Dispose();
    }

    [Fact]
    public void A_late_upgrade_station_offers_nothing_and_answers_false()
    {
        var old = Old("late-station", 98);
        old.Retire();
        using var tick = TickOnlyHere();
        static string Offer()
        {
            var ok = UpgradeStation.Offer(new EntityId(500), new UpgradeAction { Rule = "up" }, out var why);
            return $"{ok} {why}";
        }
        string? onWorker = null;
        LateCalls.LateCall(old, () => onWorker = Try(Offer), State, LateCallShapes.NullUnderFlow);
        Assert.Equal("False the mod has unloaded", onWorker);
        Assert.Equal("False the mod has unloaded", Under(old, null, Offer));
    }

    // ---- nothing keeps the old mod ----

    // Run as a gone mod's code, from a copy of this assembly in its load context (LateCalls.FromModCode).
    private static class ModCode
    {
        public static void Protect()
        {
            _ = Gameplay.Protect(new ProtectionZone { Shape = ZoneShape.Sphere, Radius = 5, Deny = GameplayActions.Interact });
            _ = Gameplay.ProtectObject(new ProtectedObject { Entity = new EntityId(4000), Deny = GameplayActions.Interact });
        }

        public static void Use()
        {
            var zone = Gameplay.Protect(new ProtectionZone { Shape = ZoneShape.Sphere, Radius = 5, Deny = GameplayActions.Interact });
            zone.Dispose();
            Gameplay.ProtectObject(new ProtectedObject { Entity = new EntityId(4000), Deny = GameplayActions.Interact }).Dispose();
            _ = Gameplay.WatchEntities(EntityCategories.Creature);
            _ = Gameplay.ReplaceNaturalSpawns(new Guid("33333333-3333-3333-3333-333333333333"), new Guid("44444444-4444-4444-4444-444444444444"));
        }
    }

    [Fact]
    public void Late_calls_from_a_gone_mods_code_keep_nothing_of_it()
    {
        ulong owner = 200;
        var kept = Kept();
        Assert.True(LateCalls.Collected(LateCalls.FromModCode(() => Old("late-collected", ++owner), typeof(ModCode), nameof(ModCode.Use),
            LateCallShapes.OnTick | LateCallShapes.NullUnderFlow)));
        Assert.Equal(kept, Kept());
    }
}
