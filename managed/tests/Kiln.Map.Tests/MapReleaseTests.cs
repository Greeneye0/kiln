// SPDX-License-Identifier: MIT
// Map.Released and Map.IsButtonDown (since 1.0, kiln#453): every click has exactly one end, after it, whatever ends the
// press: the button, the map, the game window's focus, the world. The buttons, the window and the screen are the test's.
using System.Numerics;
using Kiln;
using Xunit;

namespace MapTests;

public sealed class MapReleaseTests : MapTestBase, IDisposable
{
    private static readonly Vector2 Spot = new(1000, 700);
    private readonly HashSet<MapButton> _down = [];
    private readonly List<string> _seen = [];
    private readonly List<MapRelease> _releases = [];
    private nint _window = 7;
    private MapStateData? _state;

    public MapReleaseTests()
    {
        MapReleases.IsDownOverride = _down.Contains;
        MapReleases.WindowOverride = () => _window;
        MapNative.StateOverride = () => _state;
        ClientArea.CursorOverride = () => Spot;
        Map.Clicked += c => _seen.Add($"click {c.Button}");
        Map.Released += r =>
        {
            _seen.Add($"{r.Cause} {r.Button}");
            _releases.Add(r);
        };
    }

    void IDisposable.Dispose()
    {
        MapNative.StateOverride = null;
        Dispose();
    }

    private void Press(MapButton button = MapButton.Left)
    {
        _down.Add(button);
        MapRuntime.Press(button, KeyMods.None, Spot);
    }

    private void Step()
    {
        T.RunAll();  // Client.Post runs before the step
        MapRuntime.StepReleases();
    }

    [Fact]
    public void ALetGoComesOnceAfterItsClickWithWhereTheCursorIs()
    {
        Press();
        Assert.True(Map.IsButtonDown(MapButton.Left));
        Assert.False(Map.IsButtonDown(MapButton.Right));
        Step();
        Step();
        Assert.Equal(["click Left"], _seen);
        _down.Clear();
        Assert.False(Map.IsButtonDown(MapButton.Left));
        Step();
        Step();
        Assert.Equal(["click Left", "LetGo Left"], _seen);
        var r = Assert.Single(_releases);
        Assert.Equal(r.Click.View.ScreenToWorld(Spot), r.Position);
        Assert.Equal(Spot, r.Click.Pixel);
    }

    [Fact]
    public void ALetGoOutsideTheMapHasNoPosition()
    {
        Press();
        Step();
        ClientArea.CursorOverride = () => new Vector2(1, 1);  // beside the map's frame
        _down.Clear();
        Step();
        Assert.Equal((MapReleaseCause.LetGo, null), (Assert.Single(_releases).Cause, _releases[0].Position));
    }

    [Fact]
    public void AMapThatClosesEndsThePress()
    {
        Press();
        Step();
        ViewData = null;
        Step();
        _down.Clear();
        Step();
        Assert.Equal(["click Left", "MapClosed Left"], _seen);
        Assert.Null(_releases[0].Position);
    }

    [Fact]
    public void ALostFocusEndsThePress()
    {
        Press(MapButton.Right);
        Step();
        _window = 8;
        Step();
        _window = 7;  // back, the button still down: the press stays over
        Step();
        Assert.False(Map.IsButtonDown(MapButton.Right));
        Assert.Equal(["click Right", "FocusLost Right"], _seen);
    }

    [Fact]
    public void AnUnseenLetGoComesBeforeTheNextClick()
    {
        Press();
        _down.Clear();
        Press();  // up and down again between two steps
        Step();
        Assert.Equal(["click Left", "LetGo Left", "click Left"], _seen);
        _down.Clear();
        Step();
        Assert.Equal(4, _seen.Count);
        Assert.Equal("LetGo Left", _seen[3]);
    }

    [Fact]
    public void AClickAsShortAsOneStepStillHasBoth()
    {
        Press();
        _down.Clear();
        Step();
        Assert.Equal(["click Left", "LetGo Left"], _seen);
    }

    [Fact]
    public void TwoButtonsEndEachOnItsOwn()
    {
        Press();
        Press(MapButton.Right);
        Step();
        _down.Remove(MapButton.Left);
        Step();
        Assert.True(Map.IsButtonDown(MapButton.Right));
        _down.Clear();
        Step();
        Assert.Equal(["click Left", "click Right", "LetGo Left", "LetGo Right"], _seen);
    }

    [Fact]
    public void AWorldThatEndsEndsThePressInTheMenu()
    {
        Press();
        Step();
        MapRuntime.EndWorld();  // Client.Tick runs no more
        MapRuntime.EndWorld();
        Assert.Equal(["click Left", "MapClosed Left"], _seen);
        Assert.False(Map.IsButtonDown(MapButton.Left));
    }

    [Fact]
    public void AClickNobodySawGoesWithItsWorldAndHasNoRelease()
    {
        Press();
        MapRuntime.EndWorld();
        T.RunAll();  // the next world's first step
        MapRuntime.StepReleases();
        Assert.Empty(_seen);
    }

    [Fact]
    public void AReleaseWaitingAtTheWorldsEndStillComes()
    {
        Press();
        Step();
        _down.Clear();
        Press();  // queues the first press's release and a second click; then the world ends
        MapRuntime.EndWorld();
        Assert.Equal(["click Left", "LetGo Left"], _seen);
    }

    [Fact]
    public void AnotherMapIsNotTheOneThatWasPressed()
    {
        _state = Screen(4);
        Press();
        Step();
        Assert.True(Map.IsButtonDown(MapButton.Left));
        ViewData = null;  // an old frame alone ends nothing: the screen state says the map is open
        Step();
        Assert.Single(_seen);
        _state = Screen(5);  // closed and opened again between two steps
        Step();
        Assert.Equal(["click Left", "MapClosed Left"], _seen);
    }

    private static MapStateData Screen(ulong generation) =>
        new(MapNative.StateOpen | MapNative.StateMenu, Data().Frame, Data().Session, generation, MapNative.ScreenStandalone, 1, 0, 0, "");

    [Fact]
    public void AHandlerThatThrowsStopsNoOther()
    {
        var after = 0;
        Map.Released += _ => throw new InvalidOperationException("mine");
        Map.Released += _ => after++;
        Press();
        Step();
        _down.Clear();
        Step();
        Assert.Equal((1, 1), (_releases.Count, after));
        Assert.Contains(Logs, l => l.Contains("a Map.Released handler threw", StringComparison.Ordinal));
    }
}

/// <summary>A mod that only asks whether the button is down, with no click or release handler: the first call has to start
/// the press listener, or the answer would be false for ever.</summary>
public sealed class MapButtonReadAloneTests : MapTestBase
{
    [Fact]
    public void TheFirstReadStartsTheListenerAndAServerStartsNothing()
    {
        Assert.False(Map.IsButtonDown(MapButton.Left));
        Assert.False(MapRuntime.ClientStarted);  // a dedicated server
        MapRuntime.IsClientOverride = () => true;
        Assert.False(Map.IsButtonDown(MapButton.Left));
        Assert.True(MapRuntime.ClientStarted);
    }
}
