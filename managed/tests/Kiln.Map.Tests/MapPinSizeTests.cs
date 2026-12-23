// SPDX-License-Identifier: MIT
// MapPinSize (GitHub issue 330): what a mod's size sends to kiln.markers.map v4, whose handle drops it, the bad numbers,
// the answers where it is off, a late call and a table older than v4. Which of several mods' sizes is in force, and the
// draw itself, are kiln-markers' (pin_size.cpp).
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

#pragma warning disable KILNX002  // MapPinSize is experimental

namespace MapTests;

public sealed unsafe class MapPinSizeTests : MapTestBase, IDisposable
{
    private readonly List<(ulong Owner, double Scale)> _sent = new();
    private readonly List<ModContext> _mods = new();
    private int _rc = MapNative.Ok;
    private double _inForce = 1;

    public MapPinSizeTests()
    {
        MapPinSizeCalls.ResetForTests();
        MapPinSizeCalls.CapOverride = () => (true, "");
        MapPinSizeCalls.SetOverride = (owner, scale) => { _sent.Add((owner, scale)); return _rc; };
        MapPinSizeCalls.ScaleOverride = () => _inForce;
    }

    public new void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        MapPinSizeCalls.ResetForTests();
        base.Dispose();
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());
        _mods.Add(mod);
        return mod;
    }

    private static IDisposable As(ModContext mod, double scale)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return MapPinSize.SetScale(scale); }
        finally { ModContext.CurrentMod = previous; }
    }

    [Fact]
    public void Only_a_mods_newest_handle_drops_its_size()
    {
        var mod = Mod("pins.small", 91);
        var first = As(mod, 0.5);
        var second = As(mod, 0.7);
        first.Dispose();  // replaced: does nothing
        Assert.Equal(new[] { (91ul, 0.5), (91ul, 0.7) }, _sent);
        second.Dispose();
        second.Dispose();
        Assert.Equal(new[] { (91ul, 0.5), (91ul, 0.7), (91ul, 0d) }, _sent);
    }

    [Fact]
    public void Each_mod_sets_and_drops_its_own()
    {
        var a = As(Mod("pins.a", 91), 0.5);
        var b = As(Mod("pins.b", 92), 2);
        a.Dispose();
        b.Dispose();
        Assert.Equal(new[] { (91ul, 0.5), (92ul, 2d), (91ul, 0d), (92ul, 0d) }, _sent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e39)]
    [InlineData(1e-50)]
    public void A_bad_scale_is_an_argument_error_and_sets_nothing(double scale)
    {
        Assert.Throws<ArgumentException>(() => MapPinSize.SetScale(scale));
        Assert.Empty(_sent);
    }

    [Fact]
    public void The_scale_in_force_is_read()
    {
        Assert.True(MapPinSize.Available);
        Assert.Equal("", MapPinSize.UnavailableReason);
        Assert.Equal(1, MapPinSize.Scale);
        _inForce = 0.25;
        Assert.Equal(0.25, MapPinSize.Scale);
    }

    [Fact]
    public void Where_it_is_off_it_says_why_and_reads_the_games_size()
    {
        _inForce = 0.5;
        MapPinSizeCalls.CapOverride = () => (false, "markers.map_pin_size is off");
        Assert.False(MapPinSize.Available);
        Assert.Equal("markers.map_pin_size is off", MapPinSize.UnavailableReason);
        Assert.Equal(1, MapPinSize.Scale);
        Assert.Equal("markers.map_pin_size", Assert.Throws<KilnUnavailableException>(() => MapPinSize.SetScale(0.5)).Capability);
        Assert.Empty(_sent);
        MapPinSizeCalls.CapOverride = null;  // MapTestBase's game is no client
        Assert.False(MapPinSize.Available);
        Assert.Contains("client", MapPinSize.UnavailableReason);
    }

    [Fact]
    public void Kiln_markers_refusals_are_the_documented_errors()
    {
        var mod = Mod("pins.refused", 91);
        _rc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => As(mod, 0.5));
        _rc = MapNative.Unavailable;
        Assert.Equal("markers.map_pin_size", Assert.Throws<KilnUnavailableException>(() => As(mod, 0.5)).Capability);
        _rc = MapNative.Revoked;
        Assert.Throws<KilnUnavailableException>(() => As(mod, 0.5));
    }

    [Fact]
    public void A_late_call_sets_nothing()
    {
        var mod = Mod("pins.late", 93);
        LateCalls.LateCall(mod, () => MapPinSize.SetScale(0.5).Dispose(), () => $"sent={_sent.Count}",
            LateCallShapes.OnTick | LateCallShapes.DeadOnWorker,
            e => e is KilnUnavailableException && e.Message.Contains("is unloading", StringComparison.Ordinal));
        LateCalls.LateCall(mod, () => MapPinSize.SetScale(0.5).Dispose(), () => $"sent={_sent.Count}",
            LateCallShapes.NullUnderFlow, static _ => false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Set(ulong owner, double scale) => MapNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Get(double* scale) => MapNative.Ok;

    [Fact]
    public void A_table_older_than_v4_has_no_pin_size()
    {
        Assert.Equal(56, sizeof(MapNative.MarkersTable));
        Assert.Equal(40, (int)Marshal.OffsetOf<MapNative.MarkersTable>(nameof(MapNative.MarkersTable.SetPinScale)));
        Assert.Equal(48, (int)Marshal.OffsetOf<MapNative.MarkersTable>(nameof(MapNative.MarkersTable.PinScale)));
        MapNative.MarkersTable table = default;
        table.Header.Version = 4;
        table.Header.Size = (uint)MapNative.MarkersV4Size;
        table.SetPinScale = &Set;
        table.PinScale = &Get;
        Assert.True(MapNative.V4(&table) == &table);
        table.Header.Version = 5;  // future v5 table: v4 prefix still valid
        table.Header.Size = (uint)MapNative.MarkersV4Size + 8;
        Assert.True(MapNative.V4(&table) == &table);
        table.Header.Version = 4;  // short size
        table.Header.Size = (uint)MapNative.MarkersV3Size;
        Assert.True(MapNative.V4(&table) == null);
        table.Header.Version = 3;  // kiln-markers up to 33.x
        table.Header.Size = (uint)MapNative.MarkersV3Size;
        Assert.True(MapNative.V4(&table) == null);
        Assert.True(MapNative.V4(null) == null);
    }

    [Fact]
    public void Unloading_a_mod_drops_its_newest_entry_so_late_dispose_sends_nothing()
    {
        var mod = Mod("pins.unload", 94);
        var handle = As(mod, 0.5);
        Assert.Equal(new[] { (94ul, 0.5) }, _sent);
        mod.Retire();
        handle.Dispose();  // native already dropped it at owner retirement; managed Newest was cleaned too
        handle.Dispose();
        Assert.Equal(new[] { (94ul, 0.5) }, _sent);
        Assert.Empty(Logs);
    }

    private sealed class OneTickThread(int tick, IKilnBackend inner) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => Environment.CurrentManagedThreadId == tick;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
    }

    [Fact]
    public void A_live_mods_own_thread_uses_the_mods_owner_and_cleans_up_on_unload()
    {
        var mod = Mod("pins.worker", 95);
        var previousBackend = Backend.Current;
        Backend.Current = new OneTickThread(Environment.CurrentManagedThreadId, previousBackend);
        IDisposable? handle = null;
        Exception? error = null;
        try
        {
            var flow = ModAttribution.Enter(mod);
            var thread = new Thread(() =>
            {
                try { handle = MapPinSize.SetScale(0.4); }
                catch (Exception e) { error = e; }
            });
            thread.Start();
            ModAttribution.Restore(flow);
            thread.Join();
        }
        finally { Backend.Current = previousBackend; }
        Assert.Null(error);
        Assert.NotNull(handle);
        Assert.Equal(new[] { (95ul, 0.4) }, _sent);
        mod.Retire();
        handle!.Dispose();
        Assert.Equal(new[] { (95ul, 0.4) }, _sent);
    }

    [Fact]
    public void A_mod_unloading_between_lookup_and_set_does_not_throw_on_its_own_thread()
    {
        var mod = Mod("pins.mid", 96);
        mod.Retire();
        Assert.Null(ModContext.CurrentMod);
        MapPinSizeCalls.Set(0.5, mod, late: false).Dispose();
        Assert.Empty(_sent);
        ModContext.CurrentMod = mod;
        try
        {
            var e = Assert.Throws<KilnUnavailableException>(() => MapPinSizeCalls.Set(0.5, mod, late: false));
            Assert.Contains("is unloading", e.Message, StringComparison.Ordinal);
        }
        finally { ModContext.CurrentMod = null; }
        Assert.Empty(_sent);
    }
}
