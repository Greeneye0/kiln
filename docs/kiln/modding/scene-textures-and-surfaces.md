# Scene textures and surfaces (since 0.2.0-dev.33.3)

Show a live picture of the world on a rectangle *in* the world, hidden by whatever stands in front of it: a billboard, a
screen on a wall, a window. Client only; the contract is in
[services/scene-textures-and-surfaces.md](../services/scene-textures-and-surfaces.md), render textures themselves in
[services/render-textures.md](../services/render-textures.md).

Three pieces:

1. **A render texture** (`Render.CreateTexture`) holds the picture.
2. **A capture** fills it. `Capture` / `CaptureEvery` copy the presented frame, HUD and mod windows included.
   `CaptureWorld` / `CaptureWorldEvery` copy the world *before* the HUD: no hotbar, compass or windows in it.
3. **A scene surface** (`Render.DrawSurface`) shows the texture on a rectangle in the world, tested against the scene
   depth by default: terrain, walls and characters in front of it cover it.

```csharp
using System;
using System.Numerics;
using Kiln;

public sealed class BillboardMod : Mod
{
    private RenderTexture? _picture;
    private SurfaceDraw? _board;
    private IDisposable? _warm;

    public override void OnLoad()
    {
        // every surface, this mod's and others', gets a warm tint (overrides apply in registration order)
        _warm = Render.OverrideSurface((surface, pass) => pass with { Tint = new Color(255, 230, 200) });
    }

    // Call it when the player puts the billboard somewhere (a command, a key, an interaction).
    public void Place(WorldPosition at)
    {
        if (!Render.WorldCaptureAvailable || !Render.SurfacesAvailable)
        {
            Log.Info($"no billboard here: {Capabilities.Why(Render.SurfacePassCapability)}");
            return;
        }
        if (_picture is null || _picture.State == RenderTextureState.Ended)   // a world change ends a texture too
        {
            _picture?.Dispose();
            _picture = Render.CreateTexture(512, 256, "Billboard picture");
        }
        if (!_picture.Repeating)   // a frame with no world picture ends the repeat (NoWorldSource): ask again
        {
            var queued = _picture.CaptureWorldEvery(TimeSpan.FromMilliseconds(250));   // the world without the HUD
            if (queued != RenderTextureReason.None) Log.Info($"capture refused: {queued.DisplayName()}");
        }
        var board = new SceneSurface(at, Vector3.UnitX, Vector3.UnitY, 8, 4, _picture, "Billboard");
        if (_board is null)
            _board = Render.DrawSurface(board, SurfacePass.Default);
        else
            _board.Update(board, SurfacePass.Default);   // moves it; after a world change it makes it again
        if (_board.State != SurfaceDrawState.Live)
            Log.Info($"billboard {_board.State.DisplayName()}: {_board.Detail}");
    }

    public override void OnUnload()
    {
        // the unload ends them too; disposing says so in the code
        _warm?.Dispose();
        _board?.Dispose();
        _picture?.Dispose();
    }
}
```

## Good to know

- **Never null.** `DrawSurface` always returns a `SurfaceDraw`. Where surfaces cannot work (a dedicated server, Kiln's
  overlay off, an older Kiln) it is `Unavailable` and `Detail` says why. Bad values throw before anything is drawn.
- **What the last frame did.** `LastFrame` says `Drawn`, or why not: `Waiting` (no frame yet), `Hidden`, `NoTexture`
  (the texture has no picture yet), `OutOfView`, `NoDepth` (a Tested surface in a frame without the scene depth),
  `NoCamera` (a menu), `Gpu`. `DepthTested` says the last draw was tested against the scene.
- **Depth.** `SurfacePass.Default` is `WorldFaceDepth.Tested`: if the game's frame has no scene depth (no upscaler pass:
  menus, loading, an anti-aliasing mode that does not upscale), the surface is not drawn. Use `TestedOrPlain` to draw it
  untested then, or `Plain` to draw it over everything. `DepthBias` (0.02 m) and `DepthBiasPerMetre` (0.001) keep a
  surface on a wall from flickering into it.
- **World changes.** A surface ends when the client world it was made in stops (`Reason = WorldChanged`): leaving to the
  menu, joining another world. Call `Update` (or `DrawSurface`) again in the new world. Its render texture ends with the
  world too (`RenderTextureState.Ended`): make a new one first, as the example does, or the surface shows `NoTexture`. A
  surface made at the menu joins the next world.
- **Moving it.** `Update` with the new placement: the new record takes the old one's place in the same frame.
- **No world picture.** A world capture is refused with `NoWorldSource` when the game draws no upscaler pass (an
  anti-aliasing mode that does not upscale) or no world for 2 s; a repeating one ends then (`Repeating` is false) and
  keeps the picture it has. Ask again later, as `Place` does.
- **Overrides.** An edit runs on the thread that draws or updates, never inside the game's frame. It must not draw,
  update or override surfaces itself. One that throws or returns a bad value is skipped for that surface and logged once.
- **Not here yet.** A surface program of your own (surfaces always draw with Kiln's stock pass), a second camera
  rendering another place into a texture, and a texture on one creature's or prop's material are held in this build (see
  the service page's Held table). Use a world capture of what the player sees.
- **No feedback.** A world capture is taken before any surface is drawn, so a billboard never shows itself.
