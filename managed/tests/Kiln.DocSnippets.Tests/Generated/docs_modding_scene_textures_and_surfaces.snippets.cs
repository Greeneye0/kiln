// Made by tools/docs-site/snippets.py from docs/kiln/modding/scene-textures-and-surfaces.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_1
{
    using System;
    using System.Numerics;
    using Kiln;
#line 18 "docs/kiln/modding/scene-textures-and-surfaces.md"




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

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_2
{
    using System.IO;
    using System.Numerics;
    using System.Threading.Tasks;
    using Kiln;
#line 76 "docs/kiln/modding/scene-textures-and-surfaces.md"





public sealed class PosterMod : Mod
{
    private RenderTexture? _picture;
    private SurfaceDraw? _poster;

    // right points to the right as the player looks at the wall
    public async Task Hang(string pngFile, WorldPosition at, Vector3 right)
    {
        if (!Render.TexturesUploadAvailable || !Render.SurfacesAvailable) return;
        // on a worker: a big PNG takes a part of a second to read, and the game goes on meanwhile
        var picture = await Task.Run(() => Render.CreateTextureFromPng(File.ReadAllBytes(pngFile), "Poster"));
        _picture?.Dispose();
        _picture = picture;
        var wall = new SceneSurface(at, right, Vector3.UnitY, 2, 2f * picture.Height / picture.Width, picture, "Poster");
        if (_poster is null) _poster = Render.DrawSurface(wall, SurfacePass.Default);
        else _poster.Update(wall, SurfacePass.Default);
    }

    // the next slide: a file of the same size. The old one stays on the wall until the new one is ready
    public async Task Next(string pngFile)
    {
        if (_picture is not { } picture) return;
        var refused = await Task.Run(() => picture.SetPng(File.ReadAllBytes(pngFile)));
        if (refused != RenderTextureReason.None) Log.Warn($"the next slide was refused: {refused.DisplayName()}, {picture.Detail}");
    }

    public override void OnUnload()
    {
        _poster?.Dispose();
        _picture?.Dispose();
    }
}
#line default
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_3
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 125 "docs/kiln/modding/scene-textures-and-surfaces.md"


public SurfaceProbe? Aim(RenderTexture photo)
{
    if (!Crosshair.TryGet(out var hit) || !hit.IsHit || hit.Position is not { } at || hit.Normal is not { } n) return null;
    var right = Vector3.Cross(n, Vector3.UnitY);
    if (right.LengthSquared() < 0.001f) return null;
    return Render.ProbeSurface(new SceneSurface(at, right, Vector3.Cross(right, n), 2, 1, photo, "Wall picture"));
}
public SurfaceDraw? Hang(SurfaceProbe probe)
{
    var wall = probe.Read();
    if (wall.State != SurfaceProbeState.Hit || wall.DepthBias > 0.25f) return null;
    return Render.DrawSurface(probe.Area, SurfacePass.Default with { DepthBias = wall.DepthBias + 0.01f });
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_4
{
    public sealed partial class Snippet : Mod
    {
#line 152 "docs/kiln/modding/scene-textures-and-surfaces.md"
public SurfaceDraw HangWithLight(SceneSurface picture, RenderTexture light)
{
    if (!light.Repeating)
    {
        var reason = light.CaptureWorldEvery(TimeSpan.FromMilliseconds(250), readBack: true);
        if (reason != RenderTextureReason.None) return Render.DrawSurface(picture, SurfacePass.Default);
    }
    return Render.DrawSurface(picture, SurfacePass.Default with { LightFrom = light });
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_5
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 181 "docs/kiln/modding/scene-textures-and-surfaces.md"


static MeshVertex[] Flag() => [
    new(Vector3.Zero, Vector2.Zero, Vector4.One),
    new(Vector3.UnitX, Vector2.UnitX, Vector4.One),
    new(-Vector3.UnitY, Vector2.UnitY, Vector4.One)];
public SceneMesh FlagAt(Vector3 point, byte[] png) =>
    Render.DrawMesh(Flag(), [0, 1, 2], Matrix4x4.CreateTranslation(point), png,
        displayName: "Flag", stage: MeshStage.BeforeAA, depth: MeshDepth.Test);
public bool Repaint(SceneMesh flag, Vector3 point) =>
    flag.Update(Flag(), [0, 1, 2], Matrix4x4.CreateTranslation(point), [255, 128, 0, 255], 1, 1,
        stage: MeshStage.BeforeAA, depth: MeshDepth.Test);
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_6
{
    public sealed partial class Snippet : Mod
    {
#line 239 "docs/kiln/modding/scene-textures-and-surfaces.md"
public string? AnimateFlag(SceneMesh flag, float seconds)
{
    float wave = System.MathF.Sin(seconds);
    return flag.SetMaterial([MeshUvOp.Offset], [MeshRgbOp.Mix],
        new System.Numerics.Vector4(.05f * wave, 0, 1, .25f + .2f * wave));
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_7
{
    public sealed partial class Snippet : Mod
    {
#line 262 "docs/kiln/modding/scene-textures-and-surfaces.md"
private RenderTexture? _live;

public string? ShowTheWorld(SceneMesh pane)
{
    _live ??= Render.CreateTexture(1024, 512, "Live picture");
    var queued = _live.CaptureWorldEvery(System.TimeSpan.FromMilliseconds(50));
    return queued == RenderTextureReason.None ? pane.SetTexture(_live) : queued.DisplayName();
}

public string WhatItShows(SceneMesh pane)
{
    var now = pane.ReadTexture();
    return now.State == MeshTextureState.Shown ? $"frame {now.Frame}, {now.Width} x {now.Height}" : now.Detail;
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_8
{
    public sealed partial class Snippet : Mod
    {
#line 299 "docs/kiln/modding/scene-textures-and-surfaces.md"
private RenderTexture? _photo;

public PhotoState TakePhoto()
{
    _photo ??= Render.CreateTexture(1280, 720);
    return _photo.CapturePhoto(readBack: true).State;
}

public bool PhotoReady() => _photo?.ReadPhoto().State == PhotoState.Ready;
public void CancelPhoto() => _photo?.CancelPhoto();
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_9
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 337 "docs/kiln/modding/scene-textures-and-surfaces.md"

public TerrainRegion Watch(Vector3 at) => Render.WatchTerrain(at - new Vector3(12), at + new Vector3(12));
public SceneMesh? DrawCorner(TerrainRegion watch)
{
    foreach (var c in watch.Read().Chunks)
    {
        if (c.SizeX < 2 || c.SizeY < 2 || c.SizeZ < 2) continue;
        int y = c.SizeX, z = y * c.SizeY;
        float D(int i) => c.Samples.Span[i] >> 8;
        if (D(0) < 128 || D(1) >= 128 || D(y) >= 128 || D(z) >= 128) continue;
        MeshVertex Edge(int i, Vector3 v) => new(c.Origin + v * (.5f * (D(0) - 128) / (D(0) - D(i))), Vector2.Zero, Vector4.One);
        return Render.DrawMesh([Edge(1, Vector3.UnitX), Edge(y, Vector3.UnitY), Edge(z, Vector3.UnitZ)],
            [0, 1, 2], Matrix4x4.Identity, stage: MeshStage.AfterScene);
    }
    return null;
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_10
{
    public sealed partial class Snippet : Mod
    {
#line 393 "docs/kiln/modding/scene-textures-and-surfaces.md"
private RenderTexture? _portrait;
private ulong _taking;

public CameraPhotoReading? StartPortrait(CameraResult applied)
{
    if (!applied.Ok || applied.CommitScope != CameraCommitScope.ClientFrame ||
        applied.Lease.Endpoint != CameraEndpoint.Local) return null;
    _portrait ??= Render.CreateTexture(1280, 720);
    var request = _portrait.CaptureAtRevision(applied.Lease, applied.Revision,
        hideLocal: false, readBack: true);
    if (request.State == PhotoState.Settling) _taking = request.Generation;
    return request;
}

public CameraPhotoStamp? CheckPortrait()
{
    var shot = _portrait?.ReadCameraPhoto();
    if (shot is not { State: PhotoState.Ready, Picture: { } picture } ||
        shot.Generation != _taking || picture.Lease != shot.Lease ||
        picture.Revision != shot.Revision) return null;
    return picture;
}

public void CancelPortrait() => _portrait?.CancelCameraPhoto(_taking);
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_11
{
    using Kiln;
    public sealed partial class Snippet : Mod
    {
#line 477 "docs/kiln/modding/scene-textures-and-surfaces.md"


private string _said = "";

// once a second is plenty: room comes and goes with worlds and with other mods' previews
public bool RoomForAView()
{
    var room = Render.ViewRoom;
    if (room.DisplayName != _said)
    {
        _said = room.DisplayName;
        Log.Info(room.State switch
        {
            ViewRoomState.Ready => $"room for {room.Room} second view(s), {room.Views} open",
            ViewRoomState.Waiting => "a second view is possible once a world is loaded",
            _ => $"no second view: {room.Detail}",
        });
    }
    return room.State == ViewRoomState.Ready;
}
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_12
{
    using System.Numerics;
    using Kiln;
    public sealed partial class Snippet : Mod
    {
#line 510 "docs/kiln/modding/scene-textures-and-surfaces.md"



private RenderView? _view;

// Shows on the pane what an eye at `eye` sees along `look`. Null: it is on its way; otherwise why it can't be done.
public string? ShowPlace(SceneMesh pane, WorldPosition eye, Quaternion look)
{
    if (_view is { } old && old.Read().State != RenderViewState.Ended) return old.Move(eye, look);
    _view?.Dispose();
    _view = Render.CreateView(eye, look, new()
    {
        Width = 1024, Height = 768, DisplayName = "Cellar window",
        Content = new() { MaxObjects = 80, ObjectRange = 40, MaxActors = 12, ActorRange = 30 }
    });
    return pane.SetTexture(_view.Texture);
}

// Once a second: is the pane in sight, and how is the view?
public void Look(bool inSight)
{
    if (_view is not { } view) return;
    view.Hidden = !inSight;     // hidden costs no frame time
    var now = view.Read();
    if (now.State != RenderViewState.Live) Log.Info($"{view.DisplayName}: {now.DisplayName} {now.Detail}");
    else if (inSight)
    {
        var cost = view.ReadCost();
        Log.Info($"Frame {cost.ContentFrame} shows {cost.Objects.Shown} objects and {cost.Actors.Shown} actors. " +
                 $"{cost.Actors.Waiting} actors waiting ({cost.Actors.Reasons}).");
    }
}

public void EndView() => _view?.Dispose();
#line default
    }
}

namespace DocSnippets.docs_modding_scene_textures_and_surfaces_13
{
    public sealed partial class Snippet : Mod
    {
#line 550 "docs/kiln/modding/scene-textures-and-surfaces.md"
private RenderView? _portal;

// `eye`: the player's camera, moved to the other side the way the portal moves things. The corners lie on the other side too.
public string? LookIntoPortal(WorldPosition eye, ViewOpening there)
{
    _portal ??= Render.CreateView(eye, there, new() { Width = 768, Height = 1024, DisplayName = "Portal" });
    return _portal.LookThrough(eye, there);
}
#line default
    }
}
