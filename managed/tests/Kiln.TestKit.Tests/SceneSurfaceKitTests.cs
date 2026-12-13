// SPDX-License-Identifier: MIT
// World captures (RenderTexture.CaptureWorld) and scene surfaces (Render.DrawSurface / OverrideSurface), 0.2.0-dev.33, as
// a mod sees them under the kit: the kit's kiln.render has no render textures and no scene surfaces, so a capture refuses
// with the texture's reason and every draw is Unavailable and says why, the values and the held shader are still refused
// up front, and overrides still compose into EffectivePass.
using System.Numerics;
using TkFakes;
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("RenderFake")]
public sealed class SceneSurfaceKitTests
{
    private static SceneSurface At(RenderTexture texture) =>
        new(new WorldPosition(10, 20, 30), Vector3.UnitX, Vector3.UnitY, 2, 1, texture, "Kit surface");

    [Fact]
    public void WithoutSceneSurfacesADrawIsUnavailableAndSaysWhy()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        kiln.As(mod, () =>
        {
            Assert.False(Render.SurfacesAvailable);
            Assert.False(Render.SurfaceDepthAvailable);
            Assert.False(Render.SurfaceShadersAvailable);
            Assert.Null(Render.SurfaceStats);
            Assert.False(string.IsNullOrEmpty(Capabilities.Why(Render.SurfacePassCapability)));

            using var texture = Render.CreateTexture(64, 32);
            Assert.False(Render.WorldCaptureAvailable);  // Q8: a world capture refuses with the texture's own reason
            Assert.NotEqual(RenderTextureReason.None, texture.Reason);
            Assert.Equal(texture.Reason, texture.CaptureWorld());
            Assert.Equal(texture.Reason, texture.CaptureWorldEvery(TimeSpan.FromSeconds(1)));
            Assert.False(texture.WorldCapture);
            var draw = Render.DrawSurface(At(texture), SurfacePass.Default);
            Assert.Equal((SurfaceDrawState.Unavailable, SurfaceDrawReason.NoBackend), (draw.State, draw.Reason));
            Assert.Equal(SurfaceDrawOutcome.Ended, draw.LastFrame);
            Assert.False(draw.DepthTested);
            Assert.Equal(0UL, draw.Frame);
            Assert.False(string.IsNullOrEmpty(draw.Detail));
            Assert.Equal("Kit surface", draw.DisplayName);
            Assert.Equal(SurfacePass.Default, draw.EffectivePass);

            Assert.Equal(SurfaceDrawReason.NoBackend, draw.Update(At(texture) with { Width = 4 }, SurfacePass.Default));
            Assert.Equal(4f, draw.Surface.Width);

            draw.Dispose();
            draw.Dispose();  // idempotent
            Assert.Equal(SurfaceDrawState.Unavailable, draw.State);
            Assert.Throws<ObjectDisposedException>(() => draw.Update(At(texture), SurfacePass.Default));
        });
    }

    [Fact]
    public void BadValuesTheHeldShaderAndADisposedTextureAreRefusedUnderTheKit()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        kiln.As(mod, () =>
        {
            using var texture = Render.CreateTexture(16, 16);
            Assert.Throws<ArgumentNullException>(() => Render.DrawSurface(null!, SurfacePass.Default));
            Assert.Throws<ArgumentNullException>(() => Render.DrawSurface(At(texture), null!));
            Assert.Throws<ArgumentNullException>(() => Render.OverrideSurface(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(At(texture) with { Width = 0 }, SurfacePass.Default));
            Assert.Throws<ArgumentOutOfRangeException>(() => Render.DrawSurface(At(texture) with { Up = Vector3.UnitX }, SurfacePass.Default));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                Render.DrawSurface(At(texture), SurfacePass.Default with { DepthBias = float.NaN }));

            var shader = SurfaceShaderRef.FromAsset("kit/portal");
            Assert.Equal("Surface shader kit/portal", shader.DisplayName);
            var e = Assert.Throws<KilnUnavailableException>(() =>
                Render.DrawSurface(At(texture), SurfacePass.Default with { Shader = shader }));
            Assert.Equal(Render.SurfaceShaderCapability, e.Capability);
            Assert.Throws<ArgumentException>(() => SurfaceShaderRef.FromAsset(" "));

            var gone = Render.CreateTexture(8, 8);
            gone.Dispose();
            Assert.Throws<ObjectDisposedException>(() => Render.DrawSurface(At(gone), SurfacePass.Default));
        });
    }

    [Fact]
    public void OverridesComposeIntoTheEffectivePassUnderTheKit()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        kiln.As(mod, () =>
        {
            using var texture = Render.CreateTexture(16, 16);
            using var draw = Render.DrawSurface(At(texture), SurfacePass.Default);
            var red = Render.OverrideSurface((s, p) => p with { Tint = Color.Red, DisplayName = "Red" });
            using var late = Render.OverrideSurface((s, p) => p with { Priority = p.Priority + 3 });
            Assert.Equal((Color.Red, 3, "Red"), (draw.EffectivePass.Tint, draw.EffectivePass.Priority, draw.EffectivePass.DisplayName));
            Assert.Equal(SurfacePass.Default, draw.Pass);
            red.Dispose();
            Assert.Equal((Color.White, 3), (draw.EffectivePass.Tint, draw.EffectivePass.Priority));
            Assert.Equal(SurfaceDrawState.Unavailable, draw.State);
        });
    }
}
