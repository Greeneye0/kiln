// SPDX-License-Identifier: MIT
// R6 (DECISIONS 12-21 "Late calls R6", rule (b), and the late-call plan's decision 3) for Kiln.Chat's command registrations:
// - the retired instance's own call (Kiln running the mod's code as it unloads: the instance on the thread, on the tick or a
//   worker) makes 0.2.0-dev.33.23's checks and gets their throws (a name another mod holds), then registers nothing, no
//   permission node either, logged once (For R6 C1, C2);
// - a live mod's call from its own thread, a timer or an await (no mod on the thread) is the mod's: its unload removes the
//   command, its admin check goes with it, and it can unregister only its own commands (before, it was Kiln's own call).
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ChatRetiredAndOwnThreadTests : KilnTest
{
    public ChatRetiredAndOwnThreadTests() => ModAttribution.ForgetLogged();

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        base.Dispose();
    }

    private static class HeldMethods
    {
        [Command("heldcmd")]
        public static void Run(CommandContext c) => c.Reply("ran");
    }

    private static class FreeMethods
    {
        [Command("freemethods")]
        public static void Run(CommandContext c) => c.Reply("ran");

        [Command("freemethods strict", Permission = CommandPermission.Admin)]
        public static void Strict(CommandContext c) => c.Reply("strict");
    }

    [Fact]
    public void The_retired_instance_gets_33_23s_conflict_throws_and_then_registers_nothing()
    {
        var holder = NewMod("holder");
        using var held = As(holder, () => Commands.Register("heldcmd", _ => { }, aliases: "heldalias"));
        var old = NewMod("oldcmd");
        var thrown = new List<string>();
        void Try(Action register)
        {
            try { register(); }
            catch (InvalidOperationException e) { lock (thrown) thrown.Add(e.Message); }
        }
        // the retired instance on the tick and on a worker: each registration of a held name throws as in 33.23
        LateCalls.LateCall(old, () =>
        {
            Try(() => Commands.Register("heldcmd", _ => { }));
            Try(() => Commands.Register("mine", _ => { }, aliases: "heldalias"));
            Try(() => Commands.Register(Commands.Literal("heldcmd").Executes(c => c.Reply("x"))));
            Try(() => Commands.RegisterAll(typeof(HeldMethods)));
        }, () => (Commands.Find("heldcmd")?.Owner, Commands.Find("mine")?.Owner), LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Equal(8, thrown.Count);
        Assert.All(thrown, m => Assert.StartsWith("command 'held", m));
        Assert.All(thrown, m => Assert.EndsWith("is already registered by holder", m));
        // past the checks: nothing registered, no permission node, an empty list; logged once
        var answers = new List<int>();
        LateCalls.LateCall(old, () =>
        {
            using (Commands.Register("oldfree", _ => { })) { }
            using (Commands.Register(Commands.Literal("oldtyped").Then(Commands.Literal("sub").Requires(CommandPermission.Admin).Executes(c => c.Reply("s"))))) { }
            lock (answers) answers.Add(Commands.RegisterAll(typeof(FreeMethods)).Count);
        }, () => (Commands.Find("oldfree")?.Owner, Commands.Find("oldtyped")?.Owner, Commands.Find("freemethods")?.Owner));
        Assert.Equal([0, 0, 0], answers);
        Assert.Null(Permissions.Find("oldcmd.command.oldtyped.sub"));
        Assert.Null(Permissions.Find("oldcmd.command.freemethods.strict"));
        Assert.True(Backend.Logged("oldcmd: Commands.Register was called after the mod unloaded, so it did nothing"));
        Assert.True(Backend.Logged("oldcmd: Commands.RegisterAll was called after the mod unloaded, so it did nothing"));
        Assert.Equal("holder", Commands.Find("heldcmd")?.Owner);
    }

    [Fact]
    public void A_live_mods_commands_and_admin_check_from_its_own_thread_are_its_own()
    {
        Backend.TickThread = false;  // the shapes below run off the tick
        var other = NewMod("othercmd");
        using var others = As(other, () => Commands.Register("otherscmd", _ => { }));
        var mod = NewMod("threadcmd");
        Func<CommandSource, bool> check = _ => true;
        var unregisteredOthers = true;
        var count = -1;
        UnderFlowOf(mod, () =>
        {
            Commands.Register("threadplain", _ => { });
            Commands.Register(Commands.Literal("threadtyped").Executes(c => c.Reply("t")));
            count = Commands.RegisterAll(typeof(FreeMethods)).Count;
            Commands.SetAdminCheck(check);
            unregisteredOthers = Commands.Unregister("otherscmd");
        });
        Assert.Equal(1, count);
        Assert.False(unregisteredOthers);  // before 1.0: true (Kiln's own call removes any mod's command)
        Assert.Equal(["threadcmd", "threadcmd", "threadcmd", "othercmd"],
            new[] { "threadplain", "threadtyped", "freemethods", "otherscmd" }.Select(n => Commands.Find(n)?.Owner));
        Assert.NotNull(AdminCheck());
        mod.Retire();
        Assert.Equal([null, null, null, "othercmd"],
            new[] { "threadplain", "threadtyped", "freemethods", "otherscmd" }.Select(n => Commands.Find(n)?.Owner));
        Assert.Null(AdminCheck());
        // Kiln's own call off the tick, no mod and no flow: still Kiln's
        OnWorker(() => Commands.Register("kilnthreadcmd", _ => { }));
        Assert.Equal("kiln", Commands.Find("kilnthreadcmd")?.Owner);
        Commands.Unregister("kilnthreadcmd");
    }

    private static object? AdminCheck() =>
        typeof(Commands).GetField("_adminCheck", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);

    private static void OnWorker(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) throw new Xunit.Sdk.XunitException("the thread threw: " + error);
    }

    // As the mod's own code under its flow, with no mod on the thread: a worker it started in OnLoad or a tick.
    private static void UnderFlowOf(ModContext mod, Action action)
    {
        var flow = ModAttribution.Enter(mod);
        try { OnWorker(action); }
        finally { ModAttribution.Restore(flow); }
    }
}
