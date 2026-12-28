// SPDX-License-Identifier: MIT
// A window's content scale (UiWindowOptions.ContentScale, UiWindow.ContentScale; since 0.2.0-dev.33.2, the Kiln Shaper's ask for
// a card that shrinks as a whole): inside the window's callback UiDraw.Scale, UiKit.Scale, UiWindowChrome.WidgetScale and the
// sizes of styled text are the player's UI scale times it, all four the same product; outside the callback (after it, in the next
// window, after a callback that throws) nothing changes, and 1 changes nothing anywhere. No game: fake kiln.ui.chrome and
// kiln.ui.theme tables.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // StyledText and the look's options are experimental

namespace Kiln.UiContentScaleTests;

[Collection(UiSerial.Name)]
public sealed unsafe class UiContentScaleTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ChromeNative.Table* _chrome;
    private readonly ThemeNative.Table* _theme;
    private readonly UiDraw _ui;

    private static readonly List<float> TextSizes = [];
    private static readonly List<float> MeasuredSizes = [];

    public UiContentScaleTests()
    {
        FakeUiTable.Install();
        _chrome = (ChromeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ChromeNative.Extended));
        _chrome->Header = new ServiceHeader { Size = (uint)sizeof(ChromeNative.Table), Version = 1 };
        _chrome->Begin = &Begin;
        _chrome->End = &End;
        _chrome->ScaleHere = &ScaleHere;
        _chrome->PushClassic = &PushClassic;
        _theme = (ThemeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _theme->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _theme->GetTokens = &NoTokens;
        _theme->GetScale = &NoScale;
        _theme->Text = &Text;
        _theme->TextSize = &TextSize;
        FakeUiTable.Other[ChromeNative.Service] = (nint)_chrome;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiWindowChrome.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        UiWindowChrome.LookOverride = UiLook.Game;
        TextSizes.Clear();
        MeasuredSizes.Clear();
        _ui = UiEngine.DrawContext;
        _ui.Frame = new UiNative.Frame { DpiScale = 1, Number = 61 };
    }

    public void Dispose()
    {
        FakeUiTable.Other.Remove(ChromeNative.Service);
        FakeUiTable.Other.Remove(ThemeNative.Service);
        Backend.Current = _previous;
        UiWindowChrome.ResetForTests();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_chrome);
        NativeMemory.Free(_theme);
    }

    // the look's scale in a framed window: 1.5 (the game's UI scale 1.5 on this screen)
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static float ScaleHere() => 1.5f;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Begin(NativeStr name, ChromeNative.Window* w) => ChromeNative.Visible;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void End() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushClassic(uint style) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoTokens(ThemeNative.Tokens* t) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoScale(ThemeNative.Scale* s) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Text(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        TextSizes.Add(size);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        MeasuredSizes.Add(size);
        *w = 10;
        *h = 10;
    }

    private static ModContext Mod() => Mod("shaper");

    private static ModContext Mod(string id)
    {
        var m = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        m.BuiltForApi = new Version(0, 2, 56);
        return m;
    }

    private (float Scale, float Widget, float Kit, float Text0, float Text20, float Measure0, float Measure20) Frame(UiWindowOptions options,
        Action<UiWindow>? before = null)
    {
        (float, float, float, float, float, float, float) seen = default;
        var w = UiEngine.AddWindow(new UiWindow("Card", d =>
        {
            TextSizes.Clear();
            MeasuredSizes.Clear();
            d.StyledText(0, 0, "x", GameTextStyle.UiBody);          // the style's own size
            d.StyledText(0, 0, "x", GameTextStyle.UiBody, 20);      // an explicit one
            d.MeasureStyledText("x", GameTextStyle.UiBody);
            d.MeasureStyledText("x", GameTextStyle.UiBody, 20);
            seen = (d.Scale, UiWindowChrome.WidgetScale, new UiKit().Begin(d).Scale, TextSizes[0], TextSizes[1], MeasuredSizes[0], MeasuredSizes[1]);
        }, options, Mod()));
        try
        {
            before?.Invoke(w);
            UiEngine.DrawWindow(_ui, w);
        }
        finally
        {
            w.Dispose();
        }
        return seen;
    }

    // the style's own size as kiln.ui.theme draws it: its size in the tokens times the player's text scale
    private static float Body => UiGameLook.Tokens.TypeOf(GameTextStyle.UiBody).Size * (UiGameLook.Tokens.TextScale > 0 ? UiGameLook.Tokens.TextScale : 1f);

    [Fact]
    public void A_code_left_in_one_window_cannot_change_the_same_picker_id_in_another()
    {
        var mod = Mod();
        var a = Color.White;
        var b = new Color(1, 2, 3);
        var calls = 0;
        using var first = UiEngine.AddWindow(new UiWindow("First", d => { d.ColorPicker("tint", ref a); calls++; }, new(), mod));
        using var second = UiEngine.AddWindow(new UiWindow("Second", d => { d.ColorPicker("tint", ref b); calls++; }, new(), mod));
        FakeUiTable.FieldLabel = "##code";
        FakeUiTable.Item.Active = 1;
        FakeUiTable.Type = _ => "#0f0";
        UiEngine.DrawWindow(_ui, first);
        FakeUiTable.Item.Active = 0;
        FakeUiTable.Type = _ => null;
        UiEngine.DrawWindow(_ui, second);
        Assert.Equal(2, calls);
        Assert.Equal(new Color(1, 2, 3), b);
        UiEngine.DrawWindow(_ui, first);
        Assert.Equal(new Color(0, 255, 0), a);
    }

    [Fact]
    public void The_option_starts_at_1_and_changes_nothing()
    {
        Assert.Equal(1f, new UiWindowOptions().ContentScale);
        var (scale, widget, kit, t0, t20, m0, m20) = Frame(new UiWindowOptions());
        Assert.Equal((1.5f, 1.5f, 1.5f), (scale, widget, kit));  // the look's scale in the framed window, as before
        Assert.Equal((0f, 20f, 0f, 20f), (t0, t20, m0, m20));     // sizes as given, the style's own left to kiln.ui.theme
    }

    [Fact]
    public void Inside_the_window_the_four_scales_are_the_players_times_the_content_scale()
    {
        var (scale, widget, kit, t0, t20, m0, m20) = Frame(new UiWindowOptions { ContentScale = 0.5f });
        Assert.Equal((0.75f, 0.75f, 0.75f), (scale, widget, kit));
        Assert.Equal(20f * 0.5f, t20);
        Assert.Equal(20f * 0.5f, m20);
        Assert.True(Body > 0);
        Assert.Equal(Body * 0.5f, t0);  // the style's own size, at the player's text scale, times it
        Assert.Equal(Body * 0.5f, m0);
        // larger too: mechanism, not policy
        (scale, widget, kit, t0, t20, _, _) = Frame(new UiWindowOptions { ContentScale = 2 });
        Assert.Equal((3f, 3f, 3f), (scale, widget, kit));
        Assert.Equal(40f, t20);
    }

    [Fact]
    public void Outside_the_window_s_callback_nothing_changes()
    {
        Frame(new UiWindowOptions { ContentScale = 0.5f });
        Assert.Equal(1f, UiWindowChrome.ContentScale);
        Assert.Equal(1.5f, _ui.Scale);  // what the fake chrome answers for the look in effect: no content scale around
        // the next window, with no content scale, sees the plain scale
        var (scale, widget, kit, _, t20, _, _) = Frame(new UiWindowOptions());
        Assert.Equal((1.5f, 1.5f, 1.5f, 20f), (scale, widget, kit, t20));
        // a callback that throws puts it back too
        var w = UiEngine.AddWindow(new UiWindow("Card", _ => throw new InvalidOperationException("a mod's mistake"),
            new UiWindowOptions { ContentScale = 0.25f }, Mod("faulty")));
        try
        {
            UiEngine.DrawWindow(_ui, w);
        }
        finally
        {
            w.Dispose();
        }
        Assert.Equal(1f, UiWindowChrome.ContentScale);
    }

    [Fact]
    public void The_window_s_own_property_changes_it_from_the_next_frame()
    {
        UiWindow? made = null;
        var (scale, _, _, _, _, _, _) = Frame(new UiWindowOptions { ContentScale = 0.5f }, w =>
        {
            made = w;
            Assert.Equal(0.5f, w.ContentScale);  // from the option
            w.ContentScale = 0.8f;
        });
        Assert.Equal(1.2f, scale, 3);
        Assert.Equal(0.8f, made!.ContentScale);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_value_that_breaks_drawing_is_refused(float value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiWindowOptions { ContentScale = value });
        var w = UiEngine.AddWindow(new UiWindow("Card", _ => { }, new UiWindowOptions(), Mod()));
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => w.ContentScale = value);
            Assert.Equal(1f, w.ContentScale);  // unchanged
        }
        finally
        {
            w.Dispose();
        }
    }
}
