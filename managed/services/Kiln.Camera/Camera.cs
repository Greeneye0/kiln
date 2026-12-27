// SPDX-License-Identifier: MIT
// Camera: camera overrides as leases (docs/kiln/services/camera.md). Wrapper for kiln.camera: every entry checks its
// arguments, asks for the rows its parts need, and hands the request to the service; the answer comes back as a task.
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// Camera overrides. A request that is accepted becomes a <see cref="CameraLease"/>: one wins per player and endpoint,
/// it lasts for its <see cref="CameraOverride.Duration"/> at most, and its owner updates or ends it.
/// </summary>
/// <remarks>
/// <para>Since mod API 0.2.17. Each endpoint requires its own available capability rows.</para>
/// <para><b>Two kinds.</b> A <i>mode lock</i> (<see cref="SetMode"/>) makes the server hold a player in one of the
/// game's own camera modes; it reaches every client, vanilla ones too, and an Ok result says the server's state holds
/// it (<see cref="CameraCommitScope.ServerState"/>). A <i>visual</i> request (<see cref="SetLocal"/>, <see cref="Set"/>)
/// changes the view on a Kiln client. The default <see cref="CameraInputPolicy.VisualOnly"/> leaves aim alone.
/// <see cref="CameraInputPolicy.AimToo"/> also carries a displayed pose into that player's input.
/// See <see cref="CameraCommitScope.ClientFrame"/> for what an Ok result confirms.</para>
/// <para><b>Results.</b> A request the game or another lease refuses comes back with <c>Ok = false</c> and a
/// <see cref="CameraReason"/>; a malformed one throws <see cref="ArgumentException"/>; a part whose capability row is
/// off throws <see cref="KilnUnavailableException"/> naming the row. The task completes at a later step, never
/// inside the call. Tasks of a mod that unloads are cancelled.</para>
/// </remarks>
public static unsafe class Camera
{
    private sealed class Pending(ModContext? mod)
    {
        public readonly TaskCompletionSource<CameraResult> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ModContext? Mod = mod;
    }

    private sealed class Handler(Action<CameraChange> fn, ModContext? mod)
    {
        public readonly Action<CameraChange> Fn = fn;
        public readonly ModContext? Mod = mod;
    }

    private static readonly object Lock = new();
    private static readonly ConcurrentDictionary<nint, Pending> Waiting = new();
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static Handler[] _handlers = [];
    private static long _nextKey;
    private static int _subscribed;  // 0 no, 1 yes

    /// <summary>Locks <paramref name="player"/>'s camera to one of the game's own modes for <paramref name="duration"/>.
    /// Reaches vanilla clients. Only <see cref="CameraMode.PlayerCameraBuildingFirstPerson"/> was seen working in the
    /// real game; the game may not honour every mode in every state of the player. Read it back with <see cref="InfoOf"/>
    /// (the lease) or <see cref="CurrentOf"/> (<see cref="CameraEndpoint.ServerMode"/> and the player).</summary>
    /// <param name="player">The player; not <see cref="EntityId.None"/>.</param>
    /// <param name="mode">The stock camera mode.</param>
    /// <param name="duration">1 ms to 120 s in whole milliseconds; zero means 10 s.</param>
    /// <param name="transition">How the game moves into the mode.</param>
    /// <param name="priority">-1000 to 1000; another mod's lock replaces this one only with a higher number.</param>
    /// <exception cref="ArgumentException">A value is out of range.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException"><c>camera.server_mode</c> is off.</exception>
    /// <seealso cref="Changed"/>
    /// <seealso cref="InfoOf"/> <seealso cref="CurrentOf"/>
    [ServerOnly, TickThreadOnly, RequiresCapability("camera.server_mode")]
    public static Task<CameraResult> SetMode(EntityId player, CameraMode mode, TimeSpan duration,
        CameraTransitionOverride transition = CameraTransitionOverride.None, int priority = 0)
    {
        const string api = "Camera.SetMode";
        Services.RequireTickThread(api);
        var request = new CameraOverride(Mode: new CameraModeRequest(mode, transition), Duration: duration, Priority: priority, InputPolicy: CameraInputPolicy.StockMode);
        return Apply(api, request, CameraEndpoint.ServerMode, RequirePlayer(player, api));
    }

    /// <summary>A camera request of the server for <paramref name="player"/>: a mode lock (see <see cref="SetMode"/>),
    /// or visual parts for a player whose client runs Kiln. <see cref="CameraInputPolicy.AimToo"/> requires
    /// <see cref="CameraCapability.LocalAim"/> on that client. The client confirms its own input locally.
    /// The server still checks the player's actions and reach. Read it back with <see cref="InfoOf"/> (the lease) or
    /// <see cref="CurrentOf"/> (<see cref="CameraEndpoint.ServerMode"/> or <see cref="CameraEndpoint.Remote"/> and the
    /// player).</summary>
    /// <exception cref="ArgumentException">The request is malformed, or there is no player.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A row the request needs is off: <c>camera.server_mode</c> for a mode
    /// lock, <c>camera.remote</c> for visual parts.</exception>
    /// <seealso cref="Changed"/> <seealso cref="InfoOf"/> <seealso cref="CurrentOf"/>
    [ServerOnly, TickThreadOnly, RequiresCapability("camera.server")]
    public static Task<CameraResult> Set(EntityId player, CameraOverride request)
    {
        const string api = "Camera.Set";
        Services.RequireTickThread(api);
        ArgumentNullException.ThrowIfNull(request);
        return Apply(api, request, request.Mode is not null ? CameraEndpoint.ServerMode : CameraEndpoint.Remote, RequirePlayer(player, api));
    }

    /// <summary>A camera for this client's own player: a path, a follow profile, a lens, a shake. Render-only with
    /// <see cref="CameraInputPolicy.VisualOnly"/>; with <see cref="CameraInputPolicy.AimToo"/> the pose a frame showed
    /// must also reach a matching local input for the request to succeed. Call it on the client
    /// world's thread (<c>Client.Tick</c>, <c>Client.Post</c>). A mode lock is not a local request: it is answered
    /// <see cref="CameraReason.WrongEndpoint"/> (use <see cref="SetMode"/> on the server). Read it back with
    /// <see cref="InfoOf"/> (the lease) or <see cref="CurrentOf"/> (<see cref="CameraEndpoint.Local"/>).</summary>
    /// <exception cref="ArgumentException">The request is malformed.</exception>
    /// <exception cref="InvalidOperationException">Not on the client world's thread, or called outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A row the request needs is off: <c>camera.local_pose</c> (path),
    /// <c>camera.local_profile</c>, <c>camera.local_fov</c> (lens or planes), <c>camera.local_shake</c>, <c>camera.local_cut</c>, <c>camera.local_detail</c>, and for AimToo
    /// <c>camera.local_aim</c>.</exception>
    /// <seealso cref="Changed"/>
    /// <seealso cref="InfoOf"/> <seealso cref="CurrentOf"/>
    [ClientOnly, TickThreadOnly, RequiresCapability("camera.local")]
    public static Task<CameraResult> SetLocal(CameraOverride request)
    {
        const string api = "Camera.SetLocal";
        ArgumentNullException.ThrowIfNull(request);
        if (request.Mode is not null)
        {
            RequireOwner(api);
            CameraRequests.Build(request, CameraEndpoint.Local, EntityId.None, api);  // a malformed one still throws
            return Task.FromResult(Refused(CameraReason.WrongEndpoint, "a mode lock is the server's: use Camera.SetMode in the server world", CameraEndpoint.Local, EntityId.None));
        }
        return Apply(api, request, CameraEndpoint.Local, EntityId.None);
    }

    /// <summary>Replaces the whole request of a lease (not a merge). The lease keeps its player and its kind: a mode
    /// lock stays a mode lock. A refused update leaves the lease as it was. <see cref="InfoOf"/> reads the request in force
    /// and its revision (<see cref="CameraLeaseInfo.UpdatePending"/> while this one waits).</summary>
    /// <param name="lease">A lease of the calling mod.</param>
    /// <param name="replacement">The new request.</param>
    /// <param name="timing">Whether the lease's clock goes on or starts again.</param>
    /// <exception cref="ArgumentException">The request is malformed, or <paramref name="lease"/> is none.</exception>
    /// <exception cref="InvalidOperationException">Not on the thread of the lease's world, inside a program wrap's
    /// handler, or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">A row the new request needs is off.</exception>
    /// <seealso cref="Changed"/>
    /// <seealso cref="InfoOf"/>
    [TickThreadOnly, RequiresCapability("camera.service")]
    public static Task<CameraResult> Update(CameraLease lease, CameraOverride replacement, CameraUpdateTiming timing = CameraUpdateTiming.Preserve)
    {
        const string api = "Camera.Update";
        ArgumentNullException.ThrowIfNull(replacement);
        RequireLease(lease, api);
        RequireLeaseThread(lease, api);
        var owner = RequireOwner(api);
        if (!Enum.IsDefined(timing)) throw new ArgumentException($"{api}: timing {timing} is not Preserve or Restart", nameof(timing));
        var built = CameraRequests.Build(replacement, lease.Endpoint, lease.Player, api);
        CameraCaps.Require(CameraCaps.Service);
        var (key, pending) = Register();
        var req = Prepared(built);
        int rc;
        fixed (CameraNative.Key* keys = built.Keys)
        {
            req.Keys = built.Keys.Length == 0 ? null : keys;
            rc = CameraNative.T->Update(owner, lease.Value, (uint)timing, &req, &OnDone, (void*)key);
        }
        return Finish(rc, key, pending, api, lease.Endpoint, lease.Player, built.Parts, built.Request.InputPolicy);
    }

    /// <summary>Ends a lease of the calling mod. Works while a capability is off. A request of the lease that still
    /// waits is cancelled first. Ending a lease that has ended is Ok with <see cref="CameraResult.AlreadyEnded"/>.
    /// The task completes when the camera was let go (after a blend out, if the request had one); until then
    /// <see cref="InfoOf"/> reads it <see cref="CameraLeaseState.Ending"/>, and null after.</summary>
    /// <exception cref="ArgumentException"><paramref name="lease"/> is none.</exception>
    /// <exception cref="InvalidOperationException">Not on the thread of the lease's world, inside a program wrap's
    /// handler, or outside mod code.</exception>
    /// <seealso cref="Changed"/>
    /// <seealso cref="InfoOf"/>
    [TickThreadOnly, RequiresCapability("camera.service")]
    public static Task<CameraResult> End(CameraLease lease)
    {
        const string api = "Camera.End";
        RequireLease(lease, api);
        RequireLeaseThread(lease, api);
        var owner = RequireOwner(api);
        CameraCaps.Require(CameraCaps.Service);
        var (key, pending) = Register();
        var rc = CameraNative.T->End(owner, lease.Value, &OnDone, (void*)key);
        return Finish(rc, key, pending, api, lease.Endpoint, lease.Player, 0, 0);
    }

    /// <summary>Pushes the view of a visual lease once: a wing beat, a hoof on hard ground, a blow. The push comes on top of what
    /// the lease shows and is over by itself; the lease, its request and its clock stay as they are, and several pushes add up. An
    /// <see cref="Update"/> leaves them running, the lease's end takes them along.</summary>
    /// <remarks>Works for a lease of <see cref="SetLocal"/> and for one of <see cref="Set"/>: that player's own game plays it, from
    /// the frame it arrives in. It goes out once and nothing answers, so Ok says that it runs or was sent, not that a frame showed
    /// it. Answered at once, without a task: <see cref="CameraReason.Busy"/>: 16 pushes run on that camera already;
    /// <see cref="CameraReason.ClientCapability"/>: the player's Kiln is older (<see cref="CameraCapability.LocalKick"/>);
    /// <see cref="CameraReason.RateLimit"/>: more than 10 a second to that player (16 at once);
    /// <see cref="CameraReason.UnknownLease"/>: it has ended, or was not applied yet; <see cref="CameraReason.LeaseKind"/>: a mode
    /// lock has no view of its own. Since 0.2.0-dev.33.28.</remarks>
    /// <param name="lease">A visual lease of the calling mod.</param>
    /// <param name="metres">How far, in the camera's own axes: +X, +Y up, +Z forward.</param>
    /// <param name="rises">How long until it is there, softly at both ends, in whole milliseconds; zero: at once.</param>
    /// <param name="falls">How long until it is back, softly at both ends, in whole milliseconds; zero: at once. Both together 1 ms
    /// to 120 s.</param>
    /// <returns>Whether it runs or was sent. <see cref="CameraResult.Revision"/> is 0 and
    /// <see cref="CameraResult.CommitScope"/> None: a push is no revision of the lease.</returns>
    /// <exception cref="ArgumentException">A number is not finite or a time not one the call takes, or <paramref name="lease"/> is none.</exception>
    /// <exception cref="InvalidOperationException">Not on the thread of the lease's world, inside a program wrap's
    /// handler, or outside mod code.</exception>
    /// <exception cref="KilnUnavailableException">For a local lease: <c>camera.local_kick</c> is off.</exception>
    [Experimental("KILNX038")]
    [TickThreadOnly, RequiresCapability("camera.service")]
    public static CameraResult Kick(CameraLease lease, Vector3 metres, TimeSpan rises, TimeSpan falls)
    {
        const string api = "Camera.Kick";
        RequireLease(lease, api);
        RequireLeaseThread(lease, api);
        var owner = RequireOwner(api);
        var kick = CameraRequests.Kick(metres, rises, falls, api);
        CameraCaps.Require(CameraCaps.Service);
        if (lease.Endpoint == CameraEndpoint.Local) CameraCaps.Require(CameraCaps.LocalKick);
        uint reason = 0;
        switch (CameraNative.T->Kick(owner, lease.Value, &kick, &reason))
        {
            case CameraNative.Ok: break;
            case CameraNative.InvalidArgument: throw new ArgumentException($"{api}: kiln.camera refused the push as malformed");
            case CameraNative.WrongThread:
                throw new InvalidOperationException(lease.Endpoint == CameraEndpoint.Local
                    ? $"{api} must be called on the client world's thread (Client.Tick, Client.Post)"
                    : $"{api} must be called on the tick thread (use Scheduler.Post)");
            case CameraNative.Unavailable: throw CameraCaps.OffOneOf(lease.Endpoint == CameraEndpoint.Local ? [CameraCaps.LocalKick] : CameraCaps.RowsOf(lease.Endpoint, 0));
            case CameraNative.Revoked: throw new InvalidOperationException("the mod is unloading");
            case var rc: throw new InvalidOperationException($"{api}: kiln.camera failed ({rc})");
        }
        var code = (CameraReason)reason;
        return new CameraResult(code == CameraReason.None, code switch
        {
            CameraReason.None => null,
            CameraReason.Busy => $"{CameraNative.MaxKicks} pushes run on this camera already",
            CameraReason.UnknownLease => "no such lease now: it has ended or was not applied yet",
            CameraReason.ForeignOwner => "the lease belongs to another mod",
            CameraReason.LeaseKind => "a mode lock has no view of its own to push",
            CameraReason.ClientCapability => "the player's client runs a Kiln without Camera.Kick",
            CameraReason.RateLimit => "more than 10 pushes a second to this player",
            CameraReason.PeerUnavailable => "the player is not connected any more",
            _ => code.ToString(),
        }, code, lease, 0, CameraCommitScope.None);
    }

    /// <summary>What the camera service can do for <paramref name="endpoint"/>. A bit says the capability exists, not
    /// that a player or a frame is there now. <see cref="CameraEndpoint.Remote"/> with a player: what that player's
    /// client offered.</summary>
    /// <exception cref="ArgumentException"><paramref name="endpoint"/> is not an endpoint.</exception>
    [AnyThread, RequiresCapability("camera.service")]
    public static CameraCapability GetCapabilities(CameraEndpoint endpoint, EntityId player = default)
    {
        if (!Enum.IsDefined(endpoint)) throw new ArgumentException($"Camera.GetCapabilities: {endpoint} is not an endpoint", nameof(endpoint));
        CameraCaps.Require(CameraCaps.Service);
        ulong mask = 0;
        return CameraNative.T->Capabilities((uint)endpoint, player.Value, &mask) == CameraNative.Ok ? (CameraCapability)mask : CameraCapability.None;
    }

    /// <summary>The camera the newest frame was drawn with. Not Ok when there is none to give: no frame yet, a
    /// snapshot older than 250 ms, or one being written this instant.</summary>
    /// <exception cref="KilnUnavailableException"><c>camera.rendered_snapshot</c> is off.</exception>
    [ClientOnly, AnyThread, RequiresCapability("camera.rendered_snapshot")]
    public static CameraVisualResult GetVisual()
    {
        CameraCaps.Require(CameraCaps.RenderedSnapshot);
        var v = new CameraNative.Visual { Size = (uint)sizeof(CameraNative.Visual) };
        uint reason = 0;
        switch (CameraNative.T->GetVisual(&v, &reason))
        {
            case CameraNative.Ok: break;
            case CameraNative.Unavailable: throw CameraCaps.Off(CameraCaps.RenderedSnapshot);
            case var rc: throw new InvalidOperationException($"Camera.GetVisual: kiln.camera failed ({rc})");
        }
        if (v.Valid == 0)
        {
            var code = reason == 0 ? CameraReason.NoCameraFrame : (CameraReason)reason;
            return new CameraVisualResult(false, code.ToString(), code, null);
        }
        var pose = new CameraPose(new WorldPosition(v.Pose.X, v.Pose.Y, v.Pose.Z), new System.Numerics.Quaternion(v.Pose.Qx, v.Pose.Qy, v.Pose.Qz, v.Pose.Qw));
        var age = TimeSpan.FromTicks(Math.Max(0, (MonotonicNs() - (long)v.CapturedNs) / 100));
        return new CameraVisualResult(true, null, CameraReason.None,
            new CameraVisualSnapshot(pose, v.FovRadians * (180f / MathF.PI), v.Aspect, v.Near, v.Far, v.Frame, v.TargetSampleStep, v.Generation, age)
            {
                HeldCloserMetres = v.HeldCloserMetres, TargetSpeed = v.TargetSpeed, TargetTurnRate = v.TargetTurnRate, TiltDegrees = v.TiltDegrees,
                KickMetres = new Vector3(v.KickX, v.KickY, v.KickZ),
            });
    }

    /// <summary>The lease as kiln.camera holds it now: its state, the request in force and whose it is. Any mod's lease
    /// (compare <see cref="CameraLeaseInfo.Mine"/> or <see cref="CameraLeaseInfo.Mod"/>). Since 1.0.
    /// <para>Null when it is not live: <c>default</c>, a request that was refused (its task answered <c>Ok = false</c>),
    /// one that ended for any reason (<see cref="CameraChangeKind.Ended"/>), a world that stopped, a mod that unloaded (at
    /// once, also before kiln.camera's next step ends it), and where kiln.camera is not here or is older than 1.0. A read
    /// in this process's own lease model: a <see cref="CameraEndpoint.Remote"/> lease on a server reads what the server
    /// last heard from the player's client. A late call (code of a mod that has unloaded: its own thread, a timer or an
    /// await that resumed after the unload, or a boot-time author's code after its OnBoot) reads null, also for another
    /// mod's live lease, and kiln.log says so once. Never throws.</para></summary>
    /// <param name="lease">A lease from <see cref="CameraResult.Lease"/> or <see cref="CameraChange.Lease"/>.</param>
    /// <seealso cref="Set"/> <seealso cref="SetMode"/> <seealso cref="SetLocal"/> <seealso cref="Update"/> <seealso cref="End"/>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that reads (CameraLeaseInfo.Mine), and a late call from the mod's own thread
    public static CameraLeaseInfo? InfoOf(CameraLease lease) =>
        lease.Value != 0 && ModContext.TryReader("Camera.InfoOf", System.Reflection.Assembly.GetCallingAssembly(), out var reader)
            ? Read(lease.Value, new LeaseOwners(reader))
            : null;

    /// <summary>The live leases of one camera: the one in force (Active or Ending) first, then the one that waits to
    /// replace it (Pending), if any; empty when there is none. <see cref="CameraEndpoint.ServerMode"/> and
    /// <see cref="CameraEndpoint.Remote"/>: <paramref name="player"/> of this process's server world.
    /// <see cref="CameraEndpoint.Local"/>: this client's own player (<paramref name="player"/> is ignored). Empty where that
    /// world does not run here (Local on a dedicated server; ServerMode and Remote on a joined client), where kiln.camera
    /// is not here or is older than 1.0, and for a late call (as <see cref="InfoOf"/>). Since 1.0.</summary>
    /// <exception cref="ArgumentException"><paramref name="endpoint"/> is not an endpoint, or ServerMode or Remote without
    /// a player.</exception>
    /// <seealso cref="CurrentOf"/> <seealso cref="InfoOf"/>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that reads (CameraLeaseInfo.Mine), and a late call from the mod's own thread
    public static IReadOnlyList<CameraLeaseInfo> LeasesOf(CameraEndpoint endpoint, EntityId player = default) =>
        Leases("Camera.LeasesOf", endpoint, player, System.Reflection.Assembly.GetCallingAssembly());

    /// <summary>The lease in force on one camera (Active or Ending), or null: the camera is the game's own, or only a
    /// Pending request waits. <see cref="LeasesOf"/>'s first entry when it is in force; null for a late call (as
    /// <see cref="InfoOf"/>). Since 1.0.</summary>
    /// <exception cref="ArgumentException">As <see cref="LeasesOf"/>.</exception>
    /// <seealso cref="LeasesOf"/> <seealso cref="InfoOf"/>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the code that reads (CameraLeaseInfo.Mine), and a late call from the mod's own thread
    public static CameraLeaseInfo? CurrentOf(CameraEndpoint endpoint, EntityId player = default) =>
        Leases("Camera.CurrentOf", endpoint, player, System.Reflection.Assembly.GetCallingAssembly()) is [{ State: not CameraLeaseState.Pending } current, ..] ? current : null;

    /// <summary>Every change of every camera lease: applied, updated, ended (with the reason). Raised in the step of
    /// the lease's world, after the task of the request that caused it completed; when a world stops, its leases end
    /// with <see cref="CameraEndReason.WorldStopped"/> on the thread that tears the world down, so a handler must not
    /// touch the game for that reason. A handler that throws is logged. Handlers of a mod go with the mod.</summary>
    [AnyThread]
    public static event Action<CameraChange>? Changed
    {
        add
        {
            if (value is null) return;
            // a late add subscribes nothing; with no mod on the thread the handler is the mod's whose code it is
            if (ModContext.TryCallerOrRetired("Camera.Changed", null, out var mod, value)) AddHandler(value, mod);
        }
        remove
        {
            if (value is null) return;
            lock (Lock)
            {
                var i = Array.FindLastIndex(_handlers, h => h.Fn == value);
                if (i >= 0) _handlers = [.. _handlers[..i], .. _handlers[(i + 1)..]];
            }
        }
    }

    // The mod is the one the add read. The instance on the thread keeps 0.2.0-dev.33.23's refusal. A mod that went since its own
    // thread's call was read is a late call by now: nobody there catches an exception, it would end the process.
    private static void AddHandler(Action<CameraChange> value, ModContext? mod)
    {
        if (mod is { Alive: false } && ModContext.RunsHere(mod)) throw new InvalidOperationException("the mod is unloading");
        lock (Lock)
        {
            if (mod is not null && !Watch(mod))
            {
                ModContext.LateCall("Camera.Changed", mod);
                return;
            }
            _handlers = [.. _handlers, new Handler(value, mod)];
        }
        EnsureSubscribed();
    }

    // ---- the reads (since 1.0) ----

    private static IReadOnlyList<CameraLeaseInfo> Leases(string api, CameraEndpoint endpoint, EntityId player, System.Reflection.Assembly caller)
    {
        if (!Enum.IsDefined(endpoint)) throw new ArgumentException($"{api}: {endpoint} is not an endpoint", nameof(endpoint));
        if (endpoint != CameraEndpoint.Local && player.IsNone) throw new ArgumentException($"{api}: {endpoint} needs a player", nameof(player));
        var t = CameraNative.R;
        if (t == null) return [];
        const int most = 4;  // a camera has at most 2 in this version: the one in force and the one waiting
        ulong* ids = stackalloc ulong[most];
        uint n = 0;
        if (!ModContext.TryReader(api, caller, out var reader)) return [];  // a late call: nothing (logged once)
        if (t->LeasesOf((uint)endpoint, endpoint == CameraEndpoint.Local ? 0 : player.Value, ids, most, &n) != CameraNative.Ok || n == 0) return [];
        var owners = new LeaseOwners(reader);
        var list = new List<CameraLeaseInfo>((int)Math.Min(n, most));
        for (var i = 0; i < Math.Min(n, most); i++)
            if (Read(ids[i], owners) is { } info) list.Add(info);  // one that ended since leases_of is left out
        return list;
    }

    // lease_info with no key buffer first; a path's keys need a second call (MaxKeys always fits)
    private static CameraLeaseInfo? Read(ulong lease, LeaseOwners owners)
    {
        var t = CameraNative.R;
        if (t == null) return null;
        var info = new CameraNative.LeaseInfo { Size = (uint)sizeof(CameraNative.LeaseInfo) };
        var rc = t->LeaseInfo(lease, &info, null, 0);
        CameraNative.Key[] keys = [];
        if (rc == CameraNative.BufferTooSmall)
        {
            keys = new CameraNative.Key[CameraNative.MaxKeys];
            fixed (CameraNative.Key* k = keys) rc = t->LeaseInfo(lease, &info, k, (uint)keys.Length);
        }
        if (rc != CameraNative.Ok) return null;  // not live (NOT_FOUND), or nothing a read can do anything about
        var request = CameraRequests.ToOverride(info.Request, keys.AsSpan(0, (int)Math.Min(info.Request.KeyCount, (uint)keys.Length)));
        var fromServer = CameraTransport.CameraBridgeStartup.RemoteOwners.ContainsKey(info.Owner);
        var mod = fromServer ? null : owners.Of(info.Owner);
        return new CameraLeaseInfo
        {
            Lease = new CameraLease(info.Lease, (CameraEndpoint)info.Endpoint, new EntityId(info.Player), info.Generation),
            State = (CameraLeaseState)info.State,
            Request = request,
            Revision = info.Revision,
            UpdatePending = (info.Flags & CameraNative.LeaseUpdatePending) != 0,
            Elapsed = TimeSpan.FromMilliseconds(info.ElapsedMs),
            Mod = mod?.Id,
            Mine = info.Owner != 0 && owners.Caller is { } caller && caller.Owner == info.Owner,
            FromServer = fromServer,
            DisplayName = $"{(fromServer ? "Server" : mod?.Name is { Length: > 0 } name ? name : mod?.Id is { Length: > 0 } id ? id : "Kiln")}: {PartsOf(info.Request)}",
        };
    }

    private static string PartsOf(in CameraNative.Request r)
    {
        if ((r.Parts & CameraNative.PartMode) != 0) return "stock camera mode";
        var parts = new List<string>(4);
        if ((r.Parts & CameraNative.PartPath) != 0) parts.Add("camera path");
        if ((r.Parts & CameraNative.PartProfile) != 0) parts.Add("follow camera");
        if ((r.Parts & CameraNative.PartLens) != 0) parts.Add("lens");
        if ((r.Parts & CameraNative.PartClip) != 0) parts.Add("clip");
        if ((r.Parts & CameraNative.PartCut) != 0) parts.Add("cutAbove");
        if ((r.Parts & CameraNative.PartSlope) != 0) parts.Add("cutSlope");
        if ((r.Parts & CameraNative.PartDetail) != 0) parts.Add("detailCentre");
        if ((r.Parts & CameraNative.PartRadius) != 0) parts.Add("detailRadius");
        if ((r.Parts & CameraNative.PartShake) != 0) parts.Add("shake");
        return parts.Count == 0 ? "camera" : string.Join(", ", parts);
    }

    // A lease's mod by its native owner, looked up once per read (Kiln.Items' ModNames): the calling mod itself, else the
    // loaded mods whose live context has that owner; none for an owner no loaded mod has (Kiln's own, a native plugin).
    // `caller`: the mod whose code reads, as ModContext.TryReader found it (the any-thread reads' one rule: its tick frame,
    // else the mod whose load context holds the calling code, a worker thread of its own); null outside mod code, where
    // Mine is false.
    private sealed class LeaseOwners(ModContext? caller)
    {
        private Dictionary<ulong, ModInfo>? _byOwner;

        public readonly ModContext? Caller = caller;

        public ModInfo? Of(ulong owner)
        {
            if (owner == 0) return null;
            if (Caller is { } caller && caller.Owner == owner) return caller.Info;
            _byOwner ??= Build();
            return _byOwner.TryGetValue(owner, out var found) ? found : null;
        }

        private static Dictionary<ulong, ModInfo> Build()
        {
            var map = new Dictionary<ulong, ModInfo>();
            foreach (var m in Mods.All)
                if (m.Info is { } info && ModContext.FindLive(info) is { Owner: not 0 } live)
                    map.TryAdd(live.Owner, info);
            return map;
        }
    }

    // ---- requests ----

    private static Task<CameraResult> Apply(string api, CameraOverride request, CameraEndpoint endpoint, EntityId player)
    {
        var owner = RequireOwner(api);
        var built = CameraRequests.Build(request, endpoint, player, api);
        foreach (var row in CameraCaps.RowsOf(endpoint, built.Parts, built.Request.InputPolicy)) CameraCaps.Require(row);
        CameraCaps.Require(CameraCaps.Service);
        var (key, pending) = Register();
        var req = Prepared(built);
        ulong lease = 0;
        int rc;
        fixed (CameraNative.Key* keys = built.Keys)
        {
            req.Keys = built.Keys.Length == 0 ? null : keys;
            rc = CameraNative.T->Apply(owner, &req, &lease, &OnDone, (void*)key);
        }
        return Finish(rc, key, pending, api, endpoint, player, built.Parts, built.Request.InputPolicy);
    }

    private static CameraNative.Request Prepared(in CameraBuilt built)
    {
        var req = built.Request;
        req.Size = (uint)sizeof(CameraNative.Request);
        req.Profile.Size = (uint)sizeof(CameraNative.Profile);
        req.KeyCount = (uint)built.Keys.Length;
        return req;
    }

    private static (nint Key, Pending Pending) Register()
    {
        var mod = ModContext.CurrentMod;
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        var pending = new Pending(mod);
        var key = (nint)Interlocked.Increment(ref _nextKey);
        Waiting[key] = pending;
        if (mod is not null && !Watch(mod) && !mod.Alive)  // retired meanwhile: nothing here holds it
        {
            Waiting.TryRemove(key, out _);
            throw new InvalidOperationException("the mod is unloading");
        }
        return (key, pending);
    }

    // The service's immediate answer. KILN_OK: the task waits for `done`. Everything else: no callback will come.
    private static Task<CameraResult> Finish(int rc, nint key, Pending pending, string api, CameraEndpoint endpoint, EntityId player, uint parts, uint inputPolicy)
    {
        if (rc == CameraNative.Ok) return pending.Tcs.Task;
        Waiting.TryRemove(key, out _);
        switch (rc)
        {
            case CameraNative.InvalidArgument:
                throw new ArgumentException($"{api}: kiln.camera refused the request as malformed");
            case CameraNative.WrongThread:
                throw new InvalidOperationException(endpoint == CameraEndpoint.Local
                    ? $"{api} must be called on the client world's thread (Client.Tick, Client.Post)"
                    : $"{api} must be called on the tick thread (use Scheduler.Post)");
            case CameraNative.Unavailable:
            {
                // name a row that is off now: one of the request's parts, or for an end every row of the lease's endpoint;
                // when none reads off (the service turned it away for a reason no row shows), the service row
                throw CameraCaps.OffOneOf(CameraCaps.RowsOf(endpoint, parts != 0 ? parts : CameraNative.PartPath | CameraNative.PartProfile | CameraNative.PartLens | CameraNative.PartShake, inputPolicy));
            }
            case CameraNative.NotFound:
                // no world, or no such player in it: no step would ever bring an answer
                return Task.FromResult(endpoint == CameraEndpoint.Local
                    ? Refused(CameraReason.NoCameraFrame, "no client world with a local player is running", endpoint, player)
                    : Refused(CameraReason.PeerUnavailable, "the player is not in a running server world", endpoint, player));
            case CameraNative.BufferTooSmall:
                return Task.FromResult(Refused(CameraReason.RateLimit, "too many camera requests wait already: ask again in a later step", endpoint, player));
            case CameraNative.Revoked:
                throw new InvalidOperationException("the mod is unloading");
            default:
                throw new InvalidOperationException($"{api}: kiln.camera failed ({rc})");
        }
    }

    private static CameraResult Refused(CameraReason code, string text, CameraEndpoint endpoint, EntityId player) =>
        new(false, text, code, new CameraLease(0, endpoint, player, 0), 0, CameraCommitScope.None);

    // A lease belongs to a mod: kiln.camera refuses owner 0 (no mod), which never retires and which every caller
    // outside mod code would share.
    private static ulong RequireOwner(string api) =>
        Services.CallerOwner is var owner and not 0 ? owner : throw new InvalidOperationException($"{api}: call it from mod code (a camera lease belongs to a mod)");

    private static EntityId RequirePlayer(EntityId player, string api) =>
        player.IsNone ? throw new ArgumentException($"{api}: a player is required", nameof(player)) : player;

    private static void RequireLease(CameraLease lease, string api)
    {
        if (lease.Value == 0) throw new ArgumentException($"{api}: the lease is none", nameof(lease));
        if (!Enum.IsDefined(lease.Endpoint)) throw new ArgumentException($"{api}: the lease's endpoint {lease.Endpoint} is not an endpoint", nameof(lease));
    }

    // A server lease (mode, remote) is the tick thread's, as SetMode and Set are. A local lease is the client world's:
    // kiln.camera checks that thread; here only the program wrap's handler is refused, which runs inside a step even on
    // the world's own thread (and may cancel a write its update holds).
    private static void RequireLeaseThread(CameraLease lease, string api)
    {
        if (lease.Endpoint != CameraEndpoint.Local)
            Services.RequireTickThread(api);
        else if (SliceGuard.Depth > 0)
            throw new InvalidOperationException($"{api} cannot be called from a program wrap's handler (it runs inside the world's step, maybe on a worker); use slice.Post");
    }

    // QueryPerformanceCounter as nanoseconds: the clock kiln.camera stamps a snapshot with.
    private static long MonotonicNs() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1e9 / System.Diagnostics.Stopwatch.Frequency));

    // ---- callbacks from the service ----

    // On the lease's world thread in its Pre; for a world that stops, on the thread that destroys it. The task's
    // continuations never run in here (RunContinuationsAsynchronously): they go where the awaiting code asked.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(CameraNative.Result* r, void* user)
    {
        try
        {
            if (r == null || !Waiting.TryRemove((nint)user, out var pending)) return;  // its mod went: nobody waits
            var ok = r->Ok != 0;
            var code = (CameraReason)r->ReasonCode;
            var text = ok ? null : r->Reason.ToString() is { Length: > 0 } words ? words : code.ToString();
            pending.Tcs.TrySetResult(new CameraResult(ok, text, code,
                new CameraLease(r->Lease, (CameraEndpoint)r->Endpoint, new EntityId(r->Player), r->Generation), r->Revision, (CameraCommitScope)r->CommitScope,
                (r->Flags & CameraNative.MayHaveApplied) != 0, (r->Flags & CameraNative.AlreadyEnded) != 0));
        }
        catch
        {
            // never unwind into the game
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnChanged(CameraNative.Change* c, void* user)
    {
        var outer = ModAttribution.Capture();
        try
        {
            var handlers = Volatile.Read(ref _handlers);
            if (c == null || handlers.Length == 0) return;
            var text = c->Reason.ToString();
            var change = new CameraChange(new CameraLease(c->Lease, (CameraEndpoint)c->Endpoint, new EntityId(c->Player), c->Generation), c->Revision,
                (CameraChangeKind)c->Kind, (CameraEndReason)c->EndReason, (CameraReason)c->ReasonCode, text.Length > 0 ? text : null, c->Frame);
            foreach (var h in handlers)
            {
                if (h.Mod is { Alive: false }) continue;
                using var admission = ModAttribution.Admit(h.Mod);
                if (admission.Refused) continue;
                outer.SwitchTo(h.Mod);
                try
                {
                    h.Fn(change);
                }
                catch (Exception e)
                {
                    Report(h.Mod, $"Camera.Changed handler {h.Fn.Method.DeclaringType?.Name}.{h.Fn.Method.Name} threw", e);
                }
            }
        }
        catch (Exception e)
        {
            Report(null, "Camera.Changed dispatch failed", e);
        }
        finally
        {
            outer.Restore();
        }
    }

    private static void EnsureSubscribed()
    {
        if (Volatile.Read(ref _subscribed) != 0 || CameraNative.T == null) return;
        lock (Lock)
        {
            if (_subscribed != 0) return;
            ulong handle = 0;
            // owner 0: the handler is Kiln.Camera's own code, which stays loaded; each mod's handlers go in Forget
            if (CameraNative.T->Subscribe(0, &OnChanged, null, &handle) == CameraNative.Ok) _subscribed = 1;
        }
    }

    // ---- mods that go ----

    // Subscribes the mod's cleanup once. False for a mod that is gone: nothing here holds it.
    private static bool Watch(ModContext mod)
    {
        lock (Lock)
        {
            if (!Watched.Contains(mod))
            {
                if (!mod.TryOnRetiring(() => Forget(mod))) return false;
                Watched.Add(mod);
            }
            return !mod.Gone;
        }
    }

    // The mod's handlers are removed and its waiting tasks cancelled: the service calls nothing of a retired owner.
    private static void Forget(ModContext mod)
    {
        lock (Lock)
        {
            _handlers = Array.FindAll(_handlers, h => !ReferenceEquals(h.Mod, mod));
            Watched.Remove(mod);
        }
        foreach (var (key, pending) in Waiting)
            if (ReferenceEquals(pending.Mod, mod) && Waiting.TryRemove(key, out _)) pending.Tcs.TrySetCanceled();
    }

    private static void Report(ModContext? mod, string what, Exception e)
    {
        try
        {
            if (mod != null) mod.Log.Error(e, what);
            else Backend.Current.Log(0, LogLevel.Error, $"{what}: {e}");
        }
        catch
        {
            // logging must never unwind into the game
        }
    }
}
