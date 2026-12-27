# Camera control

Since mod API **0.2.17**, `Kiln.Camera` wraps the new, size-tagged `kiln.camera` v1 table.
Mods use Kiln's player ids and typed camera requests, never game functions, addresses, or component offsets.

## Maintained stock Mode

On the server world's tick thread, call `Camera.SetMode(player, mode, duration, transition, priority)` or
`Camera.Set(player, new CameraOverride(Mode: ..., InputPolicy: CameraInputPolicy.StockMode))`.
`camera.server_mode` requires world lifecycle, owner cleanup, the connected-player snapshot, and tracked writes.
Kiln declares its own write access; a calling mod needs no low-level `writes` manifest entry.
If the declaration is refused or the tracked-write program is not running, `camera.server_mode` reports unavailable
with a `faulted` reason instead of accepting a request that cannot complete.

One tracked three-byte camera-control write runs per held player per server step, after the game's conflicting
writer. The player's connection handle and join step distinguish a new incarnation. The first successful write,
including an already-matching `Unchanged` result, starts the lease's monotonic clock. Pausing simulation does not
pause that clock; an expired lease cannot write on resume. This reaches vanilla clients without a Kiln handshake.
Only the stock first-person mode (`PlayerCameraBuildingFirstPerson`, mode 34) has been observed in the real game;
other stock modes may be subject to the game's normal state restrictions.

`Camera.Update` is a complete replacement. `Preserve` retains the original timeline; `Restart` starts a new one at
the first successful replacement write. A same-owner Apply refuses `AlreadyOwned`; another owner's equal or lower
priority refuses `Busy`. A higher-priority request keeps the previous lease until it can commit, then emits the
old `Ended(Superseded)` before the new `Applied`.

`Camera.End` invalidates the lease before cancelling its pending write. The next stock writer determines the
hand-back; Kiln never restores a saved boot-time camera. Ending a known terminal lease succeeds with `AlreadyEnded`
and no duplicate change event. Player departure, incarnation change, expiry, owner retirement, and world loss stop
maintenance. Queued callbacks retain their own lifetime token and reject invalidated work before touching bytes.

## Results, events, and limits

The task completes after acceptance, not inline with the call. Mode success is **ServerState**, not a visual ACK or
a claim that the client drew it. Ordinary Mode completions and `Camera.Changed` run on SERVER Pre (local visual
completions on CLIENT Pre), completion before the operation's change event. Terminal `WorldStopped` may arrive on the destroying thread and must not access the game.
A retiring author receives no new callbacks; live observers can still receive its terminal change event.
Camera writes must come from mod code: native owner 0 and managed calls outside a mod are refused.
The owner-retiring observer closes that owner's callback gate before cleanup; off-thread retirement waits outside
locks for in-flight callbacks (bounded to 2 seconds, logged and retained rather than freed on timeout). Self-retirement
does not wait on its own callback. This camera-specific barrier deliberately differs from the generic observer's
non-waiting guidance. No author callback runs in a render hook.

Bad arguments throw `ArgumentException`; the wrong world's thread throws `InvalidOperationException`; missing
capabilities throw `KilnUnavailableException` naming the required row. Valid current-state refusals return
`CameraResult.Ok == false` with a stable `CameraReason`. Request durations are whole milliseconds, 1–120,000
(default 10 seconds), priority is -1000–1000, Mode blend times must be zero, and the transition enum chooses stock
blending. The native model admits at most 64 pending operations, 16 players held in stock Mode and 16 players with a
server's visual (`Camera.Set`) at once.

## The rendered camera: GetVisual, Project, LookAt

On a client, `Camera.GetVisual()` (`camera.rendered_snapshot`, any thread) reads the latest main view after shake,
extra rotation and overrides. It includes field of view, aspect and clip planes, without anti-aliasing jitter,
lens distortion or motion blur. Kiln copies values once per selection as the live world's renderer prepares the frame.
`TargetSampleStep` identifies the client step that supplied the positions. The read never waits. It returns
`Ok == false` with `SnapshotBusy` during a write, `SnapshotStale` after 250 ms, or `NoCameraFrame` if the world
has stopped, has no frame yet or uses an unsupported view (scale, a non-unit rotation or a field of view outside
0.01 to π − 0.01 radians).

`Render.Camera` uses the preceding present's view if at most 500 ms old, otherwise the input camera.
Check `Valid`. Distance comes from input or is zero on a rendered view without fresh input. The camera and
recorder count frames independently. To identify the camera of a picture, use
[`RenderTexture.CaptureAtRevision`](scene-textures-and-surfaces.md#camera-photos-since-10)
with your active local VisualOnly lease. Read the stamp on `ReadCameraPhoto().Picture`
after the request reaches `Ready`.

`CameraVisualSnapshot.Project(point, viewportOrigin, viewportSize)` puts a world point on that frame's screen.
The point must be strictly beyond the near plane and at or before the far plane. Within that depth range it keeps
its pixel even outside the rectangle, unless the coordinates overflow a float. `OnScreen` includes all four
geometric edges before rounding the returned `Vector2`. `CameraPose.LookAt(position, target, up)` builds an
orientation whose +Z looks at `target`, with `up` corrected to be square to it. A target closer than 0.0001 m or
an up vector along the view throws `ArgumentException`. Both helpers are pure and available since mod API 0.2.17.

### Pick a pixel in the rendered view

`CameraVisualSnapshot.PickRay(pixel, viewportOrigin, viewportSize)` returns a `CameraPickRay?` through the
cursor. For a top-down building view, use the snapshot of the frame that showed the local override. The player's
aim and the 2D map can point elsewhere. Like `Project`, this works on copied values on any thread, even offline.
It never reads or moves a live camera, changes aim, loads terrain, performs a query or grants edit access.

- Supply all three `Vector2` values in the same surface pixels, X right and Y down. Use the top-left corner and
  size of the **picture**, excluding bars. For a 1920 × 800 picture centred on a 1920 × 1080 surface, pass
  `(0, 140)` and `(1920, 800)`. `RenderFrameEvent.Width`/`Height` and `UiDraw.Pointer` are already in overlay
  surface pixels: do not multiply them by `RenderFrameEvent.Scale`. Convert logical UI coordinates into surface
  pixels once, including any offset. Add `(0.5, 0.5)` to integer pixel indices for their centres. Pass continuous
  cursor coordinates and `Project` pixels unchanged.
- The view starts at its left and top edges and stops just before its right and bottom edges. A pixel outside
  returns `null`, including a point rounded onto the right or bottom edge by `Project`. Never clamp a bar click.
- Both helpers describe **perspective** frames only (no orthographic projection; use the map canvas API for the
  2D map) and use the snapshot's vertical field of view in degrees and its own width-to-height ratio, even
  when the picture is stretched. Camera axes are +X right, +Y up and +Z forward. The lens is unjittered.
  Non-finite coordinates, size components outside `(0, 32768]`, or an invalid pose or lens (including zero or
  negative field of view) throw `ArgumentException` even for an outside pixel. Both require a finite position,
  rotation length squared within 0.01 of 1 (normalized before use), vertical angle in `[0.01, π − 0.01]` radians,
  aspect in `[0.05, 20]` and finite planes with `0 < NearPlane < FarPlane`.
- `Origin` is the eye in world metres. `Direction` is a unit offset stored as a double-precision `WorldPosition`.
  `ray.At(d)` computes `Origin + d × Direction` without clipping. The visible interval is
  `ray.NearMetres < d && d <= ray.FarMetres`. Each plane's forward depth is divided by the forward component
  of the unit ray, so both distances grow toward the corners. `Project` reports forward depth in `DepthMetres`.

### Hand a building preview to the server tick

Sample the cursor and actual picture rectangle together in the render callback. Read the visual snapshot on
both sides of that sample and discard it if the camera frame or world changed. Overlay frame counts and
`TargetSampleStep` have separate clocks. Compare `Frame` only with a camera frame in the same `SessionGeneration`.
`Age` is fixed at read time. A cached snapshot keeps producing the same ray after a resize or disconnect.

This Shaper-style example previews the first 64 metres past the near plane in a **hosted** world, in realm 0.
Use `Camera`, `Client` and `Queries` in `KilnServices`. Supply a synchronous `readCursor` and a thread-safe
`stillCurrent` that checks a request number. Invalidate it on a newer request, cursor or viewport change,
camera movement or lens change, world or session change, loss of camera ownership or focus, menu entry and mode
exit. Clear the old preview at invalidation, and drop replies whenever `Current()` is false so an older reply
never clears a newer preview. `report(hit, reason)` receives `(position, null)` for a visible voxel hit,
`(null, null)` for a clear segment, and `(null, reason)` when terrain is unknown (`NotLoaded`, `BudgetExceeded`,
or unavailable queries). Only copy values across threads.

```csharp
static void QueuePreview(ModContext context,
    Func<(Vector2 Pixel, Vector2 Origin, Vector2 Size)> readCursor,
    Func<bool> stillCurrent, Action<WorldPosition?, string?> report)
{
    static CameraVisualSnapshot? ReadView()
    {
        try { return Camera.GetVisual() is { Ok: true } result ? result.Snapshot : null; }
        catch (KilnUnavailableException) { return null; }
    }

    if (!Client.IsHosting || ReadView() is not { } view) return;
    var server = Client.ServerWorldSession;
    if (server == 0) return;
    var (pixel, origin, size) = readCursor();
    if (!float.IsFinite(pixel.X) || !float.IsFinite(pixel.Y) ||
        !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) ||
        !(size.X > 0 && size.X <= 32768 && size.Y > 0 && size.Y <= 32768))
        return; // minimized or resizing window; avoid throwing in a render callback
    if (view.PickRay(pixel, origin, size) is not { } ray) return;

    bool Current() => stillCurrent() && Client.IsHosting &&
        Client.ServerWorldSession == server &&
        Client.ClientWorldSession == ray.SessionGeneration &&
        ReadView() is { } now && now.SessionGeneration == ray.SessionGeneration &&
        now.Frame == ray.Frame;

    if (!Current()) return; // a new frame during sampling invalidates this cursor
    context.Scheduler.Post(() =>
    {
        if (!Current()) return;
        var end = Math.Min(ray.FarMetres, ray.NearMetres + 64);
        VoxelRayResult result;
        try { result = Queries.RaycastVoxels(ray.At(ray.NearMetres), ray.At(end)); }
        catch (KilnUnavailableException)
        {
            Client.Post(() => { if (Current()) report(null, "Unavailable"); });
            return;
        }
        catch (ArgumentException)
        {
            Client.Post(() => { if (Current()) report(null, null); }); // endpoints coincided at game precision
            return;
        }
        if (!result.Ok)
        {
            var reason = result.Reason ?? "Unavailable";
            Client.Post(() => { if (Current()) report(null, reason); });
            return;
        }
        WorldPosition? hit = result.Hit is { } h && h.Distance > 0 &&
            view.Project(h.Position, origin, size).WithinDepth ? h.Position : null;
        Client.Post(() => { if (Current()) report(hit, null); });
    });
}
```

Here the start is on the near plane, so a hit at distance zero is excluded. This strict example drops a reply
even if just one camera frame elapsed. Resample for a new preview. In a continuous preview where rendering runs
faster than the server tick, keep same-frame cursor/snapshot pairing when sampling, coalesce requests, and accept
a reply after confirming the same camera pose, lens, cursor, viewport, world sessions and selection against a
fresh sample. The [voxel query](queries.md) runs between server steps and sees terrain and building voxels.
Respect its shared budget and `Queries.MaxRayLength` per segment; for multi-segment overhead picks (such as from
300 m up), step each segment slightly below `Queries.MaxRayLength` (for example 250 m) so float narrowing at
multi-kilometre coordinates cannot round a 256 m segment over the limit. A failed query, including `NotLoaded`,
leaves the result unknown. Only a successful query with no hit proves that segment clear.

A joined client sends a request to the server mod through its own channel. Bind it to the connected player
and current server world, validate the segment and permissions on the server, and match replies to pending
requests on the client. Client and server session counters are independent. Recheck reach from the character,
protection and the entire edit on the server before any write. A visible surface only supplies a preview.

## The local visual camera: SetLocal

On a game client, `Camera.SetLocal(request)` (the client world's thread) sets a camera for this client's
own player: a keyed `Path` (`camera.local_pose`) or a follow `Profile` (`camera.local_profile`) or neither, plus a
`Lens` (`camera.local_fov`) and/or a `Shake` (`camera.local_shake`); a lens alone needs only `camera.local_fov`. Kiln writes it in one place, the renderer's camera selection: the selected pose's position and
rotation (its scale stays the game's) and/or the field of view the game is about to store. With the default
`InputPolicy.VisualOnly` the player's input camera, aim, the game's camera object and every component stay as they are,
so movement, aim and `Render.Camera` do not change; `AimToo` (below) also moves the input camera. A request is `Ok`
(`ClientFrame`) only after a frame showed it; the native completion names that frame,
and the managed result identifies its lease and confirmed revision. When something
after Kiln changes the frame (another camera writer), the request ends with `FrameFault` and `MayHaveApplied`; with
no confirming frame within 1 s it is `NoCameraFrame` (`MayHaveApplied` when one may have been drawn). An
authored camera can clip terrain and buildings, except a follow profile that asks to
[come closer](#a-follow-camera-that-stays-out-of-rock-closer) instead.

### AimToo and the player’s input camera

Use `InputPolicy = CameraInputPolicy.AimToo` on a visual request to carry the displayed position and rotation
into the local player’s input. A path, a follow profile and a shake can all move the pose. A lens alone has no
pose to copy and completes on frame confirmation alone. Stock mode locks still use `StockMode`.

What only sways the picture stays out of the input: a profile's lean (`Tilt`), its tremble (`TrembleMetres`) and the pushes of
`Camera.Kick`. The input gets the same view without them, so a bow does not wander while the picture leans. A shake, a camera
that comes closer and the point ahead of a fast target are part of the view and go along.

`SetLocal` with `AimToo` needs `camera.local_aim`. A server can request the same policy through `Set` if the player’s Kiln
client offers `LocalAim`. That client handles the request under its usual lease and priority rules. An older
client that offers only visual parts can still handle `VisualOnly`. The server has no direct write to a player’s
input. Kiln leaves the input camera’s distance, field of view, aspect and clip planes alone. It changes no
bindings, movement axes, button presses, tool checks, interaction permissions, physical reach or server validation.

For a pose, an `Ok` apply or update with `CameraCommitScope.ClientFrame` requires all three steps.

1. The client captures a valid frame matching the requested view. At client Pre the newest confirmed pose goes
   into kiln.client’s mailbox. Accepting it there leaves the request pending.
2. At a later local input visit, kiln.rules checks the original camera. kiln.client runs the game, skill and
   building consumers, then rechecks the selected player and session. The writer’s world must also match the
   current client world before Kiln writes the pose.
3. At the same step’s input message copy point, Kiln checks the record, player, session and exact pose bytes.
   The next client Pre can now confirm that revision and identify the frame it used. A foreign replacement,
   failed copy or missing confirmation cannot produce a successful apply. A frame may already have been visible
   on a refusal with `MayHaveApplied`. This includes a shown request interrupted by `End`, a world stop or
   the previous lease expiring while the update still waits for input. The flag also covers a switch
   out of `AimToo` if the replacement may already have drawn. On the server, cancelling a request
   into or out of `AimToo` after handing it to the transport sets `MayHaveApplied` while the server
   still awaits the answer. Cancelling before handoff leaves the flag clear.

The writer normally runs before client Pre, so the input trails the displayed view. There is no fixed frame
count. A busy mailbox skips a write. Focus loss alone does not tell you whether the game ran its writer. Some
menus allow input visits, while blocked input can skip the writer and copy an old record. The existing message
guard restores the original pose before a later step repeats that record, provided the bytes are still Kiln’s.
Each pose expires after 250 ms or at the lease deadline, whichever comes first. A pending pose also expires at
the one-second confirmation deadline. Even a `Restart` update needs matching input before the current lease
expires. Once the update commits, its own timeline applies. A new frame can refresh an active lease.

End (after any blend), expiry, a switch to `VisualOnly`, a superseding lease, a lost capability or a fault
withdraws the pose. A mount mod can call `End` on dismount. Owner retirement withdraws the local mailbox before
the next Pre drops the lease. Cleanup runs only on a matching input record, respects other writers and retries
a failed restore when the game presents that record again. World stop forgets the old record. A new session
or generation cannot confirm an earlier request.

These checks stop at the client’s message copy point. Screen projection uses the displayed frame. To check
what reached the simulation, read `Player.Aim` in the appropriate world. It prefers server input and can
report prediction for the joined client’s own player. An all-zero camera position yields no sample there.
A successful camera request alone cannot establish that the game sent the message, that prediction or the
server used it, or that a crosshair, interaction or hit followed the view. Those outcomes and possible camera
feedback still need a game check.

Times run on the process's monotonic clock (pausing the simulation does not pause them). T0 is the first frame that
showed the lease; it ends at T0 + `Duration` and the next frame is the game's own. Path keys: positions in straight
lines, rotations the short way round, keyed lenses linear in degrees; before the first key and after the last the
camera holds that key; no splines, no looping. `Update` replaces the whole request: `Preserve` evaluates the new one at
the time already elapsed (refused `ExpiredUpdate` when no time is left, `InsufficientLifetime` when less is left than
the new blends, and the old revision stays), `Restart` starts a new T0. Blends use smoothstep: `CameraBlend.In` from what
was on screen (the game's view on a fresh request, the previous visual on an update or a takeover), `CameraBlend.Out` over
the duration's last part toward the game's fresh view; `Camera.End` blends the last shown view out to the game's view
and completes after that. Parts a replacement drops go back to the game's view at once.

A follow `Profile` follows `Follow` (`EntityId.None`: the local player) at `Distance` metres from a pivot `OffsetLocal`
metres away in the target's axes and `OffsetWorldY` metres up. The metres are absolute: not added to the game's own
distance and not scaled with the target. `FreeOrbit` keeps the game's orientation (the player keeps turning the view),
`FollowHeading` takes the target's upright heading (yaw only: a banking or climbing target does not tilt the view)
turned by `Rotation`, `FixedWorld` uses `Rotation` as it is. Each frame Kiln reads the target's interpolated render
transform after the simulation step; only when that read fails does it use the copy taken before the last completed
client step. It never extrapolates. A target the client world does not have is refused `TargetUnavailable` (so is a
heading camera whose target points straight up or down on its first frame); one that disappears later ends the lease
`TargetLost`, one with neither a frame's read nor a step's copy for 250 ms `SafetyRejected`.
While a follow camera blends in or out, what it blends from or to moves along with its target (since
0.2.0-dev.33.28): a camera behind a target at 45 m/s starts at its distance and stays there. The blend starts from where
the last picture stood relative to the target, so nothing jumps; a target that is gone leaves the view where it was.

A `Shake` moves the camera without turning it, in the camera's own axes, never further than `AmplitudeMetres`; equal
seeds give equal shakes whatever the frame rate, `Falloff` fades it over the duration's last part, and `End` stops it.

### A follow camera that stays out of rock: Closer

Since 0.2.0-dev.33.28 (experimental, `KILNX038`), a profile with `Collision = CameraCollisionPolicy.Closer` never stands
in terrain or a building. Where it is tight, the camera comes closer to the point it turns around (the pivot: the
target plus the two offsets) along the line of sight, and goes back when there is room. It works in all three rotation
modes, with `Camera.SetLocal` and, from a server, with `Camera.Set`: the player's own client looks at its own terrain in
every frame.

```csharp
var profile = new CameraProfile(horse, Distance: 8, OffsetLocal: Vector3.Zero, OffsetWorldY: 2,
    Collision: CameraCollisionPolicy.Closer)
{
    // the numbers below are the defaults: leave Closer out to get them
    Closer = new CameraCloser { BallMetres = 0.3f, LeastMetres = 1.5f, In = TimeSpan.FromMilliseconds(50), Out = TimeSpan.FromMilliseconds(600) },
};
var result = await Camera.Set(rider, new CameraOverride(Profile: profile, Duration: TimeSpan.FromSeconds(120)));
```

- **How it looks.** A ball of `BallMetres` goes from the pivot toward the camera's place, and the camera stops where the
  ball touches. It comes closer within `In`; when it would stand in rock before that, it is out of it in the same frame.
  It goes back within `Out`, starting and ending softly. A pole that passes between target and camera pulls the camera in
  for as long as it is there.
- **`LeastMetres`** keeps the camera from sitting in the target's neck: behind a thin obstacle it stays at that distance
  even though the obstacle is then in the view. It gives way when the place at that distance is in rock too.
- **The pivot in rock or behind it** (a roof right over the rider's head, an offset to the side with a wall in between):
  the pivot stops on the way from the target to where the profile puts it, before the first rock, and the camera moves
  along with it. Under a low ceiling and seen from above it comes as far down as `LeastMetres` needs. It goes back within
  `Out`, and only when there is room behind the camera's new place too: leaving a low cave, the camera stays low until
  the roof is behind it.
- **What is in the way:** terrain and building blocks. Not in the way: water, creatures, riders, players, and props
  (trees, doors, furniture). Ground the client has not loaded yet is not in the way either.
- **A target all in rock** gets the camera where the profile puts it: there is no clear place to hold it at.
- **What it does right now:** `Camera.GetVisual().Snapshot.HeldCloserMetres` is how many metres nearer than asked the
  camera of that frame stands; 0 when nothing holds it.
- **A client that cannot do it** (a Kiln before 0.2.0-dev.33.28, or the row `camera.local_closer` is off) shows the
  profile as with `CameraCollisionPolicy.None`, and the request is `Ok`. `Camera.GetCapabilities(CameraEndpoint.Remote,
  player)` has `CameraCapability.LocalCloser` when this player's game does it.

### A follow camera that goes by its target's flight: BySpeed, Lead

Since 0.2.0-dev.33.28 (experimental, `KILNX038`), a profile can say once how the view goes along with its target's own
movement. The player's client works it out in every frame, so nothing has to arrive in time: one `Camera.Set` for the
whole flight is enough. The view's direction stays the player's, whatever the target does.

```csharp
var air = new CameraProfile(flyer, Distance: 8, OffsetLocal: Vector3.Zero, OffsetWorldY: 2,
    Collision: CameraCollisionPolicy.Closer)
{
    // metres a second, metres added to the distance, degrees added to the view
    BySpeed = [new(0, -1), new(20), new(45, 2.5f, 14)],
    SpeedEase = TimeSpan.FromMilliseconds(600),
    Lead = new CameraLead { Seconds = 0.12f, MostMetres = 4, Ease = TimeSpan.FromMilliseconds(800) },
};
var result = await Camera.Set(rider, new CameraOverride(Profile: air, Duration: TimeSpan.FromSeconds(120)));
```

- **`BySpeed`:** up to 16 rows with rising speeds. Between two rows the camera goes in a straight line; below the first
  and above the last one that row holds. The metres are added to `Distance` (never below 0), the degrees to the
  request's `Lens` or to the game's own field of view (never outside 1 to 179).
  Keep the rows in one list of your own (`static readonly`): two profiles with equal rows in different lists are not equal,
  so a mod that updates only when its profile has changed would update in every step.
- **`Lead`:** the point the camera turns around moves by the target's velocity times `Seconds`, at most `MostMetres`:
  the ground comes into the picture in a dive, the sky in a climb, the inside of a turn in a turn.
- **Every ease means the same:** after about that time a change has arrived (95 % of it), softly at both ends; zero is
  at once. `CameraCloser.Out` counts the same way.
- **The speed** is the target's own, all three directions together. The client takes it from the places it draws the
  target at, in every frame, and smooths it over about 0.1 s, so it is right for anything a profile can follow and has no
  steps between two updates from the server. A camera that has just begun knows no speed: it starts as at 0 and eases
  from there (`CameraBlend.In` hides that).
- **`OffsetLocal` names the point whose speed counts:** the target's place plus `OffsetLocal`, turned with the target. A
  target's place is at its feet; a creature that rolls about its middle swings them round in a circle, and a profile
  with `OffsetLocal.Y` at the height of that middle sees it fly straight on. `OffsetWorldY` and the lead don't count.
- **A target that is put somewhere else** (a teleport) did not fly there: the camera goes along in the same frame, and
  the speed stays what it was. A jump of less than 2 m counts as movement: then the view gives by some centimetres.
- **With `Closer`,** the lead never puts the turning point on the other side of a wall or a roof.
- **Together with blends:** a camera that takes over with a blend, `Camera.Update` and `Camera.End` start from what the
  view is right then, the field of view too. Two cameras on the same target go on from the same speed.
- **What it does right now:** `Camera.GetVisual().Snapshot.TargetSpeed` is the speed the camera of that frame went by.
- **A client that cannot do it** (a Kiln before 0.2.0-dev.33.28, or the row `camera.local_motion` is off) shows the
  profile without these parts, and the request is `Ok`. `Camera.GetCapabilities(CameraEndpoint.Remote, player)` has
  `CameraCapability.LocalMotion` when this player's game does it.

### Leaning into a turn, trembling, and a push: Tilt, TrembleMetres, Kick

Since 0.2.0-dev.33.28 (experimental, `KILNX038`). The first two belong to the profile and are worked out in every frame like
the ones above; the third is a call for one moment.

```csharp
var fast = air with
{
    BySpeed = [new(0, -1), new(20), new(40, 2, 11), new(45, 2.5f, 14) { TrembleMetres = 0.03f }],
    Tilt = new CameraTilt { DegreesPerTurnRate = 4f / 90, MostDegrees = 5, Ease = TimeSpan.FromMilliseconds(350) },
};
await Camera.Update(lease, new CameraOverride(Profile: fast, Duration: TimeSpan.FromSeconds(120)), CameraUpdateTiming.Restart);

// a wing beat: 6 cm down in 90 ms, back in 260 ms
var push = Camera.Kick(lease, new Vector3(0, -0.06f, 0), TimeSpan.FromMilliseconds(90), TimeSpan.FromMilliseconds(260));
```

- **`Tilt`** leans the picture to the inside of the turn, `DegreesPerTurnRate` degrees for each degree a second the target's
  heading turns (seen from above), at most `MostDegrees`. The target's own lean never counts: a barrel roll leans nothing, and
  neither does a loop, over whose top the heading points the other way at once. Where the target flies steeply up or down
  its heading says little, so the turn counts less there, and not at all when it is nearly vertical. A player who looks at the
  target from the side sees less of it, from the front it leans the other way: always into the turn.
- **`TrembleMetres`** is a column of `BySpeed` like the metres and the degrees: between two rows it grows in a straight line.
  The camera moves in its own axes, never further than that from its place, `CameraProfile.TrembleHz` times a second (9
  unless set), and does not turn.
- **`Camera.Kick(lease, metres, rises, falls)`** pushes the view once, in the camera's own axes (+X, +Y up, +Z forward), and is
  over by itself. It changes neither the lease nor its clock, and an `Update` leaves it running; when the lease ends, its
  pushes end with it. Several add up. It works on a lease of any visual kind, also one with only a lens, from the server
  (`Set`) and on the client (`SetLocal`), on the thread of the lease's world as `Update`.
- **A push from the server is sent once.** Nothing answers it and nothing sends it again: `Ok` says it is on its way, and it
  begins in the frame the player's game gets it. The answer comes at once, without a task: `Busy` (16 run on that camera),
  `RateLimit` (more than 10 a second to one player, 16 at once), `UnknownLease` (the lease has ended or was not applied
  yet), `ClientCapability` (that player's Kiln does not know it).
- **`Closer` holds for these three too:** a camera that is pushed or trembles toward a wall ends before it. Without `Closer` a push
  of metres can put it into rock.
- **What they do right now:** `Camera.GetVisual().Snapshot` has `TargetTurnRate` (degrees a second), `TiltDegrees` and
  `KickMetres`; `Pose` holds all of it already.
- **A client that cannot do it** shows the profile without the lean and the tremble, and the request is `Ok`:
  `CameraCapability.LocalTilt` says so before; `CameraCapability.LocalKick` is the push.

Limits: there is no distance from the player. A key or a camera position Kiln derives may be anywhere inside the world
bound, ±1,000,000 m on each axis. A path, a shake and a lens read no position of the player and run on the clock alone,
through a hitch too; only a follow profile reads one, its target's, copied each client step. A camera that would leave the
world bound, or is not a finite view, is refused `Bounds` before the first frame and ends the lease `SafetyRejected` after
it. Kiln leaves the game's view alone when it is one v1 does not take (a scaled camera, a lens outside 0.01 to pi - 0.01
rad). A write that faults turns visual writes off for the rest of the client world (the rows say so). Since mod API
0.2.17; the distance bound went in 0.2.0-dev.31.25 (until then every key and derived position had to stay within 250 m
of the local player, and a path, profile or shake needed the player's copy no older than 250 ms).

### A camera far from the player

With `VisualOnly`, a far camera shows the world as the game has it around the player's character.
`AimToo` also changes the input pose. Its effect on streaming has not been tested in a game.

- **What the server sends.** The server streams to each player around their focus (`PlayerFocus`): the character's
  position, or the game's own free camera or build-mode spark while one is used. `VisualOnly` leaves the reported input
  camera alone. Creatures, other players, dropped items and other entities can be missing far from the character
  if the server only sends them to nearby players.
- **What the client draws.** Distant objects can appear coarser, and detail the game loads as the view moves
  can come in late. A local lease can set [clip planes](#clip-planes-on-this-client-since-10).
  Moving the far plane out does not load missing detail. The Shroud's fog, sound and the HUD stay the player's.
- **What that means for a mod.** A view over the player's own surroundings works: a top-down view of the whole base
  from 300 m up, a cutscene that sweeps around the camp, a mount framed from far behind. For a place kilometres away, move
  the player there first (a teleport) if the view must show its creatures and props.

Not yet seen in a real game: how far from the character the game streams and draws at full detail.

## A server's visual for a player's client (`Camera.Set`)

`Camera.Set(player, request)` with visual parts (no `Mode`) asks one player's client to set its camera from the
server world. It needs `camera.remote`: Kiln.Camera binds its transport bridge at Kiln's first service tick (outside any
mod, so no mod owns or unloads it), opens the channel `kiln.camera` version 1 (not required: vanilla and older clients
still join; at most 16384 bytes a message) and turns the row on. Per player:

- **A guest whose client runs Kiln** gets the request over `kiln.camera`: its client says Hello with the local part rows
  it has, the server answers Welcome with a binding token, and each Apply, Update and End carries that binding, the
  lease and its revision. `Ok` comes only when a frame of that client was drawn with it (`CameraCommitScope.ClientFrame`,
  `Camera.Changed`'s `Frame` is the client's). A pose with `AimToo` also needs that client's matching input at the
  message copy point. No answer within 3 s (two resends of the same request) is
  `TransportTimeout` with `MayHaveApplied`, and the client is told to let go: a timed-out apply never becomes a lease (end
  it anyway if you keep its number), a timed-out update ends its lease `TransportTimeout` (`Changed` `Ended`), so the
  player's camera is free again. An `End` goes ahead of a request still waiting for its answer. That request is refused
  `Cancelled`, with `MayHaveApplied` if it was already sent. If it was an apply for another lease, the client is told to
  let go of that lease too. The client lets go by itself at the lease's duration, when the
  server's heartbeat is missing for 3 s, and when the connection or a world ends. A repeated copy of the same
  heartbeat cannot extend that deadline. Nor does a heartbeat that names only a replacement, waiting or refused,
  extend it for the lease the client still holds. While the server waits for a replacement's reply, heartbeats keep
  the current lease alive if every copy of the request is lost. Their serial is lower than the replacement's,
  so a client that already switched keeps its new view. Once a later heartbeat confirms withdrawal, a
  delayed copy of the withdrawn request cannot start it again. Either the client's end notice or the
  replacement's successful acknowledgement retires the old route. If a heartbeat still names a
  recently ended revision, the client repeats its end notice. If that notice arrives before the
  acknowledgement, the server waits for the matching frame result before reporting the confirmed
  revision and its end. An end notice alone cannot confirm a frame.
  The client reports its own end, including `AuthorityTimeout` when heartbeats stop on a live connection.
  A delivered notice raises `Changed` `Ended` with the client's reason. If the client's reports no longer name the
  lease and no notice arrives within 3 s, the server ends it as `AuthorityTimeout` too. After 3 s without any
  heartbeat the client starts its camera binding over: nothing the server sent before can act any more, the server
  ends what it still held for that player as `AuthorityTimeout`, and a request that was on its way is refused
  `PeerUnavailable` with `MayHaveApplied`, although the player is still connected. The next request works again.
  A player who leaves ends the lease `PeerDisconnected`. Kiln.Network takes up to its handshake timeout (`HandshakeTimeoutSeconds`, 20 s by
  default) to call a client vanilla; until then a request for a vanilla player is refused `Negotiation`, after it
  `RequiresKilnClient`.
- **The host's own player** uses a local queue between the server and client worlds. This needs no packet or
  handshake. Both queued requests and active leases stay tied to that player and both world sessions. A change
  to either session starts releasing the old lease on the next client step. An apply or update
  withdrawn by `End` or a timeout while still queued never starts on the client. The host's own
  `camera.local_*` rows decide. It also needs `camera.remote` because the bridge carries this route too
  and binds only when kiln.net is there (chapter 03 §4.4's host row, a deviation the coordinator accepted).
- **Refusals** (`Ok = false`, never a silent stock fallback): a vanilla client, or a Kiln without `kiln.camera`,
  `RequiresKilnClient`; a client without a part the request needs (its `camera.local_*` row is off there)
  `ClientCapability`; a client that does not finish the camera handshake within 2 s `Negotiation`; no such player
  connected `PeerUnavailable`; more than 10 requests a second (burst 16) to one player `RateLimit`; a request larger than
  the negotiated body `BodyTooLarge`; a client on a Kiln before 0.2.0-dev.31.25, for numbers past its old limits,
  `MalformedRemote` or `Bounds` ([Numeric limits](#numeric-limits-and-authored-data)).

`Camera.GetCapabilities(CameraEndpoint.Remote, player)` answers `Remote` plus the parts that player's client offered (the
host's own player: the host's local rows). A mount or cutscene that requires a part checks it there first.
No arbitrary pose, lens, follow profile, or shake is ever sent to a vanilla peer; a vanilla player only gets stock mode
locks (`SetMode`).

If the native End queue fills, the bridge retries on subsequent client steps with the same local lease and
owner, even after disconnect. An update into or out of `AimToo` waits for native confirmation or the transport
deadline. The bridge cannot cancel such an update simply by ignoring its reply.

A server's `AimToo` request also needs the player's client to offer `LocalAim` (its `camera.local_aim` row), else
`ClientCapability`. The reserved resource-profile bit is unavailable in v1.
`camera.service` means the table exists; `camera.server` and `camera.local` are managed aggregates, not substitutes
for checking every requested part. See [capability rows](caps.md).

## Entry points and capability rows

All members below are since mod API 0.2.17. SERVER and CLIENT refer to worlds, not the executable: a hosting client
has both. `Update` and `End` follow the lease's stored world, even if both worlds happen to use one OS thread.

| Entry | World / thread | Required row |
|---|---|---|
| `SetMode`, `Set` with Mode | SERVER Pre / tick thread | `camera.server_mode` |
| `Set` with visuals | SERVER Pre / tick thread | `camera.remote`; the player's client must offer the parts (else `ClientCapability`) |
| `SetLocal` | CLIENT Pre / client-world thread | Each requested `camera.local_*` part, and `camera.local_aim` for `AimToo`; Mode refuses `WrongEndpoint` |
| `Update` | Stored owning world / tick thread | `camera.service` and the replacement's part rows |
| `End` | Stored owning world / tick thread | `camera.service`; cleanup is allowed after a part turns off |
| `Kick` | Stored owning world / tick thread | `camera.service`; a local lease `camera.local_kick`, a player's client must know it (else `ClientCapability`) |
| `GetCapabilities` | Any thread | `camera.service`; bits mean feature availability, not a live frame/player |
| `GetVisual` | Client / any thread, try-lock once | `camera.rendered_snapshot` |
| `InfoOf`, `LeasesOf`, `CurrentOf` (since 1.0) | Any thread | None; null or empty where kiln.camera is older than 1.0 |
| `Changed` | Owning Pre; terminal `WorldStopped` may use the destroying thread | Event carries values only; no game access at terminal world stop |

### Numeric limits and authored data

Kiln keeps only the limits that protect the game (since 0.2.0-dev.31.25). All authored numbers are finite. Positions are
within ±1,000,000 m on each axis: the world bound, which keeps every position the renderer gets inside what the engine's
32.32 metres and its float maths handle (the map is about 10 km across); there is no distance from the player. Authored
quaternion norm squared must be within 0.001 of 1 (then normalized). A profile's absolute distance is 0 m or more and its
local and world-Y offsets are any finite metres; the camera it produces is checked against the world bound. Lens degrees
are 1–179, the whole degrees inside the 0.01 rad margin from 0 and 180 that the projection takes. A shake's amplitude
and frequency are any finite value of 0 or more: the offset is never longer than the amplitude, a frequency above half
the frame rate turns into an irregular jitter, and how strong or fast a shake may be is the mod's choice (a strong, fast
one can be hard to look at). Until 0.2.0-dev.31.24 the profile's distance was 0.25–200 m, its offsets at most 100 m, the
lens 5–160 degrees and a shake at most 0.5 m at 0.1–30 Hz, and an older Kiln client still refuses a `Camera.Set` past
those: `MalformedRemote` for a profile, lens or shake value past the old caps (its wire check reads such a request as
not one it takes), `Bounds` for a path key or a derived camera more than 250 m from its player. Either is a plain
refusal: nothing changes on that client, and a refused `Update` keeps the lease as it was. `Camera.GetCapabilities`
does not tell the two versions apart.
A path has 1–256 keys, first at 0, strictly increasing whole-millisecond times no later than its duration. Every key
has a lens or none does; keyed lenses cannot combine with a standalone lens. Blends are nonnegative whole
milliseconds with In + Out ≤ Duration. A `CameraCloser`'s metres are any finite value of 0 or more and its times whole
milliseconds of 0 or more; it is refused without `Collision: Closer`. `BySpeed` has at most 16 rows, their speeds 0 or
more and strictly rising; its other numbers, `Lead.Seconds` and `Tilt.DegreesPerTurnRate` are any finite value;
`TrembleMetres`, `TrembleHz`, `Lead.MostMetres` and `Tilt.MostDegrees` 0 or more. A push is finite and inside the world bound on
each axis, its two times whole milliseconds, together 1 ms to 120 s. Rotational shake, splines and looping are
not implemented. `AimToo` is for visual parts only: on a mode lock it is refused `InputPolicyUnsupported` (a stock
mode already moves the game's own camera and aim: use `StockMode`).

`request.ToJson()` / `CameraOverride.FromJson(...)` use camelCase properties, exact enum names, integer milliseconds, `[x,y,z]`
positions/vectors and `[x,y,z,w]` rotations. The same authored shape is described by
`schema/camera-override.schema.json`; no engine names, functions or offsets enter the request.

## Sample and offline fake

[CameraSample](../../../mods/samples/CameraSample/) is an SDK mod (since 0.2.17). Its admin command
`camera-mode` requests five seconds of stock first-person for the caller; `camera-mode-off` explicitly ends that
mod's lease. On a hosting game client, its local console commands `camera-lens`, `camera-path` and
`camera-local-off` post to `Client.Post` before touching the local camera. These local examples are not a remote
camera request from a dedicated server. The path starts from a copied final visual pose and moves two metres in
world X over two seconds. It has no collision. Every asynchronous result is checked and logged, including a lease
returned with `MayHaveApplied`, which the sample retains so it can be ended.

A lens-only request is `new CameraOverride(Lens: new CameraLens(40))`; it asks for no pose capability. The sample's
two-key path uses explicit poses/rotations and `CameraBlend` for the whole request, not per-part blending. End the
sample's current local lease before starting another (one that ended by itself, its time up or its world stopped, is
forgotten through `Camera.Changed`); owner retirement also cancels all its work on unload.
`MountFollow.cs` is the riding view of a big or flying mount (chapter 03's S9): `MountFollow.BuildFlyerProfile` turns the
mount's author-supplied bounds (scaled enclosing sphere with wings, seat height, top speed) into a height and an absolute
distance that keep the camera at least 1 m outside the body while the followed sample is at most 250 ms old. Any size of
mount is framed (since 0.2.0-dev.31.25; it used to refuse H over 100 m, D over 200 m or the camera more than 250 m from
the rider); it refuses only bounds that are not usable numbers, and never clamps. `MountView` asks it with `Camera.Set` for the rider (FollowHeading, 12° down, no collision, a 90° lens, 120 s
renewed with `Restart` every 30 s, ended before a controlled teleport and on dismount) and tries once more if the view
ends by itself while seated. The formula is the sample's, not Kiln API.

### Body orbit

`BodyFraming.Orbit` from `Kiln.Blocks` reads a [body's visual bounds](../modding/npc-blocks.md#visual-bounds). It centres a
`FreeOrbit` profile on the scaled box and places the camera far enough away for the padded enclosing sphere to fit within
the supplied view angle. The angle is the narrower of the horizontal and vertical fields of view. The defaults suit a
60-degree vertical lens in a landscape viewport. The caller can choose the angle, padding and minimum distance, and can
override any field of the returned profile.

```csharp
var profile = BodyFraming.Orbit(target, bounds, instanceScale, viewAngleDegrees: 60);
var request = new CameraOverride(Profile: profile, Lens: new CameraLens(60),
    Blend: new CameraBlend(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(200)));
```

Pass the current total uniform scale relative to the authored body. Rebuild the profile when that scale changes. The pivot
offset and distance are already absolute metres. The camera follows the target's interpolated position each frame and
falls back to the last completed client step only when that read fails. The orbit has no terrain collision unless
the caller adds it (`profile with { Collision = CameraCollisionPolicy.Closer }`). Submit the request using `Camera.SetLocal` on the client world's step or `Camera.Set` on the server
for the joined player's Kiln client. `Camera.End` blends back to the game's live view. Target loss ends the lease and
hands the view back immediately.

`KilnHarness.Camera` records accepted calls and models lease ownership, priorities, updates, End and change ordering.
`Expire`, `End`, `StopWorld` and `RefuseNext` script expiry, target/peer/capability losses, world stop and game
refusals; unloading a mod ends its leases with `OwnerRetired`. `KilnClient(player, parts)` makes a player's client a Kiln
client offering those local parts: a remote request to any other player is refused `RequiresKilnClient`, a missing part
`ClientCapability`. It answers `Camera.InfoOf`, `LeasesOf` and `CurrentOf` by the service's rules, with `Elapsed` counted
in steps (`KilnHarnessOptions.WallDeltaMs` each); an `End` removes the lease at once, so it never reads `Ending`. It does
not draw frames, run a lease out by its clock, blend, capture a snapshot or model the wire (no ACK, timeout or
negotiation). The sample tests use its real command for Mode and invoke the
loaded mod's local handlers on the harness world thread (the kit does not model `Client.Post`).

## Verification

`native/services/camera/tests/run.sh` exercises the real service entry point, ABI, lease model, and Mode backend on
a host, including absent dependencies, connected-player checks, cancellation, clocks, and lifecycle invalidation.
`mods/tests/camera-test` links the same Mode backend into a dedicated-server fixture with two real AutomatedPlayer
entities and a private fixture resolver. Its eight acceptance results are counted by Kiln.Testing. Those entities
are not authenticated clients. The fixture's clock and model epoch changes are deterministic; it does not claim to
reload the engine's world or prove what a connected player's screen displays.

The transport bridge (`camera.remote`) has native host tests (`tests/run-bridge.sh`: the binding's drain under ASan,
UBSan and TSan, and the REMOTE_VISUAL backend over the real lease model with a fake bridge), managed tests of both roles
on a fake network (`Kiln.Camera.Tests`, `BridgeHostTests`), and a dedicated-server lab: `camera-test`'s remote checks
against `camnet.py`, fake Kiln clients on kiln.net's lab transport that speak `kiln.camera` v1 (an applied request with
the client's frame, an update and an end, the client's own end, an update the client never answers, and the refusals
`ClientCapability`, `RequiresKilnClient`, `Negotiation` and `PeerUnavailable`). A real guest's game client and the
host's own route in a real hosted game have not run. The lab transport pads nothing; kiln.net's game transport pads every
frame with zeros to a multiple of 4 bytes, so a joined guest's body arrives with up to 3 zero bytes after its end. Since
0.2.0-dev.31.12 every decoder takes exactly that padding and nothing else (`CameraWire.EndsAt`, as kiln.markers'
wire); before, a joined guest refused every Welcome (58 bytes, 60 on the wire), so its binding never came up. Both ends
need 0.2.0-dev.31.12. `Kiln.Camera.Tests` runs the protocol over a padding rig (`Rig.PadLikeGameTransport`).

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Camera.Kick` → `CameraVisualSnapshot.KickMetres` on the client that shows it.
- `Camera.Set`, `Camera.SetLocal`, `Camera.SetMode`, `Camera.Update` and `Camera.End` → the `CameraResult` they answer (its `Lease`) and the `Camera.Changed` event (each lease applied, updated or ended). On the client, `Camera.GetVisual()` is the camera's pose now. The Gate's `PlayerCamera.Leases` and `LocalCamera.Leases` count the leases in force.
- The lease itself (since 1.0; any thread): `Camera.InfoOf(lease)` is a `CameraLeaseInfo`, or null when the lease is not live. It holds its
  `State` (`Pending` until the request's task completes, then `Active`, then `Ending` while `Camera.End` blends out),
  the whole `Request` in force as a `CameraOverride` (the one asked while Pending; an `Update` replaces it when its answer
  comes, `UpdatePending` until then), its `Revision`, `Elapsed` on its clock (from the apply or the last `Restart`
  update), and whose it is: `Mod` (the holding mod's id), `Mine` (the reading mod holds it) and `FromServer` (a server's
  `Camera.Set` shown on this client, no mod here). `Camera.LeasesOf(endpoint, player)` lists one camera's live leases,
  the one in force first and then the one that waits to replace it; `Camera.CurrentOf(endpoint, player)` is the one in
  force or null. Any mod's lease reads; a refused request, an ended lease and a lease of a mod that unloaded (at once,
  before kiln.camera's next step ends it) read null. Where kiln.camera is older than 1.0 every read is null or empty.
  Native: `lease_info` and `leases_of`, appended to `KilnCameraApi` (at 88 and 96; the version stays 1).

## Clip planes on this client (since 1.0)

Set both distances in metres, with a positive near distance and a larger far distance. A local lease can
also set the field of view. The usual priority, duration and owner cleanup apply. The game keeps its own
planes outside the frame, and other players keep their own views.

```csharp
var key = GateKey.World;
var near = Gate.Read(LocalCamera.Near, key);
var far = Gate.Read(LocalCamera.Far, key);
if (near < 2 && far > 2)
{
    var result = await Gate.Act(LocalCamera.Clip(key, 2, far, 5000, fov: 55)).ResultWithReceipt();
    if (!result.Ok) Log.Info($"Could not set clip planes. {result.Reason}");
}
```

The reads give the most recent rendered frame. Use the lease number in the
receipt with `LocalCamera.End` to stop early. `Camera.SetLocal` accepts the
same pair as `CameraOverride.NearPlane` and `FarPlane`. Remote requests
cannot change another player's clip planes.

## Look into a dungeon (since 1.0)

Use the player's own camera for a floor plan. On the client world's thread, put the eye above
the room, aim down and cut the roof away 2.6 metres above the floor. Here the centre lies on
a ramp that rises 15 cm per metre east. Omit `CutSlope` for a level floor.

```csharp
var centre = new WorldPosition(100, 10, 170);
var eye = new WorldPosition(centre.X, centre.Y + 40, centre.Z);
var pose = CameraPose.LookAt(eye, centre, System.Numerics.Vector3.UnitZ);
var path = new CameraPath([new CameraKey(TimeSpan.Zero, pose)]);
var request = new CameraOverride(Path: path, Lens: new CameraLens(55))
{
    CutAbove = (float)centre.Y + 2.6f,
    CutSlope = new CameraCutSlope(centre.X, centre.Z, .15f, 0),
    DetailCentre = centre
};
if (Capabilities.Is("camera.local") && Capabilities.Is("camera.local_pose") && Capabilities.Is("camera.local_fov") &&
    Capabilities.Is("camera.local_cut") && Capabilities.Is("camera.local_detail"))
{
    var result = await Camera.SetLocal(request);
    if (!result.Ok) Log.Info($"Could not show the room. {result.Reason}");
}
```

- **CutAbove** is a world Y in metres. The cut is horizontal by default, even if you tilt the camera.
  When the eye is more than 1 m above the plane, measured perpendicular to it, the cut replaces the ordinary near plane for this draw.
  Closer, at the cut or below it, you get the usual view. You can still set `NearPlane` and `FarPlane`
  together. The pair supplies the ordinary lens and the far distance used to build the cut.
  `Camera.GetVisual` and `Project` keep that lens and the same screen coordinates. A point above
  the cut can still project on screen.
- **CutSlope** requires `CutAbove`. Choose a point on the floor and supply its X and Z in metres.
  Give the height of the cut there and how many metres it rises per metre east and south.
  Negative values descend in that direction. For a label at `(x, y, z)`, hide it while the cut applies if
  `y > CutAbove + RiseX * (x - PointX) + RiseZ * (z - PointZ)`. The mod fits the slope to the floor.
  All values must be finite. Above a combined rise of 0.5 m per metre
  (`sqrt(RiseX² + RiseZ²)`) Kiln warns once per lease and still accepts the request.
- **DetailCentre** moves both terrain detail calls to one point. The ground around the character
  may get coarser. The game still decides what is loaded and may need several frames to fill a room.
  Kiln warns once per lease beyond 400 m because the room may be outside loaded terrain.
- **DetailRadius** is an optional positive minimum in metres around `DetailCentre`. The two outer
  radii grow to at least 2.6 and 3.2 times that minimum. Kiln never shrinks the game's radii.
  If you omit it, Kiln keeps the game's values nearby and raises them to at least 80, 208 and 256 m
  beyond 80 m from the player (or the usual terrain focus if the player position is unavailable).
  Panning back keeps those settings until 64 m. Keep the radius steady while panning to avoid
  expensive rebuilds. Above 120 m Kiln warns once per lease and still accepts the request.

The cut and focus switch on with the selected request. They stay fixed during a pose blend.
They switch off when you end the lease (even with a blend out), omit them in an update, lose the
view to a higher priority, unload the mod or leave the world. Read the active values with
`Camera.InfoOf`. Check `camera.local_cut` and `camera.local_detail` for support. The latter needs
both terrain calls. A 33.x client lacks the new fields. A 1.0 client can use them even with a 33.x
server. Like clip distances they are local only and cannot be sent to another player.

The main view temporarily skips a visibility test that can leave stripes on stairs under a cut.
Kiln also [adjusts voxel shading](../render.md#voxel-shading-under-a-camera-cut-since-10) at startup.
If that adjustment is missing, the cut still works. The available `camera.local_cut` row carries a note
and the first cut logs a warning. Walls, floors and lava may have flat colours. The result in a live
client, including upscalers and photos of a sloping room, still needs checking.

For JSON use `cutAbove`, an optional `"cutSlope": {"pointX":100,"pointZ":170,"riseX":0.15,"riseZ":0}`,
`detailCentre` (an array of X, Y, Z) and `detailRadius`. Gate and EMF use
`localCamera.level` (`LocalCamera.Level`) with `cutAbove`, `detailX`, `detailY`, `detailZ` and
`detailRadius`. To lean the plane supply `cutPointX`, `cutPointZ`, `cutRiseX` and `cutRiseZ` together with
`cutAbove`. The same request can include `near`, `far` and `fov`.

### Can I take a photo with the World Map open?

Yes, while the client world keeps ticking and drawing its main scene. Neither a local lease nor
a camera photo checks whether the map is open. The map covers the player's view. A
[photo](scene-textures-and-surfaces.md#camera-photos-since-10) takes the scene before the HUD.
After a successful `SetLocal`, call `texture.CaptureAtRevision(result.Lease, result.Revision)`
on a render texture you own. Keep that VisualOnly revision active until `ReadCameraPhoto()`
reports `Ready`. The area must be ready and the game must supply consecutive complete frames.
If drawing stops, the request can time out. Kiln's cut, lighting and photo with the map open
still need a real client check.
