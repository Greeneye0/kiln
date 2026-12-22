// SPDX-License-Identifier: MIT
// Late calls into Systems.Wrap (since 1.0): a mod that already unloaded wraps nothing, so none of its code runs on the
// game's threads, and what it gets back takes no stage and throws nothing.
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.SystemsTests;

[Collection("kiln.world fake")]
public sealed class LateWrapTests
{
    private static ModContext NewMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()) { Side = ModSide.Server }, 40 + (ulong)id.Length, Path.GetTempPath());

    internal static class ModCode
    {
        public static void Wrap() => Systems.Wrap("fuel_setup").Wrap!.After(static (ref Slice s) => { });
    }

    [Fact]
    public void A_late_call_wraps_nothing_and_its_wrap_throws_nothing()
    {
        using var w = new FakeWorld();
        var mod = NewMod("late-wrap");
        mod.Retire();
        // on the tick thread with no mod on it: a callback the unloaded mod left behind
        WrapResult<ProgramWrap> made;
        var flow = ModAttribution.Enter(mod);
        try { made = Systems.Wrap("fuel_setup"); }
        finally { ModAttribution.Restore(flow); }
        // not made, with a reason to log, and still a wrap for code that uses it unasked
        Assert.Equal((false, "the calling mod has unloaded"), (made.Ok, made.Reason));
        var wrap = made.Wrap!;
        wrap.After(static (ref Slice s) => { });
        Assert.Equal(WrapState.Removed, wrap.State);
        Assert.Empty(w.Wraps);
        // its own thread: neither Wrap nor the wrap's members do or throw anything
        LateCalls.LateCall(mod, () =>
        {
            ModCode.Wrap();
            wrap.Before(static (ref Slice s) => { }).When(static _ => true).WhenArchetype(["Transform"]);
            Assert.False(wrap.Replace(static (ref Slice s) => { }).Ok);
            wrap.Dispose();
        }, () => w.Wraps.Count, LateCallShapes.NullUnderFlow);
    }

    [Fact]
    public void A_late_typed_wrap_takes_no_stage_either()
    {
        using var w = new FakeWorld();
        var mod = NewMod("late-typed");
        mod.Retire();
        LateCalls.LateCall(mod, () =>
        {
            var made = Systems.Wrap<FuelView>();
            Assert.Equal((false, "the calling mod has unloaded"), (made.Ok, made.Reason));
            var wrap = made.Wrap!;
            wrap.BeforeEach(static (ref FuelView v) => { });
            wrap.AroundEach(static (in FuelView v) => 0, static (ref FuelView v, in int before) => { });
            Assert.Null(wrap.Replace(static (ref Slice s) => { }).Wrap);
            Assert.Equal(WrapState.Removed, wrap.State);
            wrap.Dispose();
        }, () => w.Wraps.Count, LateCallShapes.NullUnderFlow);
    }

    [Fact]
    public void A_late_call_keeps_nothing_of_the_mod()
    {
        using var w = new FakeWorld();
        var left = LateCalls.FromModCode(() => NewMod("kept-wrap"), typeof(ModCode), nameof(ModCode.Wrap), LateCallShapes.NullUnderFlow);
        Assert.True(LateCalls.Collected(left));
        Assert.Empty(w.Wraps);
    }

    [Fact]
    public void The_retired_instance_is_still_refused()
    {
        using var w = new FakeWorld();
        var mod = NewMod("retiring-wrap");
        mod.Retire();
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { Assert.Contains("is unloading", Assert.Throws<InvalidOperationException>(() => Systems.Wrap("fuel_setup")).Message); }
        finally { ModContext.CurrentMod = previous; }
        Assert.Empty(w.Wraps);
    }

    // A live mod's code on the tick thread with no mod on it: the wrap is that mod's, and goes when it unloads.
    [Fact]
    public void A_wrap_made_with_no_mod_on_the_thread_goes_with_the_mod_whose_code_asked()
    {
        using var w = new FakeWorld();
        var mod = NewMod("own-wrap");
        var context = new AssemblyLoadContext("own-wrap", isCollectible: true);
        var copy = context.LoadFromAssemblyPath(typeof(ModCode).Assembly.Location);
        ModContext.Remember(copy, mod);
        copy.GetType(typeof(ModCode).FullName!)!.GetMethod(nameof(ModCode.Wrap))!.Invoke(null, null);
        var stage = Assert.Single(w.Wraps);
        Assert.False(stage.Gone);
        mod.Retire();
        Assert.True(stage.Gone);
        context.Unload();
    }
}
