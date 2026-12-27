// SPDX-License-Identifier: MIT
// Kiln.Map's explored map, zoom steps and the game's own markers (0.2.0-dev.32.13, lane gel-native-map): the v3 / v2
// mirrors against the headers, the grid's texel of a position, a read's copy, a reveal's refusals and result, a mod's
// newest setting kept by its handle, and the rules sent to kiln-markers. kiln.map and kiln-markers are faked
// (MapFogCalls' and MapGameMarkerCalls' overrides).
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace MapTests;

public sealed class MapFogTests : MapTestBase
{
    // a 1024 m world: 128 x 128 texels of 8 m in tiles of 32
    private uint _flags = MapNative.FogReadOn | MapNative.FogRevealOn | MapNative.FogPresent | MapNative.FogZoomSteps;
    private readonly List<(MapNative.Reveal Q, Action<MapNative.Result> Done)> _reveals = new();
    private readonly List<float> _ranges = new();
    private readonly List<float[]> _zooms = new();
    private int _rc = MapNative.Ok;

    public MapFogTests()
    {
        MapRuntime.IsClientOverride = () => true;
        MapControl.ResetForTests();
        MapFogCalls.ResetForTests();
        MapGameMarkerCalls.ResetForTests();
        MapControl.MainThreadOverride = () => true;
        MapFogCalls.InfoOverride = () => new MapFogData(_flags, new MapFogGrid(3, 8, 1024, 128, 128, 32), 1, 0, 5,
            (_flags & MapNative.FogReadOn) == 0 ? "map.fog is not measured on this game build" : "");
        MapFogCalls.ReadOverride = (c, r, w, h, into) =>
        {
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                    into[y * w + x] = (byte)(c + x < 64 ? 255 : 0);  // the west half explored
            return _rc;
        };
        MapFogCalls.RevealOverride = (_, q, done) =>
        {
            _reveals.Add((q, done));
            return (_rc, _rc == MapNative.Ok ? (ulong)_reveals.Count : 0);
        };
        MapFogCalls.RangeOverride = (_, s) => { _ranges.Add(s); return MapNative.Ok; };
        MapFogCalls.ZoomOverride = (_, s) => { _zooms.Add(s); return MapNative.Ok; };
    }

    private static unsafe MapNative.Result Result(uint status, uint why, string text)
    {
        var r = new MapNative.Result { Size = (uint)sizeof(MapNative.Result), Op = MapNative.OpReveal, Status = status, Why = why };
        var b = System.Text.Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < b.Length && i < MapNative.ReasonBytes - 1; i++) r.Reason[i] = b[i];
        return r;
    }

    [Fact]
    public unsafe void TheMirrorsMatchTheHeaders()
    {
        Assert.Equal(32, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.ReadFog)));
        Assert.Equal(64, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.ZoomSteps)));
        Assert.Equal(72, MapNative.V3Size); // an older v3 without the optional bridge still serves fog and zoom
        Assert.Equal(72, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.InvalidateMarkers)));
        Assert.Equal(208, sizeof(MapNative.Fog));
        Assert.Equal(16, (int)Marshal.OffsetOf<MapNative.Fog>(nameof(MapNative.Fog.TexelMetres)));
        Assert.Equal(24, (int)Marshal.OffsetOf<MapNative.Fog>(nameof(MapNative.Fog.Width)));
        Assert.Equal(36, (int)Marshal.OffsetOf<MapNative.Fog>(nameof(MapNative.Fog.RangeScale)));
        Assert.Equal(48, (int)Marshal.OffsetOf<MapNative.Fog>("Reason"));
        Assert.Equal(40, sizeof(MapNative.Reveal));
        Assert.Equal(16, (int)Marshal.OffsetOf<MapNative.Reveal>(nameof(MapNative.Reveal.X)));
        Assert.Equal(32, (int)Marshal.OffsetOf<MapNative.Reveal>(nameof(MapNative.Reveal.Radius)));
        Assert.Equal(16, (int)Marshal.OffsetOf<MapNative.MarkersTable>(nameof(MapNative.MarkersTable.SetGameRules)));
        Assert.Equal(24, (int)Marshal.OffsetOf<MapNative.MarkersTable>(nameof(MapNative.MarkersTable.GameRows)));
        Assert.Equal(16, sizeof(MapNative.GameRule));
        Assert.Equal(48, sizeof(MapNative.GameRow));
        Assert.Equal(20, (int)Marshal.OffsetOf<MapNative.GameRow>(nameof(MapNative.GameRow.LocaId)));
        Assert.Equal(24, (int)Marshal.OffsetOf<MapNative.GameRow>(nameof(MapNative.GameRow.X)));
    }

    [Fact]
    public void TheGridHasRowZeroInTheNorth()
    {
        var g = MapFog.Grid!;
        Assert.Equal((0, 0), g.TexelOf(new WorldPosition(1, 0, 1023)));
        Assert.Equal((127, 127), g.TexelOf(new WorldPosition(1023, 0, 1)));
        Assert.Equal((12, 115), g.TexelOf(new WorldPosition(100, 0, 100)));
        Assert.Equal(new WorldPosition(4, 0, 1020), g.CenterOf(0, 0));
        Assert.False(g.Contains(128, 0));
    }

    [Fact]
    public void AReadCopiesTheTexelsAndAnswersByPosition()
    {
        Assert.True(MapFog.CanRead);
        var all = MapFog.Read()!;
        Assert.Equal((128, 128), (all.Width, all.Height));
        Assert.Equal(0.5, all.ExploredFraction(), 6);
        Assert.True(all.IsExplored(new WorldPosition(100, 0, 500)));
        Assert.False(all.IsExplored(new WorldPosition(900, 0, 500)));
        var part = MapFog.Read(new WorldPosition(512, 0, 512), 40)!;  // the texels round a disc: columns 59..69
        Assert.Equal((59, 59, 11, 11), (part.Column, part.Row, part.Width, part.Height));
        Assert.Equal(255, part[63, 60]);
        Assert.Equal(0, part[64, 60]);
        Assert.Equal(0, part[0, 0]);  // outside the copy
        _flags = MapNative.FogPresent;
        var off = Assert.Throws<KilnUnavailableException>(() => MapFog.Read());
        Assert.Equal("map.fog", off.Capability);
        Assert.Contains("not measured", MapFog.UnavailableReason);
        _flags = MapNative.FogReadOn;  // no client world
        Assert.Null(MapFog.Read());
        Assert.Null(MapFog.Grid);
        Assert.Throws<ArgumentOutOfRangeException>(() => MapFog.Read(0, 0, 0, 4));
    }

    [Fact]
    public async Task ARevealGoesToKilnMapAndEndsWithItsResult()
    {
        // bad arguments throw at the call (not in the task)
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = MapFog.Reveal(new WorldPosition(1, 0, 1), 513); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = MapFog.Reveal(new WorldPosition(1, 0, 1), 0); });
        Assert.Throws<ArgumentException>(() => { _ = MapFog.Reveal(new WorldPosition(double.NaN, 0, 1), 10); });
        var t = MapFog.Reveal(new WorldPosition(300, 7, 400), 64);
        var (q, done) = Assert.Single(_reveals);
        Assert.Equal((300.0, 400.0, 64.0, 3ul), (q.X, q.Z, q.Radius, q.Session));
        Assert.False(t.IsCompleted);
        done(Result(MapNative.Done, 0, "revealed 64 m at (300, 400)"));
        var r = await t;
        Assert.True(r.Ok);
        var late = MapFog.Reveal(new WorldPosition(300, 0, 400), 64);
        _reveals[1].Done(Result(MapNative.Refused, 7, "the game's discover did not run"));
        Assert.Equal(MapFogRefusal.NotSeen, (await late).Refusal);
        MapControl.MainThreadOverride = () => false;
        Assert.Equal(MapFogRefusal.WrongThread, (await MapFog.Reveal(new WorldPosition(1, 0, 1), 8)).Refusal);
        MapControl.MainThreadOverride = () => true;
        _rc = MapNative.BufferTooSmall;
        Assert.Equal(MapFogRefusal.QueueFull, (await MapFog.Reveal(new WorldPosition(1, 0, 1), 8)).Refusal);
        _rc = MapNative.Ok;
        _flags = MapNative.FogReadOn | MapNative.FogPresent;
        Assert.Equal(MapFogRefusal.Unavailable, (await MapFog.Reveal(new WorldPosition(1, 0, 1), 8)).Refusal);
        MapRuntime.IsClientOverride = () => false;
        Assert.Equal(MapFogRefusal.NotOnClient, (await MapFog.Reveal(new WorldPosition(1, 0, 1), 8)).Refusal);
        Assert.Equal(3, _reveals.Count);  // the queue-full one reached kiln.map, the others not
    }

    [Fact]
    public void AModsNewestSettingIsTheOneItsHandleDrops()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MapFog.ScaleDiscoveryRange(65));
        var a = MapFog.ScaleDiscoveryRange(2);
        var b = MapFog.ScaleDiscoveryRange(4);
        a.Dispose();  // b replaced it: nothing dropped
        Assert.Equal(new[] { 2f, 4f }, _ranges);
        b.Dispose();
        b.Dispose();
        Assert.Equal(new[] { 2f, 4f, 1f }, _ranges);

        Assert.Throws<ArgumentException>(() => Map.SetZoomSteps(1f));
        Assert.Throws<ArgumentException>(() => Map.SetZoomSteps(1f, 4f, 2f));
        var steps = new[] { 0.5f, 1f, 2f, 4f, 8f, 16f, 32f };
        var z = Map.SetZoomSteps(steps);
        Assert.Equal(steps, _zooms[0]);
        z.Dispose();
        Assert.Empty(_zooms[1]);
        _flags = MapNative.FogReadOn;
        Assert.Equal("map.zoom", Assert.Throws<KilnUnavailableException>(() => Map.SetZoomSteps(1f, 2f)).Capability);
        Assert.False(Map.CanSetZoomSteps);
    }

    [Fact]
    public void AnUnloadedModsRangeZoomAndMarkerRulesAreNotKept()
    {
        // only a reveal watched the mod's unload: a mod that set a range, zoom steps or marker rules and never disposed them
        // left its newest handle behind at each hot reload, for the life of the game
        var caps = new Dictionary<string, bool> { ["markers.game_rows"] = true, ["markers.game_rules"] = true, ["markers.game_hidden"] = false };
        MapGameMarkerCalls.CapOverride = n => (caps[n], caps[n] ? "" : $"{n} is off");
        MapGameMarkerCalls.SetOverride = (_, _) => MapNative.Ok;
        var previous = ModContext.CurrentMod;
        var m = HostAccess.CreateContext(new ModInfo("keeps-a", "Keeps A", "1.0.0", Path.GetTempPath()), 903, Path.GetTempPath());
        try
        {
            ModContext.CurrentMod = m;
            MapFog.ScaleDiscoveryRange(2);
            Map.SetZoomSteps(2f, 8f);
            MapGameMarkers.SetRules(MapGameMarkerRule.Hide(new MarkerIcon(10)));
            Assert.Equal((2, 1), (MapFogCalls.HeldCount, MapGameMarkerCalls.HeldCount));
            m.Retire();
            Assert.Equal((0, 0), (MapFogCalls.HeldCount, MapGameMarkerCalls.HeldCount));
        }
        finally
        {
            ModContext.CurrentMod = previous;
        }
    }

    [Fact]
    public void ZoomStepsReadBackTheCallingModsNewestList()
    {
        Assert.Null(Map.ZoomSteps);  // nothing set
        var steps = new[] { 0.5f, 1f, 2f, 4f };
        var first = Map.SetZoomSteps(steps);
        steps[0] = 99;  // the caller's array changed afterwards: the read keeps what was set
        Assert.Equal(new[] { 0.5f, 1f, 2f, 4f }, Map.ZoomSteps);
        var second = Map.SetZoomSteps(1f, 3f);
        Assert.Equal(new[] { 1f, 3f }, Map.ZoomSteps);
        first.Dispose();  // replaced already: the newest stays
        Assert.Equal(new[] { 1f, 3f }, Map.ZoomSteps);
        Assert.Throws<ArgumentException>(() => Map.SetZoomSteps(4f, 2f));  // refused: unchanged
        Assert.Equal(new[] { 1f, 3f }, Map.ZoomSteps);

        var previous = ModContext.CurrentMod;
        var a = HostAccess.CreateContext(new ModInfo("zoom-a", "Zoom A", "1.0.0", Path.GetTempPath()), 901, Path.GetTempPath());
        var b = HostAccess.CreateContext(new ModInfo("zoom-b", "Zoom B", "1.0.0", Path.GetTempPath()), 902, Path.GetTempPath());
        try
        {
            ModContext.CurrentMod = a;
            Assert.Null(Map.ZoomSteps);  // Kiln.Map's own list is not mod a's
            using var mine = Map.SetZoomSteps(2f, 8f);
            Assert.Equal(new[] { 2f, 8f }, Map.ZoomSteps);
            ModContext.CurrentMod = b;
            Assert.Null(Map.ZoomSteps);  // another mod's list is not read
            ModContext.CurrentMod = null;
            Assert.Equal(new[] { 1f, 3f }, Map.ZoomSteps);
            ModContext.CurrentMod = a;
            a.Retire();  // unloading: kiln.map drops the mod's list
            Assert.Null(Map.ZoomSteps);
        }
        finally
        {
            ModContext.CurrentMod = previous;
        }

        second.Dispose();
        Assert.Null(Map.ZoomSteps);  // the game's own steps again
        var older = Map.SetZoomSteps(1f, 2f);
        var newer = Map.SetZoomSteps(1f, 4f);
        newer.Dispose();  // the newest handle gone: the game's own steps, even with the older handle still held
        Assert.Null(Map.ZoomSteps);
        older.Dispose();
        Assert.Null(Map.ZoomSteps);
        _flags = MapNative.FogReadOn;  // map.zoom off here (a dedicated server has no map either): nothing can be set
        Assert.Throws<KilnUnavailableException>(() => Map.SetZoomSteps(1f, 2f));
        Assert.Null(Map.ZoomSteps);
    }

    [Theory]
    [InlineData(0, false)] // discovery range: update/publication
    [InlineData(1, false)] // zoom steps: update/publication
    [InlineData(2, false)] // game-marker rules: update/publication
    [InlineData(0, true)]  // discovery range: disposal
    [InlineData(1, true)]  // zoom steps: disposal
    [InlineData(2, true)]  // game-marker rules: disposal
    public async Task ConcurrentSettingsKeepTheNewestNativeValue(int kind, bool disposal)
    {
        MapGameMarkerCalls.CapOverride = _ => (true, "");
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var newerEntered = new ManualResetEventSlim();
        var active = 0;
        var blockValue = -1;
        int Native(int value)
        {
            if (value != 0) Volatile.Write(ref active, value);
            if (value == 4) newerEntered.Set();
            if (value == Volatile.Read(ref blockValue))
            {
                blocked.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("setting test was not released");
            }
            if (value == 0) Volatile.Write(ref active, value);
            return MapNative.Ok;
        }
        MapFogCalls.RangeOverride = (_, scale) => Native(scale == 1 ? 0 : (int)scale);
        MapFogCalls.ZoomOverride = (_, scales) => Native(scales.Length == 0 ? 0 : (int)scales[0]);
        MapGameMarkerCalls.SetOverride = (_, rules) => Native(rules.Length == 0 ? 0 : (int)rules[0].Type);
        IDisposable Set(int value) => kind switch
        {
            0 => MapFog.ScaleDiscoveryRange(value),
            1 => Map.SetZoomSteps(value, value * 2),
            _ => MapGameMarkers.SetRules(MapGameMarkerRule.Hide(new MarkerIcon((uint)value))),
        };
        Task<T> Thread<T>(Func<T> action) => Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Pause A after its native update but before publication, or before its native disposal takes effect.
        using var initial = Set(2);
        blockValue = disposal ? 0 : 2;
        var older = Thread(() => { if (disposal) { initial.Dispose(); return initial; } return Set(2); });
        Assert.True(blocked.Wait(TimeSpan.FromSeconds(10)));
        var newer = Thread(() => Set(4));
        try { _ = newerEntered.Wait(TimeSpan.FromSeconds(1)); }
        finally { release.Set(); }
        var a = await older.WaitAsync(TimeSpan.FromSeconds(10));
        var b = await newer.WaitAsync(TimeSpan.FromSeconds(10));
        a.Dispose();
        Assert.Equal(4, Volatile.Read(ref active));
        blockValue = -1;
        b.Dispose();
        Assert.Equal(0, Volatile.Read(ref active));
    }

    [Fact]
    public void MissingInvalidationRefusesRulesWithoutDisablingReadOnlyRows()
    {
        var rulesOn = false;
        var rowsOn = true;
        MapGameMarkerCalls.CapOverride = cap => cap switch
        {
            "markers.game_rows" => (rowsOn, "markers.game_visibility is missing on this build"),
            "markers.game_rules" => (rulesOn, "map.markers.refresh did not resolve on this build"),
            _ => (true, ""),
        };
        var calls = 0;
        MapGameMarkerCalls.SetOverride = (_, _) => { calls++; return MapNative.Ok; };
        Assert.True(MapGameMarkers.Available);
        Assert.False(MapGameMarkers.RulesAvailable);
        Assert.False(MapGameMarkers.CanShowHidden);
        Assert.Contains("map.markers.refresh", MapGameMarkers.RulesUnavailableReason);
        var refused = Assert.Throws<KilnUnavailableException>(() =>
            MapGameMarkers.SetRules(MapGameMarkerRule.Retype(new MarkerIcon(10), new MarkerIcon(11))));
        Assert.Equal("markers.game_rules", refused.Capability);
        Assert.Equal(0, calls);
        MapGameMarkers.ClearRules(); // clearing remains safe without an invalidation hook
        Assert.Equal(1, calls);
        rulesOn = true;
        Assert.True(MapGameMarkers.RulesAvailable && MapGameMarkers.CanShowHidden);
        rowsOn = false;
        Assert.False(MapGameMarkers.Available || MapGameMarkers.RulesAvailable);
        Assert.Contains("markers.game_visibility", MapGameMarkers.RulesUnavailableReason);
    }

    [Fact]
    public void GameMarkerRulesGoToKilnMarkersAndRowsComeBackNamed()
    {
        var caps = new Dictionary<string, bool> { ["markers.game_rows"] = true, ["markers.game_rules"] = true, ["markers.game_hidden"] = false };
        MapGameMarkerCalls.CapOverride = n => (caps[n], caps[n] ? "" : $"{n} is off");
        var sent = new List<MapNative.GameRule[]>();
        var rc = MapNative.Ok;
        MapGameMarkerCalls.SetOverride = (_, r) => { sent.Add(r); return rc; };
        Assert.True(MapGameMarkers.Available);
        Assert.False(MapGameMarkers.CanShowHidden);

        var h = MapGameMarkers.SetRules(MapGameMarkerRule.Hide(new MarkerIcon(10)),
            MapGameMarkerRule.Show(new MarkerIcon(12), MapGameMarkerVisibility.Visible),
            MapGameMarkerRule.Retype(new MarkerIcon(11), new MarkerIcon(50)));
        Assert.Equal(new[] { (1u, 10u, 0u), (2u, 12u, 2u), (3u, 11u, 50u) }, sent[0].Select(r => (r.Action, r.Type, r.Value)));
        Assert.Throws<ArgumentException>(() => MapGameMarkers.SetRules(MapGameMarkerRule.Hide(new MarkerIcon(10)),
            MapGameMarkerRule.Retype(new MarkerIcon(10), new MarkerIcon(50))));
        Assert.Throws<ArgumentException>(() => MapGameMarkerRule.Show(new MarkerIcon(12), MapGameMarkerVisibility.Hidden));
        Assert.Throws<ArgumentException>(() => MapGameMarkerRule.Hide(MarkerIcon.None));
        rc = MapNative.NotFound;
        Assert.Throws<ArgumentException>(() => MapGameMarkers.SetRules(MapGameMarkerRule.Retype(new MarkerIcon(11), new MarkerIcon(99))));
        rc = MapNative.Ok;
        h.Dispose();
        Assert.Empty(sent[^1]);  // the rules dropped

        MapGameMarkerCalls.RowsOverride = () =>
        [
            new MapNative.GameRow { Type = 0x1095684e, ShownType = 0, Visibility = 2, Flags = MapNative.GameRowRemoved, X = 5, Z = 9 },
            new MapNative.GameRow { Type = 11, ShownType = 50, Visibility = 0, Flags = MapNative.GameRowRetyped | MapNative.GameRowShown },
        ];
        var rows = MapGameMarkers.Current;
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].Removed);
        Assert.Equal(new WorldPosition(5, 0, 9), rows[0].Position);
        Assert.True(rows[1].Retyped && rows[1].ShownByRule && rows[1].ShownAs == new MarkerIcon(50));
        Assert.Equal(MapGameMarkerVisibility.Hidden, rows[1].Visibility);
        Assert.All(rows, r => Assert.False(string.IsNullOrEmpty(r.DisplayName)));

        caps["markers.game_rows"] = false;
        Assert.Equal("markers.game_rows", Assert.Throws<KilnUnavailableException>(() => MapGameMarkers.SetRules()).Capability);
    }
}
