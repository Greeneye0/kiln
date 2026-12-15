// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ServiceAttributionTests : ContractTest
{
    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    [Fact]
    public async Task Nested_network_and_quest_callbacks_hand_workers_their_own_mod_then_restore_the_caller()
    {
        var outer = Mod("entry", 61);
        var network = Mod("network", 62);
        var quest = Mod("quest", 63);
        var initialSync = SynchronizationContext.Current;
        Task<ModContext?>? fromNetwork = null, fromQuest = null, fromKiln = null;
        ModContext? afterQuest = null;
        HostAccess.Current = outer;
        try
        {
            Assert.True(NetModCalls.Invoke(network, () =>
            {
                QuestsInternals.RunAs(quest, () => { fromQuest = Task.Run(() => ModAttribution.FlowedMod); });
                afterQuest = ModContext.CurrentMod;
                fromNetwork = Task.Run(() => ModAttribution.FlowedMod);
            }, "network"));
            Assert.True(NetModCalls.Invoke(null, () => fromKiln = Task.Run(() => ModAttribution.FlowedMod), "internal"));
            Assert.Same(outer, ModContext.CurrentMod);
            Assert.Same(outer, ModAttribution.FlowedMod);
            Assert.Same(initialSync, SynchronizationContext.Current);
        }
        finally { HostAccess.Current = null; }
        Assert.Same(network, afterQuest);
        Assert.Same(network, await fromNetwork!);
        Assert.Same(quest, await fromQuest!);
        Assert.Null(await fromKiln!);
    }

    [Fact]
    public async Task A_Kiln_handler_in_an_entry_is_unowned_but_can_dispatch_another_mods_handler()
    {
        var outer = Mod("entry", 65);
        var quest = Mod("nested", 66);
        Task<ModContext?>? fromQuest = null, fromKiln = null;
        HostAccess.Current = outer;
        try
        {
            Assert.True(NetModCalls.Invoke(null, () =>
            {
                QuestsInternals.RunAs(quest, () => { fromQuest = Task.Run(() => ModAttribution.FlowedMod); });
                fromKiln = Task.Run(() => ModAttribution.FlowedMod);
            }, "internal"));
            Assert.Same(outer, ModAttribution.FlowedMod);
        }
        finally { HostAccess.Current = null; }
        Assert.Null(await fromKiln!);
        Assert.Same(quest, await fromQuest!);
    }

    [Fact]
    public void Dispatch_outside_an_entry_does_not_start_an_ambient_flow()
    {
        var handler = Mod("standalone", 64);
        ModContext? seen = null;
        ModAttribution.FlowToken? flow = null;
        QuestsInternals.RunAs(handler, () =>
        {
            seen = ModContext.CurrentMod;
            flow = ModAttribution.Outer;
        });
        Assert.Same(handler, seen);
        Assert.Null(flow);
        Assert.Null(ModContext.CurrentMod);
        Assert.Null(ModAttribution.Outer);
    }
}
