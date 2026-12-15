// SPDX-License-Identifier: MIT
#if KILN_OBSERVATION_FIXTURE
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    private static unsafe class WeatherCore
    {
        private const string Fixture = "kiln_catalog_fixture";
        [DllImport(Fixture)] internal static extern nint catalog_make();
        [DllImport(Fixture)] internal static extern nint catalog_table(nint host);
        [DllImport(Fixture)] internal static extern void catalog_drop(nint host);
        [DllImport(Fixture)] internal static extern void catalog_enabled(nint host, int enabled);
        [DllImport(Fixture)] internal static extern void catalog_accept(nint host, int accept);
        [DllImport(Fixture)] internal static extern void catalog_deliver(nint host, long sample);
        [DllImport(Fixture)] internal static extern uint catalog_installs(nint host);
        [DllImport(Fixture)] internal static extern uint catalog_originals(nint host);
        [DllImport(Fixture)] internal static extern uint catalog_faults(nint host);
        internal static nint Table;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        internal static void* Lookup(KilnStr name, uint version) =>
            version == 1 && new ReadOnlySpan<byte>(name.Ptr, (int)name.Len).SequenceEqual("kiln.internal.library.observations"u8)
                ? (void*)Table : null;

        internal static KilnBuildInfo Build()
        {
            KilnBuildInfo build = new() { Size = (uint)sizeof(KilnBuildInfo), Side = KilnAbi.SideServer,
                Verified = 1, HooksEnabled = 1 };
            new Span<byte>(build.ExeSha256, 64).Fill((byte)'d');
            return build;
        }
    }

    [Fact]
    public unsafe void CatalogNeedsAVerifiedDedicatedBuildAndTheExactProjection()
    {
        var host = WeatherCore.catalog_make();
        try
        {
            var api = SessionCore.Open(false);
            api.Service = &WeatherCore.Lookup;
            var build = WeatherCore.Build();
            var table = *(NativeLibraryObservations.Table*)WeatherCore.catalog_table(host);
            WeatherCore.Table = (nint)(&table);
            Assert.NotNull(NativeLibraryObservations.FromHost(&api, in build, () => true));
            build.Verified = 0;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            build.Verified = 1;
            build.HooksEnabled = 0;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            build.HooksEnabled = 1;
            build.ExeSha256[63] = 0;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            build = WeatherCore.Build();
            SessionCore.Process = KilnAbi.SideClient;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            SessionCore.Process = KilnAbi.SideServer;
            table.Projection++;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            table.Projection--;
            table.Close = null;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            WeatherCore.Table = 0;
            Assert.Null(NativeLibraryObservations.FromHost(&api, in build, () => true));
            Assert.Equal(0u, WeatherCore.catalog_installs(host));
        }
        finally { WeatherCore.Table = 0; WeatherCore.catalog_drop(host); }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public unsafe void CatalogAliasesShareOneCheckedEntryAndOnlyObserveTheCurrentSession(bool reverse, bool install, bool burst)
    {
        string[] names = ["Skytime", "Barometer", "Weatherlog", "Cloudwatch", "Almanac"];
        for (var i = 0; i < names.Length; ++i) Sample(names[i], true, "archive" + (reverse ? names.Length - i : i));
        var native = WeatherCore.catalog_make();
        try
        {
            WeatherCore.Table = WeatherCore.catalog_table(native);
            if (!install) WeatherCore.catalog_accept(native, 0);
            var api = SessionCore.Open(false);
            api.Service = &WeatherCore.Lookup;
            var address = (nint)(&api);
            var build = WeatherCore.Build();
            LibraryWorldDriver? world = null;
            var bridge = NativeLibraryObservations.FromHost(&api, in build,
                () => world?.InDedicatedWorld((KilnApi*)address) == true);
            Assert.NotNull(bridge);
            var host = new FakeHost();
            using var manager = NewManager(host, new() { Libraries = LibraryInstallation.Installed, Observations = bridge });
            manager.PreparePackageFiles();
            manager.LoadAll();
            if (!install)
            {
                Assert.True(manager.Mods.Count == 0, host.Dump());
                Assert.True(host.Has("observation publication"), host.Dump());
                Assert.Equal(0u, WeatherCore.catalog_installs(native));
                Assert.Equal(host.OwnerIds.Count, host.Revoked.Count);
                return;
            }
            Assert.True(manager.Mods.Count == 5, host.Dump());
            Assert.Equal(1, bridge.Catalog.Used);
            Assert.Equal(1u, WeatherCore.catalog_installs(native));
            world = new LibraryWorldDriver(manager, false);
            void Pre()
            {
                var tick = Tick(++SessionCore.Step);
                world.Update((KilnApi*)address, tick.Step, true);
                manager.Pre(tick, []);
            }
            Pre();
            Assert.True(host.Has("Weatherlog observation Ready"), host.Dump());
            Assert.False(host.Has("weather timestamp"));
            Assert.Equal(0u, WeatherCore.catalog_originals(native));
            SessionCore.OnThread = false;
            WeatherCore.catalog_deliver(native, 101);
            SessionCore.OnThread = true;
            SessionCore.Reported++;
            WeatherCore.catalog_deliver(native, 102);
            SessionCore.Reported--;
            Pre();
            Assert.False(host.Has("weather timestamp"), host.Dump());

            const long sample = -9876543210123;
            WeatherCore.catalog_deliver(native, sample);
            // A single game tick may sample the weather several times. The
            // direct listener posts the first, the query reads the latest.
            var latest = burst ? long.MinValue : sample;
            if (burst) WeatherCore.catalog_deliver(native, latest);
            Pre();
            Assert.True(host.Has($"Cloudwatch weather timestamp {sample}"), host.Dump());
            Assert.True(host.Has($"Almanac weather timestamp {latest}"), host.Dump());
            Assert.Equal(burst ? 4u : 3u, WeatherCore.catalog_originals(native));
            for (var i = 0; i < 256; i++) WeatherCore.catalog_deliver(native, i);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 4096; i++) WeatherCore.catalog_deliver(native, i);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(burst ? 4356u : 4355u, WeatherCore.catalog_originals(native));
            SessionCore.Serial++;
            WeatherCore.catalog_deliver(native, 103);
            Pre();
            Assert.Equal(2, host.Lines.Count(l => l.Contains("weather timestamp")));
            Assert.True(manager.Unload("barometer", out _), host.Dump());
            Assert.Null(manager.Find("cloudwatch"));
            WeatherCore.catalog_deliver(native, long.MaxValue);
            Pre();
            Assert.True(host.Has($"Almanac weather timestamp {long.MaxValue}"), host.Dump());
            Assert.Single(host.Lines, l => l.Contains("Cloudwatch weather timestamp"));
            WeatherCore.catalog_enabled(native, 0);
            Pre();
            Assert.True(host.Has("Weatherlog observation Unavailable"), host.Dump());
            WeatherCore.catalog_enabled(native, 1);
            SessionCore.Serial++;
            Pre();
            WeatherCore.catalog_deliver(native, 104);
            Pre();
            Assert.False(host.Has("weather timestamp 104"), host.Dump());
            Assert.Equal(0u, WeatherCore.catalog_faults(native));
            Assert.Equal(1u, WeatherCore.catalog_installs(native));
            Assert.True(manager.Unload("skytime", out _), host.Dump());
            Assert.Empty(manager.Mods);
            Assert.Equal(host.OwnerIds.Count, host.Revoked.Count);
            Assert.True(manager.CollectAndCountLeaks(out var leaks) == 0, string.Join(", ", leaks));
            Assert.Equal(0L, bytes);
        }
        finally { WeatherCore.Table = 0; WeatherCore.catalog_drop(native); }
    }
}
#endif
