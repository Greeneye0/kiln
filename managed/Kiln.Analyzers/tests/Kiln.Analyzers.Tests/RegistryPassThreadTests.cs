// SPDX-License-Identifier: MIT
using Xunit;
using static Kiln.Analyzers.Tests.Harness;

namespace Kiln.Analyzers.Tests;

/// <summary>KILN101 inside <c>Mod.OnRegistry</c> (owner 2026-11-27, review of LOOT-2 finding 8): the pass may run off the
/// tick when the mod declares the GameStart entry point (also by default: no [RegistryEntryPoints] on a real override) or
/// calls <c>Registries.Reauthor</c> anywhere in its compilation. A mod with neither stays as before. The tests compile against
/// the real Kiln.Api and Kiln.Registry, not name look-alikes.</summary>
public sealed class RegistryPassThreadTests
{
    private static readonly TickThreadAnalyzer A = new();

    [Fact]
    public async Task A_pass_at_GameStart_by_default_reports_a_tick_thread_call()
    {
        var d = await Run(A, """
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x");
            }
            """);
        Ids(d, "KILN101");
        var m = d[0].GetMessage();
        Assert.Equal("Broadcast", d[0].At());
        Assert.Contains("may run off", m);
        Assert.Contains("GameStart", m);
        Assert.Contains("data-stage thread", m);
        Assert.Contains("drops the mod's GameStart edits", m);
        Assert.DoesNotContain("Scheduler.Post", m);
    }

    [Fact]
    public async Task A_declared_GameStart_point_reports_too()
    {
        var d = await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    Chat.Broadcast("x");
                }
            }
            """);
        Ids(d, "KILN101");
        Assert.Contains("GameStart", d[0].GetMessage());
    }

    [Fact]
    public async Task A_mod_that_calls_Reauthor_reports_a_tick_thread_call_in_its_WorldLoad_pass()
    {
        var d = await Run(A, """
            using Kiln.Registry;
            [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnLoad() => Context.Tick.Pre += (in TickInfo t) => Registries.Reauthor();
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint != RegistryEntryPoint.WorldLoad) return;
                    Chat.Broadcast("x");
                }
            }
            """);
        Ids(d, "KILN101");
        var m = d[0].GetMessage();
        Assert.Contains("may run off", m);
        Assert.Contains("Registries.Reauthor", m);
        Assert.Contains("worker thread of Kiln's", m);
        Assert.Contains("moves", m);
        Assert.Contains("world tick", m);
        Assert.DoesNotContain("GameStart", m);
    }

    [Fact]
    public async Task Reauthor_in_another_type_of_the_mod_counts()
    {
        var d = await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x");
            }
            public static class Requests
            {
                public static void Again() => Kiln.Registry.Registries.Reauthor();
            }
            """);
        Ids(d, "KILN101");
        Assert.Contains("Registries.Reauthor", d[0].GetMessage());
    }

    [Fact]
    public async Task A_mod_with_neither_stays_quiet()
    {
        Ids(await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.WorldLoad | RegistryEntryPoint.ModLoad | RegistryEntryPoint.HotReload)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    Chat.Broadcast("x");
                    Kiln.Registry.Registries.For(context).Alter(stage => Chat.Broadcast("y"));
                }
            }
            """));
    }

    [Fact]
    public async Task Reauthor_without_a_WorldLoad_point_has_no_off_tick_pass()
    {
        // Registries.Reauthor authors the WorldLoad point only (it refuses a mod without one)
        Ids(await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.ModLoad)]
            public sealed class M : Mod
            {
                public override void OnLoad() => Kiln.Registry.Registries.Reauthor();
                public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x");
            }
            """));
    }

    [Fact]
    public async Task A_check_of_the_entry_point_that_leaves_GameStart_out_keeps_the_call_quiet()
    {
        Ids(await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint == RegistryEntryPoint.WorldLoad) Chat.Broadcast("a");
                    if (context.EntryPoint is RegistryEntryPoint.WorldLoad or RegistryEntryPoint.ModLoad) { Chat.Broadcast("b"); }
                    if (context.EntryPoint == RegistryEntryPoint.GameStart) { } else Chat.Broadcast("c");
                    _ = context.EntryPoint != RegistryEntryPoint.GameStart && Chat.Broadcast("d") > 0;
                    switch (context.EntryPoint)
                    {
                        case RegistryEntryPoint.GameStart: break;
                        case RegistryEntryPoint.WorldLoad: Chat.Broadcast("e"); break;
                    }
                    if (context.EntryPoint == RegistryEntryPoint.GameStart) return;
                    Chat.Broadcast("f");
                    Kiln.Registry.Registries.For(context).Alter(stage => Chat.Broadcast("g"));
                }
            }
            """));
    }

    [Fact]
    public async Task A_check_that_keeps_GameStart_in_still_reports()
    {
        var d = await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                bool _on;
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint == RegistryEntryPoint.GameStart) Chat.Broadcast("a");
                    if (_on) Chat.Broadcast("b");
                    switch (context.EntryPoint)
                    {
                        case RegistryEntryPoint.WorldLoad: break;
                        default: Chat.Broadcast("c"); break;
                    }
                    if (context.EntryPoint == RegistryEntryPoint.WorldLoad) return;
                    Chat.Broadcast("d");
                }
            }
            """);
        Ids(d, "KILN101", "KILN101", "KILN101", "KILN101");
    }

    [Fact]
    public async Task With_Reauthor_a_WorldLoad_check_still_reports()
    {
        var d = await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad | RegistryEntryPoint.ModLoad)]
            public sealed class M : Mod
            {
                public override void OnLoad() => Kiln.Registry.Registries.Reauthor();
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint == RegistryEntryPoint.WorldLoad) Chat.Broadcast("a");
                    if (context.EntryPoint == RegistryEntryPoint.ModLoad) Chat.Broadcast("on the tick");
                    Chat.Broadcast("both");
                }
            }
            """);
        Ids(d, "KILN101", "KILN101");
        Assert.Contains("Registries.Reauthor", d[0].GetMessage());
        Assert.DoesNotContain("GameStart", d[0].GetMessage());
        Assert.Contains("GameStart", d[1].GetMessage());
        Assert.Contains("Registries.Reauthor", d[1].GetMessage());
    }

    [Fact]
    public async Task The_stage_callbacks_run_in_the_pass()
    {
        var d = await Run(A, """
            using Kiln.Registry;
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    var registry = Registries.For(context);
                    registry.Alter(stage => Chat.Broadcast("a"));
                    registry.Final(stage => { foreach (var x in new[] { 1 }.Select(i => i)) Chat.Broadcast("b"); });
                }
            }
            """);
        Ids(d, "KILN101", "KILN101");
        Assert.Contains("GameStart", d[0].GetMessage());
    }

    // TM2 (beta 1's API shape x OWNER-CALLS): the entry class is Registries since 0.2.0-dev.32. Its Change and Read take a lambda
    // that is no stage callback: Kiln runs it later on the world tick, never in the pass, as Registry's did before. The calls
    // themselves are tick-thread only ([TickThreadOnly]), so a pass that makes them gets KILN101 for each call, never for the
    // lambdas' bodies
    [Fact]
    public async Task A_Registries_Change_or_Read_lambda_is_no_stage_callback()
    {
        var d = await Run(A, """
            using Kiln.Registry;
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    Registries.Read(stage => Chat.Broadcast("r"));
                    Registries.Change(stage => Chat.Broadcast("c"));
                }
            }
            """);
        Ids(d, "KILN101", "KILN101");
        Assert.Contains("'Registries.Read'", d[0].GetMessage());
        Assert.Contains("'Registries.Change'", d[1].GetMessage());
        Assert.DoesNotContain(d, x => x.GetMessage().Contains("Chat.Broadcast"));
    }

    [Fact]
    public async Task Work_the_pass_starts_elsewhere_keeps_its_own_thread()
    {
        var d = await Run(A, """
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    Task.Run(() => Chat.Broadcast("a"));
                    if (Game.IsTickThread) Chat.Broadcast("guarded");
                }
            }
            """);
        Ids(d, "KILN101");
        Assert.Contains("Task.Run", d[0].GetMessage());
        Assert.Contains("Scheduler.Post", d[0].GetMessage());
    }

    [Fact]
    public async Task An_inherited_override_takes_the_points_of_the_concrete_mod()
    {
        Ids(await Run(A, """
            public abstract class Base : Mod { public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x"); }
            [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
            public sealed class M : Base { }
            """));
        Ids(await Run(A, """
            public abstract class Base : Mod { public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x"); }
            public sealed class M : Base { }
            """), "KILN101");
    }

    [Fact]
    public async Task A_generic_base_s_override_takes_the_points_of_the_concrete_mod()
    {
        // review of OWNER-CALLS: M : Base<int> is a Base<T> (its constructed type), so its [RegistryEntryPoints] decide, as at run time
        Ids(await Run(A, """
            public abstract class Base<T> : Mod { public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x"); }
            [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
            public sealed class M : Base<int> { }
            """));
        Ids(await Run(A, """
            public abstract class Base<T> : Mod { public override void OnRegistry(RegistryContext context) => Chat.Broadcast("x"); }
            [RegistryEntryPoints(RegistryEntryPoint.GameStart)]
            public sealed class M : Base<int> { }
            """), "KILN101");
    }

    [Fact]
    public async Task The_Scheduler_Post_fix_is_not_offered_in_a_pass()
    {
        Assert.Empty(await Titles(A, new TickThreadCodeFix(), """
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    Chat.Broadcast("x");
                }
            }
            """));
    }

    [Fact]
    public async Task Config_read_in_a_pass_comes_from_its_inputs_and_stays_quiet()
    {
        // review of OWNER-CALLS: inside OnRegistry Kiln serves Config.Register, Config.RegisterWorld and Mod.WorldConfig from
        // the pass's input snapshot (`if (RegistryContext.Current is ...) return ...`), on the pass's thread: the samples'
        // pattern (RegistryEdits, SpellRegistry: `Config.Register<Settings>().Value` in a GameStart pass) is no tick-thread call
        Ids(await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public sealed class Settings { public int Stack { get; set; } = 1; }
                public override void OnRegistry(RegistryContext context)
                {
                    var a = Config.Register<Settings>().Value.Stack;
                    var b = Config.RegisterWorld<Settings>().Value.Stack;
                    var c = WorldConfig<Settings>().Value.Stack;
                    Kiln.Registry.Registries.For(context).Alter(stage => _ = Config.Register<Settings>(ConfigKind.Server).Value);
                }
            }
            """));
        // outside a pass it is still the tick thread's (Task.Run from the pass: KILN101, as before)
        var d = await Run(A, """
            public sealed class M : Mod
            {
                public sealed class Settings { public int Stack { get; set; } = 1; }
                public override void OnRegistry(RegistryContext context) => Task.Run(() => Config.Register<Settings>());
            }
            """);
        Ids(d, "KILN101");
        Assert.Contains("Task.Run", d[0].GetMessage());
    }

    [Fact]
    public async Task A_local_function_takes_the_entry_point_checks_around_its_calls()
    {
        // review of OWNER-CALLS: a local function runs where it is called (analyzers.md), so the checks of context.EntryPoint
        // around its calls narrow it as they narrow the call's own code
        Ids(await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint == RegistryEntryPoint.WorldLoad) Greet();
                    if (context.EntryPoint == RegistryEntryPoint.GameStart) return;
                    Greet();
                    Kiln.Registry.Registries.For(context).Alter(stage => Greet());
                    void Greet() => Chat.Broadcast("x");
                }
            }
            """));
        // one call that can run at GameStart is enough: reported in the local function, with the GameStart text
        var d = await Run(A, """
            [RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context)
                {
                    if (context.EntryPoint == RegistryEntryPoint.WorldLoad) Greet();
                    Greet();
                    void Greet() => Chat.Broadcast("x");
                }
            }
            """);
        Ids(d, "KILN101");
        Assert.Contains("GameStart", d[0].GetMessage());
    }

    [Fact]
    public async Task Other_rules_keep_their_view_of_a_pass()
    {
        // KILN105 still reports a blocking call in a stage callback as a game thread's (the rule is KILN101's only)
        var d = await Run(new BlockingAnalyzer(), """
            public sealed class M : Mod
            {
                public override void OnRegistry(RegistryContext context) =>
                    Kiln.Registry.Registries.For(context).Alter(stage => Thread.Sleep(1));
            }
            """);
        Ids(d, "KILN105");
    }
}
