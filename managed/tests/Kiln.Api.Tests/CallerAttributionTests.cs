// SPDX-License-Identifier: MIT
// Kiln 1.0, decision 3 of the late-call plan (DECISIONS "Late calls from unloaded mods: the 1.0 plan"; R6): a live mod's
// call off the tick thread (its own thread, a timer, the rest of an await: no mod on the thread) is filed under that mod,
// not under Kiln. ModContext.TryCaller / TryCallerOrRetired with a calling assembly (or none: the flow alone) are the one
// helper every service uses for it. Each shape below gets its exact answer: a live mod on and off the tick, the retired
// instance on the tick and on a worker, its own thread / timer / await after the unload, a boot author after OnBoot, and no
// mod on the thread.
using System.Reflection;
using System.Runtime.CompilerServices;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class CallerAttributionTests : KilnTest
{
    public CallerAttributionTests()
    {
        ModAttribution.ForgetLogged();
        Backend.TickThread = false;  // the fake's tick thread: none, unless a test says (the shapes below run off the tick)
    }

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        base.Dispose();
    }

    // On a fresh worker thread: the thread captures this thread's flow (as one a mod starts in a Kiln callback does) and has
    // no mod on it (CurrentMod is thread-static).
    private static string OnWorker(Func<string> member)
    {
        var seen = "";
        var thread = new Thread(() => seen = member()) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        return seen;
    }

    // As the mod's own code under its flow, with no mod on the thread: a worker it started in OnLoad or a tick.
    private static string UnderFlowOf(ModContext mod, Func<string> member)
    {
        var flow = ModAttribution.Enter(mod);
        try { return OnWorker(member); }
        finally { ModAttribution.Restore(flow); }
    }

    [Fact]
    public void A_live_mods_call_off_the_tick_is_filed_under_that_mod_by_its_flow_or_its_code()
    {
        var live = NewMod("lamp");
        // on the tick (the mod on the thread): the mod, as TryCaller always answered
        Assert.Equal("pass lamp", As(live, () => AttributionProbe.Member(true)));
        Assert.Equal("pass lamp", As(live, () => AttributionProbe.Member(false)));
        // its own thread, a timer, the rest of an await (no mod on the thread, its flow): the mod, never Kiln
        Assert.Equal("pass lamp", UnderFlowOf(live, () => AttributionProbe.Member(true)));
        Assert.Equal("pass lamp", UnderFlowOf(live, () => AttributionProbe.Member(false)));
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.Plain()));  // the plain TryCaller files it as Kiln's (the bug)
        // a thread with nothing flowed to it: the calling code's load context names the mod (the calling-assembly route)
        var alc = new System.Runtime.Loader.AssemblyLoadContext("attribution-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(AttributionProbe).Assembly.Location);
            ModContext.Remember(code, live);
            var probe = code.GetType(typeof(AttributionProbe).FullName!)!;
            string Bare(bool assembly) => (string)probe.GetMethod(nameof(AttributionProbe.OnBareThread))!.Invoke(null, [assembly])!;
            Assert.Equal("pass lamp", Bare(true));
            Assert.Equal("pass kiln", Bare(false));  // no assembly and no flow: nothing names the mod
            // a delegate the call hands over names its mod first (a handler, a provider)
            var handed = (Delegate)probe.GetMethod(nameof(AttributionProbe.Handler))!.Invoke(null, null)!;
            Assert.Equal("pass lamp", OnWorker(() => AttributionProbe.WithCode(handed)));
            // the same code in no mod's load context, on a bare thread: Kiln's own, logged nowhere (Kiln's own frames)
            Assert.Equal("pass kiln", AttributionProbe.OnBareThread(true));
            Assert.False(Backend.Logged("could not tell which mod called it"));

            // once the mod unloaded, each of those shapes is a late call: false, logged once, and the member does nothing
            live.Retire();
            Assert.Equal("late lamp", Bare(true));
            Assert.Equal("late lamp", OnWorker(() => AttributionProbe.WithCode(handed)));
            Assert.Equal("late none", UnderFlowOf(live, () => AttributionProbe.Member(true)));
            Assert.Equal("late none", UnderFlowOf(live, () => AttributionProbe.Member(false)));
            Assert.True(Backend.Logged("lamp: Test.Attributed was called after the mod unloaded, so it did nothing"));
        }
        finally { alc.Unload(); }
    }

    [Fact]
    public void The_retired_instance_the_late_shapes_a_boot_author_and_Kiln_get_their_exact_answers()
    {
        var old = NewMod("old-lamp");
        old.Retire();
        // the retired instance on the thread (Kiln runs its code as it unloads), on the tick and on a worker: TryCaller
        // refuses it (late), TryCallerOrRetired passes it to the member's own 33.23 refusal, unlogged
        Assert.Equal("late old-lamp", As(old, () => AttributionProbe.Member(true)));
        Assert.Equal("pass old-lamp", As(old, () => AttributionProbe.Retired(true)));
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        LateCalls.LateCall(old, () => answers.Enqueue(AttributionProbe.Retired(true)), LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Equal(["pass old-lamp", "pass old-lamp"], answers);
        Assert.False(Backend.Logged("old-lamp: Test.Retired"));
        // its own thread, a timer, an await after the unload: late for both, logged once
        LateCalls.LateCall(old, () => answers.Enqueue(AttributionProbe.Retired(true)), LateCallShapes.NullUnderFlow);
        LateCalls.LateCall(old, () => answers.Enqueue(AttributionProbe.Retired(false)), LateCallShapes.NullUnderFlow);
        Assert.Equal(["pass old-lamp", "pass old-lamp", "late none", "late none"], answers);
        Assert.True(Backend.Logged("old-lamp: Test.Retired was called after the mod unloaded, so it did nothing"));

        // a boot author's code after its OnBoot (alive, never retired, but gone), on the thread or by its flow: late for both
        var boot = NewMod("boot-lamp");
        boot.EndBoot();
        Assert.Equal("late boot-lamp", As(boot, () => AttributionProbe.Member(true)));
        Assert.Equal("late boot-lamp", As(boot, () => AttributionProbe.Retired(true)));
        Assert.Equal("late none", UnderFlowOf(boot, () => AttributionProbe.Retired(false)));
        Assert.True(Backend.Logged("boot-lamp: Test.Attributed was called after its OnBoot returned, so it did nothing"));

        // no mod on the thread and no mod's flow: Kiln's own call, on this thread and on a worker
        Assert.Equal("pass kiln", As(null, () => AttributionProbe.Member(true)));
        Assert.Equal("pass kiln", OnWorker(() => AttributionProbe.Member(false)));
        Assert.Equal("pass kiln", OnWorker(() => AttributionProbe.Retired(true)));
        // a Kiln handler inside a live mod's entry (the dispatch moved the flow to Kiln's own): Kiln's, not the mod's
        var host = NewMod("host-lamp");
        var outer = ModAttribution.Enter(host);
        try
        {
            ModAttribution.Within(ModAttribution.Outer, null);
            Assert.Equal("pass kiln", OnWorker(() => AttributionProbe.Member(false)));
        }
        finally { ModAttribution.Restore(outer); }
    }

    // On the tick thread Kiln sets CurrentMod around every entry into a mod, so a call there with none comes from Kiln's own
    // code, which clears CurrentMod (not always the flow) around what it registers for itself inside a mod's entry: its own
    // channels and handshake keys (ContentSync.Start, CreativeNet). The flow never names a mod there; the calling code's own
    // load context and a handed delegate still do (a mod's await continuation that a Kiln pump runs inline).
    [Fact]
    public void On_the_tick_thread_with_no_mod_on_it_only_the_mods_own_code_names_it_never_its_flow()
    {
        Backend.TickThread = true;
        var live = NewMod("tick-lamp");
        var flow = ModAttribution.Enter(live);
        try
        {
            Assert.Null(ModContext.CurrentMod);
            Assert.Equal("pass kiln", AttributionProbe.Member(true));   // Kiln's own frame under the mod's flow: Kiln's
            Assert.Equal("pass kiln", AttributionProbe.Member(false));
        }
        finally { ModAttribution.Restore(flow); }
        var alc = new System.Runtime.Loader.AssemblyLoadContext("attribution-tick-mod", isCollectible: true);
        try
        {
            var code = alc.LoadFromAssemblyPath(typeof(AttributionProbe).Assembly.Location);
            ModContext.Remember(code, live);
            var probe = code.GetType(typeof(AttributionProbe).FullName!)!;
            Assert.Equal("pass tick-lamp", (string)probe.GetMethod(nameof(AttributionProbe.Here))!.Invoke(null, [true])!);   // the mod's own code
            Assert.Equal("pass kiln", (string)probe.GetMethod(nameof(AttributionProbe.Here))!.Invoke(null, [false])!);
            var handed = (Delegate)probe.GetMethod(nameof(AttributionProbe.Handler))!.Invoke(null, null)!;
            Assert.Equal("pass tick-lamp", AttributionProbe.WithCode(handed));
            live.Retire();
            Assert.Equal("late tick-lamp", (string)probe.GetMethod(nameof(AttributionProbe.Here))!.Invoke(null, [true])!);
        }
        finally { alc.Unload(); }
    }

    // A Kiln service's own call (the calling assembly, or the handler it hands over, is a service's: Kiln.Chat here) is
    // Kiln's whatever this logical thread descends from: a service that starts at its first use, on a live mod's own thread or
    // in the rest of a gone mod's task, opens its channel as its own (0.2.0-dev.33.23), not as that mod's and not as a late
    // call. Kiln.Api is no service for this: its task runner stands between a mod and the member when the JIT drops the
    // mod's frame, so such a call stays the mod's. A closure of a service's is no proof either: it may hold a mod's delegate.
    [Fact]
    public void A_Kiln_services_own_call_is_Kilns_under_a_live_and_under_a_gone_mods_flow()
    {
        var service = typeof(Commands).Assembly;
        Delegate own = ModCalls.OwnerName, api = ModAttribution.ForgetLogged;
        var captured = AttributionProbe.Handler();
        var live = NewMod("start-lamp");
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.From(service, null)));
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.From(null, own)));
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.From(service, own)));
        Assert.Equal("pass start-lamp", UnderFlowOf(live, () => AttributionProbe.From(typeof(ModContext).Assembly, null)));
        Assert.Equal("pass start-lamp", UnderFlowOf(live, () => AttributionProbe.From(null, api)));
        Assert.Equal("pass start-lamp", UnderFlowOf(live, () => AttributionProbe.From(service, captured)));  // a mod's handler through Kiln
        Assert.Equal("pass start-lamp", UnderFlowOf(live, () => AttributionProbe.From(typeof(CallerAttributionTests).Assembly, own)));  // Kiln's delegate, handed over by a mod
        Assert.Equal("pass start-lamp", As(live, () => AttributionProbe.From(service, own)));  // on the mod's behalf: the mod is on the thread

        live.Retire();
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.From(service, null)));
        Assert.Equal("pass kiln", UnderFlowOf(live, () => AttributionProbe.From(null, own)));
        Assert.Equal("late none", UnderFlowOf(live, () => AttributionProbe.From(typeof(ModContext).Assembly, null)));
        Assert.Equal("late none", UnderFlowOf(live, () => AttributionProbe.From(service, captured)));
        Assert.Equal("late start-lamp", As(live, () => AttributionProbe.From(service, own)));
    }

    // A library's thread or timer that first started inside a call of a mod that uses it carries that mod's flow for good. What
    // the library does there is the library's: it stays when that mod unloads, and it is no late call afterwards (33.23 let it
    // act). The using mod's handler on the library's thread is the using mod's.
    [Fact]
    public void A_librarys_code_on_a_thread_the_mod_that_uses_it_started_is_the_librarys_also_after_that_mod_unloaded()
    {
        ModContext Loaded(ModInfo info) => HostAccess.CreateContext(info, 0x71b1, Path.GetTempPath());
        var library = Loaded(new ModInfo("lib", "lib", "1.0.0", ".") { Exports = ["Lib.Api.dll"] });
        var app = Loaded(new ModInfo("app", "app", "1.0.0", ".") { Dependencies = [new ModDependency("lib", "*", false)] });
        var libraryCode = new System.Runtime.Loader.AssemblyLoadContext("attribution-library", isCollectible: true);
        var appCode = new System.Runtime.Loader.AssemblyLoadContext("attribution-app", isCollectible: true);
        try
        {
            string Call(System.Runtime.Loader.AssemblyLoadContext code, string how, params object[] args) =>
                (string)code.Assemblies.Single().GetType(typeof(AttributionProbe).FullName!)!.GetMethod(how)!.Invoke(null, args)!;
            ModContext.Remember(libraryCode.LoadFromAssemblyPath(typeof(AttributionProbe).Assembly.Location), library);
            ModContext.Remember(appCode.LoadFromAssemblyPath(typeof(AttributionProbe).Assembly.Location), app);

            Assert.Equal("pass lib", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.Here), true)));
            Assert.Equal("pass lib", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.Here), false)));  // its thread alone names the app
            Assert.Equal("pass app", UnderFlowOf(library, () => Call(appCode, nameof(AttributionProbe.Here), false)));  // the app's handler, raised there
            Assert.Equal("pass app", UnderFlowOf(app, () => Call(appCode, nameof(AttributionProbe.Here), false)));

            app.Retire();
            foreach (var calling in new[] { true, false })
            {
                Assert.Equal("pass lib", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.Here), calling)));
                Assert.Equal("pass lib", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.HereRetired), calling)));
            }
            Assert.Equal("pass kiln", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.HerePlain))));  // as on 33.23
            Assert.Equal("late none", UnderFlowOf(app, () => Call(appCode, nameof(AttributionProbe.HerePlain))));  // the gone app's own code
            Assert.Equal("late app", UnderFlowOf(library, () => Call(appCode, nameof(AttributionProbe.Here), false)));

            library.Retire();
            Assert.Equal("late none", UnderFlowOf(app, () => Call(libraryCode, nameof(AttributionProbe.HerePlain))));
            Assert.Equal("late none", UnderFlowOf(library, () => Call(libraryCode, nameof(AttributionProbe.Here), false)));
        }
        finally
        {
            libraryCode.Unload();
            appCode.Unload();
        }
    }
}

/// <summary>Stands in for a Kiln member that files its call under the caller. Its assembly is also loaded again in a
/// collectible load context that names a mod (<see cref="CallerAttributionTests"/>), so code there is that mod's.</summary>
public static class AttributionProbe
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static string Member(bool assembly) =>
        Show(ModContext.TryCaller("Test.Attributed", assembly ? Assembly.GetCallingAssembly() : null, out var c), c);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static string Retired(bool assembly) =>
        Show(ModContext.TryCallerOrRetired("Test.Retired", assembly ? Assembly.GetCallingAssembly() : null, out var c), c);

    internal static string Plain() => Show(ModContext.TryCaller("Test.Plain", out var c), c);

    internal static string From(Assembly? calling, Delegate? code) => Show(ModContext.TryCaller("Test.Attributed", calling, out var c, code), c);

    internal static string WithCode(Delegate code) => Show(ModContext.TryCaller("Test.Attributed", null, out var c, code), c);

    private static string Show(bool passed, ModContext? c) => passed ? $"pass {c?.Info.Id ?? "kiln"}" : $"late {c?.Info.Id ?? "none"}";

    /// <summary>The mod's own code calling the member on this thread.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Here(bool assembly) => Member(assembly) + "";

    /// <summary>As <see cref="Here"/>, a member that keeps its answer for the retired instance.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string HereRetired(bool assembly) => Retired(assembly) + "";

    /// <summary>As <see cref="Here"/>, a member that asks for the mod on the thread alone.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string HerePlain() => Plain() + "";

    /// <summary>A mod's handler: in the copy loaded for a mod, its method is that mod's code.</summary>
    public static Delegate Handler() => new Func<int>(static () => 1);

    /// <summary>The mod's own code on a thread of its own with nothing flowed to it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string OnBareThread(bool assembly)
    {
        var seen = "";
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() => seen = Member(assembly)) { IsBackground = true };
            thread.Start();
        }
        thread.Join();
        return seen;
    }
}
