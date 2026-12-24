// SPDX-License-Identifier: MIT
// R6 (DECISIONS 12-21 "Late calls R6", rule (b), and the late-call plan's decision 3) for Kiln.Chat's command registrations:
// - the retired instance's own call (Kiln running the mod's code as it unloads: the instance on the thread, on the tick or a
//   worker) makes 0.2.0-dev.33.23's checks and gets their throws (a name another mod holds), then registers nothing, no
//   permission node either, logged once (For R6 C1, C2);
// - a live mod's call from its own thread, a timer or an await (no mod on the thread) is the mod's: its unload removes the
//   command, and its admin check goes with it. What 33.x allowed such a call still works: it unregisters any command, it
//   replaces a command Kiln or another such call holds, and a server owner's rules for "kiln.command.<name>" still decide.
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
    public void A_mod_that_unloads_while_its_own_thread_registers_is_not_thrown_at()
    {
        using var kilns = Commands.Register("kilnscmd", _ => { });  // 0.2.0-dev.33.23 replaced it from a mod's own thread
        var mod = NewMod("midcallcmd");
        mod.Retire();
        var text = typeof(Commands).GetMethod("RegisterFor", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        // the registration's own step after it read whose call it is, for a mod that unloaded in between: on a thread, a timer or
        // after an await nobody catches an exception and the process ends
        LateCalls.LateCall(mod, () =>
        {
            text.Invoke(null, System.Reflection.BindingFlags.DoNotWrapExceptions, null, [mod,
                new CommandInfo("kilnscmd", [], "", "", CommandPermission.Everyone, "midcallcmd"), (CommandHandler)(_ => { }), new[] { "kilnscmd" }], null);
            Commands.RegisterTyped(Commands.Literal("kilnscmd").Executes(c => c.Reply("x")), CommandPermission.Everyone, null, mod, "Commands.Register");
        }, () => Commands.Find("kilnscmd")?.Owner, LateCallShapes.NullUnderFlow, static _ => false);
        Assert.Equal("kiln", Commands.Find("kilnscmd")?.Owner);
        Assert.True(Backend.Logged("midcallcmd: Commands.Register was called after the mod unloaded, so it did nothing"));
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
        Assert.True(unregisteredOthers);  // counts as outside mod code, as on 33.x
        Assert.Equal(["threadcmd", "threadcmd", "threadcmd", null],
            new[] { "threadplain", "threadtyped", "freemethods", "otherscmd" }.Select(n => Commands.Find(n)?.Owner));
        Assert.NotNull(AdminCheck());
        mod.Retire();
        Assert.All(new[] { "threadplain", "threadtyped", "freemethods" }, n => Assert.Null(Commands.Find(n)));
        Assert.Null(AdminCheck());
        // Kiln's own call off the tick, no mod and no flow: still Kiln's
        OnWorker(() => Commands.Register("kilnthreadcmd", _ => { }));
        Assert.Equal("kiln", Commands.Find("kilnthreadcmd")?.Owner);
        Commands.Unregister("kilnthreadcmd");
    }

    // 33.x filed every call with no mod on the thread as Kiln's, so such calls replaced each other's commands. Refusing one now
    // would be a new throw on a mod's own thread, which ends the game.
    [Fact]
    public void A_registration_from_a_mods_own_thread_replaces_what_33x_let_it_replace_and_nothing_else()
    {
        Backend.TickThread = false;
        var first = NewMod("firstown");
        var second = NewMod("secondown");
        var ticked = NewMod("tickedcmd");
        using var held = As(ticked, () => Commands.Register("ontick", _ => { }));
        string? Owner(string name) => Commands.Find(name)?.Owner;
        Exception? refused = null;

        OnWorker(() => Commands.Register("ownshared", _ => { }));  // Kiln's own
        UnderFlowOf(first, () => Commands.Register("ownshared", _ => { }));
        Assert.Equal("firstown", Owner("ownshared"));
        UnderFlowOf(second, () => Commands.Register(Commands.Literal("ownshared").Executes(c => c.Reply("2"))));
        Assert.Equal("secondown", Owner("ownshared"));
        var twoModWarn = Assert.Single(Backend.Lines, l => l.Contains("Warn:") && l.Contains("command '/ownshared' registered twice") &&
            l.Contains("secondown (") && l.Contains("replaces firstown ("));
        Assert.Contains(nameof(ChatRetiredAndOwnThreadTests), twoModWarn);
        first.Retire();  // the one it replaced is gone already: its unload leaves the other mod's
        Assert.Equal("secondown", Owner("ownshared"));

        UnderFlowOf(second, () => refused = Record.Exception(() => Commands.Register("ontick", _ => { })));
        Assert.Equal("command 'ontick' is already registered by tickedcmd", Assert.IsType<InvalidOperationException>(refused).Message);
        refused = Record.Exception(() => As(ticked, () => Commands.Register("ownshared", _ => { })));  // on the tick: as on 33.x
        Assert.Equal("command 'ownshared' is already registered by secondown", Assert.IsType<InvalidOperationException>(refused).Message);

        OnWorker(() => Commands.Register("ownshared", _ => { }));  // Kiln's own replaces it too
        Assert.Equal("kiln", Owner("ownshared"));
        second.Retire();
        Assert.Equal("kiln", Owner("ownshared"));
        Commands.Unregister("ownshared");
    }

    private void PermissionFile(string json) => File.WriteAllText(Path.Combine(Root, "config", "permissions.json"), json);

    // The node of a command 33.x filed as Kiln's was "kiln.command.<name>": what a server owner granted or denied under it holds.
    [Fact]
    public void A_server_owners_33x_rules_for_a_command_from_a_mods_own_thread_still_decide()
    {
        const ulong steve = 76561190000000011, gus = 76561190000000012, ann = 76561190000000013;
        PermissionFile("""
            { "groups": {
                "old": { "nodes": ["kiln.command.ownplain", "kiln.command.owntyped.sub", "kiln.command.freemethods.strict", "-kiln.command.ownopen", "kiln.command.owntick"] },
                "both": { "nodes": ["kiln.command.ownplain", "-nodemod.command.ownplain"] },
                "pattern": { "nodes": ["kiln.command.*"] } },
              "players": { "76561190000000011": { "groups": ["old"] }, "76561190000000012": { "groups": ["both"] }, "76561190000000013": { "groups": ["pattern"] } } }
            """);
        Permissions.Reload();
        Backend.TickThread = false;
        var mod = NewMod("nodemod");
        UnderFlowOf(mod, () =>
        {
            Commands.Register("ownplain", _ => { }, permission: CommandPermission.Admin);
            Commands.Register("ownopen", _ => { });
            Commands.Register(Commands.Literal("owntyped").Then(Commands.Literal("sub").Requires(CommandPermission.Admin).Executes(c => c.Reply("s"))));
            Commands.RegisterAll(typeof(FreeMethods));
        });
        using var onTick = As(mod, () => Commands.Register("owntick", _ => { }, permission: CommandPermission.Admin));
        bool Has(ulong who, string node) => Permissions.Has(PermissionSubject.ForSteamId(who), node);

        Assert.Equal("nodemod.command.ownplain", Commands.Find("ownplain")!.PermissionNode);  // the new node is the one shown
        Assert.True(Has(steve, "nodemod.command.ownplain"));
        Assert.False(Has(steve, "nodemod.command.ownopen"));            // a denial holds as well
        Assert.True(Has(steve, "nodemod.command.owntyped.sub"));
        Assert.True(Has(steve, "nodemod.command.freemethods.strict"));
        Assert.False(Has(steve, "nodemod.command.owntick"));            // 33.x filed this one under the mod already
        Assert.False(Has(gus, "nodemod.command.ownplain"));             // a rule for the node it has now wins
        Assert.True(Has(ann, "nodemod.command.ownplain"));
        Assert.False(Has(76561190000000014, "nodemod.command.ownplain"));  // no rule: its own level
        Assert.True(Has(76561190000000014, "nodemod.command.ownopen"));
        mod.Retire();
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
