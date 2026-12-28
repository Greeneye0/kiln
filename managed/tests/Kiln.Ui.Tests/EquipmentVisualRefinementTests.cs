// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EquipmentOverlayTests;

[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentVisualRefinementTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly float _scale = UiWindowChrome.ContentScale;
    private readonly UiDraw _ui = new() { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1 } };
    private static readonly List<(float L, float T, float R, float B, float Radius, Color Ink)> Fills = [];
    private static readonly Dictionary<UiArt, ThemeNative.NineSlice> Slices = [];

    public EquipmentVisualRefinementTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        UiWindowChrome.ContentScale = 1;
        FakeUiTable.Table->Base.DrawRectIn = &Fill;
        Fills.Clear();
        Slices.Clear();
    }

    public void Dispose()
    {
        Fills.Clear();
        Slices.Clear();
        Backend.Current = _previous;
        UiWindowChrome.ContentScale = _scale;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Fill(uint layer, float l, float t, float r, float b, uint ink, float radius, float stroke) =>
        Fills.Add((l, t, r, b, radius, Color.FromRgba(ink)));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Art(uint kind, ThemeNative.Art* a)
    {
        a->State = (uint)UiArtState.Ready;
        a->Image = 1ul + kind;
        a->Width = a->Height = 256;
        a->Border[1] = a->Border[3] = .25f;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Nine(ulong image, ThemeNative.NineSlice* slice)
    {
        Slices[(UiArt)(image - 1)] = *slice;
        return 0;
    }

    [Fact]
    public void HoverFadesOutInBothAxesAndKeepsItsMaximumAtTheRule()
    {
        NavigationHeader.Bloom(_ui, UiLayer.Foreground, 200, 80, 120, 80, false);
        Assert.NotEmpty(Fills);
        Assert.All(Fills, f => Assert.True(f.B == 80 && f.T > 0 && f.Ink.A <= 6));
        Assert.True(Fills.Max(f => f.R - f.L) > 240);
        // Centre-line opacity before rasterization and rounded-corner AA.
        float Alpha(float x, float y) => 1 - Fills.Where(f => x > f.L && x < f.R && y > f.T)
            .Aggregate(1f, (v, f) => v * (1f - f.Ink.A / 255f));
        Assert.InRange(Alpha(200, 79), .40f, .55f);
        Assert.True(Alpha(200, 79) > Alpha(200, 55) && Alpha(200, 55) > Alpha(200, 25));
        Assert.True(Alpha(200, 79) > Alpha(260, 79) && Alpha(260, 79) > Alpha(315, 79));
        Assert.True(Alpha(200, 10) < .08f);
    }

    [Fact]
    public void AssignedBindingRetainsItsOwnPaddingAndTheCaptionAloneGrows()
    {
        var plan = Assert.IsType<EquipmentLauncher.Placement>(
            EquipmentOverlayArt.Layout(_ui, "EQUIPMENT", "Ctrl+F7", false));
        Assert.InRange(plan.Overlay.Font / NavigationHeader.CaptionSize, 1.05f, 1.10f);
        Assert.Equal(NavigationHeader.ShortcutSize, plan.Overlay.Small);
        EquipmentOverlayArt.Draw(_ui, plan, "EQUIPMENT", "Ctrl+F7", false, false);
        var cap = Assert.Single(Fills);
        Assert.Equal(Color.White, cap.Ink);
        Assert.InRange(cap.Radius / (cap.B - cap.T), .12f, .20f);
        Assert.True(cap.R - cap.L >= plan.Overlay.Hint.Width + 8);
        Assert.Contains("Ctrl+F7", FakeUiTable.Texts);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    public void ReadyMasksKeepTheWashInsideTheOrnamentAndDrawNoRings(float scale)
    {
        ThemeNative.Table theme = default;
        theme.Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        theme.GetArt = &Art;
        theme.DrawNineSlice = &Nine;
        FakeUiTable.Other[ThemeNative.Service] = (nint)(&theme);
        ThemeNative.ResetForTests();
        try
        {
            EquipmentArt.Panel(_ui, new UiRect(20, 30, 720 * scale, 420 * scale), scale);
            var frame = Slices[UiArt.Frame];
            var inside = Slices[UiArt.GradientBottom];
            Assert.True(inside.X0 >= frame.X0 + 25 * scale && inside.Y0 >= frame.Y0 + 25 * scale);
            Assert.True(inside.X1 <= frame.X1 - 25 * scale && inside.Y1 <= frame.Y1 - 25 * scale);
            Assert.DoesNotContain(UiArt.PanelPattern, Slices.Keys); // no rings behind the items
            Assert.Empty(Fills); // no extra solid shadow under either texture
            NavigationHeader.KeyBackground(_ui, UiLayer.Foreground, 80, 20, 96, 18);
            Assert.DoesNotContain(UiArt.RoundedBox, Slices.Keys);
            Assert.InRange(Assert.Single(Fills).Radius, 2f, 4f);
        }
        finally
        {
            FakeUiTable.Other.Remove(ThemeNative.Service);
            ThemeNative.ResetForTests();
        }
    }
}
