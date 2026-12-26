// SPDX-License-Identifier: MIT
// 1.0 late calls of Offers and HammerMaterials: code of a mod that already unloaded offers nothing and sets no hammer material, neither under the gone mod nor as Kiln's own, and throws
// nothing new. The retired instance keeps its 0.2.0-dev.33.23 refusal ("the mod is unloading"). A live mod's call from
// its own thread is that mod's (decision 3): its offer goes when it unloads, and it still reads and removes it.
using System.Reflection;
using System.Reflection.Emit;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class GameplayOffersLateCallTests : KilnTest
{
    private readonly FakeOfferWorld _w = new();
    private const uint Prop = 500, Other = 501;
    private static readonly EntityId Player = new(17);

    public GameplayOffersLateCallTests()
    {
        Offers.Reset();
        Offers.World = _w;
        _w.Spawn(Prop);
        _w.Spawn(Other);
        FakeHammerTable.Reset();
        Backend.Tables[HammerNative.Name] = FakeHammerTable.Table;
        Backend.Features.Add(HammerMaterials.Capability);
        HammerMaterials.ResetForTests(_ => null);
    }

    public override void Dispose()
    {
        base.Dispose();
        Offers.Reset();
        HammerMaterials.ResetForTests(null);
    }

    private static int Count(string field)
    {
        var value = typeof(Offers).GetField(field, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null)!;
        return (int)value.GetType().GetProperty("Count")!.GetValue(value)!;
    }

    private string State() => $"queue {_w.Log.Count} offers {Count("Entries")} watched {Count("Watched")}" +
                              $" | hammer sets {FakeHammerTable.Sets.Count} clears {FakeHammerTable.Clears.Count}";

    private static string Try(Func<string> call)
    {
        try { return call(); }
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

    /// <summary>The answers of T, Tw, W and Wt (see Kiln.TestKit's LateCalls), each leaving the state as it was.</summary>
    private List<string> Shapes(ModContext old, Func<string> call)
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

    private static string TryAdd()
    {
        var ok = Offers.TryAdd(new EntityId(Prop), null, OfferVerbs.Talk, static _ => { }, out var why);
        return $"{ok} {why}";
    }

    private static string Add()
    {
        Offers.Add(new EntityId(Prop), null, OfferVerbs.Talk, static _ => { });
        return "added";
    }

    private static string SpawnWith()
    {
        var t = Offers.SpawnWithOffer("some_template", default, null, OfferVerbs.Talk, static _ => { });
        return t.IsCompletedSuccessfully ? $"spawned {t.Result.IsNone}" : $"{t.Status} {t.Exception?.InnerException?.Message}";
    }

    [Fact]
    public void A_late_offer_is_not_added_and_throws_nothing()
    {
        const string late = "False the mod has unloaded";
        Assert.Equal(["False the mod is unloading", "False the mod is unloading", late, late], Shapes(NewMod("late-tryadd"), TryAdd));
        var answers = Shapes(NewMod("late-add"), Add);
        Assert.All(answers.Take(2), a => Assert.EndsWith("the mod is unloading", a));
        Assert.Equal(["added", "added"], answers.Skip(2));
        var old = NewMod("late-spawnoffer");
        old.Retire();
        Assert.Equal("spawned True", Under(old, null, SpawnWith));
        Assert.Equal(0, Count("Entries"));
    }

    // Offers are tick-only: a live mod calls with no mod on the thread from an await that resumed inside a tick, and is
    // known by its code (a copy of this assembly in the mod's load context).
    [Fact]
    public void A_live_mods_offer_from_its_own_thread_is_the_mods()
    {
        var mod = NewMod("own-offer");
        Assert.Equal("True ", AsModsCode(mod, nameof(ModCode.Add)));
        Assert.Equal(mod.Info.Id, Assert.Single(Offers.List()).Owner);
        Assert.Equal("Pending", Under(mod, mod, () => Offers.Status(new EntityId(Prop)).ToString()));
        Assert.Equal("Pending True True", AsModsCode(mod, nameof(ModCode.ReadAndRemove)));
        Assert.Equal("True ", AsModsCode(mod, nameof(ModCode.AddOther)));
        mod.Retire();
        Assert.All(Offers.List(), o => Assert.NotEqual(mod.Info.Id, o.Owner));
        // after the unload its late calls read and remove nothing
        Assert.Equal("None", Under(mod, null, () => Offers.Status(new EntityId(Other)).ToString()));
        Assert.Equal("True True", Under(mod, null, () =>
            $"{Offers.Get(new EntityId(Other)) is null} {Offers.PickOf(new EntityId(1)).IsNone}"));
        Assert.Equal("False", Under(mod, null, () => Offers.Remove(new EntityId(Other)).ToString()));
    }

    private static string AsModsCode(ModContext mod, string method)
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("live " + mod.Info.Id, isCollectible: true);
        try
        {
            var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
            ModContext.Remember(copy, mod);
            return (string)copy.GetType(typeof(ModCode).FullName!)!
                .GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.Invoke(null, null)!;
        }
        finally { context.Unload(); }
    }

    private static string SetHammer()
    {
        var r = HammerMaterials.Set(Player, 3);
        return $"{r.Ok} {r.Reason}";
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
        var gone = NewMod("late-hammer-trap");
        gone.Retire();
        Assert.Equal("True", Under(gone, null, () => $"{((HammerMaterialResult)AsKilns(typeof(HammerMaterials), "Set", Player, 3)!).Ok}"));
        Assert.Equal(0ul, Assert.Single(FakeHammerTable.Sets).Owner);
        Assert.Equal("True", Under(gone, null, () => $"{AsKilns(typeof(HammerMaterials), "Clear", Player)}"));
        Assert.Equal(0ul, Assert.Single(FakeHammerTable.Clears).Owner);
    }

    [Fact]
    public void A_late_hammer_material_reaches_nothing()
    {
        const string late = "False the mod has unloaded";
        Assert.Equal(["False the mod is unloading", "False the mod is unloading", late, late], Shapes(NewMod("late-hammer"), SetHammer));
        Assert.Equal(["cleared False", "cleared False", "cleared False", "cleared False"],
            Shapes(NewMod("late-unhammer"), () => $"cleared {HammerMaterials.Clear(Player)}"));
        var mod = NewMod("retired-hammer");
        mod.Retire();
        Assert.StartsWith("ArgumentException", Under(mod, mod, () => HammerMaterials.Set(EntityId.None, 3).Reason));
    }

    [Fact]
    public void A_live_mods_own_thread_hammer_material_is_the_mods()
    {
        var mod = NewMod("own-hammer");
        Kiln.Backend.Current = new TickOnly(Backend, Thread.CurrentThread);
        try
        {
            Assert.Equal("True ", OnOwnThread(mod, SetHammer));
            Assert.Equal(mod.Owner, Assert.Single(FakeHammerTable.Sets).Owner);
            Assert.Equal("cleared True", OnOwnThread(mod, () => $"cleared {HammerMaterials.Clear(Player)}"));
        }
        finally { Kiln.Backend.Current = Backend; }
        // Kiln's own call with no mod on the thread and no flow is Kiln's
        Assert.Equal("True ", Under(null, null, SetHammer));
        Assert.Equal(0ul, FakeHammerTable.Sets[^1].Owner);
    }

    // On a thread of the mod's own: no mod on it, the mod's flow.
    private static string OnOwnThread(ModContext mod, Func<string> call)
    {
        var answer = "";
        var previous = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() => answer = Try(call));
            worker.Start();
            worker.Join();
        }
        finally { ModAttribution.Restore(previous); }
        return answer;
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

    // Run as a gone mod's code, from a copy of this assembly in its load context (LateCalls.FromModCode).
    private static class ModCode
    {
        public static string Add() => Offer(Prop);
        public static string AddOther() => Offer(Other);

        public static string ReadAndRemove() =>
            $"{Offers.Status(new EntityId(Prop))} {Offers.IsActive(new EntityId(Prop))} {Offers.Remove(new EntityId(Prop))}";

        private static string Offer(uint entity)
        {
            var ok = Offers.TryAdd(new EntityId(entity), null, OfferVerbs.Talk, static _ => { }, out var why);
            return $"{ok} {why}";
        }

        public static void Use()
        {
            _ = Offers.TryAdd(new EntityId(Prop), null, OfferVerbs.Talk, static _ => { }, out _);
            // the retired instance's Add keeps 33.23's throw
            try { Offers.Add(new EntityId(Prop), null, OfferVerbs.Talk, static _ => { }); }
            catch (InvalidOperationException e) when (e.Message.EndsWith("the mod is unloading", StringComparison.Ordinal)) { }
            _ = HammerMaterials.Set(new EntityId(17), 3);
            _ = HammerMaterials.Clear(new EntityId(17));
        }
    }

    [Fact]
    public void Late_calls_from_a_gone_mods_code_keep_nothing_of_it()
    {
        // not NewMod: the test base would hold the instance
        var data = Path.Combine(Root, "data", "late-offer-collected");
        Assert.True(LateCalls.Collected(LateCalls.FromModCode(
            () => HostAccess.CreateContext(new ModInfo("late-offer-collected", "late-offer-collected", "1.0.0", data), 9001, data),
            typeof(ModCode), nameof(ModCode.Use), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow)));
        Assert.Equal(0, Count("Entries"));
        Assert.Equal(0, Count("Watched"));
        Assert.Empty(FakeHammerTable.Sets);
    }
}
