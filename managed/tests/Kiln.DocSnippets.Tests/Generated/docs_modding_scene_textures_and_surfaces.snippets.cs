// Made by tools/docs-site/snippets.py from docs/kiln/modding/scene-textures-and-surfaces.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_1
{
    using System;
    using System.Numerics;
    using Kiln;
#line 17 "docs/kiln/modding/scene-textures-and-surfaces.md"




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
#line default
}
