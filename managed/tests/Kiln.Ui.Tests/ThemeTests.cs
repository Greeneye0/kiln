// SPDX-License-Identifier: MIT
// kiln.ui.theme's managed surface (UiGameLook.cs, ThemeNative.cs) without the game: the table and struct layouts against
// the C header's sizes, Kiln's defaults (and that they are the native ones: theme_tokens.h is read from the tree), the
// override builder's masks, and what each call hands the native table.
#pragma warning disable KILNX033
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.Ui.Tests;

[Collection(UiSerial.Name)]
public sealed unsafe class ThemeTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private static ThemeNative.Table* _table;
    private static readonly List<string> Calls = [];
    private static ThemeNative.Override _lastOverride;
    private static ThemeNative.NineSlice _lastNine;
    private static ulong _lastImage;
    private static (uint Style, float X, float Y, string Text, float Size, uint Flags, uint Layer) _lastText;
    private static bool _pushOk = true;
    private static bool _quiet;  // the fake records nothing (the allocation test measures Kiln.Ui's side only)
    private static UiArtState _heldState;

    public ThemeTests() => Install(present: true);

    private static void Install(bool present)
    {
        if (_table != null) NativeMemory.Free(_table);
        _table = (ThemeNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _table->GetTokens = &Tokens;
        _table->PushTokens = &PushTokens;
        _table->PushLook = &PushLook;
        _table->Pop = &Pop;
        _table->SetPlayer = &SetPlayer;
        _table->GetScale = &Scale;
        _table->Text = &Text;
        _table->TextSize = &TextSize;
        _table->GetArt = &Art;
        _table->GetArtPath = &ArtPath;
        _table->DrawNineSlice = &Nine;
        _table->Preload = &Preload;
        _table->PlaySound = &Sound;
        _table->GetStatus = &Status;
        _table->GetPadGlyph = &PadGlyph;
        Calls.Clear();
        _pushOk = true;
        Backend.Current = new ThemeBackend(present);
        ThemeNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        ThemeNative.ResetForTests();
        NativeMemory.Free(_table);
        _table = null;
        Calls.Clear();
    }

    private sealed class ThemeBackend(bool present) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => present && name == ThemeNative.Service ? (nint)_table : 0;
        public ulong OwnerCreate(string id) => 99;
    }

    private static string Str(NativeStr s) => Encoding.UTF8.GetString(s.Ptr, (int)s.Len);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Tokens(ThemeNative.Tokens* t)
    {
        if (!_quiet) Calls.Add("tokens");
        var d = UiGameLook.Defaults();
        d.Colors[(int)UiToken.Panel] = 0x102030ff;
        d.TextScale = 1.2f;
        d.Flags = 1 | 4;
        *t = d;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PushTokens(ThemeNative.Override* o)
    {
        Calls.Add("push_tokens");
        _lastOverride = *o;
        return _pushOk ? 0 : 4;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PushLook(uint flags)
    {
        Calls.Add($"push_look {flags}");
        return _pushOk ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Pop() => Calls.Add("pop");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlayer(ThemeNative.Player* p)
    {
        Calls.Add(string.Create(CultureInfo.InvariantCulture, $"set_player {p->TextScale} {p->Sounds} {p->ReducedMotion}"));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Scale(ThemeNative.Scale* s)
    {
        *s = new ThemeNative.Scale { Size = s->Size, Source = 1, Value = 2.5f, PixelsPerUnit = 2, GameScale = 1, PlayerScale = 1.25f,
            TextScale = 1, CanvasWidth = 1920, CanvasHeight = 1080, UiFrame = 7 };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Text(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        _lastText = (style, x, y, Str(text), size, flags, layer);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        *w = text.Len * 10;
        *h = 24;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Art(uint id, ThemeNative.Art* a)
    {
        if (id >= 50) return 2;
        a->State = id == 7 ? 2u : 1u;
        a->Image = id == 7 ? 4242ul : 0;
        a->Width = 272;
        a->Height = 96;
        a->Border[0] = 0.25f; a->Border[1] = 0.5f; a->Border[2] = 0.25f; a->Border[3] = 0.5f;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ArtPath(NativeStr path, ThemeNative.Art* a)
    {
        if (!_quiet) Calls.Add("art_path " + Str(path));
        if (new ReadOnlySpan<byte>(path.Ptr, (int)path.Len).SequenceEqual("menu.held"u8))
        {
            a->State = (uint)_heldState;
            a->Image = 4242;  // an older provider can return a handle before Ready
            a->Width = 272;
            a->Height = 96;
            a->Border[0] = 0.25f;
            return 0;
        }
        a->State = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Nine(ulong image, ThemeNative.NineSlice* d)
    {
        _lastImage = image;
        _lastNine = *d;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Preload() => Calls.Add("preload");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Sound(uint s)
    {
        Calls.Add($"sound {s}");
        return s == (uint)UiSound.Error ? 3 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(ThemeNative.Status* s) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PadGlyph(uint family, uint button, ThemeNative.Art* a)
    {
        if (!_quiet) Calls.Add($"pad {family} {button}");
        if (family > 3 || button >= 25) return 2;
        a->State = 2;
        a->Image = 7000 + family * 100 + button;
        a->Width = a->Height = 64;
        return 0;
    }

    [Fact]
    public void Layouts_match_the_c_header()
    {
        // kiln_ui_theme.h's static_asserts
        Assert.Equal(16, sizeof(ThemeNative.TypeToken));
        Assert.Equal(744, sizeof(ThemeNative.Tokens));
        Assert.Equal(664, sizeof(ThemeNative.Override));
        Assert.Equal(32, sizeof(ThemeNative.Player));
        Assert.Equal(64, sizeof(ThemeNative.Scale));
        Assert.Equal(56, sizeof(ThemeNative.Art));
        Assert.Equal(84, sizeof(ThemeNative.NineSlice));
        Assert.Equal(128, sizeof(ThemeNative.Status));
        Assert.Equal(8 + 15 * 8, sizeof(ThemeNative.Table));
        Assert.Equal((nint)712, Marshal.OffsetOf<ThemeNative.Tokens>(nameof(ThemeNative.Tokens.TextScale)));
        Assert.Equal((nint)56, Marshal.OffsetOf<ThemeNative.Scale>(nameof(ThemeNative.Scale.UiFrame)));
        Assert.Equal((nint)8, Marshal.OffsetOf<ThemeNative.Art>(nameof(ThemeNative.Art.Image)));
    }

    [Fact]
    public void Enum_values_are_the_native_ids()
    {
        Assert.Equal(46, Enum.GetValues<UiToken>().Length);
        Assert.Equal(45, (int)UiToken.ScrollThumb);
        Assert.Equal(31, Enum.GetValues<UiMetric>().Length);
        Assert.Equal(30, (int)UiMetric.Hairline);
        Assert.Equal(13, Enum.GetValues<UiMotion>().Length);
        Assert.Equal(50, Enum.GetValues<UiArt>().Length);
        Assert.Equal(49, (int)UiArt.Attention);
        Assert.Equal(18, Enum.GetValues<UiSound>().Length);
        Assert.Equal(4, Enum.GetValues<UiPadFamily>().Length);
        Assert.Equal(1, (int)UiPadFamily.Xbox);    // kiln.ui.widgets' KILN_UI_PAD_GLYPHS_XBOX
        Assert.Equal(3, (int)UiPadFamily.Switch);
        Assert.Equal(25, Enum.GetValues<UiPadButton>().Length);
        Assert.Equal(24, (int)UiPadButton.RightStickHorizontal);
        Assert.Equal(32u, (uint)GameTextStyle.UiScreenTitle);
        Assert.Equal(44u, (uint)GameTextStyle.UiPlaceholder);
        Assert.Equal(3u, (uint)UiFont.GameItalic);
        Assert.Equal(4u, (uint)UiFont.GameBoldItalic);
    }

    // The managed defaults (a client without kiln.ui.theme) are the native ones: theme_tokens.h, read from the tree.
    [Fact]
    public void Managed_defaults_equal_theme_tokens_h()
    {
        var header = FindHeader();
        if (header == null) return;  // a test run outside the repository
        var src = File.ReadAllText(header);
        var colors = Regex.Matches(Block(src, "kDefaultColors"), @"0x([0-9a-f]{8})u").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16)).ToArray();
        var d = UiGameLook.Defaults();
        Assert.Equal(46, colors.Length);
        for (var i = 0; i < colors.Length; i++) Assert.Equal(colors[i], d.Colors[i]);
        var metrics = Numbers(Block(src, "kDefaultMetrics"));
        Assert.Equal(31, metrics.Length);
        for (var i = 0; i < metrics.Length; i++) Assert.Equal(metrics[i], d.Metrics[i]);
        var motion = Numbers(Block(src, "kDefaultMotion"));
        Assert.Equal(13, motion.Length);
        for (var i = 0; i < motion.Length; i++) Assert.Equal(motion[i], d.Motion[i]);
        var type = Regex.Matches(Block(src, "kDefaultType"), @"tt\(([^)]*)\)").Select(m => m.Groups[1].Value.Split(',')).ToArray();
        Assert.Equal(13, type.Length);
        var faces = new Dictionary<string, byte> { ["KILN_UI_FACE_REGULAR"] = 0, ["KILN_UI_FACE_BOLD"] = 1, ["KILN_UI_FACE_ITALIC"] = 2 };
        var tt = (ThemeNative.TypeToken*)d.Type;
        for (var i = 0; i < type.Length; i++)
        {
            Assert.Equal(float.Parse(type[i][0], CultureInfo.InvariantCulture), tt[i].Size);
            Assert.Equal(float.Parse(type[i][1].Trim().TrimEnd('f'), CultureInfo.InvariantCulture), tt[i].Tracking, 4);
            Assert.Equal(faces[type[i][3].Trim()], tt[i].Face);
            Assert.Equal(byte.Parse(type[i][4], CultureInfo.InvariantCulture), tt[i].Uppercase);
            var color = type[i][5].Trim()["KILN_UI_TOKEN_".Length..];
            Assert.Equal(color.Replace("_", "", StringComparison.Ordinal),
                ((UiToken)tt[i].Color).ToString().ToUpperInvariant());
        }
    }

    [Fact]
    public void Tokens_read_the_native_tokens()
    {
        var t = UiGameLook.Tokens;
        Assert.Contains("tokens", Calls);
        Assert.Equal(new Color(0x10, 0x20, 0x30), t[UiToken.Panel]);
        Assert.Equal(Color.FromRgba(0xfffbecff), t[UiToken.Ink]);
        Assert.Equal(1.2f, t.TextScale);
        Assert.True(t.ReducedMotion);
        Assert.True(t.Overridden);
        Assert.False(t.SoundsOff);
        Assert.Equal(new UiTypeToken(46, 0.035f, 1.10f, UiFace.Bold, true, UiToken.Ink), t.TypeOf(GameTextStyle.UiScreenTitle));
        Assert.Equal(default, t.TypeOf(GameTextStyle.Title));  // a game style is not a Kiln type style
        Assert.Equal(254f, t.Metric(UiMetric.SidebarWidth));
        Assert.Equal(220f, t.Motion(UiMotion.OpenMs));
        Assert.Equal(0.5f, t.Ease(UiEase.Linear, 50, 100), 3);
        Assert.Equal(0.8024f, t.Ease(UiEase.Press, 50, 100), 2);  // CSS ease at the half
        Assert.Equal(1f, t.Ease(UiEase.Standard, 10, 0));          // no duration: done
    }

    [Fact]
    public void Without_the_service_the_defaults_and_nulls()
    {
        Install(present: false);
        Assert.False(UiGameLook.Available);
        var t = UiGameLook.Tokens;
        Assert.Equal(Color.FromRgba(0x313146ff), t[UiToken.Panel]);
        Assert.Equal(1f, t.TextScale);
        Assert.Null(UiGameLook.Art(UiArt.Button));
        Assert.Null(UiGameLook.ArtAt("menu.button.standalone.background"));
        Assert.False(UiGameLook.PlaySound(UiSound.Click));
        Assert.Equal(new UiScaleInfo(1, 1, 1, 1, 1, 1920, 1080, false), UiGameLook.Scale);
        var ui = new UiDraw();
        Assert.False(ui.TokenLook().Pushed);
        Assert.False(ui.TokenOverride(new UiTokenOverride()).Pushed);
        Assert.Equal((0f, 0f), ui.MeasureStyledText("x", GameTextStyle.UiBody));
    }

    // since 1.0: each Set of the override builder reads back from the builder, the last value set, and only what was set
    [Fact]
    public void Override_builder_reads_back_what_each_set_gave()
    {
        var o = new UiTokenOverride();
        Assert.False(o.TryGetColor(UiToken.Gold, out var none));
        Assert.Equal(default, none);
        Assert.False(o.TryGetType(GameTextStyle.UiBody, out var noType));
        Assert.Equal(default, noType);
        Assert.False(o.TryGetMetric(UiMetric.PanelPadding, out var noMetric));
        Assert.Equal(0f, noMetric);
        Assert.False(o.TryGetMotion(UiMotion.OpenMs, out var noMotion));
        Assert.Equal(0f, noMotion);

        var body = new UiTypeToken(28, 0.01f, 1.3f, UiFace.Italic, false, UiToken.Sub);
        o.SetColor(UiToken.Gold, new Color(0xed, 0x85, 0x4a, 0x80))
            .SetColor(UiToken.Gold, new Color(0xed, 0x85, 0x4a))  // the last one set
            .SetType(GameTextStyle.UiBody, body)
            .SetType(GameTextStyle.UiCaption, new UiTypeToken(12, 0, 1.1f, UiFace.Bold, true, UiToken.Ink))
            .SetType(GameTextStyle.Title, new UiTypeToken(1, 0, 1, UiFace.Bold, true, UiToken.Ink))  // not a Kiln style: ignored
            .SetMetric(UiMetric.PanelPadding, 12)
            .SetMotion(UiMotion.OpenMs, 0);
        Assert.True(o.TryGetColor(UiToken.Gold, out var gold));
        Assert.Equal(new Color(0xed, 0x85, 0x4a), gold);
        Assert.False(o.TryGetColor(UiToken.Ink, out _));  // a token this override leaves alone
        Assert.True(o.TryGetType(GameTextStyle.UiBody, out var t));
        Assert.Equal(body, t);
        Assert.True(o.TryGetType(GameTextStyle.UiCaption, out var caption));
        Assert.Equal(new UiTypeToken(12, 0, 1.1f, UiFace.Bold, true, UiToken.Ink), caption);
        Assert.False(o.TryGetType(GameTextStyle.Title, out _));  // SetType ignored it
        Assert.False(o.TryGetType(GameTextStyle.UiControl, out _));
        Assert.True(o.TryGetMetric(UiMetric.PanelPadding, out var pad));
        Assert.Equal(12f, pad);
        Assert.True(o.TryGetMotion(UiMotion.OpenMs, out var open));
        Assert.Equal(0f, open);  // a value of 0 that was set reads true
        // outside Kiln's lists: false, never an index past the arrays
        Assert.False(o.TryGetColor((UiToken)999, out _));
        Assert.False(o.TryGetColor((UiToken)(-1), out _));
        Assert.False(o.TryGetMetric((UiMetric)999, out _));
        Assert.False(o.TryGetMotion((UiMotion)999, out _));
        Assert.False(o.TryGetType((GameTextStyle)999, out _));
    }

    [Fact]
    public void Override_builder_sets_masks_and_values()
    {
        var o = new UiTokenOverride()
            .SetColor(UiToken.Gold, new Color(0xed, 0x85, 0x4a))
            .SetType(GameTextStyle.UiBody, new UiTypeToken(28, 0.01f, 1.3f, UiFace.Italic, false, UiToken.Sub))
            .SetType(GameTextStyle.Title, new UiTypeToken(1, 0, 1, UiFace.Bold, true, UiToken.Ink))  // not a Kiln style: ignored
            .SetMetric(UiMetric.PanelPadding, 12)
            .SetMotion(UiMotion.OpenMs, 0);
        var ui = new UiDraw();
        using (var scope = ui.TokenOverride(o))
        {
            Assert.True(scope.Pushed);
            Assert.Equal(1ul << (int)UiToken.Gold, _lastOverride.ColorMask);
            Assert.Equal(0xed854affu, _lastOverride.Colors[(int)UiToken.Gold]);
            Assert.Equal(1u << 4, _lastOverride.TypeMask);  // UiBody is the fifth type style
            fixed (byte* p = _lastOverride.Type)
            {
                var tt = ((ThemeNative.TypeToken*)p)[4];
                Assert.Equal(28f, tt.Size);
                Assert.Equal((byte)UiFace.Italic, tt.Face);
                Assert.Equal((byte)UiToken.Sub, tt.Color);
            }
            Assert.Equal(1u << (int)UiMetric.PanelPadding, _lastOverride.MetricMask);
            Assert.Equal(12f, _lastOverride.Metrics[(int)UiMetric.PanelPadding]);
            Assert.Equal(1u << (int)UiMotion.OpenMs, _lastOverride.MotionMask);
            Assert.Equal(664u, _lastOverride.Size);
        }
        Assert.Equal(["push_tokens", "pop"], Calls);
        // a push that was refused is not popped
        Calls.Clear();
        _pushOk = false;
        using (var scope = ui.TokenLook()) Assert.False(scope.Pushed);
        Assert.Equal(["push_look 0"], Calls);
    }

    [Fact]
    public void Art_nine_slice_text_and_sounds_reach_the_table()
    {
        var button = UiGameLook.Art(UiArt.Button);
        Assert.NotNull(button);
        Assert.Equal(UiArtState.Ready, button.State);
        Assert.Equal((272, 96), (button.Width, button.Height));
        Assert.Equal((0.25f, 0.5f, 0.25f, 0.5f), button.Border);
        var loading = UiGameLook.Art(UiArt.FrameFull)!;
        Assert.Equal(UiArtState.Loading, loading.State);
        Assert.Equal(UiArtState.Missing, UiGameLook.ArtAt("inputAssets.gamepadButtons.xbox.faceBottom")!.State);
        Assert.Contains("art_path inputAssets.gamepadButtons.xbox.faceBottom", Calls);

        var ui = new UiDraw();
        Assert.False(ui.NineSlice(loading, 0, 0, 10, 10));  // not ready: the caller draws its fallback
        Assert.True(ui.NineSlice(button, 1, 2, 201, 51, new Color(0xff, 0xcb, 0x8b), UiLayer.Foreground,
            new UiNineSliceOptions { Edge = (25, 24.5f, 25, 24.5f), NoCenter = true, FlipX = true, Source = (0, 0, 0.5f, 1) }));
        Assert.Equal(4242ul, _lastImage);
        Assert.Equal(84u, _lastNine.Size);
        Assert.Equal(2u, _lastNine.Layer);
        Assert.Equal((1f, 2f, 201f, 51f), (_lastNine.X0, _lastNine.Y0, _lastNine.X1, _lastNine.Y1));
        Assert.Equal(0xffcb8bffu, _lastNine.Tint);
        Assert.Equal(1u | 2u, _lastNine.Flags);
        Assert.Equal(25f, _lastNine.Edge[0]);
        Assert.Equal(0.5f, _lastNine.U1);
        Assert.True(ui.NineSlice(button, 0, 0, 5, 5, options: new UiNineSliceOptions { Stretch = true }));
        Assert.Equal(8u, _lastNine.Flags);
        Assert.Equal(0u, _lastNine.Tint);  // no tint: white

        ui.StyledText(10, 20, "Installed mods", GameTextStyle.UiScreenTitle, align: TextAlign.Right, layer: UiLayer.Background);
        Assert.Equal((32u, 10f, 20f, "Installed mods", 0f, 16u, 1u), _lastText);
        Assert.Equal((90f, 24f), ui.MeasureStyledText("Embervale", GameTextStyle.UiBody));

        Assert.True(UiGameLook.PlaySound(UiSound.Tab));
        Assert.False(UiGameLook.PlaySound(UiSound.Error));  // the table answered UNAVAILABLE
        UiGameLook.Preload();
        Assert.True(UiGameLook.SetPlayer(1.4f, false, true));
        Assert.Contains("sound 9", Calls);
        Assert.Contains("preload", Calls);
        Assert.Contains("set_player 1.4 0 1", Calls);
        var s = UiGameLook.Scale;
        Assert.Equal(new UiScaleInfo(2.5f, 2, 1, 1.25f, 1, 1920, 1080, true), s);
        var lb = UiGameLook.PadGlyph(UiPadFamily.PlayStation, UiPadButton.ShoulderLeft)!;
        Assert.Equal(UiArtState.Ready, lb.State);
        Assert.Equal((64, 64), (lb.Width, lb.Height));
        Assert.Contains("pad 2 4", Calls);
        Assert.Null(UiGameLook.PadGlyph((UiPadFamily)4, UiPadButton.FaceBottom));
    }

    // Pages read tokens, the scale and art every frame: in a steady state that allocates nothing.
    [Fact]
    public void Per_frame_reads_allocate_nothing()
    {
        void ReadAll()
        {
            var t = UiGameLook.Tokens;
            _ = t[UiToken.Gold];
            _ = t.Metric(UiMetric.LibraryRow);
            _ = t.TypeOf(GameTextStyle.UiBody);
            _ = UiGameLook.Scale;
            _ = UiGameLook.Art(UiArt.Button);
            _ = UiGameLook.Art(UiArt.FrameFull);
            _ = UiGameLook.PadGlyph(UiPadFamily.Xbox, UiPadButton.ShoulderLeft);
            _ = UiGameLook.ArtAt("inputAssets.mouseHints.left");
        }
        _quiet = true;
        try
        {
            for (var i = 0; i < 10; i++) ReadAll();  // warm: the first reads make the cached objects
            var first = UiGameLook.Tokens;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) ReadAll();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            Assert.Same(first, UiGameLook.Tokens);                         // the same set: the same object
            Assert.Same(UiGameLook.Art(UiArt.Button), UiGameLook.Art(UiArt.Button));
        }
        finally
        {
            _quiet = false;
        }
    }

    [Fact]
    public void ArtAt_bounds_pinned_encoding_before_calling_the_provider()
    {
        var longest = new string('a', 255) + "#grey";
        Assert.Equal(longest, UiGameLook.ArtAt(longest)!.Path);
        var calls = Calls.Count;
        var tooLong = new string('a', 65536);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var refused = UiGameLook.ArtAt(tooLong);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(refused);
        Assert.Equal(calls, Calls.Count);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ArtAt_keeps_ready_copies_and_images_drawable_after_path_eviction()
    {
        _quiet = true;
        UiGameLook.ResetPathsForTests();
        try
        {
            _heldState = UiArtState.Loading;
            var loading = UiGameLook.ArtAt("menu.held")!;
            _heldState = UiArtState.Failed;
            var failed = UiGameLook.ArtAt("menu.held")!;
            _heldState = UiArtState.Ready;
            var art = UiGameLook.ArtAt("menu.held")!;
            var image = art.Image!;
            Assert.Null(loading.Image);
            Assert.Null(failed.Image);
            Assert.Equal(UiArtState.Failed, failed.State);
            Parallel.For(0, UiGameLook.MaxPaths + 32, i =>
                UiGameLook.ArtAt("menu.churn" + i.ToString(CultureInfo.InvariantCulture)));
            var again = UiGameLook.ArtAt("menu.held")!;
            Assert.NotSame(art, again);
            Assert.Equal(UiGameLook.MaxPaths, UiGameLook.PathCacheCount);
            Assert.Equal(("menu.held", 272, 96, 0.25f), (art.Path, art.Width, art.Height, art.Border.Left));
            image.Dispose();
            Assert.True(new UiDraw().NineSlice(art, 0, 0, 10, 10));
            Assert.Equal(4242ul, _lastImage);
            Assert.Equal(_lastImage, image.Handle);
            Assert.Equal(_lastImage, again.Image!.Handle);
        }
        finally
        {
            _quiet = false;
            _heldState = UiArtState.Missing;
            UiGameLook.ResetPathsForTests();
        }
    }

    // A mod asking for ever new paths: ArtAt's cache keeps the paths asked most recently, as kiln.ui.theme does (it forgets
    // the path asked longest ago and never refuses one; game_art.cpp kMaxPaths). It stays bounded; a path past the old first
    // 4096 is kept too, so asking it every frame allocates nothing; a path asked often stays the same object; a forgotten
    // one is answered again.
    [Fact]
    public void ArtAt_keeps_the_paths_asked_most_recently()
    {
        _quiet = true;
        try
        {
            var often = UiGameLook.ArtAt("menu.often")!;
            var old = UiGameLook.ArtAt("menu.old")!;
            for (var i = 0; i < UiGameLook.MaxPaths + 50; i++)
            {
                Assert.Equal(UiArtState.Missing, UiGameLook.ArtAt("menu.generated" + i.ToString(CultureInfo.InvariantCulture))!.State);
                if (i % 1000 == 0) Assert.Same(often, UiGameLook.ArtAt("menu.often"));
            }
            Assert.True(UiGameLook.PathCacheCount <= UiGameLook.MaxPaths, $"{UiGameLook.PathCacheCount} paths kept");
            Assert.Same(often, UiGameLook.ArtAt("menu.often"));
            var last = "menu.generated" + (UiGameLook.MaxPaths + 49).ToString(CultureInfo.InvariantCulture);
            Assert.Same(UiGameLook.ArtAt(last), UiGameLook.ArtAt(last));
            var past = UiGameLook.ArtAt("menu.past")!;
            Assert.Same(past, UiGameLook.ArtAt("menu.past"));
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) _ = UiGameLook.ArtAt("menu.past");
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            var again = UiGameLook.ArtAt("menu.old")!;
            Assert.NotSame(old, again);  // forgotten: made again from what the table answers
            Assert.Equal(("menu.old", UiArtState.Missing), (again.Path, again.State));
            Assert.True(UiGameLook.PathCacheCount <= UiGameLook.MaxPaths, $"{UiGameLook.PathCacheCount} paths kept");
        }
        finally
        {
            _quiet = false;
            UiGameLook.ResetPathsForTests();  // the other tests' paths are cached again
        }
    }

    // The token sets are compared by their bytes: a set made, then moved by a compacting collection, is still found.
    [Fact]
    public void A_token_set_survives_a_compacting_collection()
    {
        _quiet = true;
        try
        {
            var a = UiGameLook.Tokens;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            _ = new byte[64 * 1024];
            Assert.Same(a, UiGameLook.Tokens);
            Assert.Equal(0x102030ffu, a[UiToken.Panel].Rgba);
        }
        finally
        {
            _quiet = false;
        }
    }

    [Fact]
    public void A_changed_token_set_is_a_new_object_and_the_old_one_comes_back()
    {
        _quiet = true;
        try
        {
            var a = UiGameLook.Tokens;
            Install(present: false);  // the defaults: another set
            var b = UiGameLook.Tokens;
            Assert.NotSame(a, b);
            Assert.NotEqual(a[UiToken.Panel], b[UiToken.Panel]);
            Install(present: true);
            _quiet = true;
            Assert.Same(a, UiGameLook.Tokens);  // still among the thread's recent sets
        }
        finally
        {
            _quiet = false;
        }
    }

    private static string? FindHeader()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "native", "services", "ui", "theme_tokens.h");
            if (File.Exists(p)) return p;
        }
        var env = Environment.GetEnvironmentVariable("KILN_REPO");
        return env != null && File.Exists(Path.Combine(env, "native/services/ui/theme_tokens.h")) ? Path.Combine(env, "native/services/ui/theme_tokens.h") : null;
    }

    private static string Block(string src, string name)
    {
        var at = src.IndexOf(name, StringComparison.Ordinal);
        Assert.True(at >= 0, name);
        var open = src.IndexOf('{', at);
        var close = src.IndexOf("};", open, StringComparison.Ordinal);
        return Regex.Replace(src[(open + 1)..close], @"//[^\n]*", "");
    }

    private static float[] Numbers(string block) =>
        Regex.Matches(block, @"(?<![\w.])\d+(\.\d+)?f?").Select(m => float.Parse(m.Value.TrimEnd('f'), CultureInfo.InvariantCulture)).ToArray();
}
