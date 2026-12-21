// SPDX-License-Identifier: MIT
// Late calls into Kiln.Chat (Kiln 1.0, the late-call plan's R2: Kiln.Chat's caller helper ModCalls.TryCaller and its
// per-mod tracker ModCalls.Watch). A late call is code of a mod that already unloaded (its thread, a timer, an await) that
// still calls Kiln: it must change nothing, hold nothing of the mod and subscribe nothing on the retired mod.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ChatLateCallTests : KilnTest
{
    public ChatLateCallTests() => ModAttribution.ForgetLogged();

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        base.Dispose();
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_adds_no_Chat_Received_handler()
    {
        var mod = NewMod("greeter");
        ChatMessageHandler live = _ => { };
        As(mod, () => Chat.Received += live);
        var held = Chat.ReceivedHandlerCount;
        // the retire handler takes the live one; the late add (its dead instance, or its own thread) holds nothing, and
        // the tracker is not subscribed again on the retired mod (that cleanup would never run)
        LateCalls.LateCall(mod, () => Chat.Received += _ => { }, () => Chat.ReceivedHandlerCount);
        Assert.Equal(held - 1, Chat.ReceivedHandlerCount);
        Assert.True(Backend.Logged("greeter: Chat.Received was called after the mod unloaded, so it did nothing"));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_holds_no_shared_command()
    {
        var mod = NewMod("lateshare");
        LateCalls.LateCall(mod,
            () => Commands.RegisterShared("lateshared", () => Commands.Literal("lateshared").Executes(c => c.Reply("ok")), CommandPermission.Admin),
            () => Commands.Find("lateshared")?.Name);
        Assert.Null(Commands.Find("lateshared"));
        // a live mod still gets it
        var live = NewMod("liveshare");
        using var held = As(live, () =>
            Commands.RegisterShared("lateshared", () => Commands.Literal("lateshared").Executes(c => c.Reply("ok")), CommandPermission.Admin));
        Assert.NotNull(Commands.Find("lateshared"));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_makes_a_click_callback_that_holds_nothing_of_it()
    {
        var mod = NewMod("clicker");
        Action<ChatClick> onClick = _ => { };
        var made = new List<ClickAction>();
        LateCalls.LateCall(mod, () =>
        {
            var action = ClickAction.Callback(onClick);
            lock (made) made.Add(action);
        });
        Assert.Equal(3, made.Count);
        Assert.All(made, a =>
        {
            Assert.NotSame(onClick, a.OnClick);  // never the mod's code, not even as Kiln's
            Assert.Null(a.Owner);
        });
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_makes_a_suggesting_argument_that_suggests_nothing()
    {
        var mod = NewMod("suggester");
        var made = new List<ArgumentType>();
        LateCalls.LateCall(mod, () =>
        {
            var type = Arg.Suggest((_, _) => ["late"]);
            lock (made) made.Add(type);
        });
        Assert.Equal(3, made.Count);
        Assert.All(made, t => Assert.Empty(t.Suggest("", CommandSource.Console)));
    }

    private static object? AdminCheck() =>
        typeof(Commands).GetField("_adminCheck", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);

    private static class LateCommandMethods
    {
        [Command("latemethods")]
        public static void Run(CommandContext c) => c.Reply("ran");

        [Command("latemethods strict", Permission = CommandPermission.Admin)]
        public static void Strict(CommandContext c) => c.Reply("strict");
    }

    // R3a: the command registrations read the caller raw (ModCalls.Caller) before 1.0. The dead instance on the tick thread
    // registered a command for it that nothing removes (its tracker refused it); with no mod on the thread a late call
    // counted as outside mod code: it registered a command as Kiln's, unregistered any mod's command and replaced the admin
    // check. A late call now registers, removes and replaces nothing.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_command_and_removes_or_replaces_nothing()
    {
        var owner = NewMod("cmdowner");
        using var kept = As(owner, () => Commands.Register("keptcmd", _ => { }));
        Func<CommandSource, bool> check = _ => true;
        As(owner, () => Commands.SetAdminCheck(check));
        var adminCheck = AdminCheck();
        var mod = NewMod("latecmd");
        var unregistered = new List<bool>();
        var registeredAll = new List<int>();
        LateCalls.LateCall(mod, () =>
        {
            Commands.Register("latecmd", _ => { }, CommandPermission.Admin, null, null, "latecmd2").Dispose();
            using (Commands.Register(Commands.Literal("latetyped").Then(Commands.Literal("sub").Requires(CommandPermission.Admin)
                       .Executes(c => c.Reply("sub"))), CommandPermission.Everyone, "late", "latetyped2")) { }
            lock (unregistered) unregistered.Add(Commands.Unregister("keptcmd"));
            Commands.SetAdminCheck(null);
            Commands.SetAdminCheck(_ => false);
            lock (registeredAll) registeredAll.Add(Commands.RegisterAll(typeof(LateCommandMethods)).Count);
        }, () => (Commands.Find("latecmd")?.Owner, Commands.Find("latecmd2")?.Owner, Commands.Find("latetyped")?.Owner,
            Commands.Find("latemethods")?.Owner, Commands.Find("keptcmd")?.Owner, AdminCheck()));
        Assert.Equal([false, false, false], unregistered);
        Assert.Equal([0, 0, 0], registeredAll);
        Assert.Equal("cmdowner", Commands.Find("keptcmd")?.Owner);
        Assert.Equal(adminCheck, AdminCheck());  // the same check of the same mod (a value tuple: compared by its parts)
        Assert.True(Backend.Logged("latecmd: Commands.Register was called after the mod unloaded, so it did nothing"));
        // a live mod still registers, and its own unload still removes its command and its check
        using (As(NewMod("livecmd"), () => Commands.Register("latecmd", _ => { })))
            Assert.Equal("livecmd", Commands.Find("latecmd")?.Owner);
        owner.Retire();
        Assert.Null(Commands.Find("keptcmd"));
        Assert.Null(AdminCheck());
    }
}
