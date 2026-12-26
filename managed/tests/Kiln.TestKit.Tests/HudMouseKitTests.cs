// SPDX-License-Identifier: MIT
// The kit has the real share binding and a fake kiln.ui.input. Drive the key router as the window would.
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiInputFake")]
public sealed class HudMouseKitTests : IDisposable
{
    private sealed class PanelMod : Mod;
    private readonly KilnHarness _kiln = new(new KilnHarnessOptions { Side = HarnessSide.HostingClient });
    private readonly ModHandle _first, _second;
    private readonly KeyBinding _key;
    private readonly Func<bool> _play = HudMouseKey.InPlay;
    private static readonly UiWindowOptions Options = new() { Interactive = false, HudMouse = true };

    public HudMouseKitTests()
    {
        _first = _kiln.Load<PanelMod>(new ModManifest("first-panel"));
        _second = _kiln.Load<PanelMod>(new ModManifest("second-panel"));
        _kiln.Step();
        _key = _kiln.Run(HudMouseKey.Register);
        HudMouseKey.InPlay = () => true;
    }

    public void Dispose()
    {
        _kiln.Dispose();
        HudMouseKey.InPlay = _play;
        _key.Dispose();
        KeyBindings.HudMouseToggle = false;
    }

    private UiWindow Panel(ModHandle owner, string name, UiWindowOptions? options = null) =>
        _kiln.As(owner, () => Ui.Window(name, _ => { }, options ?? Options));

    private bool Key(bool down = true, uint vk = 0x71, byte repeat = 0, byte captured = 0, byte text = 0) =>
        _kiln.Run(() => UiEngine.Key(new UiNative.Key
        {
            Vk = vk, Down = (byte)(down ? 1 : 0), Repeat = repeat, Captured = captured, TextInput = text,
        }));

    private IReadOnlyList<GameInputShareInfo> Shares => _kiln.Run(() => GameInput.Shares);

    [Fact]
    public void NoPanelDoesNotEvenAskForTheScreenOrClaimAKey()
    {
        var asked = 0;
        HudMouseKey.InPlay = () => { asked++; return true; };
        var frames = UiEngine.FrameHandlers.Count;
        using var plain = Panel(_first, "Plain", Options with { HudMouse = false });
        using var closed = Panel(_second, "Closed", Options with { StartOpen = false });
        Assert.False(Key());
        Assert.False(Key(repeat: 1));
        Assert.False(Key(false));
        Assert.False(_key.IsDown);
        Assert.Equal(0, _key.TakePresses());
        Assert.Empty(Hud.MousePanels);
        Assert.Empty(Shares);
        Assert.Equal(0, asked);
        Assert.Equal(frames, UiEngine.FrameHandlers.Count);
        using var interactive = Panel(_first, "Screen", Options with { Interactive = true });
        Assert.Empty(Hud.MousePanels);
        Assert.Equal(1u, UiEngine.CaptureWanted());
    }

    [Fact]
    public void TwoModsNeedOnlyOneMouseShareAndCanStillWalk()
    {
        using var a = Panel(_first, "Notes##1");
        using var b = Panel(_second, "Map pins");
        using var plain = Panel(_first, "Plain", Options with { HudMouse = false });
        var changed = new List<bool>();
        _kiln.As(_first, () => Hud.MouseChanged += changed.Add);
        Assert.Equal([new HudMousePanel("first-panel", "Notes"), new HudMousePanel("second-panel", "Map pins")], Hud.MousePanels);
        Assert.True(Key());
        Assert.True(Key(repeat: 1));
        Assert.False(Key(vk: 'W'));
        Assert.False(Key(false, 'W'));
        Assert.True(Hud.MouseActive);
        Assert.True(HudMouseKey.AcceptsInput(a));
        Assert.True(HudMouseKey.AcceptsInput(b));
        Assert.False(HudMouseKey.AcceptsInput(plain));
        Assert.Equal(0u, UiEngine.CaptureWanted());
        Assert.Equal(GameInputChannels.Mouse, Assert.Single(Shares).Take);
        b.Title = "Destinations";
        Assert.Equal("Destinations", Hud.MousePanels[1].DisplayName);
        a.Hide();
        Assert.True(Hud.MouseActive);
        Assert.Single(Hud.MousePanels);
        Key(false, text: 1, captured: 1);
        Assert.False(Hud.MouseActive);
        Assert.False(HudMouseKey.AcceptsInput(b));
        Assert.Empty(Shares);
        Assert.True(b.Open);
        Assert.Equal([true, false], changed);
    }

    [Theory]
    [InlineData(GameInputShareEnd.Escape)]
    [InlineData(GameInputShareEnd.Death)]
    [InlineData(GameInputShareEnd.FocusLost)]
    [InlineData(GameInputShareEnd.WorldChanged)]
    [InlineData(GameInputShareEnd.ScreenChanged)]
    public void ForcedEndKeepsPanelsAndNeedsANewPress(GameInputShareEnd reason)
    {
        using var panel = Panel(_first, "Notes");
        var changed = new List<bool>();
        _kiln.As(_second, () => Hud.MouseChanged += changed.Add);
        Assert.True(Key());
        _kiln.Input.EndShares(reason);
        Assert.True(panel.Open);
        Assert.False(Hud.MouseActive);
        Assert.Empty(Shares);
        Key(repeat: 1);
        Assert.False(Hud.MouseActive);
        Key(false);
        Assert.Equal([true, false], changed);
        Assert.True(Key());
        panel.SetOpenFromUi(false);
        Assert.Empty(Shares);
        Assert.Equal([true, false, true, false], changed);
    }

    [Fact]
    public void CapturedTypingAndOtherGameScreensPassThrough()
    {
        using var panel = Panel(_first, "Tasks");
        Assert.False(Key(captured: 1));
        Assert.False(Key(text: 1));
        HudMouseKey.InPlay = () => false;
        Assert.False(Key());
        Assert.Empty(Shares);
        Assert.False(_key.IsDown);
    }

    [Fact]
    public void ToggleAndUnloadLeaveOtherModsAndTheirOwnSharesAlone()
    {
        using var a = Panel(_first, "Tasks");
        using var b = Panel(_second, "Pins");
        using var own = _kiln.As(_second, () => GameInput.Share(new() { Take = GameInputChannels.Mouse, Window = b }));
        var changed = new List<bool>();
        _kiln.As(_first, () => Hud.MouseChanged += changed.Add);
        KeyBindings.HudMouseToggle = true;
        Assert.True(Key());
        Key(false);
        Assert.True(Hud.MouseActive);
        Assert.Equal(2, Shares.Count);
        Assert.True(Key());
        Key(false);
        Assert.False(Hud.MouseActive);
        Assert.True(own.Active);
        Assert.True(Key());
        Key(false);
        _kiln.Unload(_first, checkCollected: false);
        Assert.True(Hud.MouseActive);
        Assert.Single(Hud.MousePanels);
        _kiln.Unload(_second, checkCollected: false);
        Assert.False(Hud.MouseActive);
        Assert.Empty(Shares);
        Assert.Equal([true, false, true], changed);
    }

    [Fact]
    public void PadAddsControllerNavigationAndReleasesWithTheButton()
    {
        using var panel = Panel(_first, "Notes");
        _key.Hold(PadKeys.RS, active: true);
        _kiln.Run(HudMouseKey.PadPress);
        Assert.Equal(GameInputChannels.Mouse | GameInputChannels.Controller, Assert.Single(Shares).Take);
        Assert.True(_key.LetGo(PadKeys.RS));
        _kiln.Run(_key.OnRelease!);
        Assert.Empty(Shares);
    }

    [Fact]
    public void AListenerCanCloseTheLastPanelDuringNotification()
    {
        using var panel = Panel(_first, "Tasks");
        var seen = new List<bool>();
        _kiln.As(_first, () => Hud.MouseChanged += active => { if (active) panel.Hide(); });
        _kiln.As(_second, () => Hud.MouseChanged += seen.Add);
        Assert.True(Key());
        Assert.Empty(Shares);
        Assert.Equal([true, false], seen);
        Assert.False(Hud.MouseActive);
        Assert.False(Key());
    }
}
