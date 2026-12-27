// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Why a camera photo could not start or finish. Since 1.0.</summary>
public enum CameraPhotoReason
{
    /// <summary>No failure.</summary>
    None = 0,
    /// <summary>The owner, texture, device or required client feature is unavailable.</summary>
    Unavailable = 1,
    /// <summary>A photo or another change to this texture is pending.</summary>
    Busy = 2,
    /// <summary>The local player or applied VisualOnly revision was missing, changed or expired.</summary>
    RevisionChanged = 3,
    /// <summary>The scene, its camera and the completed view did not agree.</summary>
    DrawMismatch = 4,
    /// <summary>The game supplied no usable pre-HUD colour.</summary>
    NoWorldSource = 5,
    /// <summary>The three second deadline passed. See <see cref="CameraPhotoReading.Detail"/>.</summary>
    Timeout = 6,
    /// <summary>The photo was stopped.</summary>
    Cancelled = 7,
}

/// <summary>The camera that drew the picture currently on the texture. Since 1.0.</summary>
public sealed record CameraPhotoStamp
{
    /// <summary>The local camera lease that drew this picture.</summary>
    public CameraLease Lease { get; init; }
    /// <summary>The applied revision of that lease.</summary>
    public ulong Revision { get; init; }
    /// <summary>The visual camera frame, in the same sequence as <see cref="CameraVisualSnapshot.Frame"/>.</summary>
    public ulong Frame { get; init; }
    /// <summary>The rendered world position and rotation.</summary>
    public required CameraPose Pose { get; init; }
    /// <summary>Vertical field of view in degrees.</summary>
    public float FieldOfViewDegrees { get; init; }
    /// <summary>Width divided by height before the crop.</summary>
    public float AspectRatio { get; init; }
    /// <summary>Near clip distance in metres.</summary>
    public float NearPlane { get; init; }
    /// <summary>Far clip distance in metres.</summary>
    public float FarPlane { get; init; }
    /// <summary>Whether Kiln requested hiding the local player for this picture.</summary>
    public bool HideLocal { get; init; }
    /// <summary>The part of the view copied into the texture.</summary>
    public RenderCaptureArea Area { get; init; }
}

/// <summary>A camera photo request and the last stamped picture still on this texture. Since 1.0.</summary>
public sealed record CameraPhotoReading
{
    /// <summary>The request's progress or final result.</summary>
    public PhotoState State { get; init; }
    /// <summary>Why a request was refused or ended early.</summary>
    public CameraPhotoReason Reason { get; init; }
    /// <summary>The awaited step or a short explanation of the result.</summary>
    public string Detail { get; init; } = "";
    /// <summary>A short name for the current state.</summary>
    public string DisplayName => State.ToString();
    /// <summary>The number to pass to <see cref="RenderTexture.CancelCameraPhoto"/>, or zero if no request started.</summary>
    public ulong Generation { get; init; }
    /// <summary>The requested local camera lease.</summary>
    public CameraLease Lease { get; init; }
    /// <summary>The requested revision.</summary>
    public ulong Revision { get; init; }
    /// <summary>Consecutive complete frames with the requested camera and visibility.</summary>
    public uint Frames { get; init; }
    /// <summary>Milliseconds in this run of complete frames.</summary>
    public uint ReadyMilliseconds { get; init; }
    /// <summary>Milliseconds since admission, frozen when the request ends.</summary>
    public uint ElapsedMilliseconds { get; init; }
    /// <summary>The displayed picture's stamp. It may predate this request. Null for an empty or unstamped texture.</summary>
    public CameraPhotoStamp? Picture { get; init; }
}

public sealed unsafe partial class RenderTexture
{
    /// <summary>Start a pre-HUD photo of your applied local VisualOnly camera. Keep that revision active while
    /// checking <see cref="ReadCameraPhoto"/>. A change or failure keeps the previous picture. Since 1.0.</summary>
    /// <param name="lease">Your local camera lease.</param>
    /// <param name="revision">The applied revision returned by the camera service.</param>
    /// <param name="hideLocal">Ask the game to hide your character and equipment for up to three seconds.
    /// False leaves visibility entirely to the game.</param>
    /// <param name="area">Part of the view to copy, or the whole view.</param>
    /// <param name="readBack">Also make pixels available through <see cref="ReadPixels"/> after GPU completion.</param>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public CameraPhotoReading CaptureAtRevision(CameraLease lease, ulong revision, bool hideLocal = true,
        RenderCaptureArea? area = null, bool readBack = false)
    {
        if (!ModContext.TryCaller("RenderTexture.CaptureAtRevision", Assembly.GetCallingAssembly(), out var mod))
            return CameraUnavailable(lease, revision);
        var a = area ?? RenderCaptureArea.Whole;
        if (!a.Valid) throw new ArgumentOutOfRangeException(nameof(area));
        if (lease.Endpoint != CameraEndpoint.Local || lease.Value == 0 || revision == 0)
            return CameraUnavailable(lease, revision) with { Reason = CameraPhotoReason.RevisionChanged,
                Detail = "Use your applied local VisualOnly camera lease and its current revision." };
        RenderNative.CameraPhotoRequest request = new() { Size = (uint)sizeof(RenderNative.CameraPhotoRequest),
            Lease = lease.Value, Revision = revision, Player = lease.Player.Value, Session = lease.SessionGeneration,
            HideLocal = hideLocal ? 1u : 0u, Capture = new() { Size = (uint)sizeof(RenderNative.Capture),
                Flags = readBack ? RenderNative.CaptureReadBack : 0, X0 = a.X0, Y0 = a.Y0, X1 = a.X1, Y1 = a.Y1 } };
        return CameraRequest(mod, &request);
    }

    /// <summary>Read the most recent admitted camera photo and the displayed picture's stamp. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public CameraPhotoReading ReadCameraPhoto() =>
        ModContext.TryReader("RenderTexture.ReadCameraPhoto", Assembly.GetCallingAssembly(), out var mod)
            ? CameraRequest(mod, null) : CameraUnavailable();

    /// <summary>Stop just this generation. A stale number leaves a later photo alone. Since 1.0.</summary>
    /// <param name="generation">The generation returned by <see cref="CaptureAtRevision"/>.</param>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public CameraPhotoReading CancelCameraPhoto(ulong generation)
    {
        if (!ModContext.TryCaller("RenderTexture.CancelCameraPhoto", Assembly.GetCallingAssembly(), out var mod))
            return CameraUnavailable();
        RenderNative.CameraPhotoRequest request = new() { Size = (uint)sizeof(RenderNative.CameraPhotoRequest),
            Generation = generation, Capture = new() { Size = (uint)sizeof(RenderNative.Capture), Flags = RenderNative.CaptureStop } };
        return CameraRequest(mod, generation == 0 ? null : &request);
    }

    private static CameraPhotoReading CameraUnavailable(CameraLease lease = default, ulong revision = 0) => new()
    {
        State = PhotoState.Unavailable, Reason = CameraPhotoReason.Unavailable,
        Detail = "A camera photo is unavailable for this texture or client.", Lease = lease, Revision = revision,
    };

    private static CameraLease LocalLease(ulong id, uint player, uint session) =>
        id == 0 ? default : new(id, CameraEndpoint.Local, new(player), session);

    private CameraPhotoReading CameraRequest(ModContext? mod, RenderNative.CameraPhotoRequest* request)
    {
        var owner = UiModCalls.OwnerId(mod);
        var lease = request == null ? default : LocalLease(request->Lease, request->Player, request->Session);
        var revision = request == null ? 0 : request->Revision;
        if (owner == 0 || owner != UiModCalls.OwnerId(Owner)) return CameraUnavailable(lease, revision);
        RenderNative.CameraPhoto result = new() { Size = (uint)sizeof(RenderNative.CameraPhoto) };
        lock (_lock)
        {
            var table = (RenderNative.TableCameraPhoto*)_table;
            if (_disposed || _handle == 0 || table == null || ((RenderNative.Table*)table)->Header.Size < sizeof(RenderNative.TableCameraPhoto)
                || table->CameraPhoto == null || table->CameraPhoto(owner, _handle, request, &result) != 0 ||
                result.Size < sizeof(RenderNative.CameraPhoto) || result.Progress.Size < sizeof(RenderNative.Photo))
                return CameraUnavailable(lease, revision);
        }
        var p = result.Progress;
        var s = result.Picture;
        var detail = RenderNative.Text(result.Detail, 160);
        return new() {
            State = (PhotoState)p.State, Reason = (CameraPhotoReason)result.Reason, Generation = p.Generation,
            Detail = detail.Length == 0 && p.State == (uint)PhotoState.NoWorldSource ? "No pre-HUD colour is available." : detail,
            Lease = LocalLease(result.Lease, result.Player, result.Session), Revision = result.Revision,
            Frames = p.Frames, ReadyMilliseconds = p.ReadyMs, ElapsedMilliseconds = p.ElapsedMs,
            Picture = s.Size < sizeof(RenderNative.CameraPhotoStamp) || s.Frame == 0 ? null : new CameraPhotoStamp {
                Lease = LocalLease(s.Lease, s.Player, s.Session), Revision = s.Revision, Frame = s.Frame,
                Pose = new CameraPose(new(s.X, s.Y, s.Z), new Quaternion(s.Qx, s.Qy, s.Qz, s.Qw)),
                FieldOfViewDegrees = s.Fov * (180f / MathF.PI), AspectRatio = s.Aspect,
                NearPlane = s.Near, FarPlane = s.Far, HideLocal = s.HideLocal != 0, Area = new(s.X0, s.Y0, s.X1, s.Y1),
            },
        };
    }
}
