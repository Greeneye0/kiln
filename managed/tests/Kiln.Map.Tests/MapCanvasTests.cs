// SPDX-License-Identifier: MIT
// Map canvases (dev.33 lane atlas, Q6): Map.DrawCanvas / MapCanvas over a fake kiln.map v5 (MapCanvasNative.TableOverride,
// its slots plain UnmanagedCallersOnly functions in FakeMapV5, shared with MapPanTests). Covers the mirrors' sizes and
// offsets, the view to the native desc (name, flags, world, rectangle, owner), the checks, Ready and Reason from
// canvas_info, Update, Dispose, a mod's unload, a client without kiln.map v5, a server, canvases off, and the projection
// helpers. The drawing itself (the game's calls, clip, rectangle, passes, faults) is tested natively
// (native/core/tests/ui_map_canvas_test.inc, map_canvas_pan_sigdb_test.py).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace MapTests;

/// <summary>A fake kiln.map v5: the canvas and pan slots (the rest of the table zero).</summary>
internal static unsafe class FakeMapV5
{
    internal sealed record Made(ulong Owner, MapCanvasNative.Desc Desc, string Name);

    internal static readonly List<Made> Created = new();
    internal static readonly List<(ulong Handle, MapCanvasNative.Desc Desc, string Name)> Updates = new();
    internal static readonly List<ulong> Destroyed = new();
    internal static readonly Dictionary<ulong, Made> Canvases = new();
    internal static readonly Dictionary<ulong, MapCanvasNative.Info> InfoOf = new();  // what canvas_info answers per canvas
    internal static readonly List<(ulong Owner, MapLayersNative.Bounds Bounds)> Limits = new();
    internal static readonly Dictionary<ulong, MapLayersNative.Bounds> LiveLimits = new();
    internal static readonly List<ulong> Removed = new();
    internal static readonly Dictionary<ulong, ulong> LimitOwners = new();  // since 1.0: pan_limit_info's owner per limit
    internal static uint LimitFlags;                                         // and its flags (KILN_MAP_PAN_LIMIT_*)
    internal static uint ServiceFlags;                                       // since 1.0: canvas_info(0).flags
    internal static int CreateRc, UpdateRc, LimitRc, RemoveRc, InfoRc;
    internal static bool ShortInfo;
    internal static Action? Destroying, Removing;
    internal static uint ServiceState, PanState;
    internal static string ServiceReason = "", PanReason = "";
    internal static MapLayersNative.Bounds PanBounds;
    internal static ulong Next;
    internal static MapNative.Table* Table;

    internal static void Install()
    {
        Created.Clear(); Updates.Clear(); Destroyed.Clear(); Canvases.Clear(); InfoOf.Clear(); Limits.Clear(); LiveLimits.Clear();
        Removed.Clear();
        LimitOwners.Clear();
        LimitFlags = 0;
        ServiceFlags = 0;
        ShortInfo = false;
        Destroying = Removing = null;
        CreateRc = UpdateRc = LimitRc = RemoveRc = InfoRc = MapNative.Ok;
        ServiceState = MapCanvasNative.StateWaiting;
        PanState = MapCanvasNative.PanIdle;
        ServiceReason = PanReason = "";
        PanBounds = default;
        Next = 0;
        // the v5 table with 1.0's pan_limit_info after it (MapPanRead.Table); a test sets a smaller Header.Size for an older one
        Table = (MapNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(MapPanRead.Table));
        Table->Header.Size = (uint)sizeof(MapPanRead.Table);
        Table->Header.Version = 4;
        Table->CanvasCreate = &Create;
        Table->CanvasUpdate = &Update;
        Table->CanvasDestroy = &Destroy;
        Table->CanvasInfo = &Info;
        Table->PanLimit = &Limit;
        Table->PanLimitRemove = &Remove;
        Table->PanInfo = &Pan;
        ((MapPanRead.Table*)Table)->PanLimitInfo = &LimitInfo;
        MapCanvasNative.TableOverride = Table;
    }

    internal static void Uninstall()
    {
        MapCanvasRuntime.ResetForTests();
        MapPanRuntime.ResetForTests();
        NativeMemory.Free(Table);
        Table = null;
    }

    private static string Name(MapCanvasNative.Desc* d) =>
        d->DisplayName.Ptr == null ? "" : System.Text.Encoding.UTF8.GetString(d->DisplayName.Ptr, (int)d->DisplayName.Len);

    private static void Text(byte* to, string s)
    {
        var b = System.Text.Encoding.UTF8.GetBytes(s);
        for (var k = 0; k < b.Length && k < MapNative.ReasonBytes - 1; k++) to[k] = b[k];
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Create(ulong owner, MapCanvasNative.Desc* d, ulong* outHandle)
    {
        if (CreateRc != MapNative.Ok) return CreateRc;
        var m = new Made(owner, *d, Name(d));
        Created.Add(m);
        *outHandle = Next = unchecked(Next + 1);
        Canvases[Next] = m;
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Update(ulong h, MapCanvasNative.Desc* d)
    {
        if (UpdateRc != MapNative.Ok) return UpdateRc;
        if (!Canvases.ContainsKey(h)) return MapNative.NotFound;
        Updates.Add((h, *d, Name(d)));
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Destroy(ulong h)
    {
        Destroying?.Invoke();
        if (!Canvases.Remove(h)) return MapNative.NotFound;
        Destroyed.Add(h);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Info(ulong h, MapCanvasNative.Info* i)
    {
        if (InfoRc != MapNative.Ok) return InfoRc;
        if (i->Size < 400) return MapNative.InvalidArgument;
        if (h == 0)
        {
            if (ShortInfo) i->Size--;
            i->State = ServiceState;
            i->Flags = ServiceFlags;
            i->Canvases = (uint)Canvases.Count;
            Text(i->Reason, ServiceReason);
            return MapNative.Ok;
        }
        if (!Canvases.ContainsKey(h)) return MapNative.NotFound;
        if (InfoOf.TryGetValue(h, out var set))
        {
            *i = set;
            if (ShortInfo) i->Size--;
        }
        else
        {
            i->State = MapCanvasNative.StateWaiting;
            i->Why = 3;
            Text(i->Reason, "no client world is loaded");
        }
        return MapNative.Ok;
    }

    internal static void SetInfo(ulong h, uint state, string reason = "", float canvasW = 0, float canvasH = 0, uint why = 0)
    {
        MapCanvasNative.Info i = default;
        i.Size = 400;
        i.State = state;
        i.Why = why;
        i.CanvasWidth = canvasW;
        i.CanvasHeight = canvasH;
        Text(i.Reason, reason);
        InfoOf[h] = i;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Limit(ulong owner, MapLayersNative.Bounds* b, ulong* outHandle)
    {
        if (LimitRc != MapNative.Ok) return LimitRc;
        Limits.Add((owner, *b));
        *outHandle = Next = unchecked(Next + 1);
        LiveLimits[Next] = *b;
        LimitOwners[Next] = owner;
        return MapNative.Ok;
    }

    // since 1.0: what kiln.map holds for one limit (ui_map_pan.cpp map_pan_limit_info); a test ends a limit on the native
    // side alone (another world, the owner's retirement) by taking it out of LiveLimits
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LimitInfo(ulong h, MapPanRead.Info* i)
    {
        if (h == 0 || i == null || i->Size < 48) return MapNative.InvalidArgument;
        if (!LiveLimits.TryGetValue(h, out var b)) return MapNative.NotFound;
        i->Flags = LimitFlags;
        i->Owner = LimitOwners[h];
        i->Bounds = b;
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Remove(ulong h)
    {
        Removing?.Invoke();
        if (RemoveRc != MapNative.Ok) return RemoveRc;
        if (!LiveLimits.Remove(h)) return MapNative.NotFound;
        Removed.Add(h);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Pan(MapCanvasNative.PanInfo* i)
    {
        if (i->Size < 224) return MapNative.InvalidArgument;
        if (ShortInfo) i->Size--;
        i->State = PanState;
        i->Limits = (uint)LiveLimits.Count;
        i->Bounds = PanBounds;
        if (PanState == MapCanvasNative.PanIdle && LiveLimits.Count > 0)
        {
            i->State = MapCanvasNative.PanActive;
            i->Bounds = new MapLayersNative.Bounds
            {
                MinX = LiveLimits.Values.Max(b => b.MinX), MinZ = LiveLimits.Values.Max(b => b.MinZ),
                MaxX = LiveLimits.Values.Min(b => b.MaxX), MaxZ = LiveLimits.Values.Min(b => b.MaxZ)
            };
        }
        Text(i->Reason, PanReason);
        return MapNative.Ok;
    }
}

public sealed unsafe class MapCanvasTests : MapTestBase, IDisposable
{
    private readonly ModContext _mod;
    private readonly ModContext? _previous;

    private static readonly MapWorldBounds Around = new(1000, 2000, 3000, 3000);  // 2000 x 1000 m
    private static readonly UiRect Corner = new(1600, 40, 280, 280);

    public MapCanvasTests()
    {
        FakeMapV5.Install();
        MapRuntime.IsClientOverride = () => true;
        _mod = HostAccess.CreateContext(new ModInfo("minimap", "Minimap", "1.0.0", Path.GetTempPath()), 77, Path.GetTempPath());
        _previous = ModContext.CurrentMod;
        ModContext.CurrentMod = _mod;
    }

    public new void Dispose()
    {
        ModContext.CurrentMod = _previous;
        MapRuntime.IsClientOverride = null;
        FakeMapV5.Uninstall();
        base.Dispose();
    }

    private static void AssertNear(Vector2 expected, Vector2 actual)
    {
        Assert.Equal(expected.X, actual.X, 0.001f);
        Assert.Equal(expected.Y, actual.Y, 0.001f);
    }

    private static MapCanvas Draw(string name = "Minimap", MapCanvasView? view = null) =>
        Map.DrawCanvas(view ?? new MapCanvasView(Around, Corner, name));

    [Fact]
    public void DisplayNameAlwaysHasAFallbackEvenBeforeDrawing()
    {
        var v = new MapCanvasView(Around, Corner, null!);
        Assert.False(string.IsNullOrWhiteSpace(v.DisplayName));
        var renamed = v with { DisplayName = " " };
        Assert.False(string.IsNullOrWhiteSpace(renamed.DisplayName));
        var (_, _, name) = renamed;
        Assert.Equal(renamed.DisplayName, name);
    }

    [Fact]
    public void InvalidClipsAreRejectedEvenWithoutANativeBackend()
    {
        MapRuntime.IsClientOverride = () => false;
        var v = new MapCanvasView(Around, new UiRect(0, 0, 1_000_001, 200), "Huge");
        Assert.Throws<ArgumentException>(() => Map.DrawCanvas(v));
        var tiny = new MapWorldBounds(0, 0, double.Epsilon, double.Epsilon);
        Assert.Throws<ArgumentException>(() => Map.DrawCanvas(v with { World = tiny, Clip = Corner }));
        Assert.Equal(0, (v with { Clip = new UiRect(float.NaN, 0, 100, 100) }).UnitsPerMetre);
    }

    [Fact]
    public void RejectedUpdatesKeepTheLastAcceptedView()
    {
        var c = Draw();
        var first = c.View;
        var next = first with { DisplayName = "New place" };
        FakeMapV5.UpdateRc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => c.Update(next));
        Assert.Same(first, c.View);
        FakeMapV5.UpdateRc = MapNative.Internal;
        Assert.Throws<InvalidOperationException>(() => c.Update(next));
        Assert.Same(first, c.View);
        FakeMapV5.UpdateRc = MapNative.Unavailable;
        Assert.Throws<InvalidOperationException>(() => c.Update(next));
        Assert.Same(first, c.View);
        c.Dispose();
        c.Update(null!);
    }

    [Fact]
    public void TheMirrorsMatchKilnMapV5()
    {
        Assert.Equal(216, sizeof(MapNative.Table));
        Assert.Equal(216, MapCanvasNative.V5Size);
        Assert.Equal(160, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.CanvasCreate)));
        Assert.Equal(184, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.CanvasInfo)));
        Assert.Equal(192, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.PanLimit)));
        Assert.Equal(208, (int)Marshal.OffsetOf<MapNative.Table>(nameof(MapNative.Table.PanInfo)));
        Assert.Equal(80, sizeof(MapCanvasNative.Desc));
        Assert.Equal(8, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.DisplayName)));
        Assert.Equal(24, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.World)));
        Assert.Equal(56, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.ClipX)));
        Assert.Equal(68, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.ClipHeight)));
        Assert.Equal(72, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.Rotation)));  // since 1.0
        Assert.Equal(76, (int)Marshal.OffsetOf<MapCanvasNative.Desc>(nameof(MapCanvasNative.Desc.Reserved)));
        Assert.Equal(400, sizeof(MapCanvasNative.Info));
        Assert.Equal(16, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.Frame)));
        Assert.Equal(40, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.Visible)));
        Assert.Equal(72, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.ClipX)));
        Assert.Equal(88, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.UnitsPerMetre)));
        Assert.Equal(100, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.CanvasWidth)));
        Assert.Equal(108, (int)Marshal.OffsetOf<MapCanvasNative.Info>(nameof(MapCanvasNative.Info.Canvases)));
        Assert.Equal(112, (int)Marshal.OffsetOf<MapCanvasNative.Info>("DisplayName"));
        Assert.Equal(240, (int)Marshal.OffsetOf<MapCanvasNative.Info>("Reason"));
        Assert.Equal(224, sizeof(MapCanvasNative.PanInfo));
        Assert.Equal(16, (int)Marshal.OffsetOf<MapCanvasNative.PanInfo>(nameof(MapCanvasNative.PanInfo.Bounds)));
        Assert.Equal(48, (int)Marshal.OffsetOf<MapCanvasNative.PanInfo>(nameof(MapCanvasNative.PanInfo.Frames)));
        Assert.Equal(64, (int)Marshal.OffsetOf<MapCanvasNative.PanInfo>("Reason"));
    }

    [Fact]
    public void DrawCanvasHandsTheViewToKilnMap()
    {
        var c = Draw();
        var m = Assert.Single(FakeMapV5.Created);
        Assert.Equal(77ul, m.Owner);
        Assert.Equal("Minimap", m.Name);
        Assert.Equal(80u, m.Desc.Size);
        Assert.Equal(0u, m.Desc.Flags);
        Assert.Equal((1000d, 2000d, 3000d, 3000d), (m.Desc.World.MinX, m.Desc.World.MinZ, m.Desc.World.MaxX, m.Desc.World.MaxZ));
        Assert.Equal((1600f, 40f, 280f, 280f), (m.Desc.ClipX, m.Desc.ClipY, m.Desc.ClipWidth, m.Desc.ClipHeight));
        Assert.Equal((0f, 0u), (m.Desc.Rotation, m.Desc.Reserved));
        Assert.Equal("Minimap", c.DisplayName);
        Assert.Equal("Minimap", c.ToString());
        Assert.False(c.IsDisposed);

        Draw(view: new MapCanvasView(Around, Corner, "Hidden") { Visible = false });
        Draw(view: new MapCanvasView(Around, Corner, "Everywhere") { AllScreens = true });
        Assert.Equal(MapCanvasNative.Hidden, FakeMapV5.Created[1].Desc.Flags);
        Assert.Equal(MapCanvasNative.AllScreens, FakeMapV5.Created[2].Desc.Flags);
    }

    [Fact]
    public void ARoundViewSetsTheRoundFlagAndKeepsTheProjection()
    {
        var square = new MapCanvasView(Around, Corner, "Square");
        var round = square with { DisplayName = "Round", Shape = MapCanvasShape.Round };
        Assert.Equal(MapCanvasShape.Rectangle, square.Shape);
        var c = Draw(view: round);
        Assert.Equal(MapCanvasNative.Round, FakeMapV5.Created[0].Desc.Flags);
        Assert.Equal(MapCanvasShape.Round, c.View.Shape);
        Assert.Equal(square.UnitsPerMetre, round.UnitsPerMetre);
        Assert.Equal(square.VisibleWorld, round.VisibleWorld);
        Assert.Equal(square.ToUi(1500, 2500), round.ToUi(1500, 2500));
        Draw(view: round with { DisplayName = "Round, hidden", Visible = false, AllScreens = true });
        Assert.Equal(MapCanvasNative.Round | MapCanvasNative.Hidden | MapCanvasNative.AllScreens, FakeMapV5.Created[1].Desc.Flags);
        Assert.Equal(25, MapCanvas.RoundPieces);
        // a core older than 0.2.0-dev.33.17 refuses the flag: the message says what is needed
        FakeMapV5.CreateRc = MapNative.InvalidArgument;
        var e = Assert.Throws<ArgumentException>(() => Draw(view: round with { DisplayName = "Old core" }));
        Assert.Contains("0.2.0-dev.33.17", e.Message);
        e = Assert.Throws<ArgumentException>(() => Draw(view: square with { DisplayName = "Old core, square" }));
        Assert.DoesNotContain("round", e.Message);
    }

    [Fact]
    public void TheViewIsChecked()
    {
        Assert.Throws<ArgumentNullException>(() => Map.DrawCanvas(null!));
        Assert.Throws<ArgumentException>(() => Draw(""));
        Assert.Throws<ArgumentException>(() => Draw("  "));
        Assert.Throws<ArgumentException>(() => Draw("Mini\0map"));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(new MapWorldBounds(0, 0, 0, 10), Corner, "Empty")));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(new MapWorldBounds(0, 0, double.NaN, 10), Corner, "NaN")));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(new MapWorldBounds(0, 0, 2e7, 10), Corner, "Far")));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(Around, new UiRect(0, 0, 0, 10), "Flat")));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(Around, new UiRect(0, 0, 10, -1), "Negative")));
        Assert.Throws<ArgumentException>(() => Draw(view: new MapCanvasView(Around, new UiRect(float.NaN, 0, 10, 10), "NaN")));
        Assert.Empty(FakeMapV5.Created);
        FakeMapV5.CreateRc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => Draw());
    }

    [Fact]
    public void ReadyAndReasonComeFromKilnMap()
    {
        var c = Draw();
        Assert.False(c.Ready);
        Assert.Equal("no client world is loaded", c.Reason);
        Assert.Null(c.UiCanvasSize);
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn, canvasW: 2560, canvasH: 1080);
        Assert.True(c.Ready);
        Assert.Equal("", c.Reason);
        Assert.Equal(new Vector2(2560, 1080), c.UiCanvasSize);
        FakeMapV5.SetInfo(1, MapCanvasNative.StateSkipped, "the canvas is hidden");
        Assert.False(c.Ready);
        Assert.Equal("the canvas is hidden", c.Reason);
        FakeMapV5.SetInfo(1, MapCanvasNative.StateOff, "");
        Assert.Equal("map canvases are off", c.Reason);  // no text from kiln.map: Kiln.Map's words
        FakeMapV5.Canvases.Remove(1);  // its native owner retired first
        Assert.False(c.Ready);
        Assert.Contains("no longer has the canvas", c.Reason);
    }

    // since 1.0: each of kiln.map's answers is a value of its own (kiln_map.h KILN_MAP_CANVAS_WHY_*, by number here)
    [Theory]
    [InlineData(1u, MapCanvasNative.StateOff, MapCanvasStatus.Unavailable)]
    [InlineData(2u, MapCanvasNative.StateWaiting, MapCanvasStatus.NoFrame)]
    [InlineData(3u, MapCanvasNative.StateWaiting, MapCanvasStatus.NotPlaying)]
    [InlineData(4u, MapCanvasNative.StateWaiting, MapCanvasStatus.ScreenCovered)]
    [InlineData(5u, MapCanvasNative.StateSkipped, MapCanvasStatus.Hidden)]
    [InlineData(6u, MapCanvasNative.StateWaiting, MapCanvasStatus.MapNotReady)]
    [InlineData(7u, MapCanvasNative.StateOff, MapCanvasStatus.Faulted)]
    [InlineData(8u, MapCanvasNative.StateSkipped, MapCanvasStatus.OffScreen)]
    [InlineData(9u, MapCanvasNative.StateWaiting, MapCanvasStatus.NotDrawPass)]
    [InlineData(10u, MapCanvasNative.StateWaiting, MapCanvasStatus.DrawLimit)]
    [InlineData(11u, MapCanvasNative.StateSkipped, MapCanvasStatus.RotationUnavailable)]
    [InlineData(12u, MapCanvasNative.StateWaiting, MapCanvasStatus.Unknown)]   // a newer kiln-core's
    [InlineData(64u, MapCanvasNative.StateWaiting, MapCanvasStatus.Unknown)]   // never read as Kiln.Map's own NotMade
    [InlineData(0u, MapCanvasNative.StateWaiting, MapCanvasStatus.Unknown)]    // no reason named
    [InlineData(uint.MaxValue, MapCanvasNative.StateOff, MapCanvasStatus.Unknown)]
    public void StatusNamesKilnMapsAnswer(uint why, uint state, MapCanvasStatus expected)
    {
        var c = Draw();
        FakeMapV5.SetInfo(1, state, "in words", why: why);
        Assert.Equal(expected, c.Status);
        Assert.False(c.Ready);
        Assert.Equal("in words", c.Reason);
    }

    // kiln-core's numbers have room to grow: Kiln.Map's own values start at 64 (kiln_map.h leaves those free)
    [Fact]
    public void KilnMapsOwnStatusValuesStayOutOfTheCoresNumbers()
    {
        Assert.Equal([MapCanvasStatus.NotMade, MapCanvasStatus.Disposed, MapCanvasStatus.ModUnloaded, MapCanvasStatus.Unknown],
            Enum.GetValues<MapCanvasStatus>().Where(s => (uint)s > MapCanvasNative.WhyNoRotation));
        Assert.Equal(64, (int)MapCanvasStatus.NotMade);
        Assert.Equal(0, (int)MapCanvasStatus.Drawn);
    }

    [Fact]
    public void StatusReadyAndReasonAgree()
    {
        var c = Draw();
        Assert.Equal(MapCanvasStatus.NotPlaying, c.Status);  // the fake's answer for a new canvas
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn);
        Assert.Equal((MapCanvasStatus.Drawn, true, ""), (c.Status, c.Ready, c.Reason));
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn, why: 10);  // inconsistent: never drawn and limited at once
        Assert.Equal((MapCanvasStatus.Unknown, false), (c.Status, c.Ready));
        FakeMapV5.SetInfo(1, 9, "a state this side does not know");
        Assert.Equal((MapCanvasStatus.Unknown, false), (c.Status, c.Ready));
        Assert.NotEmpty(c.Reason);
        FakeMapV5.InfoRc = MapNative.Internal;
        Assert.Equal((MapCanvasStatus.Unavailable, false), (c.Status, c.Ready));
        Assert.Contains("canvas_info answered", c.Reason);
        FakeMapV5.InfoRc = MapNative.Ok;
        FakeMapV5.Canvases.Remove(1);  // its native owner retired first
        Assert.Equal((MapCanvasStatus.ModUnloaded, false), (c.Status, c.Ready));
    }

    [Fact]
    public void StatusOfACanvasKilnMapDoesNotHold()
    {
        // never made: a server, and a create kiln.map would not do
        MapRuntime.IsClientOverride = () => false;
        var server = Draw("Server");
        Assert.Equal(MapCanvasStatus.NotMade, server.Status);
        Assert.NotEmpty(server.Reason);
        server.Dispose();
        Assert.Equal(MapCanvasStatus.Disposed, server.Status);
        MapRuntime.IsClientOverride = () => true;
        FakeMapV5.CreateRc = MapNative.Unavailable;
        Assert.Equal(MapCanvasStatus.NotMade, Draw("Refused").Status);
        FakeMapV5.CreateRc = MapNative.Revoked;
        var revoked = Draw("Revoked");
        Assert.Equal((MapCanvasStatus.ModUnloaded, true), (revoked.Status, revoked.IsDisposed));
        FakeMapV5.CreateRc = MapNative.Ok;

        // disposed by the mod, then the mod unloads
        var disposed = Draw("Disposed");
        disposed.Dispose();
        Assert.Equal(MapCanvasStatus.Disposed, disposed.Status);
        var kept = Draw("Kept");
        _mod.Retire();
        Assert.Equal((MapCanvasStatus.ModUnloaded, false), (kept.Status, kept.Ready));
        Assert.Contains("disposed", kept.Reason);
        var late = Draw("Late");
        Assert.Equal((MapCanvasStatus.ModUnloaded, true), (late.Status, late.IsDisposed));
    }

    [Fact]
    public void UpdateCopiesTheNewViewAndDisposeEndsIt()
    {
        var c = Draw();
        var moved = new MapCanvasView(new MapWorldBounds(5000, 5000, 5500, 5500), new UiRect(20, 20, 200, 120), "Minimap 2")
            { AllScreens = true };
        c.Update(moved);
        var u = Assert.Single(FakeMapV5.Updates);
        Assert.Equal(1ul, u.Handle);
        Assert.Equal("Minimap 2", u.Name);
        Assert.Equal(MapCanvasNative.AllScreens, u.Desc.Flags);
        Assert.Equal(5000, u.Desc.World.MinX);
        Assert.Equal(200f, u.Desc.ClipWidth);
        Assert.Same(moved, c.View);
        Assert.Equal("Minimap 2", c.DisplayName);
        Assert.Throws<ArgumentException>(() => c.Update(moved with { DisplayName = "" }));
        Assert.Throws<ArgumentNullException>(() => c.Update(null!));
        Assert.Single(FakeMapV5.Updates);
        FakeMapV5.UpdateRc = MapNative.InvalidArgument;
        Assert.Throws<ArgumentException>(() => c.Update(moved));
        FakeMapV5.UpdateRc = MapNative.Ok;

        c.Dispose();
        Assert.True(c.IsDisposed);
        Assert.Equal(new ulong[] { 1 }, FakeMapV5.Destroyed);
        c.Dispose();
        Assert.Single(FakeMapV5.Destroyed);
        c.Update(moved);
        Assert.Single(FakeMapV5.Updates);
        Assert.False(c.Ready);
        Assert.Contains("disposed", c.Reason);
    }

    [Fact]
    public void WorkerRegistrationsBelongToTheCallingModsLoadContext()
    {
        var load = new System.Runtime.Loader.AssemblyLoadContext("canvas-worker", isCollectible: true);
        try
        {
            var assembly = load.LoadFromAssemblyPath(typeof(CanvasWorker).Assembly.Location);
            ModContext.Remember(assembly, _mod);
            var method = assembly.GetType(typeof(CanvasWorker).FullName!)!.GetMethod(nameof(CanvasWorker.Register))!;
            ModContext.CurrentMod = null;
            var canvas = Assert.IsType<MapCanvas>(method.Invoke(null, null));
            Assert.Equal(77ul, Assert.Single(FakeMapV5.Created).Owner);
            Assert.Equal(77ul, Assert.Single(FakeMapV5.Limits).Owner);
            _mod.Retire();
            Assert.True(canvas.IsDisposed);
            Assert.Empty(FakeMapV5.LiveLimits);
            Assert.Empty(FakeMapV5.Canvases);
        }
        finally
        {
            ModContext.CurrentMod = _mod;
            load.Unload();
        }
    }

    // 0.2.0-dev.33.4: a mod method that is only a call of the API is what an optimized build turns into a jump, with no frame of its
    // own. Since 1.0 the API keeps that frame (System.Security.DynamicSecurityMethod), so the mod's code names it; under it is still
    // the mod whose entry the worker descends from (ModAttribution). The worker methods here carry no attribute.
    [Fact]
    public void AWorkerStartedInAModsEntryOwnsItsRegistrationsWhateverTheJitDidToItsFrame()
    {
        var load = new System.Runtime.Loader.AssemblyLoadContext("canvas-tail-worker", isCollectible: true);
        try
        {
            var assembly = load.LoadFromAssemblyPath(typeof(CanvasWorker).Assembly.Location);
            ModContext.Remember(assembly, _mod);
            var type = assembly.GetType(typeof(CanvasWorker).FullName!)!;
            var draw = type.GetMethod(nameof(CanvasWorker.DrawTail))!;
            var limit = type.GetMethod(nameof(CanvasWorker.LimitTail))!;
            Task<(MapCanvas, IDisposable)> work;
            ModContext.CurrentMod = null;
            HostAccess.Current = _mod;  // the host enters the mod's OnLoad, which starts its worker
            try { work = Task.Run(() => ((MapCanvas)draw.Invoke(null, null)!, (IDisposable)limit.Invoke(null, null)!)); }
            finally { HostAccess.Current = null; }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            var (canvas, pan) = work.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.Equal(77ul, Assert.Single(FakeMapV5.Created).Owner);
            Assert.Equal(77ul, Assert.Single(FakeMapV5.Limits).Owner);
            _mod.Retire();
            Assert.True(canvas.IsDisposed);
            Assert.Empty(FakeMapV5.LiveLimits);
            Assert.Empty(FakeMapV5.Canvases);
            pan.Dispose();
        }
        finally
        {
            ModContext.CurrentMod = _mod;
            load.Unload();
        }
    }

    [Fact]
    public void AWorkerNoModEnteredFirstIsStillUnattributedAndSaysSoOnce()
    {
        // Nothing names the mod: no context, no mod frame, no flow. Kiln makes the canvas, ties it to no mod and logs it once.
        var log = new List<string>();
        var previous = Backend.Current;
        // the call is a worker's: no thread is the tick thread here (a waited-for pool task can run on this one)
        Backend.Current = new LogCapture(previous, log) { TickThread = -1 };
        ModAttribution.ForgetLogged();
        try
        {
            ModContext.CurrentMod = null;
            // Map.DrawCanvas handed to the thread pool as a delegate: no mod's frame and no entry above it
            var draw = (Func<MapCanvas>)Delegate.CreateDelegate(typeof(Func<MapCanvas>),
                new MapCanvasView(new MapWorldBounds(0, 0, 1000, 1000), new UiRect(0, 0, 200, 200), "Region"),
                typeof(Map).GetMethod(nameof(Map.DrawCanvas))!);
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            var canvas = Task.Run(draw).GetAwaiter().GetResult();
            Task.Run(draw).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.Contains("no native owner", canvas.Reason);
            Assert.Single(log, l => l.StartsWith("Map.DrawCanvas: Kiln could not tell which mod called it", StringComparison.Ordinal));
        }
        finally
        {
            Backend.Current = previous;
            ModContext.CurrentMod = _mod;
            ModAttribution.ForgetLogged();
        }
    }

    private sealed class LogCapture(IKilnBackend inner, List<string> lines) : IKilnBackend
    {
        public string Version => inner.Version;
        public int TickThread { get; init; }  // 0: whatever the inner backend says
        public bool IsTickThread => TickThread == 0 ? inner.IsTickThread : Environment.CurrentManagedThreadId == TickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) { lock (lines) lines.Add(text); inner.Log(owner, level, text); }
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
    }

    [Fact]
    public void ConcurrentDisposeCannotReturnBeforeNativeRemoval()
    {
        var c = Draw();
        var l = Assert.IsType<MapPanLimit>(Map.LimitPan(Around));
        bool lockedCanvas = false, lockedLimit = false;
        FakeMapV5.Destroying = () => lockedCanvas = System.Threading.Monitor.IsEntered(c.Gate);
        FakeMapV5.Removing = () => lockedLimit = System.Threading.Monitor.IsEntered(l.Gate);
        c.Dispose();
        l.Dispose();
        Assert.True(lockedCanvas && lockedLimit);
    }

    [Fact]
    public void AModsUnloadEndsItsCanvases()
    {
        var a = Draw("A");
        var b = Draw("B");
        ModContext.CurrentMod = null;
        var own = Draw("Unattributed");
        Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Around));
        ModContext.CurrentMod = _mod;
        Assert.Contains("no native owner", own.Reason);
        _mod.Retire();
        Assert.True(a.IsDisposed);
        Assert.True(b.IsDisposed);
        Assert.False(own.IsDisposed);
        Assert.Equal(new ulong[] { 1, 2 }, FakeMapV5.Destroyed.OrderBy(x => x));
        var late = Draw("Late");  // a mod that is unloading gets a canvas that is gone already
        Assert.True(late.IsDisposed);
        Assert.Equal(2, FakeMapV5.Created.Count);
    }

    [Theory]
    [InlineData("old-core")]
    [InlineData("server")]
    [InlineData("off")]
    public void WhereCanvasesCannotDrawTheyAreMadeAndSayWhy(string where)
    {
        if (where == "old-core") FakeMapV5.Table->Header.Size = 160;  // kiln.map v4
        if (where == "server") MapRuntime.IsClientOverride = () => false;
        if (where == "off")
        {
            FakeMapV5.ServiceState = MapCanvasNative.StateOff;
            FakeMapV5.ServiceReason = "map.canvas is not qualified for this build";
            FakeMapV5.CreateRc = MapNative.Unavailable;
        }
        Assert.False(Map.CanvasesAvailable);
        var expected = where switch
        {
            "old-core" => "has no map canvases",
            "server" => "dedicated server",
            _ => "not qualified for this build",
        };
        Assert.Contains(expected, Map.CanvasesUnavailableReason);
        var c = Draw();
        Assert.Empty(FakeMapV5.Created);
        Assert.False(c.IsDisposed);
        Assert.False(c.Ready);
        Assert.Contains(expected, c.Reason);
        c.Update(new MapCanvasView(Around, Corner, "Still"));  // does nothing natively
        Assert.Empty(FakeMapV5.Updates);
        _mod.Retire();
        Assert.True(c.IsDisposed);
        Assert.Empty(FakeMapV5.Destroyed);
    }

    [Fact]
    public void UnavailableCanvasesAreNotRootedUntilUnload()
    {
        FakeMapV5.ServiceState = MapCanvasNative.StateOff;
        var target = DormantReference();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(target.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference DormantReference() => new(Draw());

    [Fact]
    public void RegistrationChecksTheServiceEvenIfCreateWouldSucceed()
    {
        FakeMapV5.ServiceState = MapCanvasNative.StateOff;
        FakeMapV5.ServiceReason = "the world tracker is off";
        using var c = Draw();
        FakeMapV5.ServiceState = MapCanvasNative.StateWaiting;
        Assert.Empty(FakeMapV5.Created);
        Assert.Contains("world tracker", c.Reason);
    }

    [Fact]
    public void AShortReplyCannotReportSuccess()
    {
        using var c = Draw();
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn);
        FakeMapV5.ShortInfo = true;
        Assert.False(c.Ready);
        Assert.NotEmpty(c.Reason);
        Assert.False(Map.CanvasesAvailable);
        Assert.False(Map.PanLimitsAvailable);
    }

    [Fact]
    public void AContradictoryReplyCannotReportSuccess()
    {
        using var c = Draw();
        FakeMapV5.InfoOf[1] = new MapCanvasNative.Info { Size = 400, State = MapCanvasNative.StateDrawn, Why = 7 };
        Assert.False(c.Ready);
        Assert.NotEmpty(c.Reason);
        FakeMapV5.SetInfo(1, uint.MaxValue);
        Assert.Contains("state", c.Reason);
        // kiln_map.h: the reason is "" when DRAWN. A drawn reply carrying a failure is not success.
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn, "a game call faulted while drawing a canvas", 1920, 1080);
        Assert.False(c.Ready);
        Assert.Contains("inconsistent", c.Reason);
        Assert.Null(c.UiCanvasSize);
        FakeMapV5.ServiceState = MapCanvasNative.StateDrawn;
        FakeMapV5.ServiceReason = "map canvases are off";
        Assert.False(Map.CanvasesAvailable);
        Assert.Contains("inconsistent", Map.CanvasesUnavailableReason);
        // WAITING keeps its diagnostic, for the service and for a canvas
        FakeMapV5.ServiceState = MapCanvasNative.StateWaiting;
        FakeMapV5.ServiceReason = "waiting for the game's UI frames";
        Assert.True(Map.CanvasesAvailable);
        FakeMapV5.SetInfo(1, MapCanvasNative.StateWaiting, "the play HUD is hidden or covered by another screen");
        Assert.False(c.Ready);
        Assert.Equal("the play HUD is hidden or covered by another screen", c.Reason);
    }

    [Theory]
    [InlineData(float.PositiveInfinity, 1080f)]
    [InlineData(2560f, float.PositiveInfinity)]
    [InlineData(float.NaN, 1080f)]
    [InlineData(2560f, float.NaN)]
    public void TheUiCanvasSizeIsFiniteOrUnknown(float width, float height)
    {
        using var c = Draw();
        FakeMapV5.SetInfo(1, MapCanvasNative.StateDrawn, canvasW: width, canvasH: height);
        Assert.True(c.Ready);
        Assert.Null(c.UiCanvasSize);
        // the size of the last draw stays known while the canvas waits
        FakeMapV5.SetInfo(1, MapCanvasNative.StateWaiting, "the play HUD is hidden", 3440, 1440);
        Assert.Equal(new Vector2(3440, 1440), c.UiCanvasSize);
    }

    [Fact]
    public void RefuseUnknownServiceStatesAndZeroHandles()
    {
        FakeMapV5.ServiceState = FakeMapV5.PanState = uint.MaxValue;
        Assert.False(Map.CanvasesAvailable);
        Assert.False(Map.PanLimitsAvailable);
        Assert.NotEmpty(Map.CanvasesUnavailableReason);
        Assert.NotEmpty(Map.PanLimitsUnavailableReason);

        FakeMapV5.ServiceState = MapCanvasNative.StateWaiting;
        FakeMapV5.PanState = MapCanvasNative.PanIdle;
        FakeMapV5.Next = ulong.MaxValue;
        using var c = Draw();
        Assert.False(c.Ready);
        Assert.Contains("handle", c.Reason);
        FakeMapV5.Next = ulong.MaxValue;
        Assert.Throws<InvalidOperationException>(() => Map.LimitPan(Around));
    }

    [Fact]
    public void RejectShortAndIncompleteTailsBeforeCallingAnyNewSlot()
    {
        var t = FakeMapV5.Table;
        t->Header.Version = 3;
        Refused();
        t->Header.Version = 4;
        t->Header.Size = 215;
        Refused();
        t->Header.Size = 216;
        var info = t->PanInfo;
        t->PanInfo = null;
        Refused();
        t->PanInfo = info;
        t->CanvasUpdate = null;
        Refused();

        static void Refused()
        {
            Assert.False(Map.CanvasesAvailable);
            Assert.False(Map.PanLimitsAvailable);
            using var canvas = Draw();
            using var pan = Map.LimitPan(Around);
            Assert.False(canvas.Ready);
            Assert.NotEmpty(canvas.Reason);
            Assert.Empty(FakeMapV5.Created);
            Assert.Empty(FakeMapV5.Limits);
        }
    }

    [Fact]
    public void CanvasesAvailableFollowsTheService()
    {
        Assert.True(Map.CanvasesAvailable);
        Assert.Equal("", Map.CanvasesUnavailableReason);
        FakeMapV5.InfoRc = MapNative.Internal;
        Assert.False(Map.CanvasesAvailable);
        Assert.Contains("answered 7", Map.CanvasesUnavailableReason);
        FakeMapV5.InfoRc = MapNative.Ok;
        MapCanvasNative.TableOverride = null;  // no kiln-core at all (the real lookup finds none in the test host)
        Assert.False(Map.CanvasesAvailable);
        MapCanvasNative.TableOverride = FakeMapV5.Table;
    }

    [Fact]
    public void TheViewProjectsTheWayKilnMapDrawsIt()
    {
        // 2000 x 1000 m into 280 x 280 units: 0.14 units a metre (the width fits), 2000 x 2000 m shown, centred
        var v = new MapCanvasView(Around, Corner, "Minimap");
        Assert.Equal(0.14, v.UnitsPerMetre, 9);
        var vis = v.VisibleWorld;
        Assert.Equal((1000d, 1500d, 3000d, 3500d), (Math.Round(vis.MinX, 6), Math.Round(vis.MinZ, 6), Math.Round(vis.MaxX, 6),
            Math.Round(vis.MaxZ, 6)));
        AssertNear(new Vector2(1740, 180), v.ToUi(2000, 2500));  // the centre: the rectangle's centre
        AssertNear(new Vector2(1600, 320), v.ToUi(new WorldPosition(1000, 50, 1500)));  // south-west corner: bottom left
        AssertNear(new Vector2(1880, 40), v.ToUi(3000, 3500));  // north-east corner: top right
        // a tall narrow rectangle: the width fits, more world north and south
        var tall = new MapCanvasView(Around, new UiRect(0, 0, 100, 400), "Tall");
        Assert.Equal(0.05, tall.UnitsPerMetre, 9);
        Assert.Equal(1000, Math.Round(tall.VisibleWorld.MinX, 6));
        Assert.Equal(-1500, Math.Round(tall.VisibleWorld.MinZ, 6));
        Assert.Equal(6500, Math.Round(tall.VisibleWorld.MaxZ, 6));
        Assert.Equal(0, new MapCanvasView(new MapWorldBounds(0, 0, 0, 0), Corner, "Bad").UnitsPerMetre);
    }

    [Fact]
    public void ARotatedViewTurnsItsProjectionAboutTheRectanglesCentre()
    {
        var north = new MapCanvasView(Around, Corner, "Minimap");
        var east = north with { Rotation = 90 };
        AssertNear(new Vector2(1740, 180), east.ToUi(2000, 2500));  // the centre stays
        // 500 m east of the centre is 70 units: to the right north up, at the top with east at the top
        AssertNear(new Vector2(1810, 180), north.ToUi(2500, 2500));
        AssertNear(new Vector2(1740, 110), east.ToUi(2500, 2500));
        AssertNear(new Vector2(1670, 180), east.ToUi(2000, 3000));  // 500 m north: to the left
        Assert.Equal(north.UnitsPerMetre, east.UnitsPerMetre);
        AssertNear(east.ToUi(2500, 2500), (north with { Rotation = 450 }).ToUi(2500, 2500));
        AssertNear(east.ToUi(2500, 2500), (north with { Rotation = -270 }).ToUi(2500, 2500));
        // a tall rectangle shows 2000 x 8000 m: a quarter turn swaps the two, about the same centre
        var tall = new MapCanvasView(Around, new UiRect(0, 0, 100, 400), "Tall") { Rotation = 90 };
        var vis = tall.VisibleWorld;
        Assert.Equal((-2000d, 1500d, 6000d, 3500d), (Math.Round(vis.MinX, 6), Math.Round(vis.MinZ, 6), Math.Round(vis.MaxX, 6),
            Math.Round(vis.MaxZ, 6)));
    }

    [Fact]
    public void ACanvasSendsItsRotationAndSaysWhenTheGameCannotTurnIt()
    {
        var north = new MapCanvasView(Around, Corner, "Minimap");
        Assert.Throws<ArgumentException>(() => Map.DrawCanvas(north with { Rotation = double.NaN }));
        Assert.Throws<ArgumentException>(() => Map.DrawCanvas(north with { Rotation = double.PositiveInfinity }));
        using var c = Draw(view: north with { Rotation = -90 });
        Assert.Equal(270f, FakeMapV5.Created[^1].Desc.Rotation);
        c.Update(north with { Rotation = 45 });
        Assert.Equal(45f, FakeMapV5.Updates[^1].Desc.Rotation);
        c.Update(north);
        Assert.Equal(0f, FakeMapV5.Updates[^1].Desc.Rotation);

        Assert.False(Map.CanvasRotationAvailable);  // an older kiln-core leaves the bit clear
        FakeMapV5.ServiceFlags = MapCanvasNative.CanRotate;
        Assert.True(Map.CanvasRotationAvailable);

        FakeMapV5.SetInfo(1, MapCanvasNative.StateSkipped, "this game build cannot turn a map canvas: set its rotation to 0",
            why: MapCanvasNative.WhyNoRotation);
        Assert.Equal(MapCanvasStatus.RotationUnavailable, c.Status);
        Assert.Contains("rotation", c.Reason);
    }
}

public static class CanvasWorker
{
    // The stack path's test needs this frame: with no context at all Map.DrawCanvas names its calling mod by the assembly of the
    // frame that called it. Plain code, as a mod writes it: Map.DrawCanvas keeps the frame, in a Release build too.
    public static MapCanvas Register()
    {
        var bounds = new MapWorldBounds(0, 0, 1000, 1000);
        Map.LimitPan(bounds);
        return Map.DrawCanvas(new MapCanvasView(bounds, new UiRect(0, 0, 200, 200), "Region"));
    }

    // The two as a method that is only the call: what an optimized build turns into a jump when the callee does not keep its caller.
    public static MapCanvas DrawTail() =>
        Map.DrawCanvas(new MapCanvasView(new MapWorldBounds(0, 0, 1000, 1000), new UiRect(0, 0, 200, 200), "Region"));

    public static IDisposable LimitTail() => Map.LimitPan(new MapWorldBounds(0, 0, 1000, 1000));
}
