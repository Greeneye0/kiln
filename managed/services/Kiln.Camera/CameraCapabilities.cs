// SPDX-License-Identifier: MIT
// Kiln.Camera in the capability registry (docs/kiln/services/caps.md). kiln.camera reports camera.service and one row
// per capability bit; on a game client five of them are sigdb features too (the renderer's two places). Kiln.Camera
// adds the two aggregates and, while the native service is not there, says so on every row a mod can ask for.
namespace Kiln;

internal static unsafe class CameraCaps
{
    /// <summary>kiln.camera's table is here.</summary>
    public const string Service = "camera.service";
    /// <summary>Some camera request of a server works here: a mode lock (<c>camera.server_mode</c>) or a visual for a
    /// player's client, the host's own player included (<c>camera.remote</c>).</summary>
    public const string Server = "camera.server";
    /// <summary>Some render-only part works for this client's own player.</summary>
    public const string Local = "camera.local";
    public const string ServerMode = "camera.server_mode";
    public const string LocalPose = "camera.local_pose";
    public const string LocalFov = "camera.local_fov";
    public const string LocalProfile = "camera.local_profile";
    public const string LocalCut = "camera.local_cut";
    public const string LocalDetail = "camera.local_detail";
    public const string LocalShake = "camera.local_shake";
    /// <summary>A follow profile that stays out of terrain and buildings; without it the profile works as before.</summary>
    public const string LocalCloser = "camera.local_closer";
    /// <summary>A follow profile that goes by its target's movement; without it the profile works as before.</summary>
    public const string LocalMotion = "camera.local_motion";
    /// <summary>A follow profile that leans into its target's turns and trembles; without it the profile works as before.</summary>
    public const string LocalTilt = "camera.local_tilt";
    /// <summary>A short push of the view (Camera.Kick).</summary>
    public const string LocalKick = "camera.local_kick";
    public const string RenderedSnapshot = "camera.rendered_snapshot";
    public const string Remote = "camera.remote";
    public const string ResourceProfile = "camera.resource_profile";
    /// <summary>AimToo: not a part of its own (camera.local stays the parts' aggregate); the pose rows plus the input path.</summary>
    public const string LocalAim = "camera.local_aim";

    private const string Table = CameraNative.Service;
    private static readonly string[] LocalParts = [LocalPose, LocalFov, LocalProfile, LocalShake, LocalCut, LocalDetail];
    private static readonly string[] NativeRows = [Service, ServerMode, LocalPose, LocalFov, LocalProfile, LocalShake, LocalCut, LocalDetail, LocalCloser, LocalMotion, LocalTilt, LocalKick, RenderedSnapshot, Remote, ResourceProfile, LocalAim];

    internal static readonly ServiceCapRows Rows = new(Table, Report, everySteps: 25, refreshOnlyWithService: true);

    private static bool _lowered;

    private static void Report()
    {
        var here = CameraNative.T != null;
        const string missing = "kiln.camera is not loaded";
        // The native service reports these rows itself. Without it nobody does: say why each is off, and take that back
        // when the table turns up later.
        if (!here)
        {
            ServiceCaps.LowerFeatures(Table, [RenderedSnapshot, .. LocalParts]);
            foreach (var row in NativeRows) ServiceCaps.Static(row, false, CapabilityReason.ServiceMissing, missing, Table);
            _lowered = true;
        }
        else if (_lowered)
        {
            foreach (var row in NativeRows) ServiceCaps.Static(row, true, CapabilityReason.None, "");
            _lowered = false;
        }
        var local = here && LocalParts.Any(Capabilities.Is);
        // A server world can exist on both sides (a client hosts one). Camera.Set needs camera.server_mode for a mode lock
        // and camera.remote for visual parts, the host's own player included (its local rows decide the parts after that).
        var server = here && (Capabilities.Is(ServerMode) || Capabilities.Is(Remote));
        // On a dedicated server kiln.camera reports every camera.local_* row wrong-side (the local camera is a game client's):
        // so is their aggregate, rather than a gap (since 0.2.0-dev.32.17).
        var (localReason, localWhy) = here && LocalParts.All(OtherSide)
            ? (CapabilityReason.WrongSide, $"no camera.local_* row is on: {Capabilities.Get(LocalPose).ReasonText}")
            : (CapabilityReason.ServiceMissing, here ? "no camera.local_* row is on" : missing);
        ServiceCaps.Static(Local, local, localReason, localWhy, Service);
        ServiceCaps.Static(Server, server, CapabilityReason.ServiceMissing, here ? "neither camera.server_mode nor camera.remote is on" : missing, Service);
    }

    private static bool OtherSide(string row) =>
        Capabilities.Get(row) is { State: CapabilityState.Unavailable, Reason: CapabilityReason.WrongSide };

    /// <summary>Throws <see cref="KilnUnavailableException"/> naming <paramref name="capability"/> unless it is available.</summary>
    public static void Require(string capability)
    {
        Rows.Ensure();
        if (CameraNative.T != null && Capabilities.Is(capability)) return;
        throw ServiceCaps.Unavailable(capability);
    }

    /// <summary>The exception for a native "unavailable" under a row that still read available: the rows are reported
    /// again first, so the reason is the one of now.</summary>
    public static KilnUnavailableException Off(string capability)
    {
        Rows.Ensure();
        Report();
        return ServiceCaps.Unavailable(capability, "kiln.camera answered that it is unavailable");
    }

    /// <summary><see cref="Off(string)"/> for the first of <paramref name="candidates"/> that reads off once the rows are
    /// reported again, or <see cref="Service"/> when none does.</summary>
    public static KilnUnavailableException OffOneOf(IEnumerable<string> candidates)
    {
        Rows.Ensure();
        Report();
        return ServiceCaps.Unavailable(candidates.FirstOrDefault(r => !Capabilities.Is(r)) ?? Service, "kiln.camera answered that it is unavailable");
    }

    /// <summary>The rows a request of these parts needs on its endpoint (chapter 03, 4.4: per part, not per entry point),
    /// and for a local AimToo request <c>camera.local_aim</c> (the input path; a remote player's is its client's aim bit).</summary>
    public static IEnumerable<string> RowsOf(CameraEndpoint endpoint, uint parts, uint inputPolicy = 0)
    {
        if (endpoint == CameraEndpoint.ServerMode) return [ServerMode];
        if (endpoint == CameraEndpoint.Remote) return [Remote];
        var rows = new List<string>(5);
        if ((parts & CameraNative.PartPath) != 0) rows.Add(LocalPose);
        if ((parts & CameraNative.PartProfile) != 0) rows.Add(LocalProfile);
        if ((parts & (CameraNative.PartLens | CameraNative.PartClip)) != 0) rows.Add(LocalFov);
        if ((parts & CameraNative.PartCut) != 0) rows.Add(LocalCut);
        if ((parts & CameraNative.PartDetail) != 0) rows.Add(LocalDetail);
        if ((parts & CameraNative.PartShake) != 0) rows.Add(LocalShake);
        if (inputPolicy == (uint)CameraInputPolicy.AimToo && (parts & CameraNative.PartMode) == 0) rows.Add(LocalAim);
        return rows;
    }
}

