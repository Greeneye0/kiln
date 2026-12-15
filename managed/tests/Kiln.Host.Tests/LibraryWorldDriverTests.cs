// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private static unsafe class SessionCore
    {
        internal static uint State, Kind, Serial, Process;
        internal static ulong Step;
        internal static nuint Current, Reported;
        internal static bool OnThread;

        internal static KilnApi Open(bool client)
        {
            Process = client ? KilnAbi.SideClient : KilnAbi.SideServer;
            Kind = KilnAbi.WorldServer;
            State = client ? KilnSessionInfo.Host : KilnSessionInfo.Dedicated;
            Serial = 1;
            Current = Reported = 40;
            OnThread = true;
            Step = 0;
            return new() { Size = (uint)sizeof(KilnApi), AbiVersion = KilnAbi.Version, Side = &Side,
                Session = &Session, World = &World, OnWorldThread = &OnWorldThread };
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint Side() => Process;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static nuint World(uint kind) => kind == Kind ? Current : 0;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static byte OnWorldThread(uint kind) => (byte)(kind == Kind && OnThread ? 1 : 0);
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Session(void* output)
        {
            var info = (KilnSessionInfo*)output;
            if (info->Size != sizeof(KilnSessionInfo)) return KilnAbi.ErrInvalidArgument;
            info->Side = Process;
            info->State = State;
            info->Steps[Kind] = Step;
            info->Worlds[Kind] = Reported;
            info->Sessions[Kind] = Serial;
            return KilnAbi.Ok;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void OnlyTheCurrentCoreSessionAndMatchingWorldStepCanStartQueries(bool hosted)
    {
        Sample("Ledger", true);
        using var manager = NewManager(new FakeHost(), new() { Libraries = LibraryTarget.Fixture,
            Side = hosted ? ManifestSide.Client : ManifestSide.Server });
        manager.PreparePackageFiles();
        manager.LoadAll();
        if (hosted) manager.StartHosting();
        var mod = manager.Find("ledger")!.ModContext;
        var driver = new LibraryWorldDriver(manager, hosted);
        var api = SessionCore.Open(hosted);
        LibraryWorld observed = default;
        mod.Tick.Pre += (in TickInfo _) => observed = mod.Libraries.World;
        void Check(LibraryStatus status, bool started = true, bool staleStep = false)
        {
            var current = api;
            var tick = Tick(++SessionCore.Step);
            driver.Update(&current, tick.Step + (staleStep ? 1ul : 0), started);
            observed = default;
            manager.Pre(tick, []);
            Assert.Equal(status, observed.Status);
            Assert.Equal(status == LibraryStatus.Success ? LibraryRole.Authority : LibraryRole.None, observed.Role);
        }

        manager.PostEvent(new ServerStartedEvent(1, "public"));
        Check(LibraryStatus.Pending, started: false);
        SessionCore.OnThread = false;
        Check(LibraryStatus.Pending);
        SessionCore.OnThread = true;
        SessionCore.Reported++;
        Check(LibraryStatus.Pending);
        SessionCore.Reported = SessionCore.Current;
        Check(LibraryStatus.Pending, staleStep: true);
        Check(LibraryStatus.Success);
        var first = observed;
        Check(LibraryStatus.Success);
        Assert.Equal(first, observed);
        SessionCore.Reported = ++SessionCore.Current;
        Check(LibraryStatus.Pending);
        Check(LibraryStatus.Pending); // a new address may not repair a consumed serial
        SessionCore.Serial++;
        Check(LibraryStatus.Success);
        Assert.NotEqual(first, observed);
        SessionCore.State = KilnSessionInfo.Remote;
        Check(LibraryStatus.Pending);
        SessionCore.State = hosted ? KilnSessionInfo.Host : KilnSessionInfo.Dedicated;
        Check(LibraryStatus.Pending);
        SessionCore.Serial++;
        Check(LibraryStatus.Success);
        api.Session = null;
        Check(LibraryStatus.Pending);
        driver.Retire();
        manager.UnloadAll("done");
    }

    [Fact]
    public unsafe void AJoinedClientCannotReuseWorkAcrossStopHostAndReconnect()
    {
        Sample("Compass", true);
        var host = new FakeHost();
        using var manager = NewManager(host, new() { Libraries = LibraryTarget.Fixture, Side = ManifestSide.Client });
        manager.PreparePackageFiles();
        manager.LoadAll();
        var driver = new LibraryWorldDriver(manager, true);
        var api = SessionCore.Open(true);
        void Run(string expected)
        {
            var tick = Tick(++SessionCore.Step);
            var current = api;
            driver.Update(&current, tick.Step, manager.Hosting);
            manager.Pre(tick, []);
            Assert.True(host.Has($"Compass {tick.Step} {expected}"), host.Dump());
        }
        SessionCore.Kind = KilnAbi.WorldClient;
        Run("Pending None"); // a host snapshot cannot grant the joined role
        SessionCore.State = KilnSessionInfo.Remote;
        Run("Success Client");
        driver.Stopping(KilnAbi.WorldClient, 1);
        Run("Pending None");
        Assert.False(host.Has("continuation from 2"));
        SessionCore.Serial++;
        Run("Success Client");
        driver.Stopping(KilnAbi.WorldClient, 1); // late event
        Run("Success Client");
        Assert.True(host.Has("continuation from 4 Client"));
        manager.StartHosting();
        SessionCore.Kind = KilnAbi.WorldServer;
        SessionCore.State = KilnSessionInfo.Host;
        SessionCore.Serial = 1;
        Run("WrongRole None");
        manager.StopHosting("switch");
        SessionCore.Kind = KilnAbi.WorldClient;
        SessionCore.State = KilnSessionInfo.Remote;
        SessionCore.Serial = 3;
        Run("Success Client");
        Assert.False(host.Has("continuation from 5"));
        Assert.False(host.Has("Success Authority"));
        manager.UnloadAll("done");
    }
}
