// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces in C# (0.2.0-dev.33.3, native/core/abi/services/kiln_render.h "scene surfaces"):
// Render.DrawSurface, SurfaceDraw, SceneSurface and Render.OverrideSurface. A render texture's picture on a flat surface in
// the world, drawn by Kiln's overlay and tested against the game's scene depth (the copy world faces read). Overrides are
// applied here, in registration order, before a pass reaches the native side: no managed code runs in the overlay's frame.
// The snapshot on a plane in the world follows GreeneyeDS' Town Portals (MIT, town-portals-enshrouded); see
// docs/kiln/services/scene-textures-and-surfaces.md.
using System.Numerics;

namespace Kiln;

/// <summary>Where a render texture's picture shows in the world (<see cref="Render.DrawSurface"/>): a flat four-cornered
/// surface around <paramref name="Center"/>, <paramref name="Width"/> along <paramref name="Right"/> and
/// <paramref name="Height"/> along <paramref name="Up"/>. The texture's top left corner is at Center - Right * Width / 2 +
/// Up * Height / 2. Both sides show the picture (seen from behind it is mirrored). Since 0.2.0-dev.33.3.</summary>
/// <param name="Center">The surface's centre (world metres, within 1e9 of 0).</param>
/// <param name="Right">The texture's +x direction in the world (any length but 0; not parallel to <paramref name="Up"/>).</param>
/// <param name="Up">The texture's top direction in the world (any length but 0).</param>
/// <param name="Width">Metres along <paramref name="Right"/>, above 0 and at most 65,536.</param>
/// <param name="Height">Metres along <paramref name="Up"/>, above 0 and at most 65,536.</param>
/// <param name="Texture">The render texture whose newest picture it shows (any mod's; nothing while it has none).</param>
/// <param name="DisplayName">A name for logs and tools; null or blank: "Scene surface".</param>
public sealed record SceneSurface(WorldPosition Center, Vector3 Right, Vector3 Up, float Width, float Height, RenderTexture Texture,
    string DisplayName)
{
    private readonly string _displayName = NameOf(DisplayName);

    /// <summary>The name given, or "Scene surface". Never null. Since 0.2.0-dev.33.3.</summary>
    public string DisplayName { get => _displayName; init => _displayName = NameOf(value); }

    private static string NameOf(string? name) => string.IsNullOrWhiteSpace(name) ? "Scene surface" : name;

    internal void Validate(string param)
    {
        if (Texture is null) throw new ArgumentNullException(param, "a scene surface shows a render texture");
        if (!double.IsFinite(Center.X) || !double.IsFinite(Center.Y) || !double.IsFinite(Center.Z) ||
            Math.Abs(Center.X) > 1e9 || Math.Abs(Center.Y) > 1e9 || Math.Abs(Center.Z) > 1e9)
            throw new ArgumentOutOfRangeException(param, Center, "the centre is within 1e9 m of 0");
        if (!Finite(Right) || !Finite(Up)) throw new ArgumentOutOfRangeException(param, "Right and Up are finite");
        float r = Right.Length(), u = Up.Length();
        if (!(r > 1e-6f) || !(u > 1e-6f)) throw new ArgumentOutOfRangeException(param, "Right and Up are not zero");
        if (Vector3.Cross(Right / r, Up / u).Length() < 1e-3f) throw new ArgumentOutOfRangeException(param, "Right and Up are not parallel");
        if (!(Width > 0 && Width <= 65536f) || !(Height > 0 && Height <= 65536f))
            throw new ArgumentOutOfRangeException(param, "Width and Height are above 0 and at most 65,536 m");
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal RenderNative.Surface ToNative(SurfacePass pass, ulong texture, ulong replaces)
    {
        RenderNative.Surface s = default;
        s.Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<RenderNative.Surface>();
        s.Flags = pass.Hidden ? RenderNative.SurfaceHidden : 0;
        (s.X, s.Y, s.Z) = (Center.X, Center.Y, Center.Z);
        (s.RightX, s.RightY, s.RightZ) = (Right.X, Right.Y, Right.Z);
        (s.UpX, s.UpY, s.UpZ) = (Up.X, Up.Y, Up.Z);
        (s.Width, s.Height) = (Width, Height);
        s.Texture = texture;
        (s.TintR, s.TintG, s.TintB, s.TintA) = (pass.Tint.R / 255f, pass.Tint.G / 255f, pass.Tint.B / 255f, pass.Tint.A / 255f);
        (s.UvScaleX, s.UvScaleY, s.UvOffsetX, s.UvOffsetY) = (pass.UvTransform.X, pass.UvTransform.Y, pass.UvTransform.Z, pass.UvTransform.W);
        s.DepthMode = (uint)pass.Depth;
        s.DepthBias = pass.DepthBias;
        s.DepthBiasRel = pass.DepthBiasPerMetre;
        s.Priority = pass.Priority;
        s.Replaces = replaces;
        return s;
    }
}

/// <summary>A <see cref="SurfaceDraw"/>'s state. Since 0.2.0-dev.33.3.</summary>
public enum SurfaceDrawState
{
    /// <summary>Drawn at each of Kiln's overlay frames (<see cref="SurfaceDraw.LastFrame"/> says what the last one did). Since 0.2.0-dev.33.3.</summary>
    Live = 0,
    /// <summary>Not drawn any more: disposed, its mod unloaded, the world changed or another record took its place. Only the
    /// mod's own <see cref="SurfaceDraw.Update"/> makes an ended draw (not a disposed one) again; another mod's
    /// <see cref="Render.OverrideSurface"/> never does. Since 0.2.0-dev.33.3.</summary>
    Ended = 1,
    /// <summary>No scene surfaces here (a dedicated server, Kiln's overlay off, an older Kiln, a render texture that never
    /// worked): <see cref="SurfaceDraw.Detail"/> says why. Since 0.2.0-dev.33.3.</summary>
    Unavailable = 3,
}

/// <summary>Display names of <see cref="SurfaceDrawState"/>. Since 0.2.0-dev.33.3.</summary>
public static class SurfaceDrawStates
{
    /// <summary>A short name of the state for logs and tools. Never null. Since 0.2.0-dev.33.3.</summary>
    public static string DisplayName(this SurfaceDrawState state) => state switch
    {
        SurfaceDrawState.Live => "Live",
        SurfaceDrawState.Ended => "Ended",
        SurfaceDrawState.Unavailable => "Unavailable",
        _ => $"State {(int)state}",
    };
}

/// <summary>Why a <see cref="SurfaceDraw"/> is in its state. Since 0.2.0-dev.33.3.</summary>
public enum SurfaceDrawReason
{
    /// <summary>Nothing is wrong. Since 0.2.0-dev.33.3.</summary>
    None = 0,
    /// <summary>A dedicated server, or a process without Kiln's overlay or scene surfaces. Since 0.2.0-dev.33.3.</summary>
    NoBackend = 1,
    /// <summary>Kiln's overlay does not draw with Vulkan in this session. Since 0.2.0-dev.33.3.</summary>
    OverlayOff = 2,
    /// <summary>Disposed (ended). Since 0.2.0-dev.33.3.</summary>
    Released = 3,
    /// <summary>Its mod unloaded (ended). Since 0.2.0-dev.33.3.</summary>
    OwnerUnloaded = 4,
    /// <summary>The client world it was made in stopped, or another started (ended). Since 0.2.0-dev.33.3.</summary>
    WorldChanged = 5,
    /// <summary>Another native record took its place (ended). Since 0.2.0-dev.33.3.</summary>
    Replaced = 6,
}

/// <summary>Display names of <see cref="SurfaceDrawReason"/>. Since 0.2.0-dev.33.3.</summary>
public static class SurfaceDrawReasons
{
    /// <summary>A short, readable name of the reason. Never null or empty. Since 0.2.0-dev.33.3.</summary>
    public static string DisplayName(this SurfaceDrawReason reason) => reason switch
    {
        SurfaceDrawReason.None => "None",
        SurfaceDrawReason.NoBackend => "No scene surfaces here",
        SurfaceDrawReason.OverlayOff => "Kiln's overlay is off",
        SurfaceDrawReason.Released => "Released",
        SurfaceDrawReason.OwnerUnloaded => "Its mod unloaded",
        SurfaceDrawReason.WorldChanged => "The world changed",
        SurfaceDrawReason.Replaced => "Replaced",
        _ => $"Reason {(int)reason}",
    };
}

/// <summary>What Kiln's last overlay frame did with a live <see cref="SurfaceDraw"/>. Since 0.2.0-dev.33.3.</summary>
public enum SurfaceDrawOutcome
{
    /// <summary>Drawn. Since 0.2.0-dev.33.3.</summary>
    Drawn = 0,
    /// <summary>No overlay frame since it was made. Since 0.2.0-dev.33.3.</summary>
    Waiting = 1,
    /// <summary><see cref="SurfacePass.Hidden"/>. Since 0.2.0-dev.33.3.</summary>
    Hidden = 2,
    /// <summary>Its render texture has no picture (not Ready yet, disposed or ended). Since 0.2.0-dev.33.3.</summary>
    NoTexture = 3,
    /// <summary>Behind the camera or outside the view. Since 0.2.0-dev.33.3.</summary>
    OutOfView = 4,
    /// <summary><see cref="WorldFaceDepth.Tested"/> and the frame had no scene depth: omitted. Since 0.2.0-dev.33.3.</summary>
    NoDepth = 5,
    /// <summary>The camera was not known that frame. Since 0.2.0-dev.33.3.</summary>
    NoCamera = 6,
    /// <summary>Not live. Since 0.2.0-dev.33.3.</summary>
    Ended = 7,
    /// <summary>The surfaces' pipeline could not be made on the game's device. Since 0.2.0-dev.33.3.</summary>
    Gpu = 8,
}

/// <summary>Display names of <see cref="SurfaceDrawOutcome"/>. Since 0.2.0-dev.33.3.</summary>
public static class SurfaceDrawOutcomes
{
    /// <summary>A short, readable name of the outcome. Never null or empty. Since 0.2.0-dev.33.3.</summary>
    public static string DisplayName(this SurfaceDrawOutcome outcome) => outcome switch
    {
        SurfaceDrawOutcome.Drawn => "Drawn",
        SurfaceDrawOutcome.Waiting => "Waiting for a frame",
        SurfaceDrawOutcome.Hidden => "Hidden",
        SurfaceDrawOutcome.NoTexture => "No picture yet",
        SurfaceDrawOutcome.OutOfView => "Out of view",
        SurfaceDrawOutcome.NoDepth => "No scene depth",
        SurfaceDrawOutcome.NoCamera => "No camera",
        SurfaceDrawOutcome.Ended => "Ended",
        SurfaceDrawOutcome.Gpu => "GPU objects missing",
        _ => $"Outcome {(int)outcome}",
    };
}

/// <summary><see cref="Render.SurfaceStats"/>: the scene surfaces of every mod. Since 0.2.0-dev.33.3.</summary>
/// <param name="Available">Surfaces draw now (<see cref="Render.SurfacePassCapability"/>'s native side).</param>
/// <param name="Live">Live surfaces, all mods.</param>
/// <param name="Drawn">Surfaces drawn in the last overlay frame.</param>
/// <param name="DepthLive">The last overlay frame had the scene depth.</param>
/// <param name="Frames">Overlay frames that drew surfaces.</param>
/// <param name="Detail">Why surfaces or their depth are off, in words; empty when nothing is. Never null.</param>
public readonly record struct SceneSurfaceStats(bool Available, int Live, int Drawn, bool DepthLive, long Frames, string Detail)
{
    /// <summary>"Scene surfaces". Never null. Since 0.2.0-dev.33.3.</summary>
    public string DisplayName => "Scene surfaces";
}

/// <summary>A <see cref="SceneSurface"/> drawn with a <see cref="SurfacePass"/> for a mod (since 0.2.0-dev.33.3), by Kiln's
/// overlay at every frame while it lives: under world faces, Kiln's windows and <see cref="RenderDraw"/>'s drawings, and
/// tested against the game's scene depth as the pass says. It belongs to the calling mod: its unload disposes it, and it
/// also ends when the client world it was made in stops or another starts. A surface's placement and pass are fixed per
/// native record: <see cref="Update"/> registers a new one that replaces the old in the same step (no frame shows both or
/// neither). Where there are no scene surfaces it is Unavailable and <see cref="Detail"/> says why. Every member works on
/// any thread.</summary>
[ClientOnly]
public sealed unsafe class SurfaceDraw : IDisposable
{
    private readonly object _lock = new();
    private readonly RenderNative.TableSurfaces* _table;
    private ulong _handle;
    private RenderNative.SurfaceInfo _info;
    private string _detail;
    private SceneSurface _surface;
    private SurfacePass _pass, _effective;
    private long _version, _appliedGeneration = -1;
    private bool _disposed;
    internal ModContext? Owner { get; }
    internal bool Disposed => Volatile.Read(ref _disposed);

    internal SurfaceDraw(RenderNative.TableSurfaces* table, SceneSurface surface, SurfacePass pass, ModContext? owner, string detail)
    {
        _table = table;
        _surface = surface;
        _pass = _effective = pass;
        Owner = owner;
        _detail = detail;
        _info = new() { Size = (uint)sizeof(RenderNative.SurfaceInfo), State = (uint)SurfaceDrawState.Unavailable,
            Reason = (uint)SurfaceDrawReason.NoBackend, WhyNot = (uint)SurfaceDrawOutcome.Ended };
    }

    /// <summary>A late call's draw (since 1.0): Ended because its mod unloaded, as the unload ends a draw it made; no native
    /// record, never submitted, not kept.</summary>
    internal static SurfaceDraw OfUnloadedMod(SceneSurface surface, SurfacePass pass)
    {
        var d = new SurfaceDraw(null, surface, pass, null, UiModCalls.Unloaded);
        d._info.State = (uint)SurfaceDrawState.Ended;
        d._info.Reason = (uint)SurfaceDrawReason.OwnerUnloaded;
        return d;
    }

    /// <summary>The surface's name (<see cref="SceneSurface.DisplayName"/>). Never null. Since 0.2.0-dev.33.3.</summary>
    public string DisplayName { get { lock (_lock) return _surface.DisplayName; } }
    /// <summary>Where it draws (the last <see cref="Update"/>'s). Never null. Since 0.2.0-dev.33.3.</summary>
    public SceneSurface Surface { get { lock (_lock) return _surface; } }
    /// <summary>The pass the mod asked for. Never null. Since 0.2.0-dev.33.3.</summary>
    public SurfacePass Pass { get { lock (_lock) return _pass; } }
    /// <summary>The pass drawn: <see cref="Pass"/> after every <see cref="Render.OverrideSurface"/> edit. Never null. Since 0.2.0-dev.33.3.</summary>
    public SurfacePass EffectivePass { get { lock (_lock) return _effective; } }

    private RenderNative.SurfaceInfo Read()
    {
        lock (_lock)
        {
            Refresh();
            return _info;
        }
    }

    private void Refresh()
    {
        if (_handle == 0 || _disposed || _table == null) return;
        RenderNative.SurfaceInfo info = default;
        info.Size = (uint)sizeof(RenderNative.SurfaceInfo);
        if (_table->SurfaceInfoOf(_handle, &info) == 0)
        {
            _info = info;
            _detail = RenderNative.Text(info.Detail, 128);
        }
        else
        {
            _info.State = (uint)SurfaceDrawState.Ended;
            _info.Reason = (uint)SurfaceDrawReason.Released;
            _info.WhyNot = (uint)SurfaceDrawOutcome.Ended;
            _detail = "the surface's native record is gone (surface_clear)";
        }
    }

    /// <summary>The current state, also after disposal. Since 0.2.0-dev.33.3.</summary>
    public SurfaceDrawState State => (SurfaceDrawState)Read().State;
    /// <summary>Why it is in its state (None while live). Since 0.2.0-dev.33.3.</summary>
    public SurfaceDrawReason Reason => (SurfaceDrawReason)Read().Reason;
    /// <summary>What the last overlay frame did with it. Since 0.2.0-dev.33.3.</summary>
    public SurfaceDrawOutcome LastFrame => (SurfaceDrawOutcome)Read().WhyNot;
    /// <summary>The last frame tested it against the scene depth. Since 0.2.0-dev.33.3.</summary>
    public bool DepthTested => Read().Tested != 0;
    /// <summary>The overlay frame (present count) that last drew it; 0 before the first. Since 0.2.0-dev.33.3.</summary>
    public ulong Frame => Read().Frame;

    /// <summary>The brightness multiplier used on the last draw (0 black to 1 unchanged), or null without an
    /// estimate. Includes the wall's colour and anything in front of it. See <see cref="SurfacePass.LightFrom"/>.
    /// Since 1.0.</summary>
    public float? Brightness
    {
        get
        {
            var value = Read().Brightness;
            return value is > 0 and <= 256 ? (value - 1) / 255f : null;
        }
    }
    /// <summary>Why, in words; empty when nothing is wrong. Never null. Since 0.2.0-dev.33.3.</summary>
    public string Detail { get { lock (_lock) { Refresh(); return _detail; } } }

    /// <summary>Registers the surface again with a new placement and pass: the new native record replaces the old in the same
    /// step (overrides apply to the new pass). Returns None when taken, else why not (the draw is not live). Since 0.2.0-dev.33.3.</summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of its range.</exception>
    /// <exception cref="ObjectDisposedException">The draw, or the surface's render texture, was disposed.</exception>
    /// <exception cref="InvalidOperationException">Called from inside a surface override's edit.</exception>
    public SurfaceDrawReason Update(SceneSurface surface, SurfacePass pass)
    {
        Render.CheckSurface(surface, pass);
        SceneSurfaces.RequireNotEditing();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _surface = surface;
            _pass = pass;
            _version++;
        }
        return Submit(SceneSurfaces.Snapshot(out var generation), generation, force: true);
    }

    /// <summary>Computes the effective pass with <paramref name="edits"/> and hands the surface to kiln.render, replacing the
    /// live native record. An older override generation than the one applied is ignored (unless forced by a new placement).
    /// Unforced (an override change) it only replaces a live record: an ended draw stays ended until its mod's own Update,
    /// and a draw whose render texture was disposed stays live with NoTexture.</summary>
    internal SurfaceDrawReason Submit(SceneSurfaces.Edit[] edits, long generation, bool force = false)
    {
        SceneSurface surface;
        SurfacePass pass;
        long version;
        lock (_lock)
        {
            if (_disposed) return SurfaceDrawReason.Released;
            if (!force && generation <= _appliedGeneration) return SurfaceDrawReason.None;
            (surface, pass, version) = (_surface, _pass, _version);
        }
        var effective = SceneSurfaces.Apply(surface, pass, edits);  // mods' code: outside the draw's lock
        lock (_lock)
        {
            if (_disposed) return SurfaceDrawReason.Released;
            if (version != _version || (!force && generation <= _appliedGeneration)) return SurfaceDrawReason.None;  // a newer one won
            _effective = effective;
            _appliedGeneration = Math.Max(_appliedGeneration, generation);
            if (_table == null) return (SurfaceDrawReason)_info.Reason;
            Refresh();  // the native record's state now, not the one the mod last looked at
            var live = _handle != 0 && _info.State == (uint)SurfaceDrawState.Live;
            if (!force && !live) return (SurfaceDrawReason)_info.Reason;  // never made again by another mod's override
            var texture = surface.Texture.NativeHandle;
            if (texture == 0 && !force) return SurfaceDrawReason.None;  // its texture was disposed: live, NoTexture, as it was
            if (texture == 0)
            {
                EndLocked(SurfaceDrawState.Unavailable, SurfaceDrawReason.NoBackend,
                    $"its render texture has no native texture ({surface.Texture.State}: {surface.Texture.Detail})");
                return SurfaceDrawReason.NoBackend;
            }
            RenderNative.LitSurface request = new() { Base = surface.ToNative(effective, texture, live ? _handle : 0) };
            var light = effective.LightFrom?.NativeHandle ?? 0;
            if (light != 0 && RenderNative.TP != null)
            {
                request.Base.Size = (uint)sizeof(RenderNative.LitSurface);
                request.Base.Flags |= RenderNative.SurfaceLight;
                request.Light = light;
                // the native side multiplies by the estimate and never goes over 1
                request.Base.TintR *= effective.LightGain;
                request.Base.TintG *= effective.LightGain;
                request.Base.TintB *= effective.LightGain;
            }
            ulong handle = 0;
            var rc = _table->SurfaceCreate(UiModCalls.OwnerId(Owner), &request.Base, &handle);
            if (rc == 2 && !force)  // it ended meanwhile (the world, surface_clear): it stays ended
            {
                Refresh();
                return (SurfaceDrawReason)_info.Reason;
            }
            if (rc == 2 && live)  // the old record ended meanwhile (the world, surface_clear): its own Update makes a fresh one
            {
                request.Base.Replaces = 0;
                rc = _table->SurfaceCreate(UiModCalls.OwnerId(Owner), &request.Base, &handle);
            }
            if (rc == 6)
            {
                UiModCalls.Refuse(Owner);
                EndLocked(SurfaceDrawState.Ended, SurfaceDrawReason.OwnerUnloaded, UiModCalls.Unloaded);
                return SurfaceDrawReason.OwnerUnloaded;
            }
            if (rc == 1) throw new ArgumentOutOfRangeException(nameof(surface), "kiln.render refused the surface's values");
            if (rc != 0 || handle == 0)
            {
                _detail = $"kiln.render could not make a scene surface (result {rc})";
                return (SurfaceDrawReason)_info.Reason;
            }
            if (_handle != 0 && !live) _table->SurfaceRelease(_handle);  // an ended record: forget nothing, end it for sure
            _handle = handle;
            Refresh();
            return SurfaceDrawReason.None;
        }
    }

    private void EndLocked(SurfaceDrawState state, SurfaceDrawReason reason, string detail)
    {
        if (_handle != 0 && _table != null) _table->SurfaceRelease(_handle);
        _handle = 0;
        _info.State = (uint)state;
        _info.Reason = (uint)reason;
        _info.WhyNot = (uint)SurfaceDrawOutcome.Ended;
        _detail = detail;
    }

    /// <summary>Ends the draw now. Idempotent; also called when the mod unloads. Since 0.2.0-dev.33.3.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Refresh();
            _disposed = true;
            if (_handle != 0 && _table != null) _table->SurfaceRelease(_handle);
            _handle = 0;
            if (_info.State == (uint)SurfaceDrawState.Live)
            {
                _info.State = (uint)SurfaceDrawState.Ended;
                _info.Reason = (uint)SurfaceDrawReason.Released;
                _detail = "released";
            }
            _info.WhyNot = (uint)SurfaceDrawOutcome.Ended;
        }
        SceneSurfaces.Forget(this);
    }
}

/// <summary>The live draws and the overrides (any thread). Overrides apply in registration order; a change re-submits every
/// live draw with the new effective pass.</summary>
internal static class SceneSurfaces
{
    private static readonly object Lock = new();
    private static readonly List<SurfaceDraw> Draws = new();
    private static readonly List<Edit> Edits = new();
    private static long _generation;
    [ThreadStatic] private static bool _editing;

    /// <summary>A registered override (<see cref="Render.OverrideSurface"/>): disposing it removes it.</summary>
    internal sealed class Edit : IDisposable
    {
        private int _said;
        internal Edit(ModContext? owner, Func<SceneSurface, SurfacePass, SurfacePass> fn) => (Owner, Fn) = (owner, fn);
        internal ModContext? Owner { get; }
        internal Func<SceneSurface, SurfacePass, SurfacePass> Fn { get; }
        internal volatile bool Removed;
        public string DisplayName => "Surface override";
        public void Dispose() => Remove(this);

        // One log line per override: an edit that keeps failing does not flood kiln.log.
        internal void Fault(SceneSurface s, string what, Exception? e = null)
        {
            if (Interlocked.Exchange(ref _said, 1) != 0) return;
            var text = $"a surface override {what} for \"{s.DisplayName}\": its edit is skipped (logged once)";
            if (Owner is not null) Owner.Log.Error(e ?? new InvalidOperationException(what), text);
            else UiEngine.Log(LogLevel.Error, e is null ? text : $"{text}: {e}");
        }
    }

    internal static void RequireNotEditing()
    {
        if (_editing) throw new InvalidOperationException("scene surfaces cannot be drawn, updated or overridden from inside a surface override's edit");
    }

    internal static Edit[] Snapshot(out long generation)
    {
        lock (Lock)
        {
            generation = _generation;
            return Edits.ToArray();
        }
    }

    /// <summary><paramref name="pass"/> after each edit in order; an edit that throws, returns null or returns a value out of
    /// range is skipped (logged once).</summary>
    internal static SurfacePass Apply(SceneSurface surface, SurfacePass pass, Edit[] edits)
    {
        foreach (var e in edits)
        {
            if (e.Removed || e.Owner is { Alive: false }) continue;
            using var admission = ModAttribution.Admit(e.Owner);
            if (admission.Refused) continue;
            SurfacePass? next;
            var prevMod = ModAttribution.Capture();
            var prevEditing = _editing;
            _editing = true;
            try
            {
                prevMod.SwitchTo(e.Owner);
                next = e.Fn(surface, pass);
            }
            catch (Exception ex)
            {
                e.Fault(surface, "threw", ex);
                continue;
            }
            finally
            {
                _editing = prevEditing;
                prevMod.Restore();
            }
            if (next is null)
            {
                e.Fault(surface, "returned null");
                continue;
            }
            try
            {
                next.Validate("edit");
            }
            catch (ArgumentException ex)
            {
                e.Fault(surface, "returned a pass out of range", ex);
                continue;
            }
            pass = next;
        }
        return pass;
    }

    internal static void Track(SurfaceDraw draw)
    {
        try
        {
            UiModCalls.Watch(draw.Owner);
            lock (Lock)
            {
                UiModCalls.RequireAlive(draw.Owner);
                Draws.RemoveAll(d => d.Disposed);
                Draws.Add(draw);
            }
        }
        catch
        {
            draw.Dispose();  // creation raced the owner's unload: never orphan the native surface
            throw;
        }
    }

    internal static void Forget(SurfaceDraw draw)
    {
        lock (Lock) Draws.Remove(draw);
    }

    internal static IDisposable Add(ModContext? owner, Func<SceneSurface, SurfacePass, SurfacePass> fn)
    {
        var e = new Edit(owner, fn);
        UiModCalls.Watch(owner);
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            Edits.Add(e);
            _generation++;
        }
        ResubmitAll();
        return e;
    }

    private static void Remove(Edit e)
    {
        lock (Lock)
        {
            if (!Edits.Remove(e)) return;
            e.Removed = true;
            _generation++;
        }
        ResubmitAll();
    }

    /// <summary>The mod's unload: its draws end, its overrides go (the other mods' draws are re-submitted without them).</summary>
    internal static void Retire(ModContext mod)
    {
        SurfaceDraw[] draws;
        bool edits;
        lock (Lock)
        {
            draws = Draws.Where(d => ReferenceEquals(d.Owner, mod)).ToArray();
            Draws.RemoveAll(d => ReferenceEquals(d.Owner, mod));
            var removed = Edits.Where(e => ReferenceEquals(e.Owner, mod)).ToArray();
            foreach (var e in removed) e.Removed = true;
            edits = Edits.RemoveAll(e => ReferenceEquals(e.Owner, mod)) > 0;
            if (edits) _generation++;
        }
        foreach (var d in draws) d.Dispose();
        if (edits) ResubmitAll();
    }

    private static void ResubmitAll()
    {
        SurfaceDraw[] draws;
        lock (Lock) draws = Draws.Where(d => !d.Disposed).ToArray();
        var edits = Snapshot(out var generation);
        foreach (var d in draws)
        {
            try
            {
                d.Submit(edits, generation);
            }
            catch (InvalidOperationException)
            {
                // its mod is unloading: its unload ends it
            }
        }
    }

    internal static int OverrideCount { get { lock (Lock) return Edits.Count; } }

    /// <summary>Tests only: every draw ends and every override goes (before a fake table is freed).</summary>
    internal static void ResetForTests()
    {
        SurfaceDraw[] draws;
        lock (Lock)
        {
            draws = Draws.ToArray();
            Draws.Clear();
            foreach (var e in Edits) e.Removed = true;
            Edits.Clear();
            _generation++;
        }
        foreach (var d in draws) d.Dispose();
    }
}

public static partial class Render
{
    /// <summary>Scene surfaces (<see cref="DrawSurface"/>): available on a game client once Kiln's overlay draws with Vulkan on
    /// the game's device; pending before that, unavailable with the reason otherwise (<see cref="Capabilities.Why"/>).
    /// Surfaces draw without the scene depth too (<see cref="SurfaceDepthCapability"/>). Since 0.2.0-dev.33.3.</summary>
    public const string SurfacePassCapability = "render.surface_pass";

    /// <summary>Scene surfaces tested against the game's scene depth (<see cref="WorldFaceDepth.Tested"/>): the depth world
    /// faces read (<see cref="FaceDepthCapability"/>). A frame of anti-aliasing that does not upscale still has no depth:
    /// <see cref="SurfaceDraw.LastFrame"/> says NoDepth then. Since 0.2.0-dev.33.3.</summary>
    public const string SurfaceDepthCapability = "render.surface_depth";

    /// <summary><see cref="SurfacePassCapability"/> is available now. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static bool SurfacesAvailable => Capabilities.Is(SurfacePassCapability);

    /// <summary><see cref="SurfaceDepthCapability"/> is available now. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static bool SurfaceDepthAvailable => Capabilities.Is(SurfaceDepthCapability);

    internal static void CheckSurface(SceneSurface surface, SurfacePass pass)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(pass);
        surface.Validate(nameof(surface));
        pass.Validate(nameof(pass));
        ObjectDisposedException.ThrowIf(surface.Texture.Disposed, surface.Texture);
    }

    /// <summary>Draws <paramref name="surface"/> with <paramref name="pass"/> for the calling mod (since 0.2.0-dev.33.3), at
    /// every frame until the result is disposed. Never null: where scene surfaces do not work it is Unavailable and
    /// <see cref="SurfaceDraw.Detail"/> says why. Overrides (<see cref="OverrideSurface"/>) edit the pass first. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) gets a draw that has already
    /// Ended, with the reason OwnerUnloaded (its Detail "the mod has unloaded"), that Kiln neither keeps nor submits (since 1.0).
    /// Any thread.</summary>
    /// <param name="surface">Where the picture shows.</param>
    /// <param name="pass">How it draws (<see cref="SurfacePass.Default"/>: the whole picture, tested against the scene depth).</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of its range.</exception>
    /// <exception cref="ObjectDisposedException">The surface's render texture was disposed.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading, or the call comes from a surface override's edit.</exception>
    [AnyThread]
    public static unsafe SurfaceDraw DrawSurface(SceneSurface surface, SurfacePass pass)
    {
        CheckSurface(surface, pass);
        SceneSurfaces.RequireNotEditing();
        // a late call: an Ended draw (OwnerUnloaded) Kiln does not keep or submit, not even as Kiln's own
        if (!UiModCalls.TryCaller("Render.DrawSurface", out var owner)) return SurfaceDraw.OfUnloadedMod(surface, pass);
        UiModCalls.RequireAlive(owner);
        UiCaps.Rows.Ensure();
        var table = UiNative.Available ? RenderNative.TS : null;
        var detail = !UiNative.Available ? "Kiln's overlay (kiln.ui) is not here"
            : RenderNative.Available ? "kiln.render has no scene surfaces (older than 0.2.0-dev.33.3)" : "kiln.render is not here";
        var draw = new SurfaceDraw(table, surface, pass, owner, detail);
        SceneSurfaces.Track(draw);
        draw.Submit(SceneSurfaces.Snapshot(out var generation), generation, force: true);
        return draw;
    }

    /// <summary>Edits the pass of every scene surface, every mod's, before Kiln hands it to the overlay (since 0.2.0-dev.33.3):
    /// <paramref name="edit"/> gets the surface and the pass so far and returns the pass to use. Overrides apply in the order
    /// they were registered; registering or disposing one re-submits every live surface. The edit runs on the thread that
    /// draws, updates or (un)registers, never in the overlay's frame; it must not draw, update or override surfaces itself.
    /// An edit that throws, returns null or a value out of range is skipped for that surface and logged once. Disposing the result removes the override; the mod's unload does too. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) adds no override and returns a
    /// handle that does nothing (since 1.0). Any thread.</summary>
    /// <param name="edit">The edit: (surface, pass so far) → the pass to use.</param>
    /// <exception cref="ArgumentNullException"><paramref name="edit"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading, or the call comes from a surface override's edit.</exception>
    [AnyThread]
    public static IDisposable OverrideSurface(Func<SceneSurface, SurfacePass, SurfacePass> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        SceneSurfaces.RequireNotEditing();
        if (!UiModCalls.TryCaller("Render.OverrideSurface", out var owner)) return UiModCalls.Nothing();  // a late call edits nothing
        UiModCalls.RequireAlive(owner);
        return SceneSurfaces.Add(owner, edit);
    }

    /// <summary>Every mod's scene surfaces together and why they are off; null without kiln.render's scene surfaces. Since 0.2.0-dev.33.3.</summary>
    [AnyThread]
    public static unsafe SceneSurfaceStats? SurfaceStats
    {
        get
        {
            if (RenderNative.ReadSurfaceStatus() is not { } s) return null;
            return new SceneSurfaceStats(s.Available != 0, (int)s.Live, (int)s.Drawn, s.Depth != 0, (long)s.Frames, RenderNative.Text(s.Detail, 128));
        }
    }
}
