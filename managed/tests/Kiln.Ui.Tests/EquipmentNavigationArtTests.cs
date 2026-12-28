// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.EquipmentOverlayTests;

// Record the managed draw calls, including the path without game textures.
[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentNavigationArtTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly float _bottom = NavigationHeader.Bottom;
    private readonly float _scale = UiWindowChrome.ContentScale;
    private static readonly List<(string Label, float X, float Y, Color Ink, UiLayer Layer)> Runs = [];
    private static readonly List<(float Bottom, Color Ink, float Radius, float Stroke, UiLayer Layer)> Fills = [];
    private static (float X, float Y) _pointer;

    public EquipmentNavigationArtTests()
    {
        FakeUiTable.Install();
        Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
        UiNative.ResetForTests();
        UiWindowChrome.ContentScale = 1;
        FakeUiTable.Table->PushFont = &Bold;
        FakeUiTable.Table->Base.DrawTextIn = &Label;
        FakeUiTable.Table->Base.DrawRectIn = &Fill;
        Runs.Clear();
        Fills.Clear();
    }

    public void Dispose()
    {
        Runs.Clear();
        Fills.Clear();
        UiNative.ResetForTests();
        UiWindowChrome.ContentScale = _scale;
        NavigationHeader.Bottom = _bottom;
        Backend.Current = _previous;
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Bold(uint font) => font == (uint)UiFont.GameBold ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Label(uint layer, float x, float y, uint c, float size, float wrap, NativeStr text) =>
        Runs.Add((text.ToString(), x, y, Color.FromRgba(c), (UiLayer)layer));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Fill(uint layer, float x0, float y0, float x1, float y1, uint c, float radius, float stroke) =>
        Fills.Add((y1, Color.FromRgba(c), radius, stroke, (UiLayer)layer));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Pointer(UiNative.Pointer* p)
    {
        p->Flags = UiNative.PointerValid;
        p->X = _pointer.X;
        p->Y = _pointer.Y;
        return 1;
    }

    [Fact]
    public void HoverReachesTheDividerWithoutChangingTheTargetOrShortcut()
    {
        UiDraw ui = new() { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1 } };
        var plan = Assert.IsType<EquipmentLauncher.Placement>(
            EquipmentOverlayArt.Layout(ui, "EQUIPMENT", "Shift+F8", false));
        foreach (bool hot in new[] { false, true })
        {
            Runs.Clear();
            Fills.Clear();
            EquipmentOverlayArt.Draw(ui, plan, "EQUIPMENT", "Shift+F8", false, hot);
            Assert.Equal(hot ? Color.White : EquipmentStyle.Inactive, Assert.Single(Runs, t => t.Label == "EQUIPMENT").Ink);
            Assert.Equal(EquipmentStyle.KeyInk, Assert.Single(Runs, t => t.Label == "Shift+F8").Ink);
            Assert.All(Runs, run => Assert.Equal(UiLayer.Foreground, run.Layer));
            Assert.Equal(Color.White, Fills[^1].Ink);
            if (!hot) { Assert.Single(Fills); continue; }
            var y = Fills.Max(f => f.Bottom);
            Assert.InRange(y, 77f, 78f);
            Assert.False(plan.Bounds.Contains(plan.Caption.X, y));
            Assert.All(Fills, f => Assert.True(f.Layer == UiLayer.Foreground && f.Stroke == 0 && f.Radius > 0));
        }
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(1920, 1200)]
    [InlineData(2560, 1440)]
    [InlineData(3440, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(5120, 1440)]
    public void SixNativeTargetsKeepTheirPositionsAcrossDeviceChanges(int width, int height)
    {
        UiDraw ui = new() { Frame = new UiNative.Frame { Width = width, Height = height, DpiScale = 1 } };
        var old = UiNative.DragOverride;
        UiNative.TableDrag drag = default;
        drag.PointerFn = &Pointer;
        UiNative.DragOverride = &drag;
        try
        {
            NavigationPage Draw(bool pad)
            {
                Runs.Clear();
                Fills.Clear();
                return NavigationHeader.Draw(ui, pad, previewKey: "Shift+F8", previewPad: "RS+X");
            }
            _pointer = (-1, -1);
            Assert.Equal(NavigationPage.None, Draw(false));
            var bottom = NavigationHeader.Bottom;
            Assert.InRange(bottom, 0.06f * height, .08f * height);
            Assert.All(Fills, f => Assert.True(f.Bottom <= bottom + height * .004f));
            Assert.DoesNotContain(Runs, r => r.Label == "SOCIAL");
            Assert.Contains(Runs, r => r.Label == "Shift+F8");
            Assert.Equal(Color.White, Assert.Single(Runs, r => r.Label == "EQUIPMENT").Ink);
            var keyboard = Runs.ToArray();
            foreach (var page in NavigationPages.Visible(false, true))
            {
                string name = NavigationHeader.Label(page);
                var caption = Assert.Single(keyboard, r => r.Label == name);
                // The fake measures one 8 x 16 cell per ASCII character.
                _pointer = (caption.X + name.Length * 4, caption.Y + 8);
                Assert.Equal(page, Draw(false));
                Assert.Equal(Color.White, Assert.Single(Runs, r => r.Label == name).Ink);
                Assert.Equal(NavigationPage.None, Draw(true));
                Assert.Equal(bottom, NavigationHeader.Bottom);
                Assert.Contains(Runs, r => r.Label == name && r.X == caption.X && r.Y == caption.Y);
                Assert.Contains(Runs, r => r.Label == "RS+X");
                Assert.DoesNotContain(Runs, r => r.Label == "Shift+F8");
            }
        }
        finally { UiNative.DragOverride = old; }
    }
}
