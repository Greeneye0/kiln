// SPDX-License-Identifier: MIT
// Kiln 1.0's held map, marker selection, hover card, looks, filters and player arrows (kiln#453) over a fake kiln.map
// (FakeMapV7, the table of MapHoldNative.Table; the real slots are tested in native/core/tests/ui_map_hold_test.inc).
// Covers the mirrors' sizes, what reaches the native side, the states read back, the ends (Dispose, the map closing, the
// mod's unload), late calls, a mod's own thread, a server, an older kiln-core and a build without a feature.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace MapTests;

internal static unsafe class FakeMapV7
{
    internal sealed record Held(ulong Owner, bool Point, MapHoldNative.Pick Pick);

    internal static readonly Dictionary<ulong, Held> Holds = new();
    internal static readonly Dictionary<ulong, (ulong Owner, MapHoldNative.Look Look)> Looks = new();
    internal static readonly List<(ulong Owner, bool Clear, MapHoldNative.Pick Pick)> Selects = new();
    internal static uint HoldState, PointState, Available, Why;
    internal static int HoldRc, SelectRc, ReadRc, LookRc;
    internal static string Reason = "";
    internal static MapHoldNative.Selection Selection;
    internal static MapHoldNative.Marker CardMarker;
    internal static string Title = "", Text = "";
    internal static MapHoldNative.Filter[] FilterRows = [];
    internal static MapHoldNative.Player[] PlayerRows = [];
    internal static ulong Next;
    internal static MapHoldNative.Table* Table;

    internal static void Install()
    {
        Holds.Clear(); Looks.Clear(); Selects.Clear();
        HoldState = PointState = MapHoldNative.StateNone;
        Available = 31;
        Why = 0;
        HoldRc = SelectRc = ReadRc = LookRc = MapNative.Ok;
        Reason = Title = Text = "";
        Selection = default;
        CardMarker = default;
        FilterRows = [];
        PlayerRows = [];
        Next = 0;
        Table = (MapHoldNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(MapHoldNative.Table));
        Table->Base.Base.Header.Size = (uint)sizeof(MapHoldNative.Table);
        Table->Base.Base.Header.Version = 4;
        // what the table's earlier slots need to count as there (MapCanvasNative.T5, MapPanRead.T): FakeMapV5's
        *(MapPanRead.Table*)Table = *(MapPanRead.Table*)FakeMapV5.Table;
        Table->Base.Base.Header.Size = (uint)sizeof(MapHoldNative.Table);
        Table->Hold = &Hold;
        Table->HoldRemove = &HoldRemove;
        Table->ReadHold = &ReadHold;
        Table->Selected = &Selected;
        Table->Select = &Select;
        Table->ReadCard = &ReadCard;
        Table->LookSet = &LookSet;
        Table->LookRemove = &LookRemove;
        Table->ReadLook = &ReadLook;
        Table->Filters = &Filters;
        Table->Players = &Players;
        MapCanvasNative.TableOverride = (MapNative.Table*)Table;
    }

    internal static void Uninstall()
    {
        MapHoldRuntime.ResetForTests();
        MapLookRuntime.ResetForTests();
        MapCanvasNative.TableOverride = FakeMapV5.Table;
        NativeMemory.Free(Table);
        Table = null;
    }

    private static void Put(byte* to, int room, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        for (var k = 0; k < b.Length && k < room - 1; k++) to[k] = b[k];
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Hold(ulong owner, MapHoldNative.Pick* pick, ulong* handle)
    {
        if (HoldRc != MapNative.Ok) return HoldRc;
        *handle = Next = unchecked(Next + 1);
        Holds[Next] = new Held(owner, pick != null, pick != null ? *pick : default);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HoldRemove(ulong h) => Holds.Remove(h) ? MapNative.Ok : MapNative.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadHold(ulong h, MapHoldNative.HoldInfo* i)
    {
        if (i->Size != 224) return MapNative.InvalidArgument;
        if (h != 0 && !Holds.ContainsKey(h)) return MapNative.NotFound;
        var point = h != 0 ? Holds[h].Point : i->Kind == MapHoldNative.KindPoint;
        i->State = point ? PointState : HoldState;
        if (h != 0 && i->State == MapHoldNative.StateNone) i->State = MapHoldNative.StateWaiting;  // NONE is only handle 0's
        if (i->State == MapHoldNative.StateOff) Put(i->Reason, MapNative.ReasonBytes, Reason);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Selected(MapHoldNative.Selection* s)
    {
        if (ReadRc != MapNative.Ok) return ReadRc;
        if (s->Size != 48) return MapNative.InvalidArgument;
        *s = Selection;
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Select(ulong owner, MapHoldNative.Pick* pick, uint* why)
    {
        *why = Why;
        if (SelectRc != MapNative.Ok) return SelectRc;
        Selects.Add((owner, pick == null, pick == null ? default : *pick));
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadCard(MapHoldNative.Card* c)
    {
        if (c->Size != 720) return MapNative.InvalidArgument;
        c->Marker = CardMarker;
        Put(c->Title, MapHoldNative.TitleBytes, Title);
        Put(c->Text, MapHoldNative.TextBytes, Text);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LookSet(ulong owner, MapHoldNative.Look* look, ulong* handle)
    {
        if (LookRc != MapNative.Ok) return LookRc;
        if (look->Size != 32) return MapNative.InvalidArgument;
        *handle = Next = unchecked(Next + 1);
        Looks[Next] = (owner, *look);
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LookRemove(ulong h) => Looks.Remove(h) ? MapNative.Ok : MapNative.NotFound;

    // as kiln.map: the newest look of each part, else the game's
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadLook(ulong h, MapHoldNative.LookInfo* i)
    {
        if (i->Size != 248) return MapNative.InvalidArgument;
        i->Available = Available;
        Put(i->Reason, MapNative.ReasonBytes, Reason);
        var l = new MapHoldNative.Look
        {
            Size = 32, FogRed = 43 / 255f, FogGreen = 43 / 255f, FogBlue = 43 / 255f, FogOpacity = 1,
            OwnArrow = uint.MaxValue, OtherArrows = uint.MaxValue,
        };
        foreach (var (_, set) in Looks.OrderBy(static p => p.Key).Select(static p => p.Value))
        {
            l.Flags |= set.Flags;
            if ((set.Flags & MapHoldNative.LookFogColour) != 0) (l.FogRed, l.FogGreen, l.FogBlue) = (set.FogRed, set.FogGreen, set.FogBlue);
            if ((set.Flags & MapHoldNative.LookFogOpacity) != 0) l.FogOpacity = set.FogOpacity;
            if ((set.Flags & MapHoldNative.LookOwnArrow) != 0) l.OwnArrow = set.OwnArrow;
            if ((set.Flags & MapHoldNative.LookOtherArrows) != 0) l.OtherArrows = set.OtherArrows;
        }
        i->Look = l;
        return MapNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Filters(MapHoldNative.Filter* rows, uint room, uint* n)
    {
        *n = 0;
        if (ReadRc != MapNative.Ok && ReadRc != MapNative.BufferTooSmall) return ReadRc;
        for (var k = 0; k < FilterRows.Length && k < room; k++) rows[k] = FilterRows[k];
        *n = (uint)FilterRows.Length;
        return ReadRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Players(MapHoldNative.Player* rows, uint room, uint* n)
    {
        *n = 0;
        if (ReadRc != MapNative.Ok) return ReadRc;
        for (var k = 0; k < PlayerRows.Length && k < room; k++) rows[k] = PlayerRows[k];
        *n = (uint)PlayerRows.Length;
        return MapNative.Ok;
    }
}

public sealed unsafe class MapHoldTests : MapTestBase, IDisposable
{
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly ModContext? _outer = ModContext.CurrentMod;
    private readonly ModContext _ada = NewLoad("hold-ada", 10791);
    private readonly ModContext _bo = NewLoad("hold-bo", 10792);
    private static readonly WorldPosition At = new(1200, 80, 3400);

    public MapHoldTests()
    {
        FakeMapV5.Install();
        FakeMapV7.Install();
        MapRuntime.IsClientOverride = () => true;
    }

    void IDisposable.Dispose()
    {
        _ada.Retire();
        _bo.Retire();
        ModContext.CurrentMod = _outer;
        Backend.Current = _backend;
        MapRuntime.IsClientOverride = null;
        FakeMapV7.Uninstall();
        FakeMapV5.Uninstall();
        Dispose();
    }

    private static ModContext NewLoad(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext? mod, Func<T> call)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally { ModContext.CurrentMod = previous; }
    }

    private static MapHoldNative.Marker NativeMarker(uint flags = MapHoldNative.MarkerFound) =>
        new() { Flags = flags, Type = 4711, Id = 9, Name = 0, X = 1200, Y = 80, Z = 3400 };

    [Fact]
    public void TheMirrorsHaveTheSizesOfKilnMapH()
    {
        Assert.Equal(40, sizeof(MapHoldNative.Marker));
        Assert.Equal(32, sizeof(MapHoldNative.Pick));
        Assert.Equal(224, sizeof(MapHoldNative.HoldInfo));
        Assert.Equal(48, sizeof(MapHoldNative.Selection));
        Assert.Equal(720, sizeof(MapHoldNative.Card));
        Assert.Equal(32, sizeof(MapHoldNative.Look));
        Assert.Equal(248, sizeof(MapHoldNative.LookInfo));
        Assert.Equal(8, sizeof(MapHoldNative.Filter));
        Assert.Equal(40, sizeof(MapHoldNative.Player));
        Assert.Equal(312, sizeof(MapHoldNative.Table));  // KILN_MAP_V7_SIZE
        MapHoldNative.HoldInfo i;
        Assert.Equal(32, (int)((byte*)&i.Pick - (byte*)&i));
        Assert.Equal(64, (int)(i.Reason - (byte*)&i));
        MapHoldNative.LookInfo l;
        Assert.Equal(56, (int)((byte*)&l.Look - (byte*)&l));
        Assert.Equal(88, (int)(l.Reason - (byte*)&l));
        MapHoldNative.Card c;
        Assert.Equal(48, (int)(c.Title - (byte*)&c));
        Assert.Equal(208, (int)(c.Text - (byte*)&c));
        Assert.Equal(224, (int)((byte*)&FakeMapV7.Table->Hold - (byte*)FakeMapV7.Table));
        Assert.Equal(304, (int)((byte*)&FakeMapV7.Table->Players - (byte*)FakeMapV7.Table));
    }

    [Fact]
    public void AHoldIsTheModsAndReadsItsStateBack()
    {
        Assert.True(Map.HoldAvailable);
        Assert.Equal("", Map.HoldUnavailableReason);
        Assert.False(Map.IsHeld);
        var hold = As(_ada, () => Map.Hold());
        var made = Assert.Single(FakeMapV7.Holds).Value;
        Assert.Equal((10791ul, false), (made.Owner, made.Point));
        Assert.Equal("", hold.Reason);

        FakeMapV7.HoldState = MapHoldNative.StateWaiting;
        Assert.Equal(MapHoldState.Waiting, hold.State);
        Assert.True(Map.IsHeld);
        FakeMapV7.HoldState = MapHoldNative.StateActive;
        Assert.Equal(MapHoldState.Active, hold.State);
        Assert.True(hold.IsAlive);

        hold.Dispose();
        hold.Dispose();
        Assert.Empty(FakeMapV7.Holds);
        Assert.Equal(MapHoldState.Ended, hold.State);
        Assert.Equal("it was disposed", hold.Reason);
        Assert.Empty(Logs);
    }

    [Fact]
    public void AHoldKilnMapEndedReadsEndedAndADisposeSaysNothing()
    {
        FakeMapV7.HoldState = MapHoldNative.StateActive;
        var hold = As(_ada, () => Map.Hold());
        FakeMapV7.Holds.Clear();  // the map closed: kiln.map alone ended it
        Assert.False(hold.IsAlive);
        Assert.StartsWith("the map closed", hold.Reason);
        hold.Dispose();
        Assert.Empty(Logs);
    }

    [Fact]
    public void AHoldWithTheMapClosedHasEndedAtOnceWithTheReason()
    {
        FakeMapV7.HoldRc = MapNative.NotFound;
        var hold = As(_ada, () => Map.Hold());
        Assert.Equal((MapHoldState.Ended, "the map is not open"), (hold.State, hold.Reason));
        Assert.Empty(Logs);  // nothing wrong with the mod or this build
    }

    [Fact]
    public void AModsUnloadEndsItsHoldsAndLooksOnly()
    {
        var first = As(_ada, () => Map.Hold());
        FakeMapV7.HoldState = MapHoldNative.StateOff;  // a fault turned holds off: the first one's handle is still there
        FakeMapV7.Reason = "holds went off";
        As(_ada, () => Map.PointAt(new MapMarkerPick(At)));
        Assert.Equal((false, "holds went off"), (first.IsAlive, first.Reason));
        FakeMapV7.HoldState = MapHoldNative.StateNone;
        As(_ada, () => MapFog.SetLook(new MapFogLook(Opacity: 0.5f)));
        As(_bo, () => Map.Hold());
        As(_bo, () => Map.TintPlayerArrows(new MapArrowTint(Color.White)));
        _ada.Retire();
        Assert.Equal("the mod unloaded", first.Reason);
        Assert.Equal(10792ul, Assert.Single(FakeMapV7.Holds).Value.Owner);
        Assert.Equal(10792ul, Assert.Single(FakeMapV7.Looks).Value.Owner);
    }

    [Fact]
    public void APointerCarriesItsPick()
    {
        FakeMapV7.PointState = MapHoldNative.StateActive;
        var pick = new MapMarkerPick(At) { Radius = 25, Icon = new MarkerIcon(4711), MarkerId = 9 };
        var point = As(_ada, () => Map.PointAt(pick));
        var made = Assert.Single(FakeMapV7.Holds).Value;
        Assert.True(made.Point);
        Assert.Equal((32u, 4711u, 9u, 25f, 1200d, 3400d),
            (made.Pick.Size, made.Pick.Type, made.Pick.Marker, made.Pick.Radius, made.Pick.X, made.Pick.Z));
        Assert.Equal(MapPointerState.Active, point.State);
        Assert.Same(pick, point.Marker);
        Assert.False(Map.IsHeld);  // a pointer holds nothing
        point.Dispose();
        Assert.Equal(MapPointerState.Ended, point.State);
        // the pointer's state is the hold's, cast: the values stay the same ones
        Assert.Equal(Enum.GetValues<MapHoldState>().Select(v => (v.ToString(), (int)v)), Enum.GetValues<MapPointerState>().Select(v => (v.ToString(), (int)v)));

        As(_ada, () => Map.PointAt(new MapMarkerPick(At)));
        var any = FakeMapV7.Holds.Values.Last().Pick;
        Assert.Equal((0u, 0u, 8f), (any.Type, any.Marker, any.Radius));
    }

    [Theory]
    [InlineData(double.NaN, 8)]
    [InlineData(1e9, 8)]
    [InlineData(0, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 1000.5)]
    [InlineData(0, 1e-60)]
    public void AWrongPickThrowsAndReachesNothing(double x, double radius)
    {
        var pick = new MapMarkerPick(new WorldPosition(x, 0, 0)) { Radius = radius };
        Assert.Throws<ArgumentException>(() => As(_ada, () => Map.PointAt(pick)));
        Assert.Throws<ArgumentException>(() => As(_ada, () => Map.Select(pick)));
        Assert.Throws<ArgumentNullException>(() => As(_ada, () => Map.Select(null!)));
        Assert.Empty(FakeMapV7.Holds);
        Assert.Empty(FakeMapV7.Selects);
    }

    [Fact]
    public void SelectAndClearReachKilnMapForTheMod()
    {
        Assert.True(As(_ada, () => Map.Select(new MapMarkerPick(At))).Ok);
        Assert.True(As(_ada, () => Map.ClearSelection()).Ok);
        Assert.Equal([(10791ul, false), (10791ul, true)], FakeMapV7.Selects.Select(static s => (s.Owner, s.Clear)));
        Assert.Equal((MapOperation.Select, MapOperation.ClearSelection),
            (As(_ada, () => Map.Select(new MapMarkerPick(At))).Operation, As(_ada, () => Map.ClearSelection()).Operation));
        Assert.True(Map.CanControl(MapOperation.Select) && Map.CanControl(MapOperation.ClearSelection));
    }

    [Fact]
    public void AFreePlaceIsSelectedAndNeverPointedAt()
    {
        var place = MapMarkerPick.Place(At) with { Icon = new MarkerIcon(4711), MarkerId = 9 };  // these do not count for a place
        Assert.True(As(_ada, () => Map.Select(place)).Ok);
        var sent = Assert.Single(FakeMapV7.Selects).Pick;
        Assert.Equal((0u, 0u, 0f, 1200d, 3400d), (sent.Type, sent.Marker, sent.Radius, sent.X, sent.Z));

        // what the player clicked reads back as a place, and selects the place again
        FakeMapV7.Selection = new MapHoldNative.Selection { Size = 48, Menu = 3, Selected = NativeMarker(MapHoldNative.MarkerPlace) };
        var again = MapMarkerPick.Of(Map.Selection!.Marker!);
        Assert.Equal((true, 1200d, 3400d), (again.IsPlace, again.Position.X, again.Position.Z));

        Assert.Contains("place", Assert.Throws<ArgumentException>(() => As(_ada, () => Map.PointAt(place))).Message);
        Assert.Throws<ArgumentException>(() => As(_ada, () => Map.Select(MapMarkerPick.Place(new WorldPosition(double.NaN, 0, 0)))));
        Assert.Empty(FakeMapV7.Holds);
        (FakeMapV7.SelectRc, FakeMapV7.Why) = (MapNative.NotFound, 7);
        var r = As(_ada, () => Map.Select(place));
        Assert.Equal((MapControlRefusal.NotOnMap, "the place is outside the map"), (r.Refusal, r.Message));
    }

    // the numbers are KILN_MAP_WHY_* of kiln_map.h: 2 not open, 5 busy, 7 not seen
    [Theory]
    [InlineData(2u, MapControlRefusal.NotOpen)]
    [InlineData(5u, MapControlRefusal.Busy)]
    [InlineData(7u, MapControlRefusal.NotOnMap)]
    public void ARefusedSelectSaysWhy(uint why, MapControlRefusal expected)
    {
        FakeMapV7.SelectRc = MapNative.NotFound;
        FakeMapV7.Why = why;
        var r = As(_ada, () => Map.Select(new MapMarkerPick(At)));
        Assert.False(r.Ok);
        Assert.Equal(expected, r.Refusal);
        Assert.NotEmpty(r.Message);
    }

    [Fact]
    public void TheWrongThreadIsToldAndNeverAnEmptyAnswer()
    {
        FakeMapV7.SelectRc = FakeMapV7.ReadRc = MapNative.WrongThread;
        Assert.Equal(MapControlRefusal.WrongThread, As(_ada, () => Map.ClearSelection()).Refusal);
        Assert.Throws<InvalidOperationException>(() => Map.Selection);
        Assert.Throws<InvalidOperationException>(() => Map.Filters);
        Assert.Throws<InvalidOperationException>(() => Map.PlayerArrows);
    }

    [Fact]
    public void TheSelectionReadsMarkerPlaceAndMenu()
    {
        FakeMapV7.Selection = new MapHoldNative.Selection { Size = 48, Menu = 3, Selected = NativeMarker() };
        var s = Map.Selection!;
        Assert.Equal(MapScreenMenu.Marker, s.Menu);
        Assert.Equal((4711u, 9u, 1200d, 3400d, false),
            (s.Marker!.Icon.Id, s.Marker.MarkerId, s.Marker.Position.X, s.Marker.Position.Z, s.Marker.IsPlace));
        Assert.NotEmpty(s.Marker.DisplayName);

        var again = MapMarkerPick.Of(s.Marker);  // what was read names the same marker again
        Assert.Equal((At, 4711u, 9u), (again.Position, again.Icon!.Value.Id, again.MarkerId));

        FakeMapV7.Selection = new MapHoldNative.Selection { Size = 48, Menu = 9, Selected = NativeMarker(MapHoldNative.MarkerPlace) };
        Assert.Equal((true, MapMarkerEntry.PlaceName, MapScreenMenu.Other),
            (Map.Selection!.Marker!.IsPlace, Map.Selection.Marker.DisplayName, Map.Selection.Menu));

        FakeMapV7.Selection = new MapHoldNative.Selection { Size = 48 };
        Assert.Equal(new MapSelection(null, MapScreenMenu.None), Map.Selection);
        FakeMapV7.ReadRc = MapNative.NotFound;  // the map is not open
        Assert.Null(Map.Selection);
    }

    [Fact]
    public void TheCardHasTheGamesTexts()
    {
        Assert.Null(Map.Card);  // no card in the last frame
        FakeMapV7.CardMarker = NativeMarker();
        Assert.Null(Map.Card);  // the texts are not copied yet
        (FakeMapV7.Title, FakeMapV7.Text) = ("Die Flamme nähren", "Bringe 3 Funken");
        var c = Map.Card!;
        Assert.Equal(("Die Flamme nähren", "Bringe 3 Funken", 9u), (c.Title, c.Text, c.Marker.MarkerId));
    }

    [Fact]
    public void TheFogsLookIsSetReadAndTakenAway()
    {
        Assert.True(MapFog.CanSetLook);
        Assert.Equal(MapFog.GameLook, MapFog.Look);
        var blue = As(_ada, () => MapFog.SetLook(new MapFogLook(new Color(10, 20, 200), 0.5f)));
        var set = Assert.Single(FakeMapV7.Looks).Value.Look;
        Assert.Equal((3u, 10 / 255f, 20 / 255f, 200 / 255f, 0.5f), (set.Flags, set.FogRed, set.FogGreen, set.FogBlue, set.FogOpacity));
        Assert.Equal(new MapFogLook(new Color(10, 20, 200), 0.5f), MapFog.Look);
        var clear = As(_bo, () => MapFog.SetLook(new MapFogLook(Opacity: 0)));  // only its part: the colour stays the other mod's
        Assert.Equal(new MapFogLook(new Color(10, 20, 200), 0), MapFog.Look);
        clear.Dispose();
        blue.Dispose();
        blue.Dispose();
        Assert.Equal(MapFog.GameLook, MapFog.Look);
        Assert.Empty(Logs);
    }

    [Fact]
    public void AWrongLookOrTintThrows()
    {
        Assert.Throws<ArgumentException>(() => As(_ada, () => MapFog.SetLook(new MapFogLook())));
        Assert.Throws<ArgumentException>(() => As(_ada, () => MapFog.SetLook(new MapFogLook(Opacity: 1.1f))));
        Assert.Throws<ArgumentException>(() => As(_ada, () => MapFog.SetLook(new MapFogLook(Opacity: float.NaN))));
        Assert.Throws<ArgumentNullException>(() => As(_ada, () => MapFog.SetLook(null!)));
        Assert.Throws<ArgumentException>(() => As(_ada, () => Map.TintPlayerArrows(new MapArrowTint())));
        Assert.Throws<ArgumentNullException>(() => As(_ada, () => Map.TintPlayerArrows(null!)));
        Assert.Empty(FakeMapV7.Looks);
    }

    [Fact]
    public void ATintKeepsRedInTheLowByte()
    {
        Assert.True(Map.PlayerArrowTintAvailable);
        using var tint = As(_ada, () => Map.TintPlayerArrows(new MapArrowTint(Own: new Color(1, 2, 3, 4))));
        var set = Assert.Single(FakeMapV7.Looks).Value.Look;
        Assert.Equal((MapHoldNative.LookOwnArrow, 0x04030201u, 0u), (set.Flags, set.OwnArrow, set.OtherArrows));
        Assert.Equal(new MapArrowTint(new Color(1, 2, 3, 4), Color.White), Map.PlayerArrowTint);
    }

    [Fact]
    public void ABuildWithoutAPartThrowsWithItsReasonAndDoesNothing()
    {
        FakeMapV7.Available = MapHoldNative.LookFogColour | MapHoldNative.LookFogOpacity;
        FakeMapV7.Reason = "map.arrow_tint is off on this game version";
        Assert.True(MapFog.CanSetLook);
        Assert.False(Map.PlayerArrowTintAvailable);
        Assert.False(Map.HideTerrainAvailable);
        Assert.Null(Map.PlayerArrowTint);
        Assert.Contains("map.arrow_tint is off", Map.PlayerArrowTintUnavailableReason);
        Assert.NotEqual("", Map.HideTerrainUnavailableReason);
        Assert.Equal("", MapFog.SetLookUnavailableReason);
        var tint = Assert.Throws<KilnUnavailableException>(() => As(_ada, () => Map.TintPlayerArrows(new MapArrowTint(Color.White))));
        Assert.Equal("map.arrow_tint", tint.Capability);
        Assert.Contains("map.arrow_tint is off", tint.Message);

        FakeMapV7.HoldState = MapHoldNative.StateOff;
        FakeMapV7.Reason = "map.hold is off";
        Assert.Equal((false, "map.hold is off"), (Map.HoldAvailable, Map.HoldUnavailableReason));
        Assert.Contains("map.hold is off", Assert.Throws<KilnUnavailableException>(() => As(_ada, () => Map.Hold())).Message);
        FakeMapV7.PointState = MapHoldNative.StateOff;
        Assert.Equal("map.select", Assert.Throws<KilnUnavailableException>(() => As(_ada, () => Map.PointAt(new MapMarkerPick(At)))).Capability);
        Assert.False(Map.CanControl(MapOperation.Select));
        Assert.Equal("map.hold is off", Map.ControlUnavailableReason(MapOperation.Select));  // the fake's one reason
        Assert.False(Map.IsHeld);
        Assert.Empty(FakeMapV7.Holds);
        Assert.Empty(FakeMapV7.Looks);
    }

    [Fact]
    public void FiltersAndPlayerArrowsAreCopied()
    {
        Assert.Empty(Map.Filters!);
        FakeMapV7.FilterRows = [new() { Type = 4711, Category = 2, On = 1 }, new() { Type = 4712, Category = 3 }];
        var f = Map.Filters!;
        Assert.Equal([(4711u, 2, true), (4712u, 3, false)], f.Select(static x => (x.Icon.Id, x.Section, x.On)));
        Assert.All(f, static x => Assert.NotEmpty(x.DisplayName));

        FakeMapV7.PlayerRows =
        [
            new() { Flags = MapHoldNative.PlayerOwn, X = 1, Y = 2, Z = 3 },
            new() { Flags = MapHoldNative.PlayerAtMarker, OffsetX = 12, OffsetY = -4, X = 5, Y = 6, Z = 7 },
        ];
        Assert.Equal(
            [new MapPlayerArrow(new WorldPosition(1, 2, 3), true, false, default),
             new MapPlayerArrow(new WorldPosition(5, 6, 7), false, true, new System.Numerics.Vector2(12, -4))],
            Map.PlayerArrows!);

        FakeMapV7.ReadRc = MapNative.NotFound;  // no client world
        Assert.Null(Map.Filters);
        Assert.Null(Map.PlayerArrows);
    }

    [Fact]
    public void ALateCallAddsNothingAndThrowsNothing()
    {
        var calls = new (string Name, Action Call)[]
        {
            ("Hold", () => Assert.Equal(MapHoldState.Ended, Map.Hold().State)),
            ("PointAt", () => Assert.Equal("the mod unloaded", Map.PointAt(new MapMarkerPick(At)).Reason)),
            ("Select", () => Assert.Equal(MapControlRefusal.Unavailable, Map.Select(new MapMarkerPick(At)).Refusal)),
            ("ClearSelection", () => Assert.Equal(MapControlRefusal.Unavailable, Map.ClearSelection().Refusal)),
            ("SetLook", () => MapFog.SetLook(new MapFogLook(Opacity: 0)).Dispose()),
            ("TintPlayerArrows", () => Map.TintPlayerArrows(new MapArrowTint(Color.White)).Dispose()),
        };
        foreach (var (_, call) in calls)
            LateCalls.LateCall(_ada, call, () => (FakeMapV7.Holds.Count, FakeMapV7.Looks.Count, FakeMapV7.Selects.Count, FakeMapV7.Next),
                refused: static _ => false);
    }

    [Fact]
    public void AServerAndAnOlderKilnCoreAnswerUnavailable()
    {
        void Nothing()
        {
            Assert.False(Map.HoldAvailable);
            Assert.False(Map.MarkerSelectionAvailable);
            Assert.False(MapFog.CanSetLook);
            Assert.False(Map.PlayerArrowTintAvailable);
            Assert.False(Map.HideTerrainAvailable);
            Assert.False(Map.CardAvailable);
            Assert.False(Map.FiltersAvailable);
            Assert.False(Map.PlayerArrowsAvailable);
            Assert.NotEmpty(Map.HoldUnavailableReason);
            Assert.NotEmpty(Map.MarkerSelectionUnavailableReason);
            Assert.NotEmpty(MapFog.SetLookUnavailableReason);
            Assert.Null(Map.Selection);
            Assert.Null(Map.Card);
            Assert.Null(Map.Filters);
            Assert.Null(Map.PlayerArrows);
            Assert.Null(MapFog.Look);
            Assert.Null(Map.PlayerArrowTint);
            Assert.All(new[] { Map.HideTerrainUnavailableReason, Map.PlayerArrowTintUnavailableReason, Map.CardUnavailableReason,
                Map.FiltersUnavailableReason, Map.PlayerArrowsUnavailableReason }, static why => Assert.NotEqual("", why));
            Assert.Throws<KilnUnavailableException>(() => As(_ada, () => Map.Hold()));
            Assert.Throws<KilnUnavailableException>(() => As(_ada, () => MapFog.SetLook(new MapFogLook(Opacity: 0))));
            Assert.Equal(MapCanvasNative.IsClient() ? MapControlRefusal.Unavailable : MapControlRefusal.NotOnClient,
                As(_ada, () => Map.ClearSelection()).Refusal);
        }

        FakeMapV7.Table->Base.Base.Header.Size = (uint)sizeof(MapPanRead.Table);  // kiln.map before 1.0's last slots
        Nothing();
        Assert.Contains("1.0", Map.HoldUnavailableReason);
        FakeMapV7.Table->Base.Base.Header.Size = (uint)sizeof(MapHoldNative.Table);
        Assert.True(Map.HoldAvailable);
        MapRuntime.IsClientOverride = () => false;
        Nothing();
        Assert.Contains("dedicated server", Map.HoldUnavailableReason);
        Assert.Equal(0ul, FakeMapV7.Next);
    }

    [Fact]
    public void AModsOwnThreadHoldsForThatMod()
    {
        Backend.Current = new MapLateCallTests.OneTickThread(Environment.CurrentManagedThreadId);
        var flow = ModAttribution.Enter(_ada);
        MapHold? hold = null;
        var thread = new Thread(() => hold = Map.Hold());
        thread.Start();
        ModAttribution.Restore(flow);
        thread.Join();
        Assert.Equal(10791ul, Assert.Single(FakeMapV7.Holds).Value.Owner);
        _ada.Retire();
        Assert.Empty(FakeMapV7.Holds);
        Assert.False(hold!.IsAlive);
    }

    [Theory]
    [InlineData(nameof(Map.Hold), typeof(Map))]
    [InlineData(nameof(Map.PointAt), typeof(Map))]
    [InlineData(nameof(Map.Select), typeof(Map))]
    [InlineData(nameof(Map.ClearSelection), typeof(Map))]
    [InlineData(nameof(Map.TintPlayerArrows), typeof(Map))]
    [InlineData(nameof(MapFog.SetLook), typeof(MapFog))]
    public void WhatAsksWhoCallsIsNotInlined(string name, Type type) =>
        Assert.True(type.GetMethod(name)!.MethodImplementationFlags.HasFlag(System.Reflection.MethodImplAttributes.NoInlining));
}
