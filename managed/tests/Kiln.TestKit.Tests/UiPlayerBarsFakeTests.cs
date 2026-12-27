// SPDX-License-Identifier: MIT
// Offline TestKit checks for Ui.PlayerBars (anchors, visibility, tick spacing per mod, the HUD focus-full cue) and
// Abilities.SpecialAbility (observe the game's focus-full notification, fire it per world and entity) (kiln#259).
using System.Numerics;
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("UiPlayerBarsFake")]
public sealed class UiPlayerBarsFakeTests
{
    private sealed class FocusMod : Mod;
    private sealed class OtherMod : Mod;

    [Fact]
    public void Leaving_a_slot_clears_every_shield_source_for_that_player_only()
    {
        using var h = new KilnHarness();
        var ada = h.Players.Join("Ada", 76561190000000991);
        var bob = h.Players.Join("Bob", 76561190000000992);
        h.Step(2);
        try
        {
            h.Run(() =>
            {
                Ui.ShieldBars.Set(ada.Entity, 7);
                Ui.ShieldBars.Set(bob.Entity, 9);
                ShieldBarsRuntime.SetSource(ShieldBarsRuntime.StatusSource(123), null, ada.Entity.Value, 4, 1);
            });
            Assert.Equal(11, Ui.ShieldBars.Get(ada.Entity));
            Assert.True(ada.Leave());
            h.Step(2);
            Assert.Equal(0, Ui.ShieldBars.Get(ada.Entity));
            Assert.Equal(9, Ui.ShieldBars.Get(bob.Entity));
        }
        finally { ShieldBarsRuntime.ResetForTests(); }
    }

    private static FakePlayerBar Bar(PlayerBar bar, float y, int value, int max, float gameTicks = 0) => new()
    {
        Bar = bar,
        CanvasPosition = new Vector2(40, y),
        CanvasSize = new Vector2(260, 6),
        PixelsPerUnit = 2,
        Value = value,
        Max = max,
        GameTickSpacing = gameTicks,
    };

    [Fact]
    public void AnchorsVisibilityAndNoAllocationCopy()
    {
        using var h = new KilnHarness();
        h.Step();
        Assert.True(h.Run(() => Ui.PlayerBars.Available));
        Assert.False(h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out _)));

        var frame = h.UiPlayerBars.Frame(Bar(PlayerBar.Health, 600, 80, 100), Bar(PlayerBar.Mana, 610, 50, 200, gameTicks: 25),
            Bar(PlayerBar.Stamina, 620, 90, 100), Bar(PlayerBar.Focus, 630, 40, 100));
        var focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var a) ? a : default);
        Assert.True(focus.IsVisible && focus.WasSeen && focus.HasScreenRect);
        Assert.Equal("Focus", focus.DisplayName);
        Assert.Equal(new Vector2(40, 630), focus.CanvasPosition);
        Assert.Equal(new Vector2(80, 1260), focus.ScreenPosition);
        Assert.Equal(new Vector2(520, 12), focus.ScreenSize);
        Assert.Equal(40, focus.Value);
        Assert.Equal(frame, focus.Frame);
        Assert.Equal(0f, focus.TickSpacing);

        var mana = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Mana, out var a) ? a : default);
        Assert.Equal(25f, mana.GameTickSpacing);
        Assert.Equal(25f, mana.TickSpacing);

        // a frame without the mana bar: not visible, last rectangle kept
        h.UiPlayerBars.Frame(Bar(PlayerBar.Health, 600, 80, 100), Bar(PlayerBar.Focus, 630, 41, 100));
        var all = new PlayerBarAnchor[4];
        var f = h.Run(() => Ui.PlayerBars.CopyAll(all));
        Assert.Equal(frame + 1, f);
        Assert.False(all[(int)PlayerBar.Mana].IsVisible);
        Assert.True(all[(int)PlayerBar.Mana].WasSeen);
        Assert.Equal(frame, all[(int)PlayerBar.Mana].Frame);
        Assert.Equal(41, all[(int)PlayerBar.Focus].Value);
        Assert.All(all, a => Assert.False(string.IsNullOrEmpty(a.DisplayName)));

        h.UiPlayerBars.ResetWorld();
        Assert.False(h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Health, out _)));
    }

    [Fact]
    public void TickSpacingIsPerModMostRecentWinsAndClearsOnUnload()
    {
        using var h = new KilnHarness();
        var a = h.Load<FocusMod>(new ModManifest("focus-gain"));
        var b = h.Load<OtherMod>(new ModManifest("other-hud"));
        h.Step();

        h.As(a, () => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 50));
        Assert.Equal(50f, h.Run(() => Ui.PlayerBars.GetTickSpacing(PlayerBar.Focus)));
        h.As(b, () => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 20));
        h.UiPlayerBars.Frame(Bar(PlayerBar.Focus, 630, 40, 100));
        var focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var x) ? x : default);
        Assert.True(focus.TickSpacingSet);
        Assert.Equal(20f, focus.TickSpacing);
        Assert.Equal(0f, focus.GameTickSpacing);

        h.As(b, () => Ui.PlayerBars.ClearTickSpacing(PlayerBar.Focus));
        Assert.Equal(50f, h.Run(() => Ui.PlayerBars.GetTickSpacing(PlayerBar.Focus)));
        h.Unload(a);
        Assert.Null(h.Run(() => Ui.PlayerBars.GetTickSpacing(PlayerBar.Focus)));

        Assert.Throws<ArgumentOutOfRangeException>(() => h.As(b, () => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => h.As(b, () => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, float.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => h.As(b, () => Ui.PlayerBars.SetTickSpacing((PlayerBar)9, 5)));
    }

    [Fact]
    public void TickSpacingFinerThan512TicksPerBarDrawsNone()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Run(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 0.1f));  // 1000 ticks on a 100 bar
        h.UiPlayerBars.Frame(Bar(PlayerBar.Focus, 630, 40, 100));
        var focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var x) ? x : default);
        Assert.True(focus.TickSpacingSet);
        Assert.Equal(0f, focus.TickSpacing);
        Assert.Equal(0.1f, h.Run(() => Ui.PlayerBars.GetTickSpacing(PlayerBar.Focus)));

        h.Run(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 0.2f));  // 500 ticks: drawn
        h.UiPlayerBars.Frame(Bar(PlayerBar.Focus, 630, 40, 100));
        focus = h.Run(() => Ui.PlayerBars.TryGet(PlayerBar.Focus, out var x) ? x : default);
        Assert.Equal(0.2f, focus.TickSpacing);
    }

    [Fact]
    public void FocusFullCuePlaysOnceOnTheNextHudFrame()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Run(Ui.PlayerBars.PlayFocusFullCue);
        h.Run(Ui.PlayerBars.PlayFocusFullCue);
        Assert.Equal(0, h.UiPlayerBars.CuesPlayed);
        h.UiPlayerBars.Frame(Bar(PlayerBar.Health, 600, 80, 100));
        h.UiPlayerBars.Frame(Bar(PlayerBar.Health, 600, 80, 100));
        Assert.Equal(1, h.UiPlayerBars.CuesPlayed);
    }

    [Fact]
    public void UnavailableFailsClosed()
    {
        using var h = new KilnHarness();
        h.Step();
        h.Capabilities.Override(Ui.PlayerBars.Capability, false);
        Assert.False(h.Run(() => Ui.PlayerBars.Available));
        Assert.False(string.IsNullOrEmpty(h.Run(() => Ui.PlayerBars.UnavailableReason)));
        Assert.Throws<KilnUnavailableException>(() => h.Run(() => Ui.PlayerBars.SetTickSpacing(PlayerBar.Focus, 10)));
        Assert.Equal(0UL, h.Run(() => Ui.PlayerBars.CopyAll(new PlayerBarAnchor[4])));
        h.Run(() => Ui.PlayerBars.ClearTickSpacing(PlayerBar.Focus));  // releasing stays safe
    }

    [Fact]
    public void SpecialAbilityObservesTheGamesTestAndFiresPerWorld()
    {
        using var h = new KilnHarness();
        h.Step();
        Assert.True(h.Run(() => Abilities.SpecialAbility.Available));
        var seen = new List<SpecialAbilityFull>();
        ulong cursor = 0;
        h.Run(() => Events.On<SpecialAbilityFullEvent>(e => seen.Add(e.Full)));

        var player = new EntityId(7);
        // the game's own crossing: observed, not fired
        var sent = h.SpecialAbility.Step(new FakeFocusStep(player, FakeFocusWorld.Prediction, 90, 100, 100),
            new FakeFocusStep(player, FakeFocusWorld.Server, 40, 60, 100));
        Assert.Single(sent);
        Assert.False(sent[0].Fired);
        h.Step();  // the event arrives on the tick thread at the next step
        Assert.Single(seen);
        Assert.Equal(player, seen[0].Entity);
        Assert.False(string.IsNullOrEmpty(seen[0].DisplayName));

        // fire for the local player: only the prediction world's run of a step that started below max
        h.Run(Abilities.SpecialAbility.FireLocal);
        Assert.Equal(1, h.SpecialAbility.PendingFires);
        Assert.Empty(h.SpecialAbility.Step(new FakeFocusStep(player, FakeFocusWorld.Server, 40, 60, 100)));
        Assert.Empty(h.SpecialAbility.Step(new FakeFocusStep(player, FakeFocusWorld.Prediction, 100, 100, 100)));
        var fired = h.SpecialAbility.Step(new FakeFocusStep(player, FakeFocusWorld.Prediction, 40, 60, 100));
        Assert.Single(fired);
        Assert.True(fired[0].Fired);
        Assert.Equal(60, fired[0].Value);  // the game's value is unchanged by a fire
        Assert.Equal(0, h.SpecialAbility.PendingFires);

        // CopyRecent with a cursor
        var buf = new SpecialAbilityFull[8];
        Assert.Equal(2, h.Run(() => Abilities.SpecialAbility.CopyRecent(buf, ref cursor)));
        Assert.Equal(2UL, cursor);
        Assert.Equal(0, h.Run(() => Abilities.SpecialAbility.CopyRecent(buf, ref cursor)));

        // a server-world fire for a named entity
        h.Run(() => Abilities.SpecialAbility.Fire(new EntityId(9), SpecialAbilityWorld.Server));
        Assert.Empty(h.SpecialAbility.Step(new FakeFocusStep(player, FakeFocusWorld.Server, 10, 20, 100)));
        Assert.Single(h.SpecialAbility.Step(new FakeFocusStep(new EntityId(9), FakeFocusWorld.Server, 10, 20, 100)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            h.Run(() => Abilities.SpecialAbility.Fire(player, (SpecialAbilityWorld)5)));

        h.Capabilities.Override(Abilities.SpecialAbility.Capability, false);
        Assert.False(h.Run(() => Abilities.SpecialAbility.Available));
        Assert.Throws<KilnUnavailableException>(() => h.Run(Abilities.SpecialAbility.FireLocal));
    }
}
