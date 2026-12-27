// SPDX-License-Identifier: MIT
// Kiln.Camera's records and enums. Every number is the one of native/core/abi/services/kiln_camera.h.
using System.Numerics;

namespace Kiln;

/// <summary>Whose camera a request is for, and who carries it out.</summary>
public enum CameraEndpoint
{
    /// <summary>The server locks a player's stock camera mode (<see cref="Camera.SetMode"/>). Reaches vanilla clients.</summary>
    ServerMode = 1,
    /// <summary>The camera of this game client's own player (<see cref="Camera.SetLocal"/>).</summary>
    Local = 2,
    /// <summary>A camera the server asks of a player whose client runs Kiln (<see cref="Camera.Set"/>).</summary>
    Remote = 3,
}

/// <summary>What the camera service can do here; one bit per capability row <c>camera.*</c>.</summary>
[Flags]
public enum CameraCapability : ulong
{
    /// <summary>No capability: the camera service can do nothing here.</summary>
    None = 0,
    /// <summary><c>camera.server_mode</c>: a stock camera mode lock from the server.</summary>
    ServerMode = 1 << 0,
    /// <summary><c>camera.local_pose</c>: a keyed path.</summary>
    LocalPose = 1 << 1,
    /// <summary><c>camera.local_fov</c>: a lens (field of view).</summary>
    LocalFov = 1 << 2,
    /// <summary><c>camera.local_profile</c>: a follow profile.</summary>
    LocalProfile = 1 << 3,
    /// <summary><c>camera.local_shake</c>: a shake.</summary>
    LocalShake = 1 << 4,
    /// <summary><c>camera.rendered_snapshot</c>: the camera a frame was drawn with (<see cref="Camera.GetVisual"/>).</summary>
    RenderedSnapshot = 1 << 5,
    /// <summary><c>camera.remote</c>: visual requests from the server to players whose client runs Kiln.</summary>
    Remote = 1 << 6,
    /// <summary><c>camera.resource_profile</c>: reserved; never set.</summary>
    ResourceProfile = 1 << 7,
    /// <summary><c>camera.local_aim</c>: <see cref="CameraInputPolicy.AimToo"/>, the pose a frame showed carried to
    /// the player's input camera (the aim the game sends its server).</summary>
    LocalAim = 1 << 8,
    /// <summary><c>camera.local_closer</c>: a follow profile that stays out of terrain and buildings
    /// (<see cref="CameraCollisionPolicy.Closer"/>). Without it the profile works as with
    /// <see cref="CameraCollisionPolicy.None"/>. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    LocalCloser = 1 << 9,
    /// <summary><c>camera.local_motion</c>: a follow profile that goes by its target's own movement
    /// (<see cref="CameraProfile.BySpeed"/>, <see cref="CameraProfile.Lead"/>). Without it the profile works as if they were
    /// not set. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    LocalMotion = 1 << 10,
    /// <summary><c>camera.local_kick</c>: a short push of the view (<see cref="Camera.Kick"/>). Without it nothing happens, and
    /// the answer says so. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    LocalKick = 1 << 11,
    /// <summary><c>camera.local_tilt</c>: a follow profile whose picture leans into its target's turns
    /// (<see cref="CameraProfile.Tilt"/>) and trembles with its speed (<see cref="CameraSpeedRow.TrembleMetres"/>). Without it
    /// the profile works as if they were not set. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    LocalTilt = 1 << 12,
    /// <summary>The local view can hide the part of the scene above a world height (<c>camera.local_cut</c>). Since 1.0.</summary>
    LocalCut = 1 << 13,
    /// <summary>The local view can move both terrain detail centres and raise the radii (<c>camera.local_detail</c>). Since 1.0.</summary>
    LocalDetail = 1 << 14,
}

/// <summary>What a request may touch besides the picture.</summary>
public enum CameraInputPolicy
{
    /// <summary>Only what is drawn: the player's input camera and aim stay as they are. Every visual part.</summary>
    VisualOnly = 0,
    /// <summary>A stock mode lock: the game's own camera mode changes, and with it what the game derives from it.</summary>
    StockMode = 1,
    /// <summary>
    /// Copy a confirmed frame's position and rotation to the local player's input camera. Requires
    /// <see cref="CameraCapability.LocalAim"/> on the player's client. A lens alone has no pose to copy.
    /// What only sways the picture stays out of it: a profile's lean (<see cref="CameraProfile.Tilt"/>), its tremble
    /// (<see cref="CameraSpeedRow.TrembleMetres"/>) and the pushes of <see cref="Camera.Kick"/>, so a crosshair does not wander with them.
    /// A skipped input visit cannot confirm a request. See <see cref="CameraCommitScope.ClientFrame"/>.
    /// </summary>
    AimToo = 2,
}

/// <summary>Where a follow profile takes its orientation from.</summary>
public enum CameraRotationMode
{
    /// <summary>The game's own orbit: the player keeps turning the view. <see cref="CameraProfile.Rotation"/> stays identity.</summary>
    FreeOrbit = 0,
    /// <summary>The target's heading, upright (yaw only), turned by <see cref="CameraProfile.Rotation"/>.</summary>
    FollowHeading = 1,
    /// <summary><see cref="CameraProfile.Rotation"/> as a fixed world orientation.</summary>
    FixedWorld = 2,
}

/// <summary>What a follow profile's camera does with terrain and buildings in its way.</summary>
public enum CameraCollisionPolicy
{
    /// <summary>No collision: the camera goes where the request puts it, through terrain and buildings.</summary>
    None = 0,
    /// <summary>The camera never stands in terrain or a building: where it is tight it comes closer to the point it turns
    /// around, and goes back softly when there is room (<see cref="CameraProfile.Closer"/> has the numbers). Water,
    /// creatures, players and props (trees, doors, furniture) are never in the way. A client that cannot do it (no
    /// <see cref="CameraCapability.LocalCloser"/>, e.g. a Kiln before 0.2.0-dev.33.28) shows the profile as with
    /// <see cref="None"/>. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    Closer = 1,
}

/// <summary>How the game moves into a locked stock mode.</summary>
public enum CameraTransitionOverride
{
    /// <summary>The game's own transition for that mode.</summary>
    None = 0,
    /// <summary>The game's blink transition: a quick cut into the mode at its blink blend speed.</summary>
    BlinkLerpSpeed = 1,
    /// <summary>The game's smooth transition: a blend into the mode at its camera transition speed.</summary>
    CameraTransitionLerpSpeed = 2,
}

/// <summary>What <see cref="Camera.Update"/> does with the lease's clock.</summary>
public enum CameraUpdateTiming
{
    /// <summary>The lease keeps its start: the new request is evaluated at the time already elapsed.</summary>
    Preserve = 0,
    /// <summary>The lease starts again: keys, shake and duration count from the update.</summary>
    Restart = 1,
}

/// <summary>What happened to a lease (<see cref="CameraChange"/>).</summary>
public enum CameraChangeKind
{
    /// <summary>The lease took effect for the first time.</summary>
    Applied = 1,
    /// <summary>A replacement request (<see cref="Camera.Update"/>) took effect; the revision went up.</summary>
    Updated = 2,
    /// <summary>The lease ended; <see cref="CameraChange.EndReason"/> says why. It is the lease's last change.</summary>
    Ended = 3,
}

/// <summary>Why a lease ended.</summary>
public enum CameraEndReason
{
    /// <summary>Not ended (an applied or updated change).</summary>
    None = 0,
    /// <summary>Its owner ended it (<see cref="Camera.End"/>).</summary>
    Released = 1,
    /// <summary>Its duration ran out.</summary>
    Expired = 2,
    /// <summary>The entity a follow profile followed is gone.</summary>
    TargetLost = 3,
    /// <summary>The player whose camera it was left the world.</summary>
    PlayerLeft = 4,
    /// <summary>The world the lease belonged to stopped. This change may come on the thread that destroys the world: do
    /// not touch the game in it.</summary>
    WorldStopped = 5,
    /// <summary>Another owner's request with a higher priority took its place.</summary>
    Superseded = 6,
    /// <summary>A capability the lease needs turned off (a write faulted, or the player's client dropped a part).</summary>
    CapabilityLost = 7,
    /// <summary>The mod that held it was unloaded, or one of its camera callbacks faulted.</summary>
    OwnerRetired = 8,
    /// <summary>The player's client disconnected while it showed a server's visual request.</summary>
    PeerDisconnected = 9,
    /// <summary>The client stopped hearing from the server (no heartbeat for 3 seconds) and let the camera go.</summary>
    AuthorityTimeout = 10,
    /// <summary>A safety limit stopped it after it was shown: a camera that left the world bound (±1,000,000 m on each
    /// axis) or is not a finite view, the followed target's position not updated for 250 ms, or a frame that did not show
    /// what was written.</summary>
    SafetyRejected = 11,
    /// <summary>The player's client did not answer an update within 3 seconds.</summary>
    TransportTimeout = 12,
    /// <summary>Ended by its owner before it was ever applied.</summary>
    CancelledBeforeApply = 13,
}

/// <summary>Why a request was refused. Decide by this, never by the text of <see cref="CameraResult.Reason"/>.</summary>
public enum CameraReason
{
    /// <summary>No refusal.</summary>
    None = 0,
    /// <summary>Another request holds this camera with an equal or higher priority, or one is being applied.</summary>
    Busy = 1,
    /// <summary>The caller already holds this camera: use <see cref="Camera.Update"/>.</summary>
    AlreadyOwned = 2,
    /// <summary>No such lease: it never existed, has ended or is ending.</summary>
    UnknownLease = 3,
    /// <summary>The lease belongs to another owner (another mod).</summary>
    ForeignOwner = 4,
    /// <summary>The request does not fit the endpoint (a mode lock through <see cref="Camera.SetLocal"/>, another player's lease).</summary>
    WrongEndpoint = 5,
    /// <summary>The input policy does not fit the request: <see cref="CameraInputPolicy.AimToo"/> on a stock mode lock
    /// (the stock mode moves the game's own aim already: use <see cref="CameraInputPolicy.StockMode"/>).</summary>
    InputPolicyUnsupported = 6,
    /// <summary>The player's client does not run Kiln with <c>kiln.camera</c>: only a stock mode lock reaches it.</summary>
    RequiresKilnClient = 7,
    /// <summary>The player is not connected, or left before the request took effect. Also when their client heard nothing
    /// from the server for 3 seconds while the request was on its way: they are still connected, so ask again.</summary>
    PeerUnavailable = 8,
    /// <summary>The player's client has not finished the camera handshake yet (or not within 2 seconds); ask again later.</summary>
    Negotiation = 9,
    /// <summary>The entity a follow profile names is not in the client's world.</summary>
    TargetUnavailable = 10,
    /// <summary>No frame showed the request or can give a snapshot: no frame of the live client world yet, the world
    /// stopped, or the game's view is one this version does not describe.</summary>
    NoCameraFrame = 11,
    /// <summary>The world the request or lease belongs to stopped.</summary>
    StaleWorld = 12,
    /// <summary>A <see cref="CameraUpdateTiming.Preserve"/> update of a lease that has no time left.</summary>
    ExpiredUpdate = 13,
    /// <summary>Reserved: camera collision never refuses a request (<see cref="CameraCollisionPolicy"/>).</summary>
    Collision = 14,
    /// <summary>The player's client did not answer within 3 seconds; see <see cref="CameraResult.MayHaveApplied"/>.</summary>
    TransportTimeout = 15,
    /// <summary>A camera message from the other side could not be read, or its numbers are not ones the player's Kiln
    /// takes (a client before 0.2.0-dev.31.25 answers so for a profile, lens or shake past its older limits).</summary>
    MalformedRemote = 16,
    /// <summary>The camera resource is in use: the player's client could not take its camera for the request.</summary>
    ResourceBusy = 17,
    /// <summary>The frame could not be confirmed: something after Kiln changed the drawn camera, or a write faulted.</summary>
    FrameFault = 18,
    /// <summary>The snapshot was being written at that instant; ask again.</summary>
    SnapshotBusy = 19,
    /// <summary>The newest snapshot is older than 250 ms: the game is paused or not drawing.</summary>
    SnapshotStale = 20,
    /// <summary>A value is out of its range: a camera outside the world bound (±1,000,000 m on each axis) or not a finite
    /// view, a lens outside 1 to 179 degrees, a negative distance, a time out of bounds (a client before 0.2.0-dev.31.25
    /// also answers so for a key or camera more than 250 m from its player).</summary>
    Bounds = 21,
    /// <summary>Too many camera requests wait already: ask again in a later step.</summary>
    RateLimit = 22,
    /// <summary>A mode lease stays a mode lease, a visual lease a visual one: end it and set a new one.</summary>
    LeaseKind = 23,
    /// <summary>The operation was cancelled before it completed: its lease was ended or replaced, or its owner retired.</summary>
    Cancelled = 24,
    /// <summary>The player's client runs Kiln but does not offer a part the request needs (its <c>camera.local_*</c> row is off there).</summary>
    ClientCapability = 25,
    /// <summary>A <see cref="CameraUpdateTiming.Preserve"/> update has less time left than its blends need.</summary>
    InsufficientLifetime = 26,
    /// <summary>The request is larger than the message size negotiated with the player's client.</summary>
    BodyTooLarge = 27,
}

/// <summary>What an <c>Ok</c> result proves.</summary>
public enum CameraCommitScope
{
    /// <summary>Nothing is proven: the request was not carried out.</summary>
    None = 0,
    /// <summary>The server's state holds the value. A vanilla client sends no acknowledgement.</summary>
    ServerState = 1,
    /// <summary>The client's frame capture confirmed the view. For an <see cref="CameraInputPolicy.AimToo"/>
    /// apply or update that moves the pose, Kiln also wrote that pose to the local player's input and saw it
    /// intact at the same step's message copy point. This does not confirm transmission, server acceptance,
    /// prediction or a hit.</summary>
    ClientFrame = 2,
}

/// <summary>A camera request that was accepted: what <see cref="Camera.Update"/> and <see cref="Camera.End"/> take.
/// The service checks the owner and the number itself; the other fields say where the lease lives.</summary>
/// <param name="Value">The lease's number; never reused while the game runs. 0: none.</param>
/// <param name="Endpoint">Whose camera, and who carries it out.</param>
/// <param name="Player">The player whose camera it is.</param>
/// <param name="SessionGeneration">The world the lease belongs to: it ends when that world stops.</param>
public readonly record struct CameraLease(ulong Value, CameraEndpoint Endpoint, EntityId Player, uint SessionGeneration);

/// <summary>Where a camera is and where it looks: +Z of <paramref name="Rotation"/> is forward, +Y up.</summary>
/// <param name="Position">World metres.</param>
/// <param name="Rotation">A unit quaternion.</param>
public sealed partial record CameraPose(WorldPosition Position, Quaternion Rotation);

/// <summary>A field of view, alone or next to a path, profile or shake.</summary>
/// <param name="FieldOfViewDegrees">The vertical field of view, 1 to 179 degrees.</param>
public sealed record CameraLens(float FieldOfViewDegrees);

/// <summary>One key of a <see cref="CameraPath"/>.</summary>
/// <param name="At">When, from the lease's start, in whole milliseconds. The first key is at zero.</param>
/// <param name="Pose">Where the camera is then.</param>
/// <param name="FieldOfViewDegrees">The field of view then. Either every key of a path has one, or none has.</param>
public sealed record CameraKey(TimeSpan At, CameraPose Pose, float? FieldOfViewDegrees = null);

/// <summary>A camera that moves through keys (a cutscene): positions go in straight lines, orientations the short way
/// round; before the first key and after the last the camera stays on that key.</summary>
/// <param name="Keys">1 to 256 keys with rising times, anywhere within ±1,000,000 metres on each axis (no distance from
/// the player).</param>
public sealed record CameraPath(IReadOnlyList<CameraKey> Keys);

/// <summary>How a <see cref="CameraCollisionPolicy.Closer"/> camera keeps clear of terrain and buildings. A ball goes from
/// the point the camera turns around toward the camera's place, and the camera stops where the ball touches. Any finite
/// number of 0 or more is taken. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public sealed record CameraCloser
{
    /// <summary>The ball's radius in metres: how far the camera stays from rock. 0.3 m unless set.</summary>
    public float BallMetres { get; init; } = 0.3f;
    /// <summary>The camera does not come nearer to the point it turns around than this, in metres, unless its place at that
    /// distance is in rock too. 1.5 m unless set.</summary>
    public float LeastMetres { get; init; } = 1.5f;
    /// <summary>How long coming closer takes, in whole milliseconds: after that long 95 % of the way is done. It starts at once
    /// and ends softly; a camera that would stand in rock meanwhile is out of it in the same frame. 50 ms unless set.</summary>
    public TimeSpan In { get; init; } = TimeSpan.FromMilliseconds(50);
    /// <summary>How long going back takes once there is room, in whole milliseconds: after that long 95 % of the way is done. It
    /// starts and ends softly. 600 ms unless set.</summary>
    public TimeSpan Out { get; init; } = TimeSpan.FromMilliseconds(600);
}

/// <summary>What a follow camera adds at one speed of its target (<see cref="CameraProfile.BySpeed"/>). Since
/// 0.2.0-dev.33.28.</summary>
/// <param name="MetresPerSecond">The target's speed, all three directions together: 0 or more.</param>
/// <param name="AddMetres">Added to the profile's distance; negative: nearer. The distance never goes below 0.</param>
/// <param name="AddDegrees">Added to the vertical field of view (the request's <see cref="CameraLens"/>, or the game's
/// own); negative: narrower. The lens stays inside 1 to 179 degrees. Needs <see cref="CameraCapability.LocalFov"/>.</param>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public sealed record CameraSpeedRow(float MetresPerSecond, float AddMetres = 0, float AddDegrees = 0)
{
    /// <summary>How far the camera trembles at that speed, in metres: 0 or more, and never further than this from its place. It
    /// trembles <see cref="CameraProfile.TrembleHz"/> times a second in its own axes; the view's direction does not change.
    /// 0 unless set: still. Needs <see cref="CameraCapability.LocalTilt"/>. Since 0.2.0-dev.33.28.</summary>
    public float TrembleMetres { get; init; }
}

/// <summary>The point a follow camera turns around runs ahead of its target along the flight: by the target's velocity
/// times <see cref="Seconds"/>, at most <see cref="MostMetres"/>. In a dive the ground comes into the picture. The view's
/// direction does not change. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public sealed record CameraLead
{
    /// <summary>How far ahead, in seconds of flight; negative: behind. 0.12 s unless set.</summary>
    public float Seconds { get; init; } = 0.12f;
    /// <summary>Never further than this, in metres. 4 m unless set.</summary>
    public float MostMetres { get; init; } = 4f;
    /// <summary>How long a change takes, in whole milliseconds: after about this time it has arrived, softly at both ends.
    /// 800 ms unless set.</summary>
    public TimeSpan Ease { get; init; } = TimeSpan.FromMilliseconds(800);
}

/// <summary>The picture leans into the turns of a follow camera's target: by <see cref="DegreesPerTurnRate"/> for each degree
/// a second its heading turns, at most <see cref="MostDegrees"/>, always to the inside of the turn. Only the heading counts,
/// seen from above: never the target's own lean, so a barrel roll or a loop leans nothing. Seen from the side it leans less, from
/// the front the other way round. The view's direction does not change. Since 0.2.0-dev.33.28.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public sealed record CameraTilt
{
    /// <summary>Degrees of lean for each degree a second of turning; negative: to the outside. 4/90 unless set: 4 degrees when
    /// the target turns by 90 degrees a second.</summary>
    public float DegreesPerTurnRate { get; init; } = 4f / 90f;
    /// <summary>Never more than this, in degrees. 5 unless set.</summary>
    public float MostDegrees { get; init; } = 5f;
    /// <summary>How long a change takes, in whole milliseconds: after about this time it has arrived, softly at both ends.
    /// 350 ms unless set.</summary>
    public TimeSpan Ease { get; init; } = TimeSpan.FromMilliseconds(350);
}

/// <summary>A camera that follows an entity at a fixed distance.</summary>
/// <param name="Follow">The entity to follow; <see cref="EntityId.None"/>: the local player.</param>
/// <param name="Distance">Metres from the pivot to the camera, 0 or more. Not added to the game's own distance, and
/// not scaled with the target.</param>
/// <param name="OffsetLocal">The pivot's offset from the target in the target's own axes, metres.</param>
/// <param name="OffsetWorldY">The pivot's offset straight up, metres.</param>
/// <param name="RotationMode">Where the orientation comes from.</param>
/// <param name="Rotation">See <see cref="CameraRotationMode"/>; null is identity.</param>
/// <param name="Collision"><see cref="CameraCollisionPolicy.None"/>: through terrain and buildings;
/// <see cref="CameraCollisionPolicy.Closer"/>: it comes closer instead.</param>
public sealed record CameraProfile(EntityId Follow, float Distance, Vector3 OffsetLocal,
    float OffsetWorldY = 0, CameraRotationMode RotationMode = CameraRotationMode.FreeOrbit,
    Quaternion? Rotation = null, CameraCollisionPolicy Collision = CameraCollisionPolicy.None)
{
    /// <summary>Whether the profile fixes the orientation (any mode but <see cref="CameraRotationMode.FreeOrbit"/>).</summary>
    public bool LockRotation => RotationMode != CameraRotationMode.FreeOrbit;

    /// <summary>The numbers of <see cref="CameraCollisionPolicy.Closer"/>; null: its defaults. Only together with that
    /// policy. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public CameraCloser? Closer { get; init; }

    /// <summary>What the camera adds at which speed of its target: up to 16 rows with rising speeds and straight lines
    /// between them; the first row also holds below its speed, the last one above. Null: nothing, at any speed. The player's
    /// own game measures the speed in every frame, from the places it draws the target at: that of the point
    /// <see cref="OffsetLocal"/> names, so a target that rolls about that point just flies on. Profiles compare this list by
    /// reference: keep the rows in one list of your own. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public IReadOnlyList<CameraSpeedRow>? BySpeed { get; init; }

    /// <summary>How long the camera takes to follow a change of speed in <see cref="BySpeed"/>, in whole milliseconds: after
    /// about this time it has arrived, softly at both ends. 600 ms unless set. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public TimeSpan SpeedEase { get; init; } = TimeSpan.FromMilliseconds(600);

    /// <summary>The point the camera turns around runs ahead of the target; null: it stays with it. Since
    /// 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public CameraLead? Lead { get; init; }

    /// <summary>The picture leans into the target's turns; null: it stays upright. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public CameraTilt? Tilt { get; init; }

    /// <summary>How many times a second the camera trembles where a row of <see cref="BySpeed"/> says so
    /// (<see cref="CameraSpeedRow.TrembleMetres"/>): 0 or more. 9 unless set. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public float TrembleHz { get; init; } = 9f;
}

/// <summary>A shake that moves the camera without turning it. Equal seeds give equal shakes.</summary>
/// <param name="AmplitudeMetres">The largest displacement, 0 metres or more.</param>
/// <param name="FrequencyHz">0 or more.</param>
/// <param name="Falloff">The shake fades over this last part of the duration; zero: full strength until the end.</param>
/// <param name="Seed">Picks the shake's phases.</param>
public sealed record CameraShake(float AmplitudeMetres, float FrequencyHz, TimeSpan Falloff, uint Seed = 0);

/// <summary>How a visual request fades in and out, in whole milliseconds; both together at most the duration.</summary>
/// <param name="In">The fade from what was on screen to the request, from the lease's start.</param>
/// <param name="Out">The fade back to the game's own view over the duration's last part (and after <see cref="Camera.End"/>).</param>
public sealed record CameraBlend(TimeSpan In, TimeSpan Out);

/// <summary>A stock camera mode lock.</summary>
/// <param name="Mode">The game's camera mode the player is held in.</param>
/// <param name="Transition">How the game moves into it; <see cref="CameraTransitionOverride.None"/>: the mode's own transition.</param>
public sealed record CameraModeRequest(CameraMode Mode, CameraTransitionOverride Transition = CameraTransitionOverride.None);

/// <summary>How a local camera cut follows a ramp. The height at the given point is
/// <see cref="CameraOverride.CutAbove"/>. Slopes steeper than 0.5 are accepted with a warning. Since 1.0.</summary>
/// <param name="PointX">World X in metres where the cut height is given.</param>
/// <param name="PointZ">World Z in metres where the cut height is given.</param>
/// <param name="RiseX">Metres the cut rises for each metre east. Negative slopes descend east.</param>
/// <param name="RiseZ">Metres the cut rises for each metre south. Negative slopes descend south.</param>
public readonly record struct CameraCutSlope(double PointX, double PointZ, float RiseX, float RiseZ)
{
    /// <summary>Both rises in metres per metre, for a camera settings panel. Never empty.</summary>
    public string DisplayName => $"East {RiseX:G4}, south {RiseZ:G4} m/m";
}

/// <summary>
/// One camera request. Either a <see cref="Mode"/> lock alone (with <see cref="CameraInputPolicy.StockMode"/> and no
/// blend), or visual parts: a <see cref="Path"/> or a <see cref="Profile"/> or neither, plus a <see cref="Lens"/>
/// and/or a <see cref="Shake"/>. <c>new CameraOverride(Lens: new CameraLens(40))</c> changes only the field of view.
/// </summary>
/// <param name="Mode">A stock camera mode lock.</param>
/// <param name="Profile">A follow camera.</param>
/// <param name="Path">A keyed camera.</param>
/// <param name="Lens">A field of view. Not together with keys that carry their own.</param>
/// <param name="Shake">A shake on top of whatever the view is.</param>
/// <param name="Duration">How long the lease lasts, 1 ms to 120 s in whole milliseconds; zero means 10 s. Renew a
/// longer scene with <see cref="Camera.Update"/> and <see cref="CameraUpdateTiming.Restart"/>.</param>
/// <param name="Priority">-1000 to 1000. Another mod's request replaces this one only with a higher number.</param>
/// <param name="Blend">Fade in and out; null: none.</param>
/// <param name="InputPolicy">What the request may touch besides the picture.</param>
public sealed partial record CameraOverride(CameraModeRequest? Mode = null, CameraProfile? Profile = null,
    CameraPath? Path = null, CameraLens? Lens = null, CameraShake? Shake = null,
    TimeSpan Duration = default, int Priority = 0, CameraBlend? Blend = null,
    CameraInputPolicy InputPolicy = CameraInputPolicy.VisualOnly)
{
    /// <summary>Local near clip distance in metres. Set both planes or leave both to the game. Since 1.0.</summary>
    public float? NearPlane { get; init; }
    /// <summary>Local far clip distance in metres. Must exceed the positive near distance. Since 1.0.</summary>
    public float? FarPlane { get; init; }
    /// <summary>Hide the scene above this world Y in metres in the local view. Replaces the near plane while the
    /// camera is more than a metre above the cut, measured perpendicular to the plane. Since 1.0.</summary>
    public float? CutAbove { get; init; }
    /// <summary>Lean the cut through the given point. Requires <see cref="CutAbove"/>.
    /// Leave out for a horizontal plane. Since 1.0.</summary>
    public CameraCutSlope? CutSlope { get; init; }
    /// <summary>Build fine terrain around this world point for the local view. Ground near the player may get coarser.
    /// Since 1.0.</summary>
    public WorldPosition? DetailCentre { get; init; }
    /// <summary>Minimum full-detail radius in metres around <see cref="DetailCentre"/>. Must be positive.
    /// Large radii cost frames. Omit to use the local or distant default. Since 1.0.</summary>
    public float? DetailRadius { get; init; }
}

/// <summary>The answer to a camera request.</summary>
/// <param name="Ok">True when it happened: see <paramref name="CommitScope"/> for what that proves.</param>
/// <param name="Reason">Why not, in words for a log; null when <paramref name="Ok"/>.</param>
/// <param name="ReasonCode">Why not, to decide by.</param>
/// <param name="Lease">The lease. Also set on a refusal that may need <see cref="Camera.End"/>
/// (<paramref name="MayHaveApplied"/>).</param>
/// <param name="Revision">The lease's revision in force: 1 after the first apply, higher after each update.</param>
/// <param name="CommitScope">What an Ok result proves.</param>
/// <param name="MayHaveApplied">Not confirmed, but a frame may have shown it: end the lease.</param>
/// <param name="AlreadyEnded"><see cref="Camera.End"/> of a lease that had ended already; no second change event follows.</param>
public sealed record CameraResult(bool Ok, string? Reason, CameraReason ReasonCode,
    CameraLease Lease, ulong Revision, CameraCommitScope CommitScope,
    bool MayHaveApplied = false, bool AlreadyEnded = false) : IKilnResult;

/// <summary>A lease was applied, updated or ended (<see cref="Camera.Changed"/>).</summary>
/// <param name="Lease">The lease that changed.</param>
/// <param name="Revision">The lease's revision in force after the change: 1 after the first apply, higher after each update.</param>
/// <param name="Kind">Applied, updated or ended.</param>
/// <param name="EndReason">Why it ended; <see cref="CameraEndReason.None"/> unless <paramref name="Kind"/> is
/// <see cref="CameraChangeKind.Ended"/>.</param>
/// <param name="ReasonCode">The refusal or fault behind an end, to decide by; <see cref="CameraReason.None"/> when there is none.</param>
/// <param name="Reason">The same in words for a log; null when there is none.</param>
/// <param name="Frame">The client frame that showed it, when one confirmed it; else 0.</param>
public sealed record CameraChange(CameraLease Lease, ulong Revision, CameraChangeKind Kind,
    CameraEndReason EndReason, CameraReason ReasonCode, string? Reason, ulong Frame);

/// <summary>The camera a frame was drawn with: after the game's own shake and after any camera override.</summary>
/// <param name="Pose">Where the drawn camera was and where it looked.</param>
/// <param name="FieldOfViewDegrees">The frame's vertical field of view, in degrees.</param>
/// <param name="AspectRatio">The frame's width divided by its height.</param>
/// <param name="NearPlane">The distance of the near clipping plane in front of the camera, in metres.</param>
/// <param name="FarPlane">The distance of the far clipping plane in front of the camera, in metres.</param>
/// <param name="Frame">Counts the frames this was taken from.</param>
/// <param name="TargetSampleStep">The client step whose positions the frame's camera was built from.</param>
/// <param name="SessionGeneration">The client world it belongs to.</param>
/// <param name="Age">How old the snapshot was when it was read; never above 250 ms.</param>
public sealed partial record CameraVisualSnapshot(CameraPose Pose, float FieldOfViewDegrees,
    float AspectRatio, float NearPlane, float FarPlane, ulong Frame,
    ulong TargetSampleStep, uint SessionGeneration, TimeSpan Age)
{
    /// <summary>How many metres nearer than its profile asks terrain or a building held a
    /// <see cref="CameraCollisionPolicy.Closer"/> camera in this frame; 0: it stood where it was asked to. Since
    /// 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public float HeldCloserMetres { get; init; }

    /// <summary>How fast the target of its follow profile moves in this frame, as the camera sees it: metres a second, all
    /// three directions together, smoothed over about 0.1 s. 0 without a follow profile. This is the speed
    /// <see cref="CameraProfile.BySpeed"/> goes by. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public float TargetSpeed { get; init; }

    /// <summary>How fast the heading of that target turns in this frame, as the camera sees it: degrees a second, smoothed over
    /// about 0.1 s; positive: toward its own +X side. 0 without a follow profile. This is what <see cref="CameraProfile.Tilt"/>
    /// goes by. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public float TargetTurnRate { get; init; }

    /// <summary>How far <see cref="CameraProfile.Tilt"/> leans the picture in this frame, in degrees, with the sign of
    /// <see cref="TargetTurnRate"/>; 0: upright. It is part of <see cref="Pose"/> already. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public float TiltDegrees { get; init; }

    /// <summary>What <see cref="Camera.Kick"/> adds to the camera's place in this frame, in metres in the camera's own axes
    /// (+X, +Y up, +Z forward). It is part of <see cref="Pose"/> already. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public Vector3 KickMetres { get; init; }
}

/// <summary>A world point on the screen.</summary>
/// <param name="WithinDepth">Past the near plane and at or before the far plane.</param>
/// <param name="OnScreen">Inside the viewport including all four edges, before pixel rounding.</param>
/// <param name="Pixel">Where; null when it is not within depth or the number does not fit a pixel.</param>
/// <param name="DepthMetres">Metres in front of the camera (negative: behind it).</param>
/// <param name="Frame">The snapshot's frame.</param>
public sealed record CameraProjection(bool WithinDepth, bool OnScreen, Vector2? Pixel, float DepthMetres, ulong Frame);

/// <summary>A ray from a perspective camera through a pixel of the rendered frame. It contains no world query or hit.</summary>
/// <param name="Origin">The camera's position in world metres.</param>
/// <param name="Direction">Unit offset in world axes per metre along the ray, kept in double precision.</param>
/// <param name="NearMetres">Distance from the origin along the ray to the near plane, exclusive.</param>
/// <param name="FarMetres">Distance from the origin along the ray to the far plane, inclusive.</param>
/// <param name="Frame">The visual snapshot's frame number.</param>
/// <param name="SessionGeneration">The snapshot's client world session.</param>
public sealed record CameraPickRay(WorldPosition Origin, WorldPosition Direction, double NearMetres, double FarMetres,
    ulong Frame, uint SessionGeneration)
{
    /// <summary>The world point <paramref name="metres"/> along the ray from the camera, without clipping.</summary>
    /// <param name="metres">Distance along the ray from <see cref="Origin"/> in metres; may be negative or outside
    /// (<see cref="NearMetres"/>, <see cref="FarMetres"/>].</param>
    /// <returns>The world position <c>Origin + metres * Direction</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="metres"/>, the ray, or the resulting point is not finite.</exception>
    [AnyThread]
    public WorldPosition At(double metres)
    {
        if (!double.IsFinite(metres))
            throw new ArgumentException("CameraPickRay.At: the distance is not finite", nameof(metres));
        if (!CameraPose.Finite(Origin.X, Origin.Y, Origin.Z) || !CameraPose.Finite(Direction.X, Direction.Y, Direction.Z))
            throw new ArgumentException("CameraPickRay.At: the ray is not finite");
        var point = new WorldPosition(Origin.X + Direction.X * metres, Origin.Y + Direction.Y * metres, Origin.Z + Direction.Z * metres);
        if (!CameraPose.Finite(point.X, point.Y, point.Z))
            throw new ArgumentException("CameraPickRay.At: the point is not finite", nameof(metres));
        return point;
    }
}

/// <summary>The answer of <see cref="Camera.GetVisual"/>. Not Ok: there is no frame to give
/// (<see cref="CameraReason.NoCameraFrame"/>, <see cref="CameraReason.SnapshotBusy"/>, <see cref="CameraReason.SnapshotStale"/>).</summary>
/// <param name="Ok">True when <paramref name="Snapshot"/> holds a frame's camera.</param>
/// <param name="Reason">Why not, in words for a log; null when <paramref name="Ok"/>.</param>
/// <param name="ReasonCode">Why not, to decide by; <see cref="CameraReason.None"/> when <paramref name="Ok"/>.</param>
/// <param name="Snapshot">The newest frame's camera; null when not <paramref name="Ok"/>.</param>
public sealed record CameraVisualResult(bool Ok, string? Reason, CameraReason ReasonCode, CameraVisualSnapshot? Snapshot) : IKilnResult;

/// <summary>Where a live camera lease stands (<see cref="CameraLeaseInfo.State"/>). Since 1.0.</summary>
public enum CameraLeaseState
{
    /// <summary>Accepted and not decided yet: the task of <see cref="Camera.Set"/>, <see cref="Camera.SetMode"/> or
    /// <see cref="Camera.SetLocal"/> still waits. Not on screen yet; a lease of another mod in force may still hold the
    /// camera.</summary>
    Pending = 1,
    /// <summary>In force: applied and not ended.</summary>
    Active = 2,
    /// <summary><see cref="Camera.End"/> was called and the camera is being let go (a blend out). Its
    /// <see cref="CameraChangeKind.Ended"/> comes when it has been.</summary>
    Ending = 3,
}

/// <summary>One live camera lease as kiln.camera holds it now (<see cref="Camera.InfoOf"/>, <see cref="Camera.LeasesOf"/>,
/// <see cref="Camera.CurrentOf"/>): its state, the request in force and whose it is. A snapshot of values: read again
/// for a newer one. Any mod's lease reads the same; <see cref="Mine"/> and <see cref="Mod"/> tell them apart. Since 1.0.</summary>
public sealed record CameraLeaseInfo
{
    /// <summary>The lease, as <see cref="CameraResult.Lease"/> gave it. Its <see cref="CameraLease.Endpoint"/> says the
    /// kind: <see cref="CameraEndpoint.ServerMode"/> (<see cref="Camera.SetMode"/>, or <see cref="Camera.Set"/> with a
    /// <see cref="CameraOverride.Mode"/>), <see cref="CameraEndpoint.Remote"/> (<see cref="Camera.Set"/> with visual parts),
    /// <see cref="CameraEndpoint.Local"/> (<see cref="Camera.SetLocal"/>, or a server's visual request shown on this
    /// client: <see cref="FromServer"/>).</summary>
    public required CameraLease Lease { get; init; }

    /// <summary>Pending, Active or Ending.</summary>
    public CameraLeaseState State { get; init; }

    /// <summary>The whole request in force (an <see cref="Camera.Update"/> replaces it whole); while
    /// <see cref="CameraLeaseState.Pending"/>, the one asked. As kiln.camera keeps it: whole milliseconds, a zero
    /// <see cref="CameraOverride.Duration"/> as 10 s, a zero blend as null, a path's keyed lens on its keys, rotations
    /// normalized (an identity profile rotation as null). Compare <see cref="Revision"/>, not this record: a path's keys
    /// are a new list on each read.</summary>
    public required CameraOverride Request { get; init; }

    /// <summary>The revision in force: 1 after the first apply, higher after each update (as
    /// <see cref="CameraResult.Revision"/>); 0 while <see cref="CameraLeaseState.Pending"/>.</summary>
    public ulong Revision { get; init; }

    /// <summary>An <see cref="Camera.Update"/> of it waits for its answer; <see cref="Request"/> and
    /// <see cref="Revision"/> are still the ones before it.</summary>
    public bool UpdatePending { get; init; }

    /// <summary>Time on the lease's clock as this process saw it, in whole milliseconds: from the step its first revision
    /// took effect, or its last <see cref="CameraUpdateTiming.Restart"/> update; zero while Pending. What is left is about
    /// <c>Request.Duration - Elapsed</c>. A joined client's own clock of a server's request can differ from the server's
    /// by the round trip.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>The id of the loaded mod that holds it; null when none does (Kiln's own, a native plugin, or a server's
    /// request shown on this client: <see cref="FromServer"/>).</summary>
    public string? Mod { get; init; }

    /// <summary>The mod whose code reads it holds it (the same native owner: on a hosting client a mod's client and server
    /// instances are two owners). On any thread: the mod's tick, its own code on a thread of its own, or a task it started.
    /// False outside mod code.</summary>
    public bool Mine { get; init; }

    /// <summary>A server's <see cref="Camera.Set"/> as this client shows it (a joined client, or a hosting client's own
    /// player): a <see cref="CameraEndpoint.Local"/> lease. Which server mod sent it is not known here.</summary>
    public bool FromServer { get; init; }

    private readonly string _displayName = "Kiln";

    /// <summary>Whose lease and what it does, for a player or an admin: "&lt;holder&gt;: &lt;parts&gt;". The holder is the
    /// mod's name (its id when the name is empty), "Server" when <see cref="FromServer"/>, else "Kiln"; the parts are "stock camera mode", "camera path",
    /// "follow camera", "lens" and "shake", comma-separated ("Photo Mode: camera path, lens"). Never null or empty: an
    /// empty value reads "Kiln".</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrEmpty(value) ? "Kiln" : value;
    }
}
