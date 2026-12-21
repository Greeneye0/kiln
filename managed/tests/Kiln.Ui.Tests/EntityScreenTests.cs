// SPDX-License-Identifier: MIT
// Ui.OpenEntityScreen (0.2.0-dev.32.2, EMBER #14d) over a fake kiln.ui.entityscreens table: the result mapping (opened,
// every refusal, Kiln's own bound as a result), the argument checks, cancellation (and a result that arrived first),
// unload (also during the native request and while the result waits for its dispatcher), the unavailable paths and
// where the task completes (Client.Post in a world, Kiln.Ui's UI dispatcher out of one). Since 0.2.0-dev.32.3: the v2
// kinds and refusals, and kiln:ui.entityscreens' transport (UiEntityScreensNet) over a fake kiln.ui.entitycheck table:
// the link's question (a joined client sends it only to a server with the channel, a host checks in process), the
// server's check and its answer to the asker, the answer handed to kiln-core.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;
using Kiln;
using FakeUi = Kiln.FakeUi;

namespace EntityScreenTestSuite;

/// <summary>The fake kiln.ui.entityscreens table: requests and cancels recorded, kiln-core's done() called by the test.</summary>
internal static unsafe class FakeEntityScreens
{
    public static UiEntityScreens.Table* Table;
    public static int RequestRc, CancelRc;
    public static uint Available, Screens;
    public static string Reason = "";
    public static ulong NextId;
    public static Action? BeforeRequestReturns;
    public static readonly List<(ulong Owner, uint Target, uint Screen, ulong Id, nint Done, nint User)> Requests = [];
    public static readonly List<(ulong Owner, ulong Id)> Cancels = [];
    public static readonly List<nint> Links = [];
    public static readonly List<(ulong Id, uint Why, string Reason)> Answers = [];

    public static void Install()
    {
        Table = (UiEntityScreens.Table*)NativeMemory.AllocZeroed((nuint)sizeof(UiEntityScreens.Table));
        *Table = new() { Header = new() { Size = (uint)sizeof(UiEntityScreens.Table), Version = 2 }, GetStatus = &Status,
            Request = &Request, Cancel = &Cancel, Link = &Link, Answer = &Answer };
        FakeUi.FakeUiTable.Other[UiEntityScreens.Service] = (nint)Table;
        (RequestRc, CancelRc, Available, Screens, Reason, NextId) = (0, 0, 1, (1u << 1) | (1u << 2), "", 70);
        Requests.Clear();
        Cancels.Clear();
        Links.Clear();
        Answers.Clear();
        BeforeRequestReturns = null;
    }

    public static void Free()
    {
        FakeUi.FakeUiTable.Other.Remove(UiEntityScreens.Service);
        NativeMemory.Free(Table);
        Table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(UiEntityScreens.NativeStatus* s)
    {
        s->Available = Available;
        s->Screens = Available != 0 ? Screens : 0;
        s->Pending = (uint)Requests.Count;
        var bytes = Encoding.UTF8.GetBytes(Reason);
        var n = Math.Min(bytes.Length, UiEntityScreens.ReasonBytes - 1);
        for (var i = 0; i < n; i++) s->Reason[i] = bytes[i];
        s->Reason[n] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Request(ulong owner, uint target, uint screen, delegate* unmanaged[Cdecl]<UiEntityScreens.Result*, void*, void> done,
        void* user, ulong* id)
    {
        *id = 0;
        if (RequestRc != 0) return RequestRc;
        *id = ++NextId;
        Requests.Add((owner, target, screen, *id, (nint)done, (nint)user));
        BeforeRequestReturns?.Invoke();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Cancel(ulong owner, ulong id)
    {
        Cancels.Add((owner, id));
        return CancelRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Link(delegate* unmanaged[Cdecl]<ulong, uint, uint, void*, uint> ask, void* user)
    {
        Links.Add((nint)ask);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Answer(ulong id, uint why, byte* reason)
    {
        Answers.Add((id, why, reason == null ? "<null>" : Marshal.PtrToStringUTF8((nint)reason) ?? ""));
        return 0;
    }

    /// <summary>kiln-core's done() for a request (the last by default), as its UI tick calls it.</summary>
    public static void Deliver(uint status, uint why = 0, string reason = "", int index = -1, uint flags = 0)
    {
        var r = Requests[index < 0 ? Requests.Count - 1 : index];
        UiEntityScreens.Result result = default;
        result.Size = (uint)sizeof(UiEntityScreens.Result);
        result.Status = status;
        result.Id = r.Id;
        result.Target = r.Target;
        result.Screen = r.Screen;
        result.Why = why;
        result.Flags = flags;
        var bytes = Encoding.UTF8.GetBytes(reason);
        for (var i = 0; i < bytes.Length; i++) result.Reason[i] = bytes[i];
        ((delegate* unmanaged[Cdecl]<UiEntityScreens.Result*, void*, void>)r.Done)(&result, (void*)r.User);
    }
}

[Collection(FakeUi.UiSerial.Name)]
public sealed class EntityScreenTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static List<(ulong Owner, uint Target, uint Screen, ulong Id, nint Done, nint User)> Requests => FakeEntityScreens.Requests;
    private static readonly EntityId Npc = new(500), Station = new(600);

    public EntityScreenTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();  // kiln.ui is this fake table now, not one an earlier test cached
        FakeEntityScreens.Install();
        FakeEntityCheck.Install();
        UiEntityScreens.ResetForTests();
        UiEntityScreensNet.ResetForTests();
        UiKeyDispatch.ResetForTests();
    }

    public void Dispose()
    {
        UiEntityScreensNet.ResetForTests();
        FakeEntityCheck.Free();
        UiEntityScreens.ResetForTests();
        UiKeyDispatch.ResetForTests();
        Backend.Current = _previous;
        // the kiln.ui table cached while these tests ran is freed below: a later test (GameLookSettingsTests' PlayerLook.Apply
        // through UiNative.Looks) must not call into it
        UiNative.ResetForTests();
        FakeEntityScreens.Free();
        FakeUi.FakeUiTable.Free();
    }

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext mod, Func<T> f)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return f(); }
        finally { HostAccess.Current = previous; }
    }

    [Fact]
    public void AbiLayoutsMatchTheNativeHeader()
    {
        Assert.Equal((208, 224, 88), (Unsafe.SizeOf<UiEntityScreens.NativeStatus>(), Unsafe.SizeOf<UiEntityScreens.Result>(),
            Unsafe.SizeOf<UiEntityScreens.Table>()));
        Assert.Equal((32, 40, 32), (Marshal.OffsetOf<UiEntityScreens.Table>(nameof(UiEntityScreens.Table.Link)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Table>(nameof(UiEntityScreens.Table.Answer)).ToInt32(), UiEntityScreens.V1Size));
        Assert.Equal((8, 12, 16), (Marshal.OffsetOf<UiEntityScreens.NativeStatus>(nameof(UiEntityScreens.NativeStatus.Screens)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.NativeStatus>(nameof(UiEntityScreens.NativeStatus.Pending)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.NativeStatus>(nameof(UiEntityScreens.NativeStatus.Reason)).ToInt32()));
        Assert.Equal((8, 16, 20, 24, 28, 32), (Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Id)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Target)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Screen)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Why)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Flags)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Result>(nameof(UiEntityScreens.Result.Reason)).ToInt32()));
        Assert.Equal((8, 16, 24), (Marshal.OffsetOf<UiEntityScreens.Table>(nameof(UiEntityScreens.Table.GetStatus)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Table>(nameof(UiEntityScreens.Table.Request)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreens.Table>(nameof(UiEntityScreens.Table.Cancel)).ToInt32()));
        // the kinds and the refusals are the header's numbers
        Assert.Equal((1, 2, 3, 4, 5), ((int)EntityScreenKind.NpcCrafting, (int)EntityScreenKind.StationCrafting,
            (int)EntityScreenKind.StorageChest, (int)EntityScreenKind.Factory, (int)EntityScreenKind.FlameAltar));
        // (64 ModUnloaded is Kiln.Ui's own answer to a late call, since 1.0: never one of the header's, nor read from one)
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 64 },
            Enum.GetValues<EntityScreenRefusal>().Select(v => (int)v));
        Assert.Equal(64, (int)EntityScreenRefusal.ModUnloaded);
        Assert.Equal(EntityScreenRefusal.NotSeen, UiEntityScreens.RefusalOf(64));
        Assert.Equal(18, (int)EntityScreenRefusal.NoCraftingMenu);  // kiln#179 (0.2.0-dev.32.11)
        Assert.Equal(19, (int)EntityScreenRefusal.Protected);  // 0.2.0-dev.32.17
        // the altar's pages (v4, 0.2.0-dev.32.17) and the result's F_CONFIRMED
        Assert.Equal((6, 7, 8, 9, 10), ((int)EntityScreenKind.AltarUpgrade, (int)EntityScreenKind.FlameUpgrade,
            (int)EntityScreenKind.AltarDeactivate, (int)EntityScreenKind.AltarReskill, (int)EntityScreenKind.AltarItemPickup));
        Assert.Equal(1u, UiEntityScreens.FlagConfirmed);
        Assert.Equal((10, 11, 12, 13, 14, 15, 16, 17), ((int)EntityScreenRefusal.NoInventory, (int)EntityScreenRefusal.NotInStationBase,
            (int)EntityScreenRefusal.NotAnAltar, (int)EntityScreenRefusal.NoPermission, (int)EntityScreenRefusal.Locked,
            (int)EntityScreenRefusal.NotOffered, (int)EntityScreenRefusal.ServerMissing, (int)EntityScreenRefusal.NotConfirmed));
        // kiln.ui.entitycheck's layouts (native/core/abi/services/kiln_ui_entity_check.h; screens since 0.2.0-dev.32.17)
        Assert.Equal(12, Marshal.OffsetOf<UiEntityScreensNet.CheckStatus>(nameof(UiEntityScreensNet.CheckStatus.Screens)).ToInt32());
        Assert.Equal((208, 16, 24, 8, 16), (Unsafe.SizeOf<UiEntityScreensNet.CheckStatus>(),
            Marshal.OffsetOf<UiEntityScreensNet.CheckStatus>(nameof(UiEntityScreensNet.CheckStatus.Reason)).ToInt32(),
            Unsafe.SizeOf<UiEntityScreensNet.CheckTable>(),
            Marshal.OffsetOf<UiEntityScreensNet.CheckTable>(nameof(UiEntityScreensNet.CheckTable.Status)).ToInt32(),
            Marshal.OffsetOf<UiEntityScreensNet.CheckTable>(nameof(UiEntityScreensNet.CheckTable.Check)).ToInt32()));
    }

    [Fact]
    public async Task OpenedAndNotOpenedAreResults()
    {
        var mod = Mod("screens-map", 321);
        try
        {
            var npc = As(mod, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            var r = Requests.Single();
            Assert.Equal((321ul, 500u, 1u), (r.Owner, r.Target, r.Screen));
            Assert.True(npc.CreationOptions.HasFlag(TaskCreationOptions.RunContinuationsAsynchronously));
            FakeEntityScreens.Deliver(UiEntityScreens.Opened);
            Assert.False(npc.IsCompleted);  // completed from the UI dispatcher, not inside kiln-core's callback
            UiKeyDispatch.Drain();
            var opened = await npc;
            Assert.True(opened.Opened && opened.Ok);
            Assert.Null(opened.Reason);
            Assert.Equal((Npc, EntityScreenKind.NpcCrafting, EntityScreenRefusal.None), (opened.Target, opened.Screen, opened.Refusal));
            Assert.IsAssignableFrom<IKilnResult>(opened);

            var station = As(mod, () => Ui.OpenEntityScreen(Station, EntityScreenKind.StationCrafting, Ct));
            Assert.Equal((600u, 2u), (Requests[^1].Target, Requests[^1].Screen));
            FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, 6, "the entity has no crafting workshop the game can show");
            UiKeyDispatch.Drain();
            var refused = await station;
            Assert.False(refused.Opened || refused.Ok);
            Assert.Equal((Station, EntityScreenKind.StationCrafting, EntityScreenRefusal.NoWorkshop),
                (refused.Target, refused.Screen, refused.Refusal));
            Assert.Equal("the entity has no crafting workshop the game can show", refused.Reason);

            // every native reason maps to its refusal; a reason a newer kiln-core adds reads as NotSeen
            foreach (var (why, want) in new (uint, EntityScreenRefusal)[]
                     {
                         (1, EntityScreenRefusal.NotInWorld), (2, EntityScreenRefusal.WorldChanged), (3, EntityScreenRefusal.HudHidden),
                         (4, EntityScreenRefusal.NoUpdate), (5, EntityScreenRefusal.TargetGone), (7, EntityScreenRefusal.Replaced),
                         (8, EntityScreenRefusal.NotSeen), (18, EntityScreenRefusal.NoCraftingMenu), (42, EntityScreenRefusal.NotSeen),
                     })
            {
                var task = As(mod, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
                FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, why);
                UiKeyDispatch.Drain();
                var result = await task;
                Assert.Equal(want, result.Refusal);
                Assert.False(string.IsNullOrEmpty(result.Reason));  // a refusal always says why, in words
            }
            Assert.Equal(0, UiEntityScreens.Open);
            FakeEntityScreens.Deliver(UiEntityScreens.Opened);  // a second end of the same request is ignored
            UiKeyDispatch.Drain();
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void ArgumentsAreCheckedBeforeKilnIsAsked()
    {
        Assert.Throws<ArgumentException>(() => { _ = Ui.OpenEntityScreen(EntityId.None, EntityScreenKind.NpcCrafting, Ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Ui.OpenEntityScreen(Npc, (EntityScreenKind)0, Ct); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = Ui.OpenEntityScreen(Npc, (EntityScreenKind)11, Ct); });
        Assert.Empty(Requests);
        Assert.False(Ui.CanOpenEntityScreen((EntityScreenKind)11));
        Assert.Contains("not an EntityScreenKind", Ui.EntityScreenUnavailableReason((EntityScreenKind)11));
    }

    [Fact]
    public async Task AFullOlderRuntimeQueueIsAResultNotAnException()
    {
        FakeEntityScreens.RequestRc = UiEntityScreens.BufferTooSmall;
        var busy = await Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct);
        Assert.Equal((false, EntityScreenRefusal.Busy), (busy.Ok, busy.Refusal));
        Assert.Contains("older", busy.Reason);
        Assert.Equal(0, UiEntityScreens.Open);
        FakeEntityScreens.RequestRc = UiEntityScreens.Revoked;
        Assert.Throws<InvalidOperationException>(() => { _ = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct); });
        FakeEntityScreens.RequestRc = UiEntityScreens.InvalidArgument;
        Assert.Throws<ArgumentException>(() => { _ = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct); });
        Assert.Equal(0, UiEntityScreens.Open);
    }

    [Fact]
    public async Task CancellationCancelsTheTaskAndTheRequest()
    {
        using var already = new CancellationTokenSource();
        await already.CancelAsync();
        var before = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, already.Token);
        Assert.True(before.IsCanceled);
        Assert.Empty(Requests);

        using var cts = new CancellationTokenSource();
        var task = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, cts.Token);
        var id = Requests.Single().Id;
        await cts.CancelAsync();
        Assert.Equal(id, FakeEntityScreens.Cancels.Single().Id);
        Assert.True(task.IsCanceled);
        await Assert.ThrowsAsync<TaskCanceledException>(() => task);
        FakeEntityScreens.Deliver(UiEntityScreens.Cancelled, reason: "the mod cancelled the request");  // ignored
        UiKeyDispatch.Drain();
        Assert.Equal(0, UiEntityScreens.Open);

        using var late = new CancellationTokenSource();
        var opened = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, late.Token);
        FakeEntityScreens.Deliver(UiEntityScreens.Opened);
        await late.CancelAsync();  // the result came first
        UiKeyDispatch.Drain();
        Assert.True((await opened).Opened);
        Assert.Single(FakeEntityScreens.Cancels);
    }

    [Fact]
    public async Task ANativeResultWaitingForDeliveryWinsOverTokenCancellation()
    {
        using var cts = new CancellationTokenSource();
        var task = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, cts.Token);
        // kiln-core has decided already and queued done() for its post-frame tick: its cancel answers NOT_FOUND
        FakeEntityScreens.CancelRc = UiEntityScreens.NotFound;
        await cts.CancelAsync();
        Assert.False(task.IsCompleted);
        FakeEntityScreens.Deliver(UiEntityScreens.Opened);
        UiKeyDispatch.Drain();
        Assert.True((await task).Opened);
        Assert.Equal(0, UiEntityScreens.Open);
    }

    [Fact]
    public async Task UnloadCancelsTheModsRequestsOnly()
    {
        var leaving = Mod("screens-leaving", 501);
        var staying = Mod("screens-staying", 502);
        try
        {
            var a = As(leaving, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            var b = As(leaving, () => Ui.OpenEntityScreen(Station, EntityScreenKind.StationCrafting, Ct));
            var c = As(staying, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            leaving.Retire();
            Assert.True(a.IsCanceled && b.IsCanceled);
            Assert.Equal(new[] { (501ul, Requests[0].Id), (501ul, Requests[1].Id) }, FakeEntityScreens.Cancels.OrderBy(x => x.Id).ToArray());
            Assert.False(c.IsCompleted);
            FakeEntityScreens.Deliver(UiEntityScreens.Opened, index: 0);  // a late end for an unloaded mod's request: nothing
            FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, 5, index: 2);
            UiKeyDispatch.Drain();
            Assert.Equal(EntityScreenRefusal.TargetGone, (await c).Refusal);
            Assert.Equal(0, UiEntityScreens.Open);
            Assert.Throws<InvalidOperationException>(() => { _ = As(leaving, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct)); });
        }
        finally { leaving.Retire(); staying.Retire(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnloadCancelsAResultStillWaitingForItsDispatcher(bool inWorld)
    {
        var mod = Mod("screens-dispatch-unload", 503);
        var client = new List<Action>();
        UiEntityScreens.InWorld = () => inWorld;
        UiEntityScreens.PostToClient = client.Add;
        try
        {
            var task = As(mod, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            FakeEntityScreens.Deliver(UiEntityScreens.Opened);
            Assert.False(task.IsCompleted);
            mod.Retire();
            Assert.True(task.IsCanceled);
            Assert.Equal(0, UiEntityScreens.Open);
            UiKeyDispatch.Drain();
            foreach (var work in client) work();
            Assert.True(task.IsCanceled);
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void UnloadDuringRequestDoesNotOrphanTheNativeRequest()
    {
        var mod = Mod("screens-request-unload", 504);
        try
        {
            FakeEntityScreens.BeforeRequestReturns = mod.Retire;
            var task = As(mod, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            Assert.True(task.IsCanceled);
            Assert.Equal((504ul, Requests.Single().Id), FakeEntityScreens.Cancels.Single());
            Assert.Equal(0, UiEntityScreens.Open);
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public async Task UnavailableIsNotSupportedWithTheNativeReason()
    {
        Assert.True(Ui.CanOpenEntityScreen(EntityScreenKind.NpcCrafting));
        Assert.True(Ui.CanOpenEntityScreen(EntityScreenKind.StationCrafting));
        Assert.Equal("", Ui.EntityScreenUnavailableReason(EntityScreenKind.NpcCrafting));
        // a kiln-core that opens only one of the kinds
        FakeEntityScreens.Screens = 1u << 1;
        Assert.True(Ui.CanOpenEntityScreen(EntityScreenKind.NpcCrafting));
        Assert.False(Ui.CanOpenEntityScreen(EntityScreenKind.StationCrafting));
        Assert.Contains("StationCrafting", Ui.EntityScreenUnavailableReason(EntityScreenKind.StationCrafting));
        FakeEntityScreens.Screens = (1u << 1) | (1u << 2);

        FakeEntityScreens.Available = 0;
        FakeEntityScreens.Reason = "the game's screens about an entity are measured on client build 26430625 only; this game is another build";
        Assert.False(Ui.CanOpenEntityScreen(EntityScreenKind.NpcCrafting));
        Assert.Equal(FakeEntityScreens.Reason, Ui.EntityScreenUnavailableReason(EntityScreenKind.NpcCrafting));
        FakeEntityScreens.RequestRc = UiEntityScreens.ErrUnavailable;
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct); });
        Assert.IsAssignableFrom<NotSupportedException>(e);
        Assert.Equal(Ui.EntityScreensCapability, e.Capability);
        Assert.Equal(FakeEntityScreens.Reason, e.Reason);
        Assert.Equal(0, UiEntityScreens.Open);

        // the feature went off before the result (a refused hook install, a fault of the game's code): the task faults
        (FakeEntityScreens.RequestRc, FakeEntityScreens.Available, FakeEntityScreens.Reason) = (0, 1, "");
        foreach (var (status, reason) in new[] { (UiEntityScreens.Failed, "the game's HUD screen setter faulted inside Kiln's call"),
                     (UiEntityScreens.Unavailable, "kiln.hooks refused the hook inside the game's player-UI update (kiln.log says why)") })
        {
            var open = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct);
            FakeEntityScreens.Deliver(status, reason: reason);
            UiKeyDispatch.Drain();
            var failed = await Assert.ThrowsAsync<KilnUnavailableException>(() => open);
            Assert.Equal(reason, failed.Reason);
        }

        // no kiln.ui.entityscreens table at all (a server, an older kiln-core)
        FakeUi.FakeUiTable.Other.Remove(UiEntityScreens.Service);
        UiEntityScreens.ResetForTests();
        Assert.False(Ui.CanOpenEntityScreen(EntityScreenKind.NpcCrafting));
        Assert.Equal(UiEntityScreens.NoService, Ui.EntityScreenUnavailableReason(EntityScreenKind.NpcCrafting));
        Assert.Equal(UiEntityScreens.NoService,
            Assert.Throws<KilnUnavailableException>(() => { _ = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct); }).Reason);
    }

    [Fact]
    public async Task InAWorldTheResultCompletesThroughClientPostAndTheMenuCatchesAWorldThatEnded()
    {
        var inWorld = true;
        var client = new List<Action>();
        UiEntityScreens.InWorld = () => inWorld;
        UiEntityScreens.PostToClient = client.Add;
        var task = Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct);
        FakeEntityScreens.Deliver(UiEntityScreens.Opened);
        UiKeyDispatch.Drain();  // a UI frame in the world does not complete it
        Assert.False(task.IsCompleted);
        Assert.Single(client);
        client[0]();  // the client world's next step
        Assert.True((await task).Opened);

        var second = Ui.OpenEntityScreen(Station, EntityScreenKind.StationCrafting, Ct);
        FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, 2);
        Assert.Equal(2, client.Count);
        UiKeyDispatch.Drain();
        Assert.False(second.IsCompleted);
        inWorld = false;  // the world ended before its next step: Client.Post's work would wait for the next world
        UiKeyDispatch.Drain();
        Assert.True(second.IsCompletedSuccessfully);
        Assert.Equal(EntityScreenRefusal.WorldChanged, (await second).Refusal);
        client[1]();  // a later client step changes nothing
        Assert.Equal(EntityScreenRefusal.WorldChanged, (await second).Refusal);
    }

    [Fact]
    public void ResultToStringNamesTheOutcome()
    {
        Assert.Equal("NpcCrafting of 500: opened", new EntityScreenOpenResult(Npc, EntityScreenKind.NpcCrafting, EntityScreenRefusal.None, "").ToString());
        Assert.Equal("StationCrafting of 600: not opened (TargetGone): gone",
            new EntityScreenOpenResult(Station, EntityScreenKind.StationCrafting, EntityScreenRefusal.TargetGone, "gone").ToString());
        Assert.Equal("TargetGone", new EntityScreenOpenResult(Station, EntityScreenKind.StationCrafting, EntityScreenRefusal.TargetGone, "").Reason);
    }
    // ---- v2 (0.2.0-dev.32.3): chests, factories and altars, after the server's yes ----

    [Fact]
    public async Task V2KindsAndTheServersRefusalsAreResults()
    {
        FakeEntityScreens.Screens = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5);
        foreach (var kind in new[] { EntityScreenKind.StorageChest, EntityScreenKind.Factory, EntityScreenKind.FlameAltar })
            Assert.True(Ui.CanOpenEntityScreen(kind), kind.ToString());
        var mod = Mod("screens-v2", 77);
        try
        {
            var cases = new (uint Why, EntityScreenRefusal Refusal)[]
            {
                (16, EntityScreenRefusal.ServerMissing), (17, EntityScreenRefusal.NotConfirmed), (14, EntityScreenRefusal.Locked),
                (13, EntityScreenRefusal.NoPermission), (15, EntityScreenRefusal.NotOffered), (12, EntityScreenRefusal.NotAnAltar),
                (11, EntityScreenRefusal.NotInStationBase), (10, EntityScreenRefusal.NoInventory),
                (18, EntityScreenRefusal.NoCraftingMenu), (19, EntityScreenRefusal.Protected), (20, EntityScreenRefusal.NotSeen),
            };
            foreach (var (why, refusal) in cases)
            {
                var task = As(mod, () => Ui.OpenEntityScreen(new EntityId(800), EntityScreenKind.StorageChest, Ct));
                Assert.Equal(3u, Requests[^1].Screen);
                FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, why, "the server's words");
                UiKeyDispatch.Drain();
                var r = await task;
                Assert.Equal((refusal, "the server's words"), (r.Refusal, r.Reason));
            }
        }
        finally { mod.Retire(); }
    }

    [Fact]
    public void V2KindsNeedAKilnCoreThatOpensThem()
    {
        FakeEntityScreens.Screens = (1u << 1) | (1u << 2);  // a 0.2.0-dev.32.2 kiln-core: v1's kinds only
        Assert.False(Ui.CanOpenEntityScreen(EntityScreenKind.StorageChest));
        Assert.Contains("does not open StorageChest", Ui.EntityScreenUnavailableReason(EntityScreenKind.StorageChest));
        unsafe
        {
            FakeEntityScreens.Table->Header.Size = (uint)UiEntityScreens.V1Size;  // no link, no answer
            Assert.True(UiEntityScreens.T != null);
            Assert.True(UiEntityScreens.T2 == null);
            Assert.False(UiEntityScreensNet.Link());
        }
    }

    [Fact]
    public void TheLinkIsSetOnceAndAsksOnlyAServerWithTheChannel()
    {
        Assert.True(UiEntityScreensNet.Link());
        Assert.True(UiEntityScreensNet.Link());
        Assert.Single(FakeEntityScreens.Links);
        Assert.NotEqual(0, FakeEntityScreens.Links[0]);
        var sent = new List<EntityScreenAsk>();
        UiEntityScreensNet.IsHosting = static () => false;
        UiEntityScreensNet.SendToServer = m => { sent.Add(m); return true; };
        UiEntityScreensNet.ServerHasChannel = static () => false;  // vanilla, or a Kiln older than 0.2.0-dev.32.3
        Assert.False(UiEntityScreensNet.Ask(41, 800, 3));
        Assert.Empty(sent);
        UiEntityScreensNet.ServerHasChannel = static () => true;
        Assert.True(UiEntityScreensNet.Ask(42, 800, 3));
        Assert.Equal(new EntityScreenAsk(42, 800, 3), Assert.Single(sent));
        UiEntityScreensNet.SendToServer = static _ => false;  // the send refused: no server to ask
        Assert.False(UiEntityScreensNet.Ask(43, 800, 3));
        Assert.Equal(0, FakeEntityCheck.Checks.Count);
    }

    [Fact]
    public void AHostChecksInProcessAndAnswersKilnCore()
    {
        var answers = new List<(ulong, uint, string)>();
        UiEntityScreensNet.IsHosting = static () => true;
        UiEntityScreensNet.LocalPlayer = static () => new EntityId(1);
        UiEntityScreensNet.Answer = (id, why, reason) => answers.Add((id, why, reason));
        Assert.True(UiEntityScreensNet.Ask(7, 800, 5));
        var c = Assert.Single(FakeEntityCheck.Checks);
        Assert.Equal((1u, 800u, 5u), (c.Player, c.Target, c.Screen));
        Assert.Empty(answers);  // decided on the server tick
        FakeEntityCheck.Decide(0, 0, "");
        Assert.Equal((7ul, 0u, ""), Assert.Single(answers));
        Assert.Equal(0, UiEntityScreensNet.WaitingCount);
        // the host's check not available here: an answer at once, NOT_CONFIRMED with its words (not SERVER_MISSING)
        FakeEntityCheck.CheckRc = UiEntityScreens.ErrUnavailable;
        FakeEntityCheck.Reason = "measured on another build";
        Assert.True(UiEntityScreensNet.Ask(8, 800, 3));
        Assert.Equal(8ul, answers[^1].Item1);
        Assert.Equal(17u, answers[^1].Item2);
        Assert.Contains("measured on another build", answers[^1].Item3);
        // a server answer arriving on a host is not handed on (the host answers itself)
        var count = FakeEntityScreens.Answers.Count;
        UiEntityScreensNet.OnAnswer(new EntityScreenAnswer(9, 0, ""));
        Assert.Equal(count, FakeEntityScreens.Answers.Count);
    }

    [Fact]
    public void TheServerChecksThePlayerAndAnswersTheAsker()
    {
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance, null, [3u], null)!;
        var replies = new List<(NetPeer, EntityScreenAnswer)>();
        UiEntityScreensNet.SendToClient = (p, m) => { replies.Add((p, m)); return true; };
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(55, 900, 4));
        var c = Assert.Single(FakeEntityCheck.Checks);
        Assert.Equal((3u, 900u, 4u), (c.Player, c.Target, c.Screen));
        Assert.Empty(replies);
        FakeEntityCheck.Decide(0, 14, "the entity's water lock refuses now");
        var (to, answer) = Assert.Single(replies);
        Assert.Same(peer, to);
        Assert.Equal(new EntityScreenAnswer(55, 14, "the entity's water lock refuses now"), answer);
        // refusals before a check: an unknown player, a v1 kind, no native check, busy
        UiEntityScreensNet.OnServerAsk(peer, EntityId.None, new EntityScreenAsk(56, 900, 3));
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(57, 900, 1));
        FakeEntityCheck.CheckRc = UiEntityScreens.BufferTooSmall;
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(58, 900, 3));
        Assert.Equal(new ulong[] { 55, 56, 57, 58 }, replies.Select(r => r.Item2.Id));
        Assert.All(replies.Skip(1), r => Assert.Equal(17u, r.Item2.Why));
        Assert.Contains("too many", replies[^1].Item2.Reason);
        FakeEntityCheck.Free();
        UiEntityScreensNet.ResetForTests();
        UiEntityScreensNet.SendToClient = (p, m) => { replies.Add((p, m)); return true; };
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(59, 900, 3));
        Assert.Equal((59ul, 17u), (replies[^1].Item2.Id, replies[^1].Item2.Why));
        Assert.Contains("no kiln.ui.entitycheck", replies[^1].Item2.Reason);
        FakeEntityCheck.Install();
        // a long reason is cut to what kiln-core's field holds, on a whole character
        var reason = new string('é', 200);
        UiEntityScreensNet.ResetForTests();
        UiEntityScreensNet.SendToClient = (p, m) => { replies.Add((p, m)); return true; };
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(60, 900, 3));
        FakeEntityCheck.Decide(^1, 17, reason);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(replies[^1].Item2.Reason) <= UiEntityScreensNet.ReasonBytes);
        Assert.StartsWith("éé", replies[^1].Item2.Reason);
    }

    // ---- v4 (0.2.0-dev.32.17): the altar's pages, the crafting kinds asked to the server, ServerConfirmed ----

    [Fact]
    public async Task AltarPagesAreKindsAndTheResultSaysWhetherTheServerConfirmed()
    {
        FakeEntityScreens.Screens = 0x7FEu;  // kinds 1..10
        foreach (var kind in new[] { EntityScreenKind.AltarUpgrade, EntityScreenKind.FlameUpgrade, EntityScreenKind.AltarDeactivate,
                     EntityScreenKind.AltarReskill, EntityScreenKind.AltarItemPickup })
            Assert.True(Ui.CanOpenEntityScreen(kind), kind.ToString());
        var mod = Mod("screens-v4", 78);
        try
        {
            var page = As(mod, () => Ui.OpenEntityScreen(new EntityId(820), EntityScreenKind.AltarReskill, Ct));
            Assert.Equal((820u, 9u), (Requests[^1].Target, Requests[^1].Screen));
            FakeEntityScreens.Deliver(UiEntityScreens.Opened, flags: 1);
            UiKeyDispatch.Drain();
            var opened = await page;
            Assert.True(opened.Opened && opened.ServerConfirmed);
            // a crafting screen no server could check (F_UNCHECKED): opened, not confirmed
            var npc = As(mod, () => Ui.OpenEntityScreen(Npc, EntityScreenKind.NpcCrafting, Ct));
            FakeEntityScreens.Deliver(UiEntityScreens.Opened, flags: 2);
            UiKeyDispatch.Drain();
            var unchecked_ = await npc;
            Assert.True(unchecked_.Opened);
            Assert.False(unchecked_.ServerConfirmed);
            // a refusal is never confirmed; Kiln's protection is its own refusal
            var station = As(mod, () => Ui.OpenEntityScreen(Station, EntityScreenKind.StationCrafting, Ct));
            FakeEntityScreens.Deliver(UiEntityScreens.NotOpened, 19, "Kiln's protection refuses the player this entity (zone 5 denies Interact)", flags: 1);
            UiKeyDispatch.Drain();
            var refused = await station;
            Assert.Equal((EntityScreenRefusal.Protected, false), (refused.Refusal, refused.ServerConfirmed));
            Assert.Contains("zone 5", refused.Reason);
        }
        finally { mod.Retire(); }
        // a kiln-core older than 0.2.0-dev.32.17 does not open the pages
        FakeEntityScreens.Screens = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5);
        Assert.False(Ui.CanOpenEntityScreen(EntityScreenKind.AltarUpgrade));
        Assert.Contains("does not open AltarUpgrade", Ui.EntityScreenUnavailableReason(EntityScreenKind.AltarUpgrade));
        Assert.False(Ui.CanOpenEntityScreen((EntityScreenKind)11));
    }

    [Fact]
    public void AClientAsksOnTheCheckChannelWhereTheServerHasIt()
    {
        var wide = new List<EntityScreenAsk>();
        var old = new List<EntityScreenAsk>();
        UiEntityScreensNet.IsHosting = static () => false;
        UiEntityScreensNet.SendCheckToServer = m => { wide.Add(m); return true; };
        UiEntityScreensNet.SendToServer = m => { old.Add(m); return true; };
        // a Kiln server of 0.2.0-dev.32.17 or newer: every kind on kiln:ui.entitycheck
        UiEntityScreensNet.ServerHasCheckChannel = static () => true;
        UiEntityScreensNet.ServerHasChannel = static () => true;
        Assert.True(UiEntityScreensNet.Ask(1, 500, 1));
        Assert.True(UiEntityScreensNet.Ask(2, 820, 6));
        Assert.True(UiEntityScreensNet.Ask(3, 800, 3));
        Assert.Equal(new[] { new EntityScreenAsk(1, 500, 1), new EntityScreenAsk(2, 820, 6), new EntityScreenAsk(3, 800, 3) }, wide);
        Assert.Empty(old);
        // a Kiln server of 0.2.0-dev.32.3 to 32.16: the older channel for a chest, factory or altar only; a crafting kind
        // or a page is not sent (kiln-core opens a crafting kind on the client's checks, refuses a page SERVER_MISSING)
        UiEntityScreensNet.ServerHasCheckChannel = static () => false;
        Assert.True(UiEntityScreensNet.Ask(4, 800, 5));
        Assert.False(UiEntityScreensNet.Ask(5, 500, 1));
        Assert.False(UiEntityScreensNet.Ask(6, 600, 2));
        Assert.False(UiEntityScreensNet.Ask(7, 820, 6));
        Assert.Equal(new EntityScreenAsk(4, 800, 5), Assert.Single(old));
        // vanilla: nothing sent
        UiEntityScreensNet.ServerHasChannel = static () => false;
        Assert.False(UiEntityScreensNet.Ask(8, 500, 1));
        Assert.Equal(3, wide.Count);
        Assert.Single(old);
        Assert.Equal(0, FakeEntityCheck.Checks.Count);
    }

    [Fact]
    public void ACheckChannelSendFailureDoesNotBecomeAClientOnlyCraftingOpen()
    {
        UiEntityScreensNet.IsHosting = static () => false;
        UiEntityScreensNet.ServerHasCheckChannel = static () => true;
        UiEntityScreensNet.SendCheckToServer = static _ => false;
        var answers = new List<(ulong Id, uint Why, string Reason)>();
        UiEntityScreensNet.Answer = (id, why, reason) => answers.Add((id, why, reason));
        // Returning false tells native code "no server checks this kind" and enables its unchecked fallback.
        Assert.True(UiEntityScreensNet.Ask(81, 500, 1));
        Assert.Equal((81ul, 17u), (Assert.Single(answers).Id, answers[0].Why));
        Assert.Contains("send", answers[0].Reason);
    }

    [Fact]
    public unsafe void AThrowingCheckLinkAnswersNotConfirmedInsteadOfReportingNoServer()
    {
        UiEntityScreensNet.IsHosting = static () => false;
        UiEntityScreensNet.ServerHasCheckChannel = static () => true;
        UiEntityScreensNet.SendCheckToServer = static _ => throw new InvalidOperationException("test send fault");
        var answers = new List<(ulong Id, uint Why, string Reason)>();
        UiEntityScreensNet.Answer = (id, why, reason) => answers.Add((id, why, reason));
        Assert.True(UiEntityScreensNet.Link());
        var ask = (delegate* unmanaged[Cdecl]<ulong, uint, uint, void*, uint>)Assert.Single(FakeEntityScreens.Links);
        Assert.Equal(1u, ask(82, 500, 1, null));
        Assert.Equal((82ul, 17u), (Assert.Single(answers).Id, answers[0].Why));
    }

    [Theory]
    [InlineData(NetPeerState.Connecting)]
    [InlineData(NetPeerState.Rejected)]
    [InlineData(NetPeerState.Closed)]
    public void AnUnreadyConnectionIsNotEvidenceOfAVanillaServer(NetPeerState state)
    {
        var engine = typeof(Network).Assembly.GetType("Kiln.NetEngine", throwOnError: true)!;
        var link = engine.GetField("_link", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var previous = link.GetValue(null);
        try
        {
            var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance, null, [3u], null)!;
            typeof(NetPeer).GetProperty(nameof(NetPeer.State))!.SetValue(peer, state);
            link.SetValue(null, peer);
            UiEntityScreensNet.IsHosting = static () => false;
            UiEntityScreensNet.ServerHasCheckChannel = static () => false;
            UiEntityScreensNet.ServerHasChannel = static () => false;
            var answers = new List<(ulong Id, uint Why, string Reason)>();
            UiEntityScreensNet.Answer = (id, why, reason) => answers.Add((id, why, reason));
            Assert.True(UiEntityScreensNet.Ask(83, 500, 1));
            Assert.Equal((83ul, 17u), (Assert.Single(answers).Id, answers[0].Why));
        }
        finally { link.SetValue(null, previous); }
    }

    [Fact]
    public void TheServerChecksEveryKindOnTheCheckChannelAndAnswersThere()
    {
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance, null, [3u], null)!;
        var wide = new List<(NetPeer, EntityScreenAnswer)>();
        var old = new List<(NetPeer, EntityScreenAnswer)>();
        UiEntityScreensNet.SendCheckToClient = (p, m) => { wide.Add((p, m)); return true; };
        UiEntityScreensNet.SendToClient = (p, m) => { old.Add((p, m)); return true; };
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(70, 500, 1));
        var c = Assert.Single(FakeEntityCheck.Checks);
        Assert.Equal((3u, 500u, 1u), (c.Player, c.Target, c.Screen));
        FakeEntityCheck.Decide(0, 19, "Kiln's protection refuses the player this entity (protected object 41)");
        var (to, answer) = Assert.Single(wide);
        Assert.Same(peer, to);
        Assert.Equal(new EntityScreenAnswer(70, 19, "Kiln's protection refuses the player this entity (protected object 41)"), answer);
        Assert.Empty(old);
        // a page; then the kinds the channel does not know
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(71, 820, 10));
        Assert.Equal(10u, FakeEntityCheck.Checks[^1].Screen);
        FakeEntityCheck.Decide(^1, 0, "");
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(72, 820, 11));
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(73, 820, 0));
        Assert.Equal(new[] { (70ul, 19u), (71ul, 0u), (72ul, 17u), (73ul, 17u) }, wide.Select(w => (w.Item2.Id, w.Item2.Why)));
        // the older channel keeps its kinds (a crafting kind there is refused, as before)
        UiEntityScreensNet.OnServerAsk(peer, new EntityId(3), new EntityScreenAsk(74, 500, 1));
        Assert.Equal((74ul, 17u), (old[^1].Item2.Id, old[^1].Item2.Why));
        // This server advertised the checking channel but its check is off: NOT_CONFIRMED for every kind.
        // That is a failed check, not evidence of an older/vanilla server.
        FakeEntityCheck.CheckRc = UiEntityScreens.ErrUnavailable;
        FakeEntityCheck.Reason = "measured on another build";
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(75, 600, 2));
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(76, 800, 3));
        Assert.Equal(((75ul, 17u), (76ul, 17u)), ((wide[^2].Item2.Id, wide[^2].Item2.Why), (wide[^1].Item2.Id, wide[^1].Item2.Why)));
        Assert.Contains("measured on another build", wide[^2].Item2.Reason);
        FakeEntityCheck.Free();
        UiEntityScreensNet.ResetForTests();
        UiEntityScreensNet.SendCheckToClient = (p, m) => { wide.Add((p, m)); return true; };
        UiEntityScreensNet.OnServerCheckAsk(peer, new EntityId(3), new EntityScreenAsk(77, 500, 1));
        Assert.Equal((77ul, 17u), (wide[^1].Item2.Id, wide[^1].Item2.Why));
        Assert.Contains("no kiln.ui.entitycheck", wide[^1].Item2.Reason);
        FakeEntityCheck.Install();
    }

    [Fact]
    public void AHostChecksACraftingKindInProcessToo()
    {
        var answers = new List<(ulong, uint, string)>();
        UiEntityScreensNet.IsHosting = static () => true;
        UiEntityScreensNet.LocalPlayer = static () => new EntityId(1);
        UiEntityScreensNet.Answer = (id, why, reason) => answers.Add((id, why, reason));
        Assert.True(UiEntityScreensNet.Ask(9, 600, 2));
        Assert.Equal((1u, 600u, 2u), (FakeEntityCheck.Checks[^1].Player, FakeEntityCheck.Checks[^1].Target, FakeEntityCheck.Checks[^1].Screen));
        FakeEntityCheck.Decide(^1, 0, "");
        Assert.Equal((9ul, 0u, ""), Assert.Single(answers));
        FakeEntityCheck.CheckRc = UiEntityScreens.ErrUnavailable;
        Assert.True(UiEntityScreensNet.Ask(10, 500, 1));
        Assert.Equal((10ul, 17u), (answers[^1].Item1, answers[^1].Item2));  // the host's failed check cannot allow an unchecked open
    }

    [Fact]
    public void AnAnswerFromTheServerReachesKilnCore()
    {
        UiEntityScreensNet.IsHosting = static () => false;
        UiEntityScreensNet.OnAnswer(new EntityScreenAnswer(12, 0, ""));
        UiEntityScreensNet.OnAnswer(new EntityScreenAnswer(13, 15, "opens another screen (21, not 22)"));
        Assert.Equal(new[] { (12ul, 0u, ""), (13ul, 15u, "opens another screen (21, not 22)") }, FakeEntityScreens.Answers);
    }

    [Fact]
    public void TheMessagesRoundTrip()
    {
        var w = new NetWriter();
        EntityScreenAsk.Encode(new EntityScreenAsk(ulong.MaxValue, 0xabcdef, 5), w);
        var r = new NetReader(w.ToArray());
        Assert.Equal(new EntityScreenAsk(ulong.MaxValue, 0xabcdef, 5), EntityScreenAsk.Decode(ref r));
        w = new NetWriter();
        EntityScreenAnswer.Encode(new EntityScreenAnswer(3, 17, "no"), w);
        r = new NetReader(w.ToArray());
        Assert.Equal(new EntityScreenAnswer(3, 17, "no"), EntityScreenAnswer.Decode(ref r));
    }
}

/// <summary>The fake kiln.ui.entitycheck table: checks recorded, kiln-core's done() called by the test.</summary>
internal static unsafe class FakeEntityCheck
{
    public static UiEntityScreensNet.CheckTable* Table;
    public static int CheckRc;
    public static string Reason = "";
    public static readonly List<(ulong Owner, uint Player, uint Target, uint Screen, nint Done, nint User)> Checks = [];

    public static void Install()
    {
        Table = (UiEntityScreensNet.CheckTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiEntityScreensNet.CheckTable));
        *Table = new() { Header = new() { Size = (uint)sizeof(UiEntityScreensNet.CheckTable), Version = 1 }, Status = &Status, Check = &Check };
        FakeUi.FakeUiTable.Other[UiEntityScreensNet.CheckService] = (nint)Table;
        (CheckRc, Reason) = (0, "");
        Checks.Clear();
    }

    public static void Free()
    {
        if (Table == null) return;
        FakeUi.FakeUiTable.Other.Remove(UiEntityScreensNet.CheckService);
        NativeMemory.Free(Table);
        Table = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(UiEntityScreensNet.CheckStatus* s)
    {
        s->Available = CheckRc == 0 ? 1u : 0u;
        var bytes = System.Text.Encoding.UTF8.GetBytes(Reason);
        var n = Math.Min(bytes.Length, UiEntityScreens.ReasonBytes - 1);
        for (var i = 0; i < n; i++) s->Reason[i] = bytes[i];
        s->Reason[n] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Check(ulong owner, uint player, uint target, uint screen,
        delegate* unmanaged[Cdecl]<ulong, uint, byte*, void*, void> done, void* user, ulong* id)
    {
        *id = 0;
        if (CheckRc != 0) return CheckRc;
        Checks.Add((owner, player, target, screen, (nint)done, (nint)user));
        *id = (ulong)Checks.Count;
        return 0;
    }

    /// <summary>kiln-core's decision of a check (the server tick), as its done() delivers it.</summary>
    public static void Decide(Index index, uint why, string reason)
    {
        var c = Checks[index];
        var bytes = System.Text.Encoding.UTF8.GetBytes(reason + "\0");
        fixed (byte* p = bytes)
            ((delegate* unmanaged[Cdecl]<ulong, uint, byte*, void*, void>)c.Done)((ulong)(index.GetOffset(Checks.Count) + 1), why, p,
                (void*)c.User);
    }
}
