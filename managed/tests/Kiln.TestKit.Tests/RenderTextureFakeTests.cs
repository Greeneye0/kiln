// SPDX-License-Identifier: MIT
// The kit's render textures (Fakes/Render/RenderTextureFake.cs, 1.0, GitHub issue #440): a mod's test sets a picture, sees it
// after the next step and reads it back, on Kiln.Ui's own RenderTexture.
using TkFakes;
using System.Numerics;
using Xunit;

namespace Kiln.TestKit.Tests;

[Collection("RenderFake")]
public sealed class RenderTextureFakeTests
{
    [Fact]
    public void TerrainCopiesGridsAndDrawsACornerInCompletedColour()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        var watch = kiln.As(mod, () => Render.WatchTerrain(new(-12), new(12), capacityBytes: 48, displayName: "Hill"));
        var passive = kiln.As(mod, () => Render.WatchTerrain(Vector3.Zero, Vector3.One, refresh: false));
        Assert.Equal("Hill", watch.DisplayName);
        Assert.False(kiln.As(mod, passive.Read).Refreshed);
        ushort[] samples = [0xff17, 0, 0, 0, 0, 0, 0, 0];
        kiln.SupplyTerrainChunk(-4, 0, 1, 2, 2, 2, samples);
        samples[0] = 0;
        kiln.SupplyTerrainChunk(0, 0, 0, 2, 2, 2, samples);
        kiln.Step();
        var snapshot = kiln.As(mod, watch.Read);
        Assert.True(snapshot.RefreshRequested && snapshot.Refreshed);
        Assert.Equal((1ul, 48, new Vector3(-12), new Vector3(12)),
            (snapshot.Omitted, snapshot.CapacityBytes, snapshot.Minimum, snapshot.Maximum));
        Assert.Contains("full", snapshot.LastOmission);
        Assert.Equal(Vector3.Zero, Assert.Single(kiln.As(mod, passive.Read).Chunks).Origin);
        var grid = Assert.Single(snapshot.Chunks);
        Assert.True(grid.AgeMilliseconds > 0);
        Assert.Equal(new Vector3(-2, 0, .5f), grid.Origin);
        Assert.Equal((ushort)0xff17, grid.Samples.Span[0]);
        MeshVertex Edge(int i, Vector3 axis)
        {
            float a = grid.Samples.Span[0] >> 8, b = grid.Samples.Span[i] >> 8;
            return new(grid.Origin + axis * (.5f * (a - 128) / (a - b)), Vector2.Zero, Vector4.One);
        }
        var mesh = kiln.As(mod, () => Render.DrawMesh([Edge(1, Vector3.UnitX), Edge(grid.SizeX, Vector3.UnitY),
            Edge(grid.SizeX * grid.SizeY, Vector3.UnitZ)], [0, 1, 2], Matrix4x4.Identity, stage: MeshStage.AfterScene));
        kiln.Step();
        var draw = kiln.As(mod, mesh.Read);
        Assert.True(draw.Drawn);
        Assert.Equal(MeshStage.AfterScene, draw.Effective);
        kiln.SupplyTerrainChunk(-4, 0, 1, 2, 2, 2, samples);
        Assert.Equal((ushort)0, Assert.Single(kiln.As(mod, watch.Read).Chunks).Samples.Span[0]);
        Assert.Equal((ushort)0xff17, grid.Samples.Span[0]);
        Assert.False(kiln.As(mod, () => watch.Update(Vector3.Zero, Vector3.Zero)));
        Assert.Equal(snapshot.Revision, kiln.As(mod, watch.Read).Revision);
        Assert.True(kiln.As(mod, () => watch.Update(-Vector3.One, Vector3.One, false)));
        var updated = kiln.As(mod, watch.Read);
        Assert.Empty(updated.Chunks);
        Assert.Equal((snapshot.Revision + 1, 0ul, false), (updated.Revision, updated.Omitted, updated.RefreshRequested));
        kiln.As(mod, watch.Dispose);
        kiln.As(mod, watch.Dispose);
        Assert.Equal(0ul, kiln.As(mod, watch.Read).Revision);
        kiln.As(mod, passive.Dispose);
        kiln.As(mod, mesh.Dispose);
    }

    [Fact]
    public void SceneMeshReplacementIsIndependentAndOwned()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        MeshVertex[] vertices = [new(Vector3.Zero, Vector2.Zero, Vector4.One),
            new(Vector3.UnitX, Vector2.UnitX, Vector4.One), new(Vector3.UnitY, Vector2.UnitY, Vector4.One)];
        SceneMesh Draw() => Render.DrawMesh(vertices, [0, 1, 2], Matrix4x4.Identity);
        var one = kiln.As(mod, Draw);
        var two = kiln.As(mod, Draw);
        Assert.False(kiln.As(mod, one.Read).Drawn);
        kiln.Step();
        Assert.True(kiln.As(mod, one.Read).Drawn);
        Assert.False(kiln.Run(() => one.Update(vertices, [0, 1, 2], Matrix4x4.Identity)));
        Assert.False(kiln.As(mod, () => one.Update(vertices, [0, 1, 2], Matrix4x4.Identity, [1, 2, 3])));
        Assert.True(kiln.As(mod, () => one.Update(vertices, [0, 1, 2], Matrix4x4.Identity, Png(2, 2, 10))));
        Assert.False(kiln.As(mod, one.Read).Drawn);
        Assert.Equal(2ul, kiln.As(mod, one.Read).Generation);
        Assert.Equal(1ul, kiln.As(mod, two.Read).Generation);
        Assert.True(kiln.As(mod, two.Read).Drawn);
        Assert.False(kiln.As(mod, () => two.Update(vertices, [0, 1, 2], Matrix4x4.Identity, depth: MeshDepth.Test)));
        Assert.False(kiln.As(mod, () => two.Update(vertices, [0, 1, 2], Matrix4x4.Identity,
            stage: MeshStage.BeforeAA, motion: true)));
        Assert.True(kiln.As(mod, () => two.Update(vertices, [0, 1, 2], Matrix4x4.Identity,
            priority: -5, stage: MeshStage.Auto, depth: MeshDepth.TestAndWrite, motion: true)));
        Assert.True(kiln.As(mod, () => two.Move(Matrix4x4.CreateTranslation(4, 1, 0), cut: true)));
        Assert.False(kiln.As(mod, () => two.Move(Matrix4x4.CreateTranslation(float.NaN, 1, 0))));
        kiln.Step();
        var moved = kiln.As(mod, two.Read);
        Assert.Equal(3ul, moved.Generation);
        Assert.Equal(MeshStage.Auto, moved.Requested);
        Assert.Equal(MeshStage.BeforeWater, moved.Effective);
        Assert.Equal(MeshDepth.TestAndWrite, moved.EffectiveDepth);
        Assert.Equal(-5, moved.Priority);
        Assert.True(moved.MotionRequested);
        Assert.NotNull(kiln.As(mod, () => two.ProjectLight(Vector3.One, 1)));
        Assert.NotNull(kiln.Run(() => one.SetMaterial([], [MeshRgbOp.Mix], Vector4.One)));
        Assert.NotNull(kiln.As(mod, () => one.SetMaterial([(MeshUvOp)16], [], Vector4.Zero)));
        Assert.NotNull(kiln.As(mod, () => one.SetMaterial([], [MeshRgbOp.DepthFade], Vector4.One)));
        Assert.NotNull(kiln.As(mod, () => one.ProjectLight(Vector3.One, 1)));
        Assert.Equal(2ul, kiln.As(mod, one.Read).Generation);
        Assert.Null(kiln.As(mod, () => one.SetMaterial([MeshUvOp.Offset], [MeshRgbOp.Mix], Vector4.One)));
        Assert.Equal(3ul, kiln.As(mod, one.Read).Generation);
        Assert.True(kiln.As(mod, () => one.Update(vertices, [0, 1, 2], Matrix4x4.Identity,
            stage: MeshStage.BeforeAA, depth: MeshDepth.Test)));
        Assert.Null(kiln.As(mod, () => one.ProjectLight(Vector3.One, 1)));
        Assert.NotNull(kiln.As(mod, () => one.ProjectLight(Vector3.One, float.NaN)));
        Assert.Null(kiln.As(mod, one.ClearMaterial));
        Assert.Equal(6ul, kiln.As(mod, one.Read).Generation);
        Assert.Equal(3ul, kiln.As(mod, two.Read).Generation);
        kiln.As(mod, one.Dispose);
        Assert.NotNull(kiln.As(mod, one.ClearMaterial));
        kiln.As(mod, one.Dispose);
        Assert.Equal(0ul, kiln.As(mod, one.Read).Generation);
        kiln.As(mod, two.Dispose);
    }

    [Fact]
    public void AMeshWaitsForThePictureOfTheWorldAndThenReadsItsCamera()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        MeshVertex[] vertices = [new(Vector3.Zero, Vector2.Zero, Vector4.One),
            new(Vector3.UnitX, Vector2.UnitX, Vector4.One), new(Vector3.UnitY, Vector2.UnitY, Vector4.One)];
        var pane = kiln.As(mod, () => Render.DrawMesh(vertices, [0, 1, 2], Matrix4x4.Identity));
        using var view = kiln.As(mod, () => Render.CreateTexture(64, 32, "View"));
        using var foreign = kiln.Run(() => Render.CreateTexture(64, 32, "Somebody else's"));
        Assert.True(kiln.Run(() => Render.MeshTexturesAvailable));
        Assert.Equal(MeshTextureState.None, kiln.As(mod, pane.ReadTexture).State);
        Assert.NotNull(kiln.As(mod, () => pane.SetTexture(foreign)));
        Assert.Equal(MeshTextureState.None, kiln.As(mod, pane.ReadTexture).State);
        Assert.NotNull(kiln.Run(() => pane.SetTexture(view)));

        Assert.Null(kiln.As(mod, () => pane.SetTexture(view)));
        var waiting = kiln.As(mod, pane.ReadTexture);
        Assert.Equal((MeshTextureState.Waiting, 0L), (waiting.State, waiting.Frame));
        Assert.Same(view, waiting.Texture);
        Assert.NotEqual("", waiting.Detail);

        var camera = Matrix4x4.CreateTranslation(1, 2, 3);
        var lens = Matrix4x4.CreatePerspectiveFieldOfView(1, 2, 0.1f, 100);
        Assert.True(kiln.RenderTextures.FinishWorldPicture(view, 48, 24, camera, lens));
        var shown = kiln.As(mod, pane.ReadTexture);
        Assert.Equal((MeshTextureState.Shown, 48, 24, ""), (shown.State, shown.Width, shown.Height, shown.Detail));
        Assert.Equal(((Matrix4x4?)camera, (Matrix4x4?)lens), (shown.View, shown.Projection));
        Assert.True(kiln.RenderTextures.FinishWorldPicture(view));
        var next = kiln.As(mod, pane.ReadTexture);
        Assert.Equal((64, 32, (Matrix4x4?)null), (next.Width, next.Height, next.View));
        Assert.True(next.Frame > shown.Frame);
        Assert.Throws<ArgumentException>(() => kiln.RenderTextures.FinishWorldPicture(view, 65));
        Assert.Throws<ArgumentException>(() => kiln.RenderTextures.FinishWorldPicture(view, view: camera));

        // another pose and another model keep it
        Assert.True(kiln.As(mod, () => pane.Move(Matrix4x4.CreateTranslation(4, 1, 0))));
        Assert.True(kiln.As(mod, () => pane.Update(vertices, [0, 1, 2], Matrix4x4.Identity)));
        Assert.Equal(MeshTextureState.Shown, kiln.As(mod, pane.ReadTexture).State);
        kiln.RenderTextures.EndDevice();
        Assert.Equal(MeshTextureState.Waiting, kiln.As(mod, pane.ReadTexture).State);
        Assert.False(kiln.RenderTextures.FinishWorldPicture(view));
        Assert.Null(kiln.As(mod, pane.ClearTexture));
        Assert.Equal((MeshTextureState.None, (RenderTexture?)null),
            (kiln.As(mod, pane.ReadTexture).State, kiln.As(mod, pane.ReadTexture).Texture));

        var cost = kiln.Run(Render.ReadFrameCost);
        Assert.Equal((false, (TimeSpan?)null, TimeSpan.Zero), (cost.Ready, cost.Graphics, cost.KilnTotal));
        Assert.Contains("draws no frames", cost.Detail);
        kiln.As(mod, pane.Dispose);
        Assert.NotNull(kiln.As(mod, () => pane.SetTexture(view)));
        Assert.Equal(MeshTextureState.None, kiln.As(mod, pane.ReadTexture).State);
    }

    private static byte[] Rgba(int w, int h, byte value) =>
        [.. Enumerable.Range(0, w * h * 4).Select(i => (byte)(i % 4 == 3 ? 128 : value + i % 4))];

    private static byte[] Png(int w, int h, byte value) => DataImage.FromRgba8(Rgba(w, h, value), w, h).EncodePng();

    // docs/kiln/modding/unit-tests.md's example
    [Fact]
    public void TheNextSlideIsOnTheTexture()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        using var slides = kiln.Run(() => Render.CreateTexture(1, 1, "Slides"));
        slides.SetPixels([255, 0, 0, 255]);     // one red pixel
        kiln.Step();                            // the overlay's next frame shows it
        Assert.Equal(RenderTextureContent.Pixels, slides.Content);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, kiln.RenderTextures.Pixels(slides));
    }

    [Fact]
    public void APictureShowsAfterTheNextStepAndComesBackAsItWasSet()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        var texture = kiln.As(mod, () =>
        {
            Assert.True(Render.TexturesUploadAvailable);
            Assert.False(Render.TexturesAvailable);  // no picture of the game to capture
            return Render.CreateTextureFromPng(Png(8, 4, 10), "Poster", readBack: true);
        });
        Assert.Equal((8, 4, RenderTextureState.Waiting, true, false, 0),
            (texture.Width, texture.Height, texture.State, texture.Pending, texture.PixelsReady, texture.MipLevels));
        Assert.Empty(kiln.RenderTextures.Pixels(texture));

        kiln.Step();
        Assert.Equal((RenderTextureState.Ready, RenderTextureReason.None, RenderTextureContent.Pixels, 4),
            (texture.State, texture.Reason, texture.Content, texture.MipLevels));
        Assert.Equal((false, true, ""), (texture.Pending, texture.PixelsReady, texture.Detail));
        Assert.Equal(Rgba(8, 4, 10), texture.ReadPixels());
        Assert.Equal(Rgba(8, 4, 10), kiln.RenderTextures.Pixels(texture));
        Assert.NotEqual(0UL, texture.Image.Handle);
        Assert.Equal(new FakeRenderTexture(8, 4, RenderTextureState.Ready, RenderTextureReason.None, RenderTextureContent.Pixels, 4, false,
            mod.Id), kiln.RenderTextures.Of(texture));
        Assert.Equal(kiln.RenderTextures.Of(texture), Assert.Single(kiln.RenderTextures.Live));
    }

    [Fact]
    public void TheOldPictureStaysUntilTheNextStepAndWhenANewOneIsRefused()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        using var slides = kiln.Run(() => Render.CreateTexture(2, 2));
        Assert.Equal(RenderTextureReason.None, slides.SetPixels(Rgba(2, 2, 1), mipmaps: false));
        kiln.Step();
        Assert.Equal(1, slides.MipLevels);
        Assert.False(slides.PixelsReady);  // the mod did not ask to read it back
        var once = slides.MemoryBytes;

        Assert.Equal(RenderTextureReason.None, slides.SetPng(Png(2, 2, 50), mipmaps: false));
        Assert.Equal(Rgba(2, 2, 1), kiln.RenderTextures.Pixels(slides));
        kiln.Step();
        Assert.Equal(Rgba(2, 2, 50), kiln.RenderTextures.Pixels(slides));
        Assert.Equal(2 * once, slides.MemoryBytes);

        kiln.RenderTextures.RefuseNext = RenderTextureReason.MemoryLimit;
        Assert.Equal(RenderTextureReason.MemoryLimit, slides.SetPixels(Rgba(2, 2, 90)));
        kiln.RenderTextures.RefuseNext = RenderTextureReason.GpuMemory;
        Assert.Equal(RenderTextureReason.None, slides.SetPixels(Rgba(2, 2, 90)));  // the graphics card says it a frame later
        kiln.Step();
        Assert.Equal((RenderTextureState.Ready, RenderTextureReason.GpuMemory), (slides.State, slides.LastRefusal));
        Assert.Contains("memory", slides.Detail);
        Assert.Equal(Rgba(2, 2, 50), kiln.RenderTextures.Pixels(slides));
        Assert.Equal(RenderTextureReason.None, kiln.RenderTextures.RefuseNext);  // once
        Assert.Throws<ArgumentOutOfRangeException>(() => kiln.RenderTextures.RefuseNext = RenderTextureReason.Format);
    }

    [Fact]
    public void BadPicturesThrowAndCapturesAreRefused()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        using var texture = kiln.Run(() => Render.CreateTexture(4, 4));
        Assert.Throws<ArgumentException>(() => texture.SetPixels(new byte[4]));
        Assert.Contains("2x2", Assert.Throws<ArgumentException>(() => texture.SetPng(Png(2, 2, 0))).Message);
        var broken = Png(4, 4, 0);
        broken[^20] ^= 0xFF;
        Assert.Throws<ArgumentException>(() => texture.SetPng(broken));
        Assert.Equal(RenderTextureReason.Unreadable, texture.Capture());
        Assert.Equal(RenderTextureReason.NoWorldSource, texture.CaptureWorld());
        Assert.NotEqual("", texture.Detail);
    }

    [Fact]
    public void TexturesEndWithTheWorldTheDeviceAndTheirMod()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        RenderTexture Make() => kiln.As(mod, () => Render.CreateTextureFromPng(Png(2, 2, 7)));
        var world = Make();
        Assert.Equal(PhotoState.Idle, kiln.As(mod, () => world.ReadPhoto().State));
        Assert.Equal(PhotoState.NoWorldSource, kiln.As(mod, () => world.CapturePhoto().State));
        Assert.Equal(PhotoState.NoWorldSource, kiln.As(mod, () => world.CancelPhoto().State));
        var lease = new CameraLease(101, CameraEndpoint.Local, new(35), 1);
        Assert.Equal(PhotoState.Idle, kiln.As(mod, () => world.ReadCameraPhoto().State));
        var unavailable = kiln.As(mod, () => world.CaptureAtRevision(lease, 9, hideLocal: false));
        Assert.Equal((lease, 9ul, PhotoState.NoWorldSource, CameraPhotoReason.NoWorldSource),
            (unavailable.Lease, unavailable.Revision, unavailable.State, unavailable.Reason));
        Assert.Null(unavailable.Picture);
        Assert.Equal(unavailable, kiln.As(mod, world.ReadCameraPhoto));
        Assert.Equal(unavailable, kiln.As(mod, () => world.CancelCameraPhoto(123)));
        kiln.Step();
        kiln.RenderTextures.EndWorld();
        Assert.Equal((RenderTextureState.Ended, RenderTextureReason.WorldChanged, RenderTextureContent.Empty), (world.State, world.Reason, world.Content));
        Assert.Equal(RenderTextureReason.WorldChanged, world.SetPixels(Rgba(2, 2, 1)));
        var device = Make();
        kiln.RenderTextures.EndDevice();
        Assert.Equal((RenderTextureState.Ended, RenderTextureReason.DeviceChanged), (device.State, device.Reason));

        var own = Make();
        Assert.Single(kiln.RenderTextures.Live);
        kiln.Unload(mod);
        Assert.Empty(kiln.RenderTextures.Live);
        Assert.Equal(RenderTextureState.Ended, own.State);
        Assert.Equal(3, kiln.RenderTextures.All.Count);
        Assert.Null(kiln.RenderTextures.Of(own));
    }

    [Fact]
    public void ASecondViewLivesOnceThereIsRoom()
    {
        using var kiln = new KilnHarness();
        var nobodys = kiln.Run(() => Render.CreateView(default, Quaternion.Identity));  // no mod behind it
        Assert.Contains("no mod", nobodys.Read().Detail);
        var mod = kiln.Load<TkFakesMod>();
        kiln.Step();
        var eye = new WorldPosition(100, 50, 200);
        var view = kiln.As(mod, () => Render.CreateView(eye, Quaternion.Identity, new() { Width = 512, Height = 256, Every = 2 }));
        kiln.Step();
        var r = kiln.As(mod, view.Read);
        Assert.Equal((RenderViewState.Waiting, ViewRoomReason.NeedsRestart, (long?)null), (r.State, r.Reason, r.Age));
        Assert.NotEmpty(r.Detail);
        kiln.RenderTextures.ViewRoom = new() { State = ViewRoomState.Ready, Room = 1 };
        kiln.Step(5);
        r = kiln.As(mod, view.Read);
        Assert.Equal((RenderViewState.Live, ViewRoomReason.None, 3L, 512, 256, eye, 1), (r.State, r.Reason, r.Drawings, r.UsedWidth, r.UsedHeight, r.Position, r.TimesMade));
        var fake = Assert.Single(kiln.RenderTextures.Views);
        Assert.Equal((eye, 2, false, false, RenderViewFeatures.Standard), (fake.Position, fake.Every, fake.Hidden, fake.ThroughOpening, fake.Features));
        Assert.Equal(new RenderViewContent(), fake.Content);
        var content = new RenderViewContent { LocalPlayer = false, MaxActors = 123, Objects = false, ActorRange = 90 };
        Assert.Null(kiln.As(mod, () => view.Update(view.Options with { Content = content })));
        Assert.Equal(content, Assert.Single(kiln.RenderTextures.Views).Content);
        // hidden: kept, and nothing is drawn
        kiln.As(mod, () => view.Hidden = true);
        kiln.Step(5);
        Assert.Equal(3, kiln.As(mod, view.Read).Drawings);
        kiln.As(mod, () => view.Hidden = false);
        Assert.Null(kiln.As(mod, () => view.Move(new(1, 2, 3), Quaternion.Identity)));
        kiln.Step();
        Assert.Equal((4L, new WorldPosition(1, 2, 3)), (kiln.As(mod, view.Read).Drawings, kiln.As(mod, view.Read).Position));
        var cost = kiln.As(mod, view.ReadCost);
        Assert.True(cost.ContentFrame > 0);
        Assert.Equal((RenderViewOmission.Disabled, RenderViewOmission.Disabled, RenderViewOmission.None),
            (cost.Objects.Reasons, cost.Plants.Reasons, cost.Actors.Reasons));
        // the world ends its texture, and the view with it
        kiln.RenderTextures.EndWorld();
        Assert.Equal((RenderViewState.Ended, ViewRoomReason.Texture), (kiln.As(mod, view.Read).State, kiln.As(mod, view.Read).Reason));
        kiln.Step();
        Assert.Empty(kiln.RenderTextures.Views);
    }

    [Fact]
    public void ATestSaysWhatRoomThereIsForASecondView()
    {
        var off = new ViewRoom
        {
            State = ViewRoomState.Off, Reason = ViewRoomReason.TaskQueues, Requested = 1, NextStart = 1, Scenes = 4, TaskQueues = 48,
            TaskQueuesInUse = 46, ViewsPerFrame = 5, FogRoom = true, Detail = "too few task queues",
        };
        using (var kiln = new KilnHarness())
        {
            Assert.Equal(new ViewRoom(), kiln.Run(() => Render.ViewRoom));  // nobody asked
            kiln.RenderTextures.ViewRoom = off;
            Assert.Equal(off, kiln.Run(() => Render.ViewRoom));
        }
        using var next = new KilnHarness();  // one lives at a time; the next one starts without it
        Assert.Equal(ViewRoomState.None, next.Run(() => Render.ViewRoom.State));
    }

    [Fact]
    public void ATestCanSwitchPicturesOff()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Capabilities.Override(Render.TextureUploadCapability, false);
        using var texture = kiln.Run(() =>
        {
            Assert.False(Render.TexturesUploadAvailable);
            return Render.CreateTextureFromPng(Png(2, 2, 7));
        });
        Assert.Equal((RenderTextureState.Unavailable, RenderTextureReason.OverlayOff), (texture.State, texture.Reason));
        Assert.Equal(RenderTextureReason.OverlayOff, texture.LastRefusal);
        Assert.Contains("switched off", texture.Detail);
    }
}
