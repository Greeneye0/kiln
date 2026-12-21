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
}
