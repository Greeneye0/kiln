// SPDX-License-Identifier: MIT
// Whose a subscription is (1.0, DECISIONS "Late calls from unloaded mods", decision 3, and "Late calls R6" rule (b)), for
// Events.On and Events.Register ([Subscribe]):
// - code of a mod that unloaded (its thread, a timer, an await: no mod on the thread) gets an inert subscription: nothing is
//   stored, nothing throws, one log line. In 33.23 the bus kept the handler as Kiln's own and ran it for good;
// - the retired instance itself on the thread keeps 33.23's "the mod is unloading";
// - a loaded mod's own thread subscribes as that mod: the handler runs as the mod and goes with its unload;
// - what Kiln's own services subscribe stays Kiln's, also when a service starts on a mod's thread, or on what is left of a
//   mod that unloaded. EventSubscriptionSitesTests (Kiln.Contract.Tests) holds every such place to it.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

/// <summary>Mod code that subscribes: also run from a second copy of this assembly in a mod's own load context, so it uses
/// only types that copy shares with the tests (Kiln's and the runtime's).</summary>
public static class EventsModCode
{
    private static readonly List<string?> Ran = [];

    /// <summary>The mods the handlers of this copy ran as.</summary>
    public static string Seen() => string.Join(",", Ran.Select(m => m ?? "kiln"));

    private static void Handle(ServerStoppingEvent e) => Ran.Add(HostAccess.Current?.Info.Id);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EventSubscription Method() => Events.On<ServerStoppingEvent>(Handle);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EventSubscription Closure()
    {
        var text = new string('x', 3);
        var sub = Events.On<ServerStoppingEvent>(_ => Ran.Add(text), EventPriority.Low);
        GC.KeepAlive(sub);
        return sub;
    }

    /// <summary>A handler of the framework's: only the calling code says whose the call is.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EventSubscription FrameworksHandler(List<KilnEvent> into)
    {
        var sub = Events.On<KilnEvent>(into.Add, EventPriority.Monitor);
        GC.KeepAlive(sub);
        return sub;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IReadOnlyList<EventSubscription> Attributes()
    {
        var subs = Events.Register(typeof(EventsModHandlers));
        GC.KeepAlive(subs);
        return subs;
    }

    public static object NewTarget() => new EventsModTarget();

    /// <summary>All of it, as a late call makes it.</summary>
    public static void Everything()
    {
        Method();
        Closure();
        FrameworksHandler([]);
        Attributes();
        Events.Register(NewTarget());
    }

    /// <summary><paramref name="method"/> on a thread of the mod's own that carries nothing of any Kiln callback.</summary>
    public static object? OnBareThread(string method, params object?[] args)
    {
        object? made = null;
        Exception? error = null;
        Thread thread;
        using (ExecutionContext.SuppressFlow())
        {
            thread = new Thread(() =>
            {
                try { made = typeof(EventsModCode).GetMethod(method)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null); }
                catch (Exception e) { error = e; }
            }) { IsBackground = true };
            thread.Start();
        }
        thread.Join();
        return error ?? made;
    }
}

public static class EventsModHandlers
{
    [Subscribe]
    private static void OnStopping(ServerStoppingEvent e) { }
}

public sealed class EventsModTarget
{
    [Subscribe]
    private void OnStopping(ServerStoppingEvent e) { }
}

public sealed class NeedsProducerEvent : KilnEvent;

public sealed class EventsLateCallTests : KilnTest
{
    private readonly List<AssemblyLoadContext> _loads = [];

    public EventsLateCallTests()
    {
        ModAttribution.ForgetLogged();
        Events.Reset();  // the first test of the process starts Kiln.Chat (KilnTest resets its console), which subscribes
    }

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        Events.Reset();
        base.Dispose();
        foreach (var load in _loads) load.Unload();
    }

    /// <summary><see cref="EventsModCode"/> as <paramref name="mod"/>'s own code.</summary>
    private Type CodeOf(ModContext mod)
    {
        var load = new AssemblyLoadContext("events-" + mod.Info.Id, isCollectible: true);
        _loads.Add(load);
        var code = load.LoadFromAssemblyPath(typeof(EventsModCode).Assembly.Location);
        ModContext.Remember(code, mod);
        return code.GetType(typeof(EventsModCode).FullName!)!;
    }

    private static object? Call(Type code, string method, params object?[] args) =>
        code.GetMethod(method)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null);

    private static object? Bare(Type code, string method, params object?[] args) => Call(code, nameof(EventsModCode.OnBareThread), method, args);

    private static void OnWorker(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) throw new AggregateException(error);
    }

    private static void UnderFlowOf(ModContext mod, Action body)
    {
        var flow = ModAttribution.Enter(mod);
        try { OnWorker(body); }
        finally { ModAttribution.Restore(flow); }
    }

    private static string Listed() => string.Join(",", Events.Subscriptions.OrderBy(s => s.Order).Select(s => $"{s.Owner}:{s.Type.Name}"));

    public static TheoryData<string> Members => new("On", "OnFiltered", "Register", "RegisterType");

    private static object Subscribe(string member) => member switch
    {
        "On" => Events.On<PingEvent>(_ => { }),
        "OnFiltered" => Events.On<PingEvent>(_ => { }, new EventFilter()),
        "Register" => Events.Register(new EventsModTarget()),
        _ => Events.Register(typeof(EventsModHandlers)),
    };

    // ---- code of a mod that unloaded ----

    [Theory]
    [MemberData(nameof(Members))]
    public void The_retired_instance_keeps_33_23s_throw_and_a_late_call_gets_an_inert_answer(string member)
    {
        var api = member.StartsWith("On") ? "Events.On" : "Events.Register";
        var mod = NewMod("gone");
        using var kilns = Events.On<PingEvent>(_ => { });
        // the instance on the thread, on the tick and on a worker: 33.23's refusal, unlogged
        var thrown = new List<string>();
        LateCalls.LateCall(mod, () =>
        {
            var e = Assert.Throws<InvalidOperationException>(() => Subscribe(member));
            lock (thrown) thrown.Add(e.Message);
        }, Listed, LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Equal(["the mod is unloading", "the mod is unloading"], thrown);
        Assert.False(Backend.Logged("after the mod unloaded"));
        // its thread, a timer, an await: no throw, nothing on the bus, a dead answer, said once
        var answers = new List<object>();
        void Late() { var a = Subscribe(member); lock (answers) answers.Add(a); }
        LateCalls.LateCall(mod, Late, Listed, LateCallShapes.NullUnderFlow);
        LateCalls.LateCall(mod, Late, Listed, LateCallShapes.NullUnderFlow);
        Assert.Equal(2, answers.Count);
        foreach (var answer in answers)
        {
            if (answer is not EventSubscription sub)
            {
                Assert.Empty((IReadOnlyList<EventSubscription>)answer);
                continue;
            }
            Assert.False(sub.Active);
            Assert.Equal(typeof(PingEvent), sub.Type);
            Assert.Equal("gone", sub.Owner);
            Assert.Equal(0, sub.Stats.Calls);
            sub.Dispose();
            sub.Dispose();
        }
        Assert.Single(Backend.Lines, l => l.Contains($"gone: {api} was called after the mod unloaded, so it did nothing"));
        Assert.True(kilns.Active);
    }

    [Fact]
    public void A_late_call_is_known_by_its_code_where_its_thread_says_nothing()
    {
        var mod = NewMod("bare");
        var code = CodeOf(mod);
        mod.Retire();
        Backend.TickThread = false;
        foreach (var (method, args) in new (string, object?[])[]
                 {
                     (nameof(EventsModCode.Method), []), (nameof(EventsModCode.Closure), []),
                     (nameof(EventsModCode.FrameworksHandler), [new List<KilnEvent>()]),
                 })
            Assert.False(Assert.IsType<EventSubscription>(Bare(code, method, args)).Active);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<EventSubscription>>(Bare(code, nameof(EventsModCode.Attributes))));
        Assert.Equal("", Listed());
    }

    [Fact]
    public void A_late_call_leaves_nothing_of_the_mod_behind()
    {
        var left = LateCalls.FromModCode(() => HostAccess.CreateContext(new ModInfo("collect", "collect", "1", Root), 900, Root),
            typeof(EventsModCode), nameof(EventsModCode.Everything), LateCallShapes.NullUnderFlow);
        Assert.Equal("", Listed());
        Assert.True(LateCalls.Collected(left));
    }

    [Fact]
    public void An_event_that_is_not_produced_here_refuses_a_loaded_mods_thread_and_not_a_late_call()
    {
        EventProducers.Register(typeof(NeedsProducerEvent), "test.no-such-row");
        try
        {
            var mod = NewMod("producerless");
            LateCalls.LateCall(mod, () => Events.On<NeedsProducerEvent>(_ => { }), Listed, LateCallShapes.NullUnderFlow);
            // a loaded mod is refused by name from its own thread too, as in 33.23, and nothing stays
            var live = NewMod("asking");
            Backend.TickThread = false;
            UnderFlowOf(live, () => Assert.Throws<KilnUnavailableException>(() => Events.On<NeedsProducerEvent>(_ => { })));
            Assert.Equal("", Listed());
        }
        finally { EventProducers.Forget(typeof(NeedsProducerEvent)); }
    }

    [Fact]
    public void A_boot_authors_code_after_its_OnBoot_gets_an_inert_answer()
    {
        var author = NewMod("author");
        author.EndBoot();
        Assert.False(As(author, () => Events.On<PingEvent>(_ => { })).Active);
        UnderFlowOf(author, () => Assert.False(Events.On<PingEvent>(_ => { }).Active));
        Assert.Equal("", Listed());
        Assert.True(Backend.Logged("author: Events.On was called after its OnBoot returned, so it did nothing"));
    }

    // ---- a loaded mod's own thread ----

    [Fact]
    public void A_loaded_mods_own_thread_subscribes_as_the_mod_and_its_unload_takes_it_back()
    {
        var mod = NewMod("threads");
        var code = CodeOf(mod);
        Backend.TickThread = false;
        EventSubscription? plain = null, filtered = null;
        string? ranAs = null;
        UnderFlowOf(mod, () =>
        {
            plain = Events.On<PingEvent>(_ => ranAs = HostAccess.Current?.Info.Id);
            filtered = Events.On<PingEvent>(_ => { }, new EventFilter());
            Assert.Single(Events.Register(new EventsModTarget()));
        });
        // a thread that carries nothing: the code says whose it is
        var method = Assert.IsType<EventSubscription>(Bare(code, nameof(EventsModCode.Method)));
        var closure = Assert.IsType<EventSubscription>(Bare(code, nameof(EventsModCode.Closure)));
        var frameworks = Assert.IsType<EventSubscription>(Bare(code, nameof(EventsModCode.FrameworksHandler), new List<KilnEvent>()));
        var attributes = Assert.IsAssignableFrom<IReadOnlyList<EventSubscription>>(Bare(code, nameof(EventsModCode.Attributes)));
        EventSubscription[] all = [plain!, filtered!, method, closure, frameworks, .. attributes];
        Assert.All(all, s => Assert.Equal(("threads", true), (s.Owner, s.Active)));
        Assert.All(Events.Subscriptions, s => Assert.Same(mod, s.Mod));
        Backend.TickThread = true;
        Events.Post(new PingEvent());
        Events.Post(new ServerStoppingEvent(1, "test"));
        Assert.Equal("threads", ranAs);
        Assert.Equal("threads,xxx", (string)Call(code, nameof(EventsModCode.Seen))!);
        mod.Retire();
        Assert.All(all, s => Assert.False(s.Active));
        Assert.Equal("", Listed());
        Assert.False(Backend.Logged("could not tell which mod called it"));
    }

    [Fact]
    public void On_the_tick_with_no_mod_named_the_code_says_whose_it_is_and_the_flow_does_not()
    {
        var mod = NewMod("ticked");
        var code = CodeOf(mod);
        Assert.Equal("ticked", ((EventSubscription)Call(code, nameof(EventsModCode.Method))!).Owner);
        // Kiln registers a mod's object for it: the object's mod, not Kiln
        Assert.Equal("ticked", Assert.Single(Events.Register(Call(code, nameof(EventsModCode.NewTarget))!)).Owner);
        // Kiln's code there clears the thread's mod, not always the flow, around what is its own
        var flow = ModAttribution.Enter(mod);
        try { Assert.Equal("kiln", Events.On<PingEvent>(_ => { }).Owner); }
        finally { ModAttribution.Restore(flow); }
    }

    [Fact]
    public void A_loaded_mods_code_on_a_thread_an_unloaded_mod_left_subscribes_as_itself()
    {
        var gone = NewMod("leftathread");
        var live = NewMod("usesit");
        var code = CodeOf(live);
        gone.Retire();
        foreach (var tick in new[] { true, false })
        {
            Backend.TickThread = tick;
            UnderFlowOf(gone, () =>
            {
                foreach (var made in new[] { nameof(EventsModCode.Method), nameof(EventsModCode.Closure) })
                    Assert.Equal(("usesit", true), (((EventSubscription)Call(code, made)!).Owner, ((EventSubscription)Call(code, made)!).Active));
                Assert.Equal("usesit", ((EventSubscription)Call(code, nameof(EventsModCode.FrameworksHandler), new List<KilnEvent>())!).Owner);
                Assert.Equal("usesit", Assert.Single((IReadOnlyList<EventSubscription>)Call(code, nameof(EventsModCode.Attributes))!).Owner);
            });
        }
        Assert.False(Backend.Logged("after the mod unloaded"));
        live.Retire();
        Assert.Equal("", Listed());
    }

    [Fact]
    public void Handing_a_mods_object_over_in_another_mods_call_files_it_under_the_mod_on_the_thread()
    {
        var a = NewMod("moda");
        var b = NewMod("modb");
        var target = Call(CodeOf(a), nameof(EventsModCode.NewTarget))!;
        Assert.Equal("modb", Assert.Single(As(b, () => Events.Register(target))).Owner);  // as in 33.23
    }

    [Fact]
    public void Order_priority_and_Kilns_first_place_do_not_depend_on_the_thread()
    {
        var a = NewMod("ordera");
        var b = NewMod("orderb");
        var ran = new List<string>();
        As(a, () => Events.On<PingEvent>(_ => ran.Add("a1")));
        Backend.TickThread = false;
        UnderFlowOf(b, () =>
        {
            Events.On<PingEvent>(_ => ran.Add("b"));
            Events.On<PingEvent>(_ => ran.Add("b high"), EventPriority.Highest);
        });
        Backend.TickThread = true;
        As(a, () => Events.On<PingEvent>(_ => ran.Add("a2")));
        var first = Events.OnBeforeMods<PingEvent>(_ => ran.Add("kiln"));
        Events.Post(new PingEvent());
        Assert.Equal(["kiln", "b high", "a1", "b", "a2"], ran);
        Assert.Equal("kiln", first.Owner);
    }

    /// <summary>The bus's own step after it read whose call it is, for a mod that unloaded in between.</summary>
    private static EventSubscription AddFor(ModContext mod) =>
        (EventSubscription)typeof(Events).GetMethod("Add", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null,
            ["Events.On", mod, typeof(PingEvent), (Action<PingEvent>)(_ => { }), EventPriority.Normal, false, (Action<object>)(_ => { }), null, null, false], null)!;

    [Fact]
    public void A_mod_that_unloads_while_its_own_thread_subscribes_is_not_thrown_at()
    {
        var mod = NewMod("midcall");
        mod.Retire();
        Backend.TickThread = false;
        EventSubscription? sub = null;
        // on a thread, a timer or after an await nobody catches it and the process ends (33.23 did not throw there)
        UnderFlowOf(mod, () => sub = AddFor(mod));
        Assert.Equal(("midcall", false), (sub!.Owner, sub.Active));
        Assert.Equal("", Listed());
        Assert.Equal(0, mod.RetiringHandlers);
        // with the instance on the thread: 33.23's refusal
        Assert.Equal("the mod is unloading", Assert.Throws<InvalidOperationException>(() => As(mod, () => AddFor(mod))).Message);
        Assert.Equal("", Listed());
    }

    [Fact]
    public void An_unload_that_races_the_mods_own_thread_never_misses_a_subscription()
    {
        Backend.TickThread = false;  // the worker is not the tick thread, so its flow says whose it is
        for (var i = 0; i < 400; i++)
        {
            var mod = NewMod("racing" + i);
            using var started = new ManualResetEventSlim();
            Exception? thrown = null;
            var flow = ModAttribution.Enter(mod);
            var worker = new Thread(() =>
            {
                try
                {
                    for (var n = 0; n < 2000; n++)
                    {
                        var active = n % 2 == 0 ? Events.On<PingEvent>(static _ => { }).Active : Events.Register(new EventsModTarget()) is [{ Active: true }];
                        started.Set();
                        if (!active) break;
                    }
                }
                catch (Exception e)
                {
                    thrown = e;  // unhandled on a thread it ends the process
                    started.Set();
                }
            }) { IsBackground = true };
            worker.Start();
            ModAttribution.Restore(flow);
            Assert.True(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            mod.Retire();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
            Assert.Null(thrown);
            Assert.Equal("", Listed());
            Assert.Equal(0, mod.RetiringHandlers);
        }
    }

    // ---- shapes that try to break the owner order ----

    /// <summary>A handler the runtime or an expression compiler made: no mod's assembly holds it.</summary>
    private static Action<PingEvent> Compiled(List<string> ran)
    {
        var e = System.Linq.Expressions.Expression.Parameter(typeof(PingEvent));
        return System.Linq.Expressions.Expression.Lambda<Action<PingEvent>>(System.Linq.Expressions.Expression.Call(
            System.Linq.Expressions.Expression.Constant(ran), typeof(List<string>).GetMethod("Add")!, System.Linq.Expressions.Expression.Constant("ran")), e).Compile();
    }

    [Fact]
    public void A_handler_no_assembly_holds_is_the_mods_whose_thread_subscribes_it()
    {
        var mod = NewMod("compiles");
        var ran = new List<string>();
        Backend.TickThread = false;
        EventSubscription? compiled = null, reflected = null;
        UnderFlowOf(mod, () =>
        {
            compiled = Events.On(Compiled(ran));
            // On itself called by reflection: the runtime's assembly calls it
            reflected = (EventSubscription)typeof(Events).GetMethods().Single(m => m.Name == "On" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType == typeof(EventPriority))
                .MakeGenericMethod(typeof(PingEvent)).Invoke(null, [Compiled(ran), EventPriority.Normal, false])!;
        });
        Assert.Equal(("compiles", "compiles"), (compiled!.Owner, reflected!.Owner));
        Backend.TickThread = true;
        Events.Post(new PingEvent());
        Assert.Equal(["ran", "ran"], ran);
        mod.Retire();
        Assert.False(compiled.Active || reflected.Active);
        Backend.TickThread = false;
        // and what is left of it afterwards subscribes nothing
        UnderFlowOf(mod, () => Assert.False(Events.On(Compiled(ran)).Active));
        Assert.Equal("", Listed());
    }

    [Fact]
    public void One_delegate_subscribed_by_two_mods_is_two_subscriptions_that_go_one_by_one()
    {
        var a = NewMod("sharea");
        var b = NewMod("shareb");
        var ran = new List<string?>();
        Action<PingEvent> shared = _ => ran.Add(HostAccess.Current?.Info.Id);
        Backend.TickThread = false;
        EventSubscription? first = null, second = null;
        UnderFlowOf(a, () => first = Events.On(shared));
        UnderFlowOf(b, () => second = Events.On(shared));
        Backend.TickThread = true;
        Events.Post(new PingEvent());
        Assert.Equal(["sharea", "shareb"], ran);
        first!.Dispose();
        first.Dispose();
        Assert.True(second!.Active);
        Assert.Equal("shareb:PingEvent", Listed());
        a.Retire();
        Assert.True(second.Active);
        b.Retire();
        Assert.Equal("", Listed());
    }

    [Fact]
    public void A_handler_that_ends_itself_and_a_mod_that_goes_inside_its_own_handler_leave_nothing()
    {
        var mod = NewMod("oncea");
        var ran = 0;
        Backend.TickThread = false;
        EventSubscription? once = null;
        UnderFlowOf(mod, () => once = Events.On<PingEvent>(_ => { ran++; once!.Dispose(); }));
        Backend.TickThread = true;
        Events.Post(new PingEvent());
        Events.Post(new PingEvent());
        Assert.Equal((1, ""), (ran, Listed()));
        // the unload begins inside the mod's own handler: what it subscribes then is refused as in 33.23, and nothing stays
        var thrown = "";
        Backend.TickThread = false;
        UnderFlowOf(mod, () => Events.On<PingEvent>(_ =>
        {
            mod.Retire();
            try { Events.On<PingEvent>(_ => ran++); }
            catch (InvalidOperationException e) { thrown = e.Message; }
        }));
        Backend.TickThread = true;
        Events.Post(new PingEvent());
        Assert.Equal(("the mod is unloading", 1, ""), (thrown, ran, Listed()));
    }

    [Fact]
    public void The_next_load_subscribes_as_itself_while_the_last_ones_thread_still_runs()
    {
        var old = NewMod("reloads");
        var next = NewMod("reloads");
        old.Retire();
        Backend.TickThread = false;
        UnderFlowOf(old, () => Assert.False(Events.On<PingEvent>(_ => { }).Active));
        EventSubscription? made = null;
        UnderFlowOf(next, () => made = Events.On<PingEvent>(_ => { }));
        Assert.Same(next, made!.Mod);
        UnderFlowOf(old, () => Assert.False(Events.On<PingEvent>(_ => { }).Active));
        Assert.True(made.Active);
        Assert.Equal("reloads:PingEvent", Listed());
    }

    // ---- Kiln's own ----

    // Kiln.Players' reply pump: started by the first call that needs it, its handler captures the object it made.
    private static void StartAService() =>
        typeof(Players).Assembly.GetType("Kiln.RespawnChoiceReplies", throwOnError: true)!
            .GetMethod("Start", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, null, null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_a_service_subscribes_when_it_starts_on_a_mods_thread_is_Kilns_for_good(bool gone)
    {
        var mod = NewMod("starter");
        Backend.TickThread = false;
        if (gone) mod.Retire();
        UnderFlowOf(mod, StartAService);
        var sub = Assert.Single(Events.Subscriptions, s => s.Type == typeof(ServerStoppingEvent));
        Assert.Equal(("kiln", true), (sub.Owner, sub.Active));
        Assert.Null(sub.Mod);
        mod.Retire();
        Assert.True(sub.Active);
        Assert.False(Backend.Logged("after the mod unloaded"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_a_service_subscribes_when_it_starts_inside_a_mods_call_is_Kilns_for_good(bool gone)
    {
        var mod = NewMod("caller");
        if (gone) mod.Retire();  // the dead instance still on the thread
        As(mod, StartAService);
        var sub = Assert.Single(Events.Subscriptions, s => s.Type == typeof(ServerStoppingEvent));
        Assert.Equal(("kiln", true), (sub.Owner, sub.Active));
        mod.Retire();
        Assert.True(sub.Active);
        var ran = sub.Stats.Calls;
        Events.Post(new ServerStoppingEvent(1, "test"));
        Assert.Equal(ran + 1, sub.Stats.Calls);  // for everyone else, after the unload
    }

    [Fact]
    public void Kilns_first_place_stays_Kilns_on_what_is_left_of_an_unloaded_mod()
    {
        var mod = NewMod("firstgone");
        mod.Retire();
        EventSubscription? first = null;
        UnderFlowOf(mod, () => first = Events.OnBeforeMods<PingEvent>(_ => { }));
        Assert.Equal(("kiln", true), (first!.Owner, first.Active));
    }
}
