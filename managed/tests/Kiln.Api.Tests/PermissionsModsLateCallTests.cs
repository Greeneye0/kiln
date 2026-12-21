// SPDX-License-Identifier: MIT
// Late calls (Kiln 1.0, lane R3a) into Permissions.Register and Mods.Send: code of a mod that already unloaded (its thread, a
// timer, an await) registers no permission node and sends no inter-mod message, neither for the gone mod nor as Kiln's.
// Before 1.0 both read the caller raw: the dead instance registered a node that its retired tracker never removed, and with
// no mod on the thread the node or the message was Kiln's own.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class PermissionsModsLateCallTests : KilnTest
{
    public PermissionsModsLateCallTests() => ModAttribution.ForgetLogged();

    public override void Dispose()
    {
        ModAttribution.ForgetLogged();
        base.Dispose();
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_permission_node_not_even_as_Kiln()
    {
        var mod = NewMod("permslate");
        var answers = new List<PermissionNode>();
        LateCalls.LateCall(mod, () =>
        {
            var node = Permissions.Register("permslate.fly", PermissionLevel.Everyone, "late");
            lock (answers) answers.Add(node);
        }, () => Permissions.Find("permslate.fly")?.Owner);
        Assert.Equal(3, answers.Count);
        Assert.All(answers, n => Assert.Equal("permslate.fly", n.Node));
        Assert.Null(Permissions.Find("permslate.fly"));
        Assert.True(Backend.Logged("permslate: Permissions.Register was called after the mod unloaded, so it did nothing"));
        // a live mod still registers, and its unload still removes its nodes
        var live = NewMod("permslive");
        As(live, () => Permissions.Register("permslive.fly", PermissionLevel.Everyone));
        Assert.Equal("permslive", Permissions.Find("permslive.fly")?.Owner);
        live.Retire();
        Assert.Null(Permissions.Find("permslive.fly"));
    }

    private sealed class RecordingMods : IModsBackend
    {
        public readonly List<(string? Sender, string Target, string Method)> Sent = [];
        public IReadOnlyList<ModEntry> All => [];
        public ModSide Side => ModSide.Server;
        public ModEntry? Get(string id) => null;
        public ModStats Stats(string id) => default;

        public bool Send(ModContext? sender, string targetId, string method, object? payload)
        {
            lock (Sent) Sent.Add((sender?.Info.Id, targetId, method));
            return true;
        }

        public Task<ModOperationResult> Request(ModOperation op, string arg) => throw new NotSupportedException();
        public void Request(ModOperation op, string arg, Action<ModOperationResult> done, ModContext? caller) => throw new NotSupportedException();
    }

    [Fact]
    public void A_late_Mods_Send_sends_nothing_not_even_as_Kiln()
    {
        var outer = ModsBackend.Current;
        var mods = new RecordingMods();
        ModsBackend.Current = mods;
        try
        {
            var mod = NewMod("sendlate");
            var answers = new List<bool>();
            LateCalls.LateCall(mod, () =>
            {
                var sent = Mods.Send("receiver", "hello", 1);
                lock (answers) answers.Add(sent);
            }, () => mods.Sent.Count);
            Assert.Equal([false, false, false], answers);
            Assert.Empty(mods.Sent);
            // a live mod still sends as itself
            Assert.True(As(NewMod("sendlive"), () => Mods.Send("receiver", "hello")));
            Assert.Equal([("sendlive", "receiver", "hello")], mods.Sent);
        }
        finally
        {
            ModsBackend.Current = outer;
        }
    }
}
