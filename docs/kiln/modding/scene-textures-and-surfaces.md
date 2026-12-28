# Scene textures and surfaces (since 0.2.0-dev.33.3)

Show a live picture of the world on a rectangle *in* the world, hidden by whatever stands in front of it: a billboard, a
screen on a wall, a window. Client only; the contract is in
[services/scene-textures-and-surfaces.md](../services/scene-textures-and-surfaces.md), render textures themselves in
[services/render-textures.md](../services/render-textures.md).

Three pieces:

1. **A render texture** (`Render.CreateTexture`) holds the picture.
2. **A capture** fills it. `Capture` / `CaptureEvery` copy the presented frame, HUD and mod windows included.
   `CaptureWorld` / `CaptureWorldEvery` copy the world *before* the HUD: no hotbar, compass or windows in it. Since 0.2.0-dev.33.42
   your own PNG or pixels can go there instead: see [A picture of your own](#a-picture-of-your-own-since-020-dev3342).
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

## A picture of your own (since 0.2.0-dev.33.42)

A picture frame, a poster or a slideshow: `Render.CreateTextureFromPng` makes the texture, `SetPng` swaps its picture.

```csharp
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Kiln;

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
```

Far posters stay calm because the picture has mipmaps. Its transparent parts stay transparent. After another world is loaded
the texture and the surface have ended: call `Hang` again.

## Hang a picture on a rough wall (since 1.0)

Start with [Crosshair.TryGet](../services/client-crosshair.md) for the point and normal on the wall or prop.
The collider may be flat even where stones stick out. Ask once with the whole proposed picture in view, then call
`Hang` on later ticks until the answer leaves `Pending`. Keep the returned draw and dispose the probe when done.

```csharp
using System.Numerics;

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
```

Here 1 cm gives a little room between samples. The example leaves a gap above 25 cm alone because it might be
a person or a pillar. Pick your own distance. A larger bias paints over anything closer to the picture than that.
If you change the rectangle or view, measure again. A miss means sky. For `Unknown`, check `Detail`.

## Dim a picture with the wall (since 1.0)

Use one small world capture for all your pictures. Keep the capture and draws while they are on screen.
Dispose them when done. This example takes a new reading four times a second.

```csharp
public SurfaceDraw HangWithLight(SceneSurface picture, RenderTexture light)
{
    if (!light.Repeating)
    {
        var reason = light.CaptureWorldEvery(TimeSpan.FromMilliseconds(250), readBack: true);
        if (reason != RenderTextureReason.None) return Render.DrawSurface(picture, SurfacePass.Default);
    }
    return Render.DrawSurface(picture, SurfacePass.Default with { LightFrom = light });
}
```

Make `light` with `Render.CreateTexture(128, 72)`. Check `draw.Brightness` for the multiplier, or null while
there is no estimate. The camera sees a darker wall at night, so the picture darkens too. Dark wood or a
person walking in front can have the same effect. This estimate gives the whole picture one brightness.
It adds no game material, shadows or highlights.

The estimate holds the wall's own colour too: white paint on brown wood comes out as dark as the wood. `LightGain` takes
that out again: about 1 divided by how bright the wall is in daylight, 2.2 for brown wood, 1.2 for white plaster.
The picture never gets brighter than you made it. For text on a thing of your mod, see [signs](placed-texts.md).

## Draw your model before the HUD (since 1.0)

Use `Render.DrawMesh` for triangles in the player's finished world picture. At
`MeshStage.AfterScene` the model is unlit and visible through walls. Local positions
are in metres. Use a row-vector model matrix and UV coordinates from zero at the
top left to one at the bottom right. Kiln copies the vertices, indices and picture.
Keep the handle and dispose it when done. A change of world ends the draw.

```csharp
using System.Numerics;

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
```

Call `FlagAt` twice and pass just the first handle to `Repaint`. Only its picture
changes. A PNG has no width or height arguments. Raw pixels are tightly packed
RGBA8 with sRGB colour and straight alpha, up to 4096 pixels on a side. Without a
picture you get white multiplied by each vertex's linear tint. Kiln draws lower
priorities first, then older models. An invalid update returns false and preserves
the previous revision. After a valid update the new picture can take several frames
to upload. Read `flag.Read().Detail` for a skipped draw. A drawn triangle may be
outside the camera. The GPU test checked one triangle and two pictures. More
triangles can take more upload space and defer a frame. Kiln warns above 131,072
triangles, 16 models for one mod or 64 overall. Those are warning levels. A draw
still needs room for every triangle in one upload chunk.

Use `MeshStage.BeforeAA` with `MeshDepth.Test` to hide the flag behind walls.
The other strict stages are `BeforeWater`, `BeforeEffects` and `BeforeGlow`.
They need exposure from the preceding frame, so allow one frame to warm up.
`Auto` takes the first compatible early stage, including BeforeAA. It never falls
back to `AfterScene`, the default, which ignores walls and requires `MeshDepth.Off`.
An update replaces all options. Use `flag.Move(matrix)` to change just the pose.

`TestAndWrite` also writes the depth of opaque pixels for later effects.
With a depth test, `motion: true` requests motion vectors for opaque pixels.
Call `Move(matrix, cut: true)` on a teleport or camera cut. Missing history,
a resize, a sharp camera change or a gap of 200 ms skips motion. Check
`Read().Effective`, `EffectiveDepth`, `HalfDepth`, `Motion` and `Detail` separately.
Half depth applies only before the second effects pass. Missing contributions
leave the model's colour in place.

This is local to each client. Either side can run an older Kiln. A dedicated server
or a client without the mesh calls returns an inert handle and sends nothing.

### Project light or animate a material

Use a separate horizontal mesh just above the ground, with `MeshDepth.Test`,
an early stage and motion off. Call `patch.ProjectLight(new Vector3(1, .3f, 0), .5f)`
to brighten visible surfaces behind its triangles. The picture masks the light.
The gain fades to zero over half a unit along the camera's view axis. A nearer
wall blocks the projection. Sky receives nothing. This screen-space effect
cannot cast shadows or light a surface off screen. For a point light in the
world use a [VFX light block](vfx.md#lights-and-fog).

For a custom material on the flag, pass elapsed seconds each tick. This moves
the UVs left and right and mixes the picture with a changing colour.

```csharp
public string? AnimateFlag(SceneMesh flag, float seconds)
{
    float wave = System.MathF.Sin(seconds);
    return flag.SetMaterial([MeshUvOp.Offset], [MeshRgbOp.Mix],
        new System.Numerics.Vector4(.05f * wave, 0, 1, .25f + .2f * wave));
}
```

Each program has four vertex slots for UV operations and four fragment slots
for colour operations. Both read the same four finite parameters. Kiln keeps
the program when only the values change. Use depth Off or Test and turn motion
off. An operation that needs scene depth requires Test. These calls return null
on acceptance and a reason on refusal. Check `Read().Detail` for a later driver
rejection. The previous working program stays available. `Move` keeps the
material. `ClearMaterial` and full model replacement restore the stock program.
See the [stage interface](../services/scene-textures-and-surfaces.md#mesh-materials-since-10).

### Show the world on your model

`SetTexture` puts a render texture's picture of the world on the model, in place of its own picture. The game draws the
model with it, so walls, exposure and anti-aliasing work as for any other model. Capture as often as you need:

```csharp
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
```

- The model shows its own picture until the first picture of the world is finished, and keeps the last one when the
  captures stop. Give it a colour that looks fine meanwhile.
- A picture is always a little old: it is the newest finished one, never the current frame's. `ReadTexture` says which
  frame it is from, how much of the texture it used, and the camera's `View` and `Projection` at that moment.
- The picture fills the UV range zero to one, also when the game draws at a lower size than your texture.
- Several models may show one texture. It costs one copy, however many show it.
- If the texture ends while the model is still alive, the model shows its own picture again. `ReadTexture` returns
  `Waiting` and gives the reason in `Detail`. Bind a new texture or call `ClearTexture` to remove the binding.
- `Update`, `Move` and a new material keep the texture. `ClearTexture` goes back to the model's own picture.
- `Render.MeshTexturesAvailable` says whether this game build can do it. Otherwise `SetTexture` returns the reason.
- To see what it costs, read [`Render.ReadFrameCost`](../render.md#what-a-frame-costs-since-10).

## Take a photo without your character (since 1.0)

Ask once from a client mod. The player will see their body and carried equipment
disappear on their own screen for up to three seconds. The camera can still move
while the picture settles. Other players remain in the picture. Models that mods draw with `DrawMesh`
are not in it and disappear from the player's view meanwhile too. The photo uses the same pre-HUD source,
rectangle and optional pixel readback as `CaptureWorld`.

```csharp
private RenderTexture? _photo;

public PhotoState TakePhoto()
{
    _photo ??= Render.CreateTexture(1280, 720);
    return _photo.CapturePhoto(readBack: true).State;
}

public bool PhotoReady() => _photo?.ReadPhoto().State == PhotoState.Ready;
public void CancelPhoto() => _photo?.CancelPhoto();
```

Keep the texture alive. After `Ready`, draw its `Image` or wait for
`PixelsReady` to read back pixels. Dispose it when done and make a new texture
in a new world. `Busy` means another photo is in progress or this texture already
has work pending. Other textures' regular captures wait. Writes to the photo
texture return `PhotoBusy`. Use `CancelPhoto` to stop the photo.

`ReadPhoto()` gives the frame count, times in milliseconds and the last body
and equipment observations. Kiln waits for 24 ready frames and 400 ms with
the area loaded. Observations older than 500 ms break the run. Without the
equipment call, Kiln needs half a second and confirmation that no equipment
is linked. If readiness lapses, Kiln waits for a new run and discards queued
copies from the earlier run. `PhotoReading.Frame` identifies the graphics recording.
A matching frame number from `Camera.GetVisual()` cannot tell you which camera
made the picture. A timeout, cancellation or missing source keeps the last picture.
The view never falls back to a HUD screenshot. The server and other clients,
including older versions, receive nothing. Visibility in a live game still
needs checking.

## Read a patch of terrain (since 1.0)

In a loaded world, keep a watch on a box in world metres. Read it later, as the
client builds terrain. This example draws one triangle where the first solid
corner meets three empty neighbours. It uses the finished scene colour, before
the HUD. Choose your own density threshold, materials and surface algorithm.

```csharp
using System.Numerics;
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
```

Keep the returned mesh and dispose it before drawing a replacement. Dispose the
watch when finished. Both end on unload or world exit. Open a new watch on rejoin.

- Each chunk is a **whole grid** touching your box. Its first sample is at
  `Origin`. Add half a metre per step on each axis. At index
  `x + SizeX * (y + SizeY * z)`, the low byte is the material and the high
  byte is density. `AgeMilliseconds` is its age when you called `Read`.
  You can keep a snapshot across later updates.
- A watch requests one local rebuild per revision. `Refreshed` means the request
  went through. Workers can still be busy or the client may have no terrain
  loaded there. Use `refresh: false` to collect only ordinary reads. `Detail`
  explains a wait or why only passive reads are possible. A zero `Revision`
  means the watch has ended or could not start.
- `Update(minimum, maximum)` starts over, even for the same box. A change of
  terrain source also invalidates the old grids. A failed update leaves the
  previous box in place. Read occasionally, since each read copies the data.
  Don't call `Update` every frame: each revision with a refresh has the client
  build that patch of ground again.
- The fixture uses a 24 metre box. Larger boxes work with a warning and can
  cost more frame time. Each watch reserves `capacityBytes` (8 MiB by default).
  Budget 32 bytes per chunk plus two per sample, rounded up to eight bytes.
  Check `Omitted` and `LastOmission` for failed reads or missed grids. If the
  buffer fills, open a new watch with more space or try a smaller box.

This sees the local client's terrain. A dedicated server has no renderer.
There is no network traffic, so a 1.0 client can use it with a 33.x server
and a 33.x client stays unchanged on a 1.0 server. Live terrain and refresh
cost have yet to be checked in the game.

## Take a photo with your camera settings (since 1.0)

Use `Camera.SetLocal` with `CameraInputPolicy.VisualOnly` on the client tick.
Pass its completed result to this example. Allow the lease to run for the
whole photo. The camera can follow a moving subject or play a path while the
photo settles. An update, release, expiry or a different camera ends the
attempt. A refused update leaves the current revision in place.

```csharp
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
```

Check `State`, `Reason` and `Detail` when starting and while waiting. Kiln
needs at least 24 complete frames and 400 ms in the loaded area within
three seconds. With the default `hideLocal: true` the same visibility checks
as `CapturePhoto` apply. With `false` Kiln leaves your character and equipment
alone. They may still be hidden by the game or out of view.

`Picture` belongs to the image on the texture. Its frame is the visual camera
frame that drew it. The pose, vertical field of view in degrees, aspect ratio
and clip distances describe the full view. `Area` is the crop copied from it.
When another request is pending or fails, the old picture, stamp and readable
pixels stay together. A successful ordinary capture or upload clears the stamp.
Wait for `PixelsReady` before reading a new picture and dispose the texture
when done. Cancelling an old generation leaves a newer request alone.

This is a client operation. Servers and peers, including 33.x peers, receive
no photo or camera change from it. Without the required client links the
request returns `Unavailable` with a reason. Ordinary photos work independently.

## Watch for a drawing stage (native, since 1.0)

For a native mod with the client's `KilnRenderApi`, keep a watch across frames.
Pass zero in `handle` on the first call. See the [stage list](../services/scene-textures-and-surfaces.md#primary-frame-stages-native-since-10)
for what each bit means. Pass `end = true` when done.

```cpp
bool hasGlow(const KilnRenderApi* api, KilnOwner owner, KilnHandle& handle, bool end) {
    if (!api || api->header.size < offsetof(KilnRenderApi, stages_read) + sizeof(api->stages_read)
        || !api->stages_watch || !api->stages_read) return false;
    if (end) {
        if (handle) api->stages_read(owner, handle, nullptr);
        handle = 0;
        return false;
    }
    if (!handle && api->stages_watch(owner, KILN_RENDER_BEFORE_GLOW, &handle) != KILN_OK) return false;
    KilnRenderStages frame{};
    frame.size = sizeof frame;
    return api->stages_read(owner, handle, &frame) == KILN_OK && frame.available != 0;
}
```

## Ask for room for a second view (since 1.0)

A portal you can look through or a screen that shows another place needs a second view of the world, and the game has room for its
own only. Ask in a content file of your mod (`content/view.json`), so that Kiln knows it before the game starts:

```json
{
  "registry": {
    "alter": [
      { "registry": "limits", "select": { "id": "game:limits" }, "field": "sceneViews", "op": { "min": 1 } }
    ]
  }
}
```

Then look at `Render.ViewRoom` before you count on it, and have a still picture ready for players where it says no:

```csharp
using Kiln;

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
```

Use a client or both-sides mod. With no request at startup, a later registry request can produce `NeedsRestart`. A request in
`OnRegistry` will be late on every launch, so move it into the file before restarting. Check `room.Room > room.Views` before
asking for another view. See [Room for a second view](../render.md#room-for-a-second-view-since-10) for the costs and reasons.

## Look into another place (since 1.0)

`Render.CreateView` draws a second view of the world into a texture of its own while the game goes on: a window into the
cellar, a screen that shows the gate, a portal with the other side in it. First [ask for room](#ask-for-room-for-a-second-view-since-10).
Then make the view and put its texture on a model whose picture coordinates go from zero to one:

```csharp
using System.Numerics;
using Kiln;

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
```

A door or portal should look right from where the player stands. Give the view the opening's four corners on the other side, as
the moved eye sees them, and call `LookThrough` in every frame. The picture then belongs exactly on those corners:

```csharp
private RenderView? _portal;

// `eye`: the player's camera, moved to the other side the way the portal moves things. The corners lie on the other side too.
public string? LookIntoPortal(WorldPosition eye, ViewOpening there)
{
    _portal ??= Render.CreateView(eye, there, new() { Width = 768, Height = 1024, DisplayName = "Portal" });
    return _portal.LookThrough(eye, there);
}
```

- **The place has to be loaded** in the player's own game: near them, or kept there by the server. The first picture needs some
  seconds, because the terrain of the place loads first. Keep a still picture on the model until `Read().Drawings` is above zero.
- **The room fills in over several drawings.** `RenderViewContent.Objects` copies furniture and props and keeps cleared plants hidden
  where both scenes have loaded them. The game can still draw vegetation when this is off. `RenderViewContent.Actors` adds
  players, villagers and creatures. Both start on. Set `RenderViewContent.LocalPlayer` to false to leave yourself out.
  In a crowd, `ReadCost().Actors.Waiting` can include actors still showing their previous pose. After repeated pose changes
  during a drawing, the view can show just the surroundings for half a second. Effects and flames are still absent.
- **Cheap first.** Kiln's own settings aim at 1.5 ms of graphics time a frame on average and make the picture smaller or rarer to
  keep to it. `Every`, `Scale`, `BudgetMilliseconds` and everything in `Quality` are yours to change
  ([the table](../render.md#a-second-view-of-the-world-since-10)). `ReadCost` says what a drawing took.
- **Hide it** when nobody looks: too far away, behind the player, behind a wall. That is the biggest saving there is.
- **After a change of world** the view has ended with its texture. Make a new one, as `ShowPlace` does.
- Not yet seen in a real game.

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
- **Placing on walls and pillars (`Crosshair.TryGet`).** `Crosshair.TryGet` gives the game's own ray hit on terrain,
  building blocks and props (not yet seen in a real game; unlike `Queries.RaycastVoxels`, which sees voxels only, or
  `Build.PropBounds`, which gives an entity's bounding box). Its `Position` lies on the flat voxel or physics collider surface, whereas
  drawn stone relief protrudes by about 0.1 m and a pillar or trim away from the centre ray can stand further forward.
  Raising `SurfacePass.DepthBias` (for example to `0.15f`) keeps a picture clear of displaced stone rows; anything
  standing closer than that bias in front of the picture is painted over by it.
- **Moving with the camera.** Surfaces project with the camera that drew the frame (including shake and aiming field of
  view; not yet seen in a real game). Upscalers (DLSS, FSR) add no delay; with forced-on external frame generation,
  interpolated frames can still be off by up to half a frame.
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
- **Scope.** Use `SceneMesh.SetMaterial` for your own triangles. Overlay surfaces still use Kiln's stock pass.
  A picture on a creature's or prop's shared game material remains in the service page's Held table.
- **No overlay feedback.** A world capture precedes overlay surfaces. It may include models drawn in the game frame: a
  model that shows the world appears in the next picture with the one before it.
