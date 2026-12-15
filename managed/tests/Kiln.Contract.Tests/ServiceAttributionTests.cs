// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class ServiceAttributionTests : ContractTest
{
    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "."), owner, ".");

    internal sealed class FakeLibraryClient(bool allow) : ILibraryClient
    {
        public int Enters, Leaves;
        public bool Allow = allow;
        public bool MayReceiveEvent => Allow;
        public bool TryEnterEvent()
        {
            if (!Allow) return false;
            Enters++;
            return true;
        }
        public void LeaveEvent() => Leaves++;
        public LibraryWorld Capture() => default;
        public string? Origin => null;
        public string? Caller => null;
        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) => default;
        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) => default;
        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) => new(LibraryStatus.Unavailable);
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Unavailable;
    }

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

    [Fact]
    public void Nested_service_callbacks_do_not_borrow_or_replace_the_callers_scheduler_on_throw()
    {
        var outer = Mod("outer", 71);
        var target = Mod("target", 72);
        var saved = SynchronizationContext.Current;
        HostAccess.Current = outer;
        SynchronizationContext.SetSynchronizationContext(outer.Scheduler.SynchronizationContext);
        try
        {
            SynchronizationContext? seen = null;
            Assert.Throws<InvalidOperationException>(() => QuestsInternals.RunAs(target, () =>
            {
                seen = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                throw new InvalidOperationException();
            }));
            Assert.Same(outer.Scheduler.SynchronizationContext, SynchronizationContext.Current);
            Assert.Same(target.Scheduler.SynchronizationContext, seen);
            Assert.Same(outer, ModContext.CurrentMod);
            Assert.Same(outer, ModAttribution.FlowedMod);
            QuestsInternals.RunAs(null, () => { seen = SynchronizationContext.Current; });
            Assert.Null(seen);
            Assert.Same(outer.Scheduler.SynchronizationContext, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(saved);
            HostAccess.Current = null;
        }
    }

    [Fact]
    public void Service_callbacks_clear_sync_context_for_kiln_handlers_and_during_observations()
    {
        var outer = Mod("sync-outer", 67);
        var target = Mod("sync-target", 68);
        var savedSync = SynchronizationContext.Current;
        SynchronizationContext? netKilnSync = outer.Scheduler.SynchronizationContext;
        SynchronizationContext? uiKilnSync = outer.Scheduler.SynchronizationContext;
        SynchronizationContext? questKilnSync = outer.Scheduler.SynchronizationContext;
        SynchronizationContext? netObsSync = outer.Scheduler.SynchronizationContext;
        SynchronizationContext? uiObsSync = outer.Scheduler.SynchronizationContext;
        SynchronizationContext? questObsSync = outer.Scheduler.SynchronizationContext;
        HostAccess.Current = outer;
        SynchronizationContext.SetSynchronizationContext(outer.Scheduler.SynchronizationContext);
        try
        {
            Assert.True(NetModCalls.Invoke(null, () => netKilnSync = SynchronizationContext.Current, "kiln"));
            Assert.True(UiModCalls.Invoke(null, _ => uiKilnSync = SynchronizationContext.Current, 0, "kiln"));
            _ = QuestsInternals.CallAs(null, () => { questKilnSync = SynchronizationContext.Current; return Task.CompletedTask; });
            Assert.Same(outer.Scheduler.SynchronizationContext, SynchronizationContext.Current);

            using (new LibraryExecution.Observation())
            {
                Assert.True(NetModCalls.Invoke(target, () => netObsSync = SynchronizationContext.Current, "obs-net"));
                Assert.True(UiModCalls.Invoke(target, _ => uiObsSync = SynchronizationContext.Current, 0, "obs-ui"));
                _ = QuestsInternals.CallAs(target, () => { questObsSync = SynchronizationContext.Current; return Task.CompletedTask; });
                Assert.Null(SynchronizationContext.Current);
            }
            Assert.Same(outer.Scheduler.SynchronizationContext, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(savedSync);
            HostAccess.Current = null;
        }
        Assert.Null(netKilnSync);
        Assert.Null(uiKilnSync);
        Assert.Null(questKilnSync);
        Assert.Null(netObsSync);
        Assert.Null(uiObsSync);
        Assert.Null(questObsSync);
    }

    [Fact]
    public void Service_callbacks_enforce_library_admission_and_strip_verified_authority()
    {
        var stagedClient = new FakeLibraryClient(allow: false);
        var liveClient = new FakeLibraryClient(allow: true);
        var staged = Mod("lib-staged", 69);
        staged.Libraries = new ModLibraries(stagedClient);
        var live = Mod("lib-live", 70);
        live.Libraries = new ModLibraries(liveClient);

        int stagedHits = 0, liveHits = 0;
        bool netVerified = true, uiVerified = true, questVerified = true;
        int insideDuringNet = 0, insideDuringUi = 0;
        var prevVerified = LibraryExecution.Verified;
        HostAccess.Current = live;
        LibraryExecution.Verified = true;
        try
        {
            Assert.False(NetModCalls.Invoke(staged, () => stagedHits++, "staged-net"));
            Assert.False(UiModCalls.Invoke(staged, _ => stagedHits++, 0, "staged-ui", requireRun: true));
            Assert.True(UiModCalls.Invoke(staged, _ => stagedHits++, 0, "staged-draw"));

            Assert.True(NetModCalls.Invoke(live, () =>
            {
                liveHits++;
                netVerified = LibraryExecution.Verified;
                insideDuringNet = liveClient.Enters - liveClient.Leaves;
            }, "live-net"));
            Assert.True(LibraryExecution.Verified);

            Assert.True(UiModCalls.Invoke(live, _ =>
            {
                liveHits++;
                uiVerified = LibraryExecution.Verified;
                insideDuringUi = liveClient.Enters - liveClient.Leaves;
            }, 0, "live-ui"));
            Assert.True(LibraryExecution.Verified);

            QuestsInternals.RunAs(live, () =>
            {
                liveHits++;
                questVerified = LibraryExecution.Verified;
            });
            Assert.True(LibraryExecution.Verified);
        }
        finally
        {
            LibraryExecution.Verified = prevVerified;
            HostAccess.Current = null;
        }
        Assert.Equal(0, stagedHits);
        Assert.Equal(0, stagedClient.Enters);
        Assert.Equal(3, liveHits);
        Assert.Equal(2, liveClient.Enters);
        Assert.Equal(2, liveClient.Leaves);
        Assert.Equal(1, insideDuringNet);
        Assert.Equal(1, insideDuringUi);
        Assert.False(netVerified);
        Assert.False(uiVerified);
        Assert.False(questVerified);
    }
}
