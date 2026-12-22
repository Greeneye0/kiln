// SPDX-License-Identifier: MIT
// Kiln.BuildCursor: a mod's session-scoped target for the game's own building cursor (kiln.client.build_cursor,
// native/core/abi/services/kiln_client_build_cursor.h; docs/kiln/services/client-build-cursor.md). While a session has a
// target, the game's building input (the hammer's shapes, a held prop) aims at that world position and surface normal
// instead of what is under the crosshair. Since 0.2.0-dev.32.16.
// The session ends as a tool input session does (Kiln.ToolInput, the same wave): the mod (Dispose), a game screen over
// play and the local player's death (from Kiln's client tick: Ui.Screens and Kiln.Players' PlayerStates), the client
// world (Kiln.Client's session, and the native service's own), the mod's unload, and a fault of the native write.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Why a building cursor session ended (<see cref="BuildCursorSession.Ended"/>). Since 0.2.0-dev.32.16.</summary>
public enum BuildCursorEnd : uint
{
    /// <summary>Not ended: the session is active, or it never began (<see cref="BuildCursorSession.Ok"/> false).</summary>
    None = 0,

    /// <summary>The mod ended it (<see cref="BuildCursorSession.Dispose"/>).</summary>
    Closed = 1,

    /// <summary>A game screen opened over play: the pause menu, the inventory, the map, a crafting menu, a chest, a dialog,
    /// the text chat (any <see cref="ScreenKind"/> but <see cref="ScreenKind.InGame"/>).</summary>
    GameMenu = 2,

    /// <summary>The local player died (Kiln.Players' <see cref="PlayerStateId.Dead"/>).</summary>
    Death = 3,

    /// <summary>The client world ended or changed, or the local player is another entity (leaving the world, joining
    /// another).</summary>
    World = 4,

    /// <summary>The mod that began it is unloading.</summary>
    Unloaded = 5,

    /// <summary>Writing the target into the game's cursor faulted (kiln.log says more): nothing more of this session.</summary>
    Fault = 6,
}

/// <summary>How <see cref="BuildCursor.Begin"/> begins a session. Since 0.2.0-dev.32.16.</summary>
public sealed class BuildCursorOptions
{
    /// <summary>A name for kiln.log and the refusals of other sessions; null or empty: the mod's id.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Once, when the session ends, with the reason, on the thread that ended it (as the mod; not for
    /// <see cref="BuildCursorEnd.Unloaded"/>, where the mod is already going).</summary>
    public Action<BuildCursorEnd>? OnEnd { get; init; }
}

/// <summary>A building cursor session (<see cref="BuildCursor.Begin"/>): while it has a target, the game's building cursor
/// aims there. Dispose it to end it. Since 0.2.0-dev.32.16.</summary>
/// <remarks>The game builds its ghost, its own checks and the cursor it sends from the target exactly as from a real hit
/// under the crosshair; the server judges the placement as always (reach, zones, occupied area, materials, permission).
/// Nothing new is trusted: a target the server would not allow for the player's own cursor is refused there too.</remarks>
public sealed class BuildCursorSession : IDisposable, IKilnResult
{
    private readonly BuildCursorOptions _options;
    private readonly ModContext? _mod;
    private readonly object _gate = new();
    private Action? _retire;  // on the mod's Retiring while active
    private int _ended;       // a BuildCursorEnd; None while active
    private (WorldPosition Position, Vector3 Normal)? _target;

    internal BuildCursorSession(BuildCursorOptions options, ModContext? mod, string name, string? reason, ulong id,
                                uint world, EntityId player)
    {
        _options = options;
        _mod = mod;
        DisplayName = name;
        Reason = reason;
        Ok = reason == null;
        Id = id;
        World = world;
        Player = player;
    }

    /// <summary>The session began. False: <see cref="Reason"/> says why, and nothing changed.</summary>
    public bool Ok { get; }

    /// <summary>Why it did not begin; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>Its name: <see cref="BuildCursorOptions.DisplayName"/>, else the mod's id. Never null.</summary>
    public string DisplayName { get; }

    /// <summary>It began and has not ended.</summary>
    public bool Active => Ok && Volatile.Read(ref _ended) == (int)BuildCursorEnd.None;

    /// <summary>Why it ended; <see cref="BuildCursorEnd.None"/> while active or when it never began.</summary>
    public BuildCursorEnd Ended => (BuildCursorEnd)Volatile.Read(ref _ended);

    /// <summary>The target's world position while one is set; null otherwise (the game's own hit is used).</summary>
    public WorldPosition? Target
    {
        get
        {
            lock (_gate) return Active ? _target?.Position : null;
        }
    }

    /// <summary>The target's surface normal (unit length) while one is set; null otherwise.</summary>
    public Vector3? TargetNormal
    {
        get
        {
            lock (_gate) return Active ? _target?.Normal : null;
        }
    }

    /// <summary>The game's cursor steps that took this session's target so far (0 when it never began).</summary>
    public ulong Applied => Ok ? BuildCursor.Host.Status(UiModCalls.OwnerId(_mod), Id).Applied : 0;

    /// <summary>Aims the building cursor at <paramref name="position"/> with surface normal <paramref name="normal"/>.
    /// The game's current valid hit supplies the voxel material at an exact position match; otherwise Kiln reads the
    /// terrain material (1–127) at the target from the live client world so items with <c>allowedVoxels</c> (such as
    /// seedlings) see real soil automatically since 0.2.0-dev.33. Older hosts report no material for a moved
    /// target. Falls back to no material (0) when no terrain lies within 0.375 m below the target along the normal (in
    /// the air, or on top of a tall prop), the target is on a building block, the tile is not loaded, or the voxel grid
    /// is unavailable. Any thread.</summary>
    /// <returns>True if the session accepted the target.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is nonfinite or outside the open range
    /// ±2^31 metres, or the normal is nonfinite or too short to normalise.</exception>
    public bool SetTarget(WorldPosition position, Vector3 normal) => SetTargetWithMaterial(position, normal, null);

    /// <summary>Aims the building cursor at a surface with an explicit or automatic voxel material for placements such
    /// as seedlings. Any thread. Since 0.2.0-dev.32.38.</summary>
    /// <param name="position">The target in world metres.</param>
    /// <param name="normal">The surface normal. Kiln normalises it.</param>
    /// <param name="material">The voxel material byte for this target. A non-null value overrides world sampling
    /// (for a ground ray hit, use <c>(byte)(surface.Voxel &amp; 0xff)</c>; the ray's separate <c>surface.Material</c>
    /// is a 32-bit ID). Zero explicitly means no material even over terrain.
    /// Null matches <see cref="SetTarget(WorldPosition, Vector3)"/>: keeps an exact valid hit's material, otherwise
    /// samples the live client voxel world for terrain material (1–127), falling back to zero when unreadable,
    /// unloaded, in the air or on top of a tall prop, or on a building block.</param>
    /// <returns>True if accepted. False if the session ended or the host refused the target, including an explicit
    /// material on an older host. A refusal can leave a previous target in place.</returns>
    /// <remarks>The target applies from the next cursor step until replaced, cleared or ended. With an explicit
    /// material, refresh the sample when the surface changes; with null or <see cref="SetTarget(WorldPosition, Vector3)"/>,
    /// Kiln samples the live client world on each cursor step. Call <see cref="ClearTarget"/> if the target goes stale.
    /// The game still checks placement.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is nonfinite or outside the open range
    /// ±2^31 metres, or the normal is nonfinite or too short to normalise.</exception>
    public bool SetTargetWithMaterial(WorldPosition position, Vector3 normal, byte? material)
    {
        BuildCursor.CheckTarget(position, normal, out var unit);
        lock (_gate)
        {
            if (!Active) return false;
            var rc = BuildCursor.Host.Set(UiModCalls.OwnerId(_mod), Id, position, unit, material);
            if (rc == BuildCursorNative.Ok)
            {
                _target = (position, unit);
                return true;
            }
        }
        BuildCursor.Sync(this);  // ended under it (the world, a fault, the owner): take the native reason
        return false;
    }

    /// <summary>Takes the target away: the game's own hit under the crosshair is used again; the session stays. Any thread.</summary>
    public void ClearTarget()
    {
        if (!Active) return;
        lock (_gate)
        {
            _target = null;
            BuildCursor.Host.Clear(UiModCalls.OwnerId(_mod), Id);
        }
    }

    /// <summary>Ends the session (<see cref="BuildCursorEnd.Closed"/>); the game's own hit is used again. Any thread, also
    /// inside <see cref="BuildCursorOptions.OnEnd"/>.</summary>
    public void Dispose() => End(BuildCursorEnd.Closed);

    internal ModContext? Mod => _mod;
    internal ulong Id { get; }
    internal uint World { get; }
    internal EntityId Player { get; }

    // The mod's unload ends it; an earlier end takes the handler off again (a mod may begin many sessions in one load).
    internal void EndAtUnload(ModContext mod)
    {
        Action retire = () => End(BuildCursorEnd.Unloaded);
        Volatile.Write(ref _retire, retire);
        if (!mod.TryOnRetiring(retire))
        {
            // gone meanwhile: no subscription (it would never run); the session ends now, as the unload would have ended it
            Volatile.Write(ref _retire, null);
            End(BuildCursorEnd.Unloaded);
            return;
        }
        if (!Active) Unwatch();
        if (!mod.Alive) End(BuildCursorEnd.Unloaded);  // retired meanwhile: its Retiring may have run already
    }

    private void Unwatch()
    {
        if (_mod != null && Interlocked.Exchange(ref _retire, null) is { } retire) _mod.Retiring -= retire;
    }

    /// <summary>Ends it once with <paramref name="why"/>: the native session ends (unless it ended there already,
    /// <paramref name="native"/> false), then OnEnd. False when it had ended already.</summary>
    internal bool End(BuildCursorEnd why, bool native = true)
    {
        if (!Ok || Interlocked.CompareExchange(ref _ended, (int)why, (int)BuildCursorEnd.None) != (int)BuildCursorEnd.None) return false;
        lock (_gate) _target = null;
        if (native) BuildCursor.Host.End(UiModCalls.OwnerId(_mod), Id, why);
        Unwatch();
        BuildCursor.Ended(this);
        UiEngine.Log(LogLevel.Info, $"building cursor '{DisplayName}' ended: {why}");
        if (why != BuildCursorEnd.Unloaded && _options.OnEnd is { } fn)
            UiModCalls.Invoke(_mod, fn, why, $"BuildCursor '{DisplayName}' OnEnd");
        return true;
    }
}

/// <summary>
/// A mod's target for the game's own building cursor: while a session has one, the hammer's shapes and a held prop are
/// placed at that world position and surface normal instead of what is under the crosshair, so a piece can be placed in
/// the air at a distance the mod chooses. One session at a time in the game. Game client only. Since 0.2.0-dev.32.16.
/// </summary>
/// <remarks>
/// <para>Capability row <c>client.build_cursor</c>: the game client, kiln.client.build_cursor, the sigdb feature
/// <c>client.build_cursor_query</c> on this build, not safe idle, the hook not failed. The game's screens (<c>ui.screens</c>)
/// end a session at a menu where they are known; where they are not, a session ends only by the mod, death, the world,
/// the unload and a fault.</para>
/// <para>Kiln supplies the target position, normal and voxel material. The game and the server decide everything else as for the
/// player's own cursor. The server's reach check, zones and permissions still apply (Kiln.Rules' waivers, where a mod
/// sets them, apply as usual). The surface normal is a check the server leaves to the client, as always.</para>
/// <para>The hook goes in at the first <see cref="Begin"/> of the game, never before: a game without a mod that uses it
/// never has it.</para>
/// </remarks>
[ClientOnly]
public static class BuildCursor
{
    /// <summary>The capability row: available on a game client whose build has the game's cursor query verified (hooked at
    /// the first begin), unless the hook failed.</summary>
    public const string Capability = "client.build_cursor";

    private static readonly object Gate = new();
    private static BuildCursorSession? _current;
    internal static IBuildCursorHost Host = new BuildCursorGameHost();

    /// <summary>Sessions can begin here (capability <c>client.build_cursor</c>). Any thread; never throws.</summary>
    [CapabilityGuard(Capability)]
    [AnyThread]
    public static bool Available => Host.State().Ok;

    /// <summary>Begins a building cursor session for the calling mod, without a target yet (the game's own hit is used
    /// until <see cref="BuildCursorSession.SetTarget(WorldPosition, Vector3)"/>). Not <see cref="BuildCursorSession.Ok"/> (with the reason) where
    /// <see cref="Available"/> is false, a game screen is open, the player is dead or not in a world, another session is
    /// active, or the first hook of the game was refused (try again later). A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
    /// begins nothing: not Ok, with the reason "the mod has unloaded" (since 1.0). Any thread.</summary>
    /// <param name="options">Its name and end handler; null: the defaults.</param>
    /// <exception cref="InvalidOperationException">Not called from mod code, or the mod is unloading.</exception>
    [AnyThread]
    public static BuildCursorSession Begin(BuildCursorOptions? options = null)
    {
        options ??= new BuildCursorOptions();
        // a late call begins nothing (not Ok, "the mod has unloaded"), where it threw "call it from mod code" before 1.0
        if (!UiModCalls.TryCaller("BuildCursor.Begin", out var caller))
            return new BuildCursorSession(options, null, string.IsNullOrEmpty(options.DisplayName) ? "Building cursor" : options.DisplayName,
                UiModCalls.Unloaded, 0, 0, EntityId.None);
        var mod = caller ?? throw new InvalidOperationException("building cursor sessions belong to a mod: call BuildCursor.Begin from mod code");
        UiModCalls.RequireAlive(mod);
        var name = string.IsNullOrEmpty(options.DisplayName) ? mod.Info.Id : options.DisplayName;
        var facts = Host.Facts();
        var why = Refusal(facts);
        BuildCursorSession session;
        lock (Gate)
        {
            if (why == null && _current is { Active: true } other)
                why = $"the building cursor session '{other.DisplayName}' of mod '{other.Mod?.Info.Id ?? "kiln"}' is active";
            ulong id = 0;
            if (why == null)
            {
                var rc = Host.Begin(UiModCalls.OwnerId(mod), out id);
                why = rc switch
                {
                    BuildCursorNative.Ok => null,
                    BuildCursorNative.Busy => "another building cursor session is active",
                    BuildCursorNative.Stale => "not in a client world",
                    BuildCursorNative.Revoked => "the mod is unloading",
                    BuildCursorNative.Unavailable => Host.State() is { Ok: false } off
                        ? $"the building cursor is unavailable here ({Capability}: {off.Why})"
                        : "hooking the game's building cursor was refused for now (kiln.log says why); try again later",
                    _ => $"kiln.client.build_cursor's begin answered {rc}",
                };
            }
            session = new BuildCursorSession(options, mod, name, why, id, facts.World, facts.Player);
            if (why != null) return session;
            _current = session;
        }
        session.EndAtUnload(mod);
        Host.WatchTicks();
        UiEngine.Log(LogLevel.Info, $"building cursor '{name}' of mod '{mod.Info.Id}' began");
        return session;
    }

    /// <summary>Why a session cannot begin with these facts; null when it can.</summary>
    internal static string? Refusal(in BuildCursorFacts facts)
    {
        var state = Host.State();
        if (!state.Ok) return $"the building cursor is unavailable here ({Capability}: {state.Why})";
        return EndFor(facts, facts.World, facts.Player) switch
        {
            null => null,
            BuildCursorEnd.World => "not in a world with a local player",
            BuildCursorEnd.GameMenu => $"a game screen is open ({facts.Screen})",
            _ => "the local player is dead",
        };
    }

    /// <summary>Why a session that began in <paramref name="world"/> as <paramref name="player"/> ends with
    /// <paramref name="f"/>; null when it goes on. The world first (also a screen outside any world), then a game screen
    /// over play, then death; an unknown screen or state ends nothing.</summary>
    internal static BuildCursorEnd? EndFor(in BuildCursorFacts f, uint world, EntityId player)
    {
        if (!f.InGame || f.World == 0 || f.World != world || f.Player == EntityId.None || f.Player != player ||
            f.Screen is ScreenKind.None or ScreenKind.Title or ScreenKind.MainMenu or ScreenKind.Loading)
            return BuildCursorEnd.World;
        if (f.Screen is { } screen && screen != ScreenKind.InGame) return BuildCursorEnd.GameMenu;
        if (f.Dead == true) return BuildCursorEnd.Death;
        return null;
    }

    /// <summary>The target's checks (SetTarget's exceptions); the normal made unit length.</summary>
    internal static void CheckTarget(WorldPosition position, Vector3 normal, out Vector3 unit)
    {
        static void CheckCoordinate(double v, string name)
        {
            const double max = 2147483648.0;  // the game's 32.32 fixed point holds +-2^31 metres
            if (!double.IsFinite(v) || !(Math.Abs(v) < max))
                throw new ArgumentOutOfRangeException(nameof(position), v, $"position.{name} must be finite and inside +-2^31 metres");
        }
        CheckCoordinate(position.X, nameof(position.X));
        CheckCoordinate(position.Y, nameof(position.Y));
        CheckCoordinate(position.Z, nameof(position.Z));
        // Squaring a finite float can overflow in Vector3.Length().
        double x = normal.X, y = normal.Y, z = normal.Z;
        var length = Math.Sqrt(x * x + y * y + z * z);
        if (!double.IsFinite(length) || length < 1e-6f)
            throw new ArgumentOutOfRangeException(nameof(normal), normal, "the normal must be finite and at least 1e-6 long");
        unit = new Vector3((float)(x / length), (float)(y / length), (float)(z / length));
    }

    /// <summary>The active session's end checks against the facts and the native session now (Kiln's client tick; a test
    /// calls it).</summary>
    internal static void Check()
    {
        var s = Volatile.Read(ref _current);
        if (s is not { Active: true }) return;
        if (Sync(s)) return;
        if (EndFor(Host.Facts(), s.World, s.Player) is { } end) s.End(end);
    }

    /// <summary>A session the native service ended (the world, the owner, a fault) ends here with its reason. True when it
    /// did.</summary>
    internal static bool Sync(BuildCursorSession s)
    {
        if (!s.Active) return false;
        var st = Host.Status(UiModCalls.OwnerId(s.Mod), s.Id);
        if (st.State == BuildCursorNative.StateActive) return false;
        var why = st.State == BuildCursorNative.StateEnded && st.EndReason is >= 1 and <= 6 ? (BuildCursorEnd)st.EndReason : BuildCursorEnd.World;
        return s.End(why, native: false);
    }

    internal static void Ended(BuildCursorSession s)
    {
        lock (Gate)
            if (ReferenceEquals(_current, s)) _current = null;
    }

    internal static void ResetForTests(IBuildCursorHost host)
    {
        lock (Gate) _current = null;
        Host = host;
    }
}

/// <summary>What a session needs of the game at a moment (<see cref="IBuildCursorHost.Facts"/>).</summary>
internal readonly record struct BuildCursorFacts(bool InGame, uint World, EntityId Player, ScreenKind? Screen, bool? Dead);

/// <summary>A copy of the native session's state (KilnBuildCursorStatus).</summary>
internal readonly record struct BuildCursorStatus(uint State, uint EndReason, bool HasTarget, ulong Applied);

/// <summary>What sessions need of the game (the game's own in <see cref="BuildCursorGameHost"/>; a test's fake).</summary>
internal interface IBuildCursorHost
{
    (bool Ok, CapabilityReason Reason, string Why) State();
    BuildCursorFacts Facts();
    int Begin(ulong owner, out ulong session);
    int Set(ulong owner, ulong session, WorldPosition position, Vector3 normal, byte? material);
    int Clear(ulong owner, ulong session);
    int End(ulong owner, ulong session, BuildCursorEnd why);
    BuildCursorStatus Status(ulong owner, ulong session);
    void WatchTicks();
}

/// <summary>The game's: kiln.client.build_cursor, Kiln.Client's session and local player, kiln.ui's screens and Kiln.Players.</summary>
internal sealed unsafe class BuildCursorGameHost : IBuildCursorHost
{
    private int _ticks;

    public (bool Ok, CapabilityReason Reason, string Why) State()
    {
        if (!Client.IsClient) return (false, CapabilityReason.WrongSide, "the building cursor belongs to a game client");
        if (BuildCursorNative.Members == null)
            return (false, CapabilityReason.ServiceMissing, "kiln.client.build_cursor is not here (a Kiln before 0.2.0-dev.32.16)");
        if (!Capabilities.Is(BuildCursor.Capability))
            return (false, CapabilityReason.SymbolMissing, Capabilities.Why(BuildCursor.Capability));
        return (true, CapabilityReason.None, "");
    }

    public BuildCursorFacts Facts()
    {
        var player = Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
        ScreenKind? screen = Ui.Screens.Available ? Ui.Screens.Current.Kind : null;
        bool? dead = player != EntityId.None ? PlayerStates.Check(player, PlayerStateId.Dead) : null;
        return new BuildCursorFacts(Client.InGame, Client.ClientWorldSession, player, screen, dead);
    }

    public int Begin(ulong owner, out ulong session)
    {
        session = 0;
        var t = BuildCursorNative.Members;
        if (t == null) return BuildCursorNative.Unavailable;
        ulong id = 0;
        var rc = t->Begin(owner, &id);
        session = id;
        return rc;
    }

    public int Set(ulong owner, ulong session, WorldPosition position, Vector3 normal, byte? material)
    {
        var t = BuildCursorNative.Members;
        if (t == null) return BuildCursorNative.Unavailable;
        var target = PackTarget(position, normal, material);
        return t->Set(owner, session, &target);
    }

    internal static BuildCursorNative.Target PackTarget(WorldPosition position, Vector3 normal, byte? material)
    {
        var target = new BuildCursorNative.Target
        {
            Size = (uint)sizeof(BuildCursorNative.Target),
            Flags = BuildCursorNative.TargetSet | (material.HasValue ? BuildCursorNative.TargetMaterial : 0u),
            Reserved = material.GetValueOrDefault(),
        };
        target.Position[0] = position.X;
        target.Position[1] = position.Y;
        target.Position[2] = position.Z;
        target.Normal[0] = normal.X;
        target.Normal[1] = normal.Y;
        target.Normal[2] = normal.Z;
        return target;
    }

    public int Clear(ulong owner, ulong session)
    {
        var t = BuildCursorNative.Members;
        return t == null ? BuildCursorNative.Unavailable : t->Set(owner, session, null);
    }

    public int End(ulong owner, ulong session, BuildCursorEnd why)
    {
        var t = BuildCursorNative.Members;
        return t == null ? BuildCursorNative.Unavailable : t->End(owner, session, (uint)why);
    }

    public BuildCursorStatus Status(ulong owner, ulong session)
    {
        var t = BuildCursorNative.Members;
        var s = new BuildCursorNative.Status { Size = (uint)sizeof(BuildCursorNative.Status) };
        if (t == null || t->GetStatus(owner, session, &s) != BuildCursorNative.Ok) return default;
        return new BuildCursorStatus(s.State, s.EndReason, s.HasTarget != 0, s.Applied);
    }

    // Kiln's own client tick (no mod owns it): the active session's end checks, once a step.
    public void WatchTicks()
    {
        if (Interlocked.Exchange(ref _ticks, 1) != 0) return;
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            Client.Tick += OnTick;
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void OnTick(in TickInfo tick)
    {
        try
        {
            BuildCursor.Check();
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"building cursor: {e}");
        }
    }
}

/// <summary>kiln.client.build_cursor v1 (native/core/abi/services/kiln_client_build_cursor.h). Byte-exact with the header:
/// Kiln.Ui.Tests' BuildCursorTests check every size and offset.</summary>
internal static unsafe class BuildCursorNative
{
    public const string Service = "kiln.client.build_cursor";
    public const int Ok = 0, InvalidArgument = 1, Unavailable = 3, Revoked = 6;  // KilnResult (kiln_api.h)
    public const int Busy = 200, Stale = 201;                                     // KILN_BUILD_CURSOR_ERR_*
    public const uint TargetSet = 1, TargetMaterial = 2;                          // KILN_BUILD_CURSOR_TARGET_*
    public const uint StateUnknown = 0, StateActive = 1, StateEnded = 2;          // KILN_BUILD_CURSOR_STATE_*

    /// <summary>KilnBuildCursorTarget (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Target
    {
        public uint Size, Flags;
        public fixed double Position[3];
        public fixed float Normal[3];
        public uint Reserved;
    }

    /// <summary>KilnBuildCursorStatus (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, State, EndReason, ClientSession, HasTarget, Reserved;
        public ulong Applied;
    }

    /// <summary>KilnClientBuildCursorApi (40 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> Begin;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Target*, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, ulong, uint, int> End;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Status*, int> GetStatus;
    }

    // The table found under a backend (a test swaps backends; a game has one): asked once per backend while it is there.
    private sealed record Found(IKilnBackend Backend, nint Address);
    private static volatile Found? _found;

    /// <summary>The table (header.size of at least 40), or null.</summary>
    public static Table* Members
    {
        get
        {
            var backend = Backend.Current;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) return (Table*)found.Address;
            var t = Services.Get<Table>(Service, 1);
            if (t != null) _found = new Found(backend, (nint)t);
            return t;
        }
    }
}
