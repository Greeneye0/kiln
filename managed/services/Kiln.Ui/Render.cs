// SPDX-License-Identifier: MIT
// Kiln.Ui render events: code every presented frame, 2D drawing in pixels and drawing at world positions with the game's
// camera. Native side: kiln.render (native/core/abi/services/kiln_render.h). Usage: docs/kiln/render.md.
using System.Numerics;

namespace Kiln;

/// <summary>
/// Posted on the Kiln event bus once per presented frame of the game client, while anything subscribes to it
/// (Forge: <c>RenderGuiEvent</c> / <c>RenderLevelStageEvent</c>). Draw through <see cref="Draw"/> (pixels) and
/// <see cref="World"/> (world positions) during the handler.
/// </summary>
/// <remarks>
/// <para><b>Game menus:</b> since 0.2.0-dev.31, <see cref="World"/> draws nothing while one of the game's menus covers the world
/// (map, inventory, crafting, storage, character, journal, skill tree, NPC dialog, pause and settings, and the main menu,
/// loading and cinematic screens): its markers, labels, icons, lines, boxes and rings are left out for that frame. Its
/// projection (<see cref="WorldDraw.ToScreen"/>, <see cref="WorldDraw.Ready"/>) and return values stay as they were, so a mod's
/// own logic does not change. On the HUD, in the text chat, on a screen Kiln does not know and while the game's screen is not
/// known it draws as before. <see cref="WorldOverMenus"/> draws over the menus too, and <see cref="Draw"/> (pixels) is never
/// hidden. <see cref="PlayHud"/> (since 0.2.0-dev.32.2) is pixel drawing with <see cref="World"/>'s rule: drawn only on the
/// play HUD, nothing while one of those menus is open; <see cref="PlayHudShown"/> says which this frame is.</para>
/// </remarks>
/// <remarks>
/// <para><b>Thread:</b> the game's render thread (the thread presenting frames), not the tick thread. Read only what your
/// mod keeps itself (copies, snapshots); act on the game with <c>Client.Post</c> (client world) or
/// <c>Context.Scheduler.Post</c> (server world); post bus events with <c>Events.Enqueue</c>.</para>
/// <para><b>Budget:</b> each handler gets <see cref="Render.HandlerBudgetMs"/> per frame. A handler that runs over it in
/// most frames, stalls a frame for over 100 ms three times, or throws five times is turned off (logged, and a toast says
/// which mod). Hard stalls count during warm-up and on faults. Nothing can interrupt a handler that is running, so keep it short.</para>
/// <para>The event object, <see cref="Draw"/> and <see cref="World"/> are reused every frame: don't keep them.</para>
/// <para>Never posted on a dedicated server. Subscribing there is harmless.</para>
/// </remarks>
public sealed class RenderFrameEvent : KilnEvent
{
    internal override bool TickDispatchAllowed => false;

    // Runs when the first handler subscribes (the bus runs an event class's static constructor then).
    static RenderFrameEvent() => RenderDispatch.Start();

    internal RenderFrameEvent()
    {
        Draw = new RenderDraw();
        PlayHud = new RenderDraw(this);
        World = new WorldDraw(this, overMenus: false);
        WorldOverMenus = new WorldDraw(this, overMenus: true);
    }

    /// <summary>Overlay frames since the game started.</summary>
    public ulong Frame { get; internal set; }

    /// <summary>Seconds since the previous frame (at most 0.25).</summary>
    public float DeltaSeconds { get; internal set; }

    /// <summary>Frames per second, smoothed over about half a second.</summary>
    public float Fps { get; internal set; }

    /// <summary>Screen size in pixels.</summary>
    public float Width { get; internal set; }

    /// <summary>Screen height in pixels (<see cref="Width"/> is the width).</summary>
    public float Height { get; internal set; }

    /// <summary>UI scale (DPI); multiply your own pixel sizes by it.</summary>
    public float Scale { get; internal set; }

    /// <summary>The Kiln menu is open.</summary>
    public bool MenuOpen { get; internal set; }

    /// <summary>A Kiln screen or window has the mouse and keyboard.</summary>
    public bool Capturing { get; internal set; }

    /// <summary>The camera the game renders with this frame (<see cref="RenderCamera.Valid"/> expires 500 ms after the last write,
    /// or is false when the camera is not found on this game build).</summary>
    public RenderCamera Camera { get; internal set; }

    /// <summary>The game's screen (main menu, in game, map, ...): the one read for this frame (since 0.2.0-dev.31; read again at
    /// each call before).</summary>
    public GameScreen Screen => ScreenSnapshot ?? Ui.Screens.Current;

    /// <summary>The game's screen read once for this frame; null: not known (no game UI integration, or the read failed).</summary>
    internal GameScreen? ScreenSnapshot { get; set; }

    /// <summary>A known game menu covers the world this frame: <see cref="World"/> submits nothing.</summary>
    internal bool OverGameMenu => ScreenSnapshot is { } s && WorldDraw.HiddenOn(s.Kind);

    /// <summary>Drawing in pixels, under Kiln's windows and over the game's picture, the game's menus included.</summary>
    public RenderDraw Draw { get; }

    /// <summary>Drawing in pixels like <see cref="Draw"/>, but only on the game's play HUD: it draws nothing while one of the
    /// game's menus covers the world (the screens <see cref="World"/> leaves out: map, inventory, crafting, storage, character,
    /// journal, skill tree, NPC dialog, pause and settings, and the main menu, loading and cinematic screens), so a mod's HUD
    /// does not sit over the game's menus. In the text chat, on a screen Kiln does not know and while the game's screen is
    /// not known it draws as <see cref="Draw"/>. <see cref="RenderDraw.MeasureText"/> measures the same either way.
    /// Since 0.2.0-dev.32.2.</summary>
    public RenderDraw PlayHud { get; }

    /// <summary>True when the game's play HUD shows this frame: no known game menu covers the world, so <see cref="PlayHud"/>
    /// and <see cref="World"/> draw (also true in the text chat, on a screen Kiln does not know and while the game's screen is
    /// not known). The same test as <see cref="GameScreen.CoversWorld"/> on <see cref="Screen"/>, negated. Since
    /// 0.2.0-dev.32.2.</summary>
    public bool PlayHudShown => !OverGameMenu;

    /// <summary>Drawing at world positions with <see cref="Camera"/>. Draws nothing while a game menu (map, inventory, crafting,
    /// ...) is open; see <see cref="WorldOverMenus"/>.</summary>
    public WorldDraw World { get; }

    /// <summary>Drawing at world positions like <see cref="World"/>, but also while a game menu (map, inventory, crafting, ...)
    /// covers the world: for a mod that means to draw there. Since 0.2.0-dev.31.</summary>
    public WorldDraw WorldOverMenus { get; }
}

/// <summary>The game's camera: where it is, where it looks, its lens.</summary>
/// <remarks>World metres, x east, y up, z north. Camera space: x right, y up, z forward. Read from the live client
/// renderer's finalised frame camera (with camera shake and the rendered field of view), falling back to
/// <c>ClientPlayerInput.camera</c> (which also supplies <see cref="Distance"/>).</remarks>
public readonly struct RenderCamera
{
    internal RenderCamera(in RenderNative.Camera c)
    {
        Valid = c.Valid != 0 && RenderMath.ValidLens(c.FovY) && RenderMath.ValidRotation(new Quaternion(c.Qx, c.Qy, c.Qz, c.Qw));
        Position = new WorldPosition(c.X, c.Y, c.Z);
        Rotation = Valid ? Quaternion.Normalize(new Quaternion(c.Qx, c.Qy, c.Qz, c.Qw)) : Quaternion.Identity;
        FovY = c.FovY > 0 ? c.FovY : MathF.PI / 3;
        Aspect = c.Aspect;
        Near = c.Near;
        Far = c.Far;
        Distance = c.Distance;
        Frame = c.Frame;
        AgeMs = c.AgeMs;
    }

    /// <summary>A camera for tests and tools.</summary>
    public RenderCamera(WorldPosition position, Quaternion rotation, float fovY, float near = 0.1f, float distance = 0)
    {
        Valid = double.IsFinite(position.X) && double.IsFinite(position.Y) && double.IsFinite(position.Z) &&
            RenderMath.ValidLens(fovY) && RenderMath.ValidRotation(rotation);
        Position = position;
        Rotation = Valid ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        FovY = fovY;
        Near = near;
        Far = 10000;
        Distance = distance;
        Aspect = 0;
        Frame = 0;
        AgeMs = 0;
    }

    /// <summary>A camera was written in the last half second (in game).</summary>
    public bool Valid { get; }

    /// <summary>Where the camera is, in world metres.</summary>
    public WorldPosition Position { get; }

    /// <summary>Turns camera space into world space.</summary>
    public Quaternion Rotation { get; }

    /// <summary>Vertical field of view in radians.</summary>
    public float FovY { get; }

    /// <summary>The game's own aspect value (projection uses the screen's width / height).</summary>
    public float Aspect { get; }

    /// <summary>The near plane's distance, in metres.</summary>
    public float Near { get; }
    /// <summary>The far plane's distance, in metres.</summary>
    public float Far { get; }

    /// <summary>Distance of the third-person camera from what it looks at (the character), metres.</summary>
    public float Distance { get; }

    /// <summary>Camera writes since the game started (one per client frame).</summary>
    public ulong Frame { get; }

    /// <summary>Milliseconds since the game last wrote the camera.</summary>
    public uint AgeMs { get; }

    /// <summary>The view direction (unit vector, world space).</summary>
    public Vector3 Forward => (Vector3)RenderMath.Rotate(Rotation, 0, 0, 1);

    /// <summary>The camera's right direction (unit vector, world space).</summary>
    public Vector3 Right => (Vector3)RenderMath.Rotate(Rotation, 1, 0, 0);
    /// <summary>The camera's up direction (unit vector, world space).</summary>
    public Vector3 Up => (Vector3)RenderMath.Rotate(Rotation, 0, 1, 0);

    /// <summary>Compass heading of the view in degrees: 0 north (+z), 90 east (+x), 180 south, 270 west.</summary>
    public double Heading
    {
        get
        {
            var f = Forward;
            var h = Math.Atan2(f.X, f.Z) * 180 / Math.PI;
            return h < 0 ? h + 360 : h;
        }
    }

    /// <summary>Degrees above the horizon (negative: looking down).</summary>
    public double Pitch => Math.Asin(Math.Clamp(Forward.Y, -1f, 1f)) * 180 / Math.PI;

    /// <summary>What the camera looks at: <see cref="Position"/> + <see cref="Forward"/> x <see cref="Distance"/> (about
    /// the character's head in third person).</summary>
    public WorldPosition Pivot
    {
        get
        {
            var f = Forward;
            return new WorldPosition(Position.X + f.X * Distance, Position.Y + f.Y * Distance, Position.Z + f.Z * Distance);
        }
    }

    /// <summary>A world point in camera space (x right, y up, z forward; metres).</summary>
    public (double X, double Y, double Z) ToCameraSpace(WorldPosition p)
    {
        var inv = new Quaternion(-Rotation.X, -Rotation.Y, -Rotation.Z, Rotation.W);
        var v = RenderMath.Rotate(inv, p.X - Position.X, p.Y - Position.Y, p.Z - Position.Z);
        return (v.X, v.Y, v.Z);
    }

    /// <summary>Pixels of a world point on a <paramref name="width"/> x <paramref name="height"/> screen. False when it is
    /// behind the camera (do not draw it then; <see cref="WorldDraw.ToScreenClamped"/> gives an edge position).</summary>
    public bool Project(WorldPosition p, float width, float height, out Vector2 screen, out float depth)
    {
        var (x, y, z) = ToCameraSpace(p);
        return RenderMath.ProjectCamera(this, x, y, z, width, height, out screen, out depth);
    }
}

/// <summary>The projection kiln.render uses (also native/services/ui/render_math.h).</summary>
/// <summary>Where a trimmed image goes (pure; kiln.ui's image_rect.h does the same for UiDraw's trimmed draws).</summary>
internal static class ImageTrim
{
    public readonly record struct Quad(float X0, float Y0, float X1, float Y1, float U0, float V0, float U1, float V1);

    public static Quad Whole(float x0, float y0, float x1, float y1) => new(x0, y0, x1, y1, 0, 0, 1, 1);

    /// <summary>The opaque rectangle (<paramref name="rx"/>, <paramref name="ry"/>, <paramref name="rw"/> x
    /// <paramref name="rh"/> pixels) of an <paramref name="iw"/> x <paramref name="ih"/> image as UVs, fitted inside the box
    /// keeping its aspect ratio, centred. A bad size (none, outside the image): the whole image over the box.</summary>
    public static Quad Fit(uint rx, uint ry, uint rw, uint rh, int iw, int ih, float x0, float y0, float x1, float y1)
    {
        if (iw <= 0 || ih <= 0 || rw == 0 || rh == 0 || rx + rw > (uint)iw || ry + rh > (uint)ih) return Whole(x0, y0, x1, y1);
        float bx = Math.Min(x0, x1), by = Math.Min(y0, y1), bw = Math.Abs(x1 - x0), bh = Math.Abs(y1 - y0);
        var k = Math.Min(bw / rw, bh / rh);
        float w = rw * k, h = rh * k, ox = bx + (bw - w) / 2, oy = by + (bh - h) / 2;
        return new(ox, oy, ox + w, oy + h, (float)rx / iw, (float)ry / ih, (float)(rx + rw) / iw, (float)(ry + rh) / ih);
    }
}

internal static class RenderMath
{
    public readonly record struct D3(double X, double Y, double Z)
    {
        public static explicit operator Vector3(D3 d) => new((float)d.X, (float)d.Y, (float)d.Z);
    }

    public static D3 Rotate(Quaternion q, double vx, double vy, double vz)
    {
        double x = q.X, y = q.Y, z = q.Z, w = q.W;
        var tx = 2.0 * (y * vz - z * vy);
        var ty = 2.0 * (z * vx - x * vz);
        var tz = 2.0 * (x * vy - y * vx);
        return new D3(vx + w * tx + (y * tz - z * ty), vy + w * ty + (z * tx - x * tz), vz + w * tz + (x * ty - y * tx));
    }

    public static bool ValidLens(float fov) => float.IsFinite(fov) && fov > 0 && fov < MathF.PI;
    public static bool ValidRotation(Quaternion q) => float.IsFinite(q.LengthSquared()) && q.LengthSquared() > 1e-12f;

    public static float NearPlane(in RenderCamera c) => float.IsFinite(c.Near) && c.Near > 0.01f ? c.Near : 0.05f;

    public static bool ProjectCamera(in RenderCamera c, double x, double y, double z, float width, float height, out Vector2 screen,
        out float depth)
    {
        screen = default;
        depth = 0;
        if (!c.Valid || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
            !float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0) return false;
        var aspect = (double)width / height;
        var t = Math.Tan(c.FovY * 0.5);
        double tx, ty;
        if (Render.FieldOfViewIsHorizontal)
        {
            tx = t;
            ty = t / aspect;
        }
        else
        {
            tx = t * aspect;
            ty = t;
        }
        var front = z > NearPlane(c);
        var zz = Math.Abs(z) < 1e-6 ? (z < 0 ? -1e-6 : 1e-6) : z;
        var sx = (x / (zz * tx) * 0.5 + 0.5) * width;
        var sy = (0.5 - y / (zz * ty) * 0.5) * height;
        screen = new Vector2(Clamp(sx), Clamp(sy));
        depth = (float)z;
        return front;
    }

    // Clip in camera space before perspective division, preserving lines whose endpoints are far off screen.
    internal static bool ClipLine(in RenderCamera c, (double X, double Y, double Z) a, (double X, double Y, double Z) b,
        float width, float height, out Vector2 sa, out Vector2 sb)
    {
        sa = sb = default;
        if (!c.Valid || width <= 0 || height <= 0 || !float.IsFinite(width) || !float.IsFinite(height) ||
            !double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(a.Z) ||
            !double.IsFinite(b.X) || !double.IsFinite(b.Y) || !double.IsFinite(b.Z)) return false;
        var t = Math.Tan(c.FovY / 2.0);
        var aspect = (double)width / height;
        var horizontal = Render.FieldOfViewIsHorizontal;
        var tx = horizontal ? t : t * aspect;
        var ty = horizontal ? t / aspect : t;
        var near = NearPlane(c) + 1e-6;
        // Sequential plane clipping also avoids subtracting enormous screen coordinates after projection.
        if (!Plane(ref a, ref b, a.Z - near, b.Z - near) ||
            !Plane(ref a, ref b, a.X + a.Z * tx, b.X + b.Z * tx) ||
            !Plane(ref a, ref b, a.Z * tx - a.X, b.Z * tx - b.X) ||
            !Plane(ref a, ref b, a.Y + a.Z * ty, b.Y + b.Z * ty) ||
            !Plane(ref a, ref b, a.Z * ty - a.Y, b.Z * ty - b.Y)) return false;
        return ProjectCamera(c, a.X, a.Y, a.Z, width, height, out sa, out _) &&
            ProjectCamera(c, b.X, b.Y, b.Z, width, height, out sb, out _);
    }

    private static bool Plane(ref (double X, double Y, double Z) a, ref (double X, double Y, double Z) b, double da, double db)
    {
        if (!double.IsFinite(da) || !double.IsFinite(db) || (da < 0 && db < 0)) return false;
        if ((da < 0) == (db < 0)) return true;
        // Scale the distances before dividing so da-db cannot overflow.
        var scale = Math.Max(Math.Abs(da), Math.Abs(db));
        var t = (da / scale) / (da / scale - db / scale);
        var cut = (a.X * (1 - t) + b.X * t, a.Y * (1 - t) + b.Y * t, a.Z * (1 - t) + b.Z * t);
        if (da < 0) a = cut;
        else b = cut;
        return true;
    }

    private static float Clamp(double v) => double.IsFinite(v) ? (float)Math.Clamp(v, -1e7, 1e7) : (v < 0 ? -1e7f : 1e7f);
}

/// <summary>Text alignment for <see cref="RenderDraw.Text(float, float, string, Color?, float, TextAlign, TextStyle, bool)"/>
/// and its game-style overload.</summary>
public enum TextAlign
{
    /// <summary>The text starts at x.</summary>
    Left,
    /// <summary>The text is centred on x.</summary>
    Center,
    /// <summary>The text ends at x.</summary>
    Right,
}

/// <summary>Text look for <see cref="RenderDraw.Text(float, float, string, Color?, float, TextAlign, TextStyle, bool)"/>.</summary>
public enum TextStyle
{
    /// <summary>Plain text.</summary>
    Plain,
    /// <summary>Text with a drop shadow. The default of
    /// <see cref="RenderDraw.Text(float, float, string, Color?, float, TextAlign, TextStyle, bool)"/>.</summary>
    Shadow,
    /// <summary>Text with an outline.</summary>
    Outline,
}

/// <summary>Named game text appearances for <see cref="RenderDraw.GameText(float, float, string, GameTextStyle, float, TextAlign)"/>.
/// Since 0.2.0-dev.32.2.</summary>
public enum GameTextStyle : uint
{
    /// <summary>The existing overlay text: white with its default shadow, not a game style.</summary>
    None = 0,
    /// <summary>HUD player names: small regular text with a dark outline.</summary>
    PlayerName = 1,
    /// <summary>Player names on the map: bold text with a dark outline.</summary>
    MapPlayerName = 2,
    /// <summary>Map marker labels: plain regular white text.</summary>
    MapLabel = 3,
    /// <summary>Map location names: spaced uppercase text in muted warm grey with an outline.</summary>
    PlaceName = 4,
    /// <summary>HUD boss names: bold, spaced uppercase text with a dark outline.</summary>
    BossName = 5,
    /// <summary>Menu titles: large bold, spaced uppercase text.</summary>
    Title = 6,
    /// <summary>HUD celebration headlines: bold, spaced uppercase text with an outline.</summary>
    Notice = 7,
    /// <summary>Menu button hints: small regular white text.</summary>
    Hint = 8,
    /// <summary>Kiln's screen title: 46 units, bold capitals, tracked (the design's type scale, at the UI scale and the player's text scale). Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiScreenTitle = 32,
    /// <summary>Kiln's window and detail titles: 43 units, bold. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiWindowTitle = 33,
    /// <summary>Kiln's subsection titles: 30 units, bold. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiSubsection = 34,
    /// <summary>A row's name in Kiln's lists: 25 units, bold. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiListName = 35,
    /// <summary>Kiln's body text: 24 units. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiBody = 36,
    /// <summary>Values, choices and hints: 21 units. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiControl = 37,
    /// <summary>Second lines and metadata: 18 units, the secondary colour. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiSecondary = 38,
    /// <summary>Caps captions: 16 units, bold capitals, widely tracked. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiCaption = 39,
    /// <summary>Small origin marks and labels: 14 units, bold gold capitals. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiMark = 40,
    /// <summary>State tabs: 18 units, bold capitals. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiTab = 41,
    /// <summary>A button's label: 21 units, bold, the buttons' cream. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiButton = 42,
    /// <summary>A key cap's legend: 15 units, bold, dark. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiKeycap = 43,
    /// <summary>An empty field's hint: 22 units, italic. Experimental (KILNX033).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX033", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx033")]
    UiPlaceholder = 44,
}

/// <summary>Marker shapes for <see cref="WorldDraw.Marker"/>.</summary>
public enum MarkerShape
{
    /// <summary>A diamond.</summary>
    Diamond,
    /// <summary>A circle.</summary>
    Circle,
    /// <summary>A square.</summary>
    Square,
    /// <summary>A triangle.</summary>
    Triangle,
    /// <summary>A cross.</summary>
    Cross,
}

/// <summary>Immediate-mode drawing in pixels (origin top left, y down) for a <see cref="RenderFrameEvent"/> handler. Drawn
/// under every Kiln window, screen, HUD line and toast, over the game's picture (<see cref="RenderFrameEvent.Draw"/>), or only
/// on the play HUD (<see cref="RenderFrameEvent.PlayHud"/>). Only valid during the handler.</summary>
[ClientOnly]
public sealed unsafe class RenderDraw
{
    internal RenderDraw() { }

    // RenderFrameEvent.PlayHud: valid when the frame's Draw is (the same handler), and draws nothing over a game menu
    internal RenderDraw(RenderFrameEvent playHudOf) => _playHudOf = playHudOf;

    private readonly RenderFrameEvent? _playHudOf;
    private int _thread;
    internal bool Active => _playHudOf is { } f ? f.Draw.Active : Volatile.Read(ref _thread) == Environment.CurrentManagedThreadId;
    internal void Begin() => Volatile.Write(ref _thread, Environment.CurrentManagedThreadId);
    internal void End() => Volatile.Write(ref _thread, 0);
    // drawing: nothing over a game menu for PlayHud; measuring (M) is the same either way
    private RenderNative.Table* T => Active && (_playHudOf is null || _playHudOf.PlayHudShown) ? RenderNative.T : null;
    private RenderNative.Table* M => Active ? RenderNative.T : null;

    /// <summary>A line from (x0, y0) to (x1, y1) in pixels.</summary>
    public void Line(float x0, float y0, float x1, float y1, Color color, float thickness = 1)
    {
        if (T != null) T->Line(x0, y0, x1, y1, color.Rgba, thickness);
    }

    /// <summary>A line from <paramref name="a"/> to <paramref name="b"/> in pixels.</summary>
    public void Line(Vector2 a, Vector2 b, Color color, float thickness = 1) => Line(a.X, a.Y, b.X, b.Y, color, thickness);

    /// <summary>A rectangle outline from (x0, y0) to (x1, y1).</summary>
    public void Rect(float x0, float y0, float x1, float y1, Color color, float thickness = 1, float rounding = 0)
    {
        if (T != null) T->Rect(x0, y0, x1, y1, color.Rgba, rounding, thickness, 0);
    }

    /// <summary>A filled rectangle from (x0, y0) to (x1, y1).</summary>
    public void FillRect(float x0, float y0, float x1, float y1, Color color, float rounding = 0)
    {
        if (T != null) T->Rect(x0, y0, x1, y1, color.Rgba, rounding, 1, 1);
    }

    /// <summary>A circle outline; <paramref name="segments"/> 0 = automatic.</summary>
    public void Circle(float x, float y, float radius, Color color, float thickness = 1, int segments = 0)
    {
        if (T != null) T->Circle(x, y, radius, color.Rgba, segments, thickness, 0);
    }

    /// <summary>A filled circle; <paramref name="segments"/> 0 = automatic.</summary>
    public void FillCircle(float x, float y, float radius, Color color, int segments = 0)
    {
        if (T != null) T->Circle(x, y, radius, color.Rgba, segments, 1, 1);
    }

    /// <summary>A triangle outline through three points.</summary>
    public void Triangle(Vector2 a, Vector2 b, Vector2 c, Color color, float thickness = 1)
    {
        if (T != null) T->Triangle(a.X, a.Y, b.X, b.Y, c.X, c.Y, color.Rgba, thickness, 0);
    }

    /// <summary>A filled triangle through three points.</summary>
    public void FillTriangle(Vector2 a, Vector2 b, Vector2 c, Color color)
    {
        if (T != null) T->Triangle(a.X, a.Y, b.X, b.Y, c.X, c.Y, color.Rgba, 1, 1);
    }

    /// <summary>Connected lines through <paramref name="points"/> (2..4096).</summary>
    public void Polyline(ReadOnlySpan<Vector2> points, Color color, float thickness = 1, bool closed = false)
    {
        if (T == null || points.Length < 2) return;
        fixed (Vector2* p = points) T->Polyline((float*)p, (uint)points.Length, color.Rgba, thickness, closed ? 1 : 0, 0);
    }

    /// <summary>A filled convex polygon (3..4096 points, clockwise on screen).</summary>
    public void FillPolygon(ReadOnlySpan<Vector2> points, Color color)
    {
        if (T == null || points.Length < 3) return;
        fixed (Vector2* p = points) T->Polyline((float*)p, (uint)points.Length, color.Rgba, 1, 1, 1);
    }

    /// <summary>A filled arrow head at <paramref name="tip"/> pointing along <paramref name="angle"/> (radians, 0 = right,
    /// pi/2 = down), <paramref name="size"/> pixels long.</summary>
    public void Arrow(Vector2 tip, float angle, float size, Color color)
    {
        var d = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        var n = new Vector2(-d.Y, d.X);
        var back = tip - d * size;
        FillTriangle(tip, back + n * (size * 0.5f), back - n * (size * 0.5f), color);
    }

    /// <summary>Text at (x, y): the top left corner, the top centre (<see cref="TextAlign.Center"/>) or the top right.
    /// <paramref name="size"/> 0 = the overlay's font size; <paramref name="middle"/> centres it vertically on y.</summary>
    public void Text(float x, float y, string text, Color? color = null, float size = 0, TextAlign align = TextAlign.Left,
        TextStyle style = TextStyle.Shadow, bool middle = false)
    {
        if (T == null || string.IsNullOrEmpty(text)) return;
        uint flags = style switch { TextStyle.Shadow => 1u, TextStyle.Outline => 2u, _ => 0u };
        flags |= align switch { TextAlign.Center => 4u, TextAlign.Right => 16u, _ => 0u };
        if (middle) flags |= 8u;
        T->Text(x, y, (color ?? Color.White).Rgba, size, flags, Utf8.Of(text));
    }

    /// <summary>Text at (x, y) in a named game style. Since 0.2.0-dev.32.2.</summary>
    /// <remarks>
    /// <para>Positions are pixels. Size is in UI units of the font's em, as the game sizes its text: one em is units *
    /// min(viewport width / 1920, viewport height / 1080) pixels, without multiplying by Kiln's UI scale. A non-positive
    /// size selects the style's default. Alignment places the text's left edge, centre or right edge at x. The style
    /// supplies the game face, colours, uppercase, tracking and effects; outlines approximate the game's shader with eight
    /// copies at one pixel. The game's own styles have no italic; Kiln's <c>Ui*</c> styles (KILNX033) are sized by
    /// <c>UiGameLook.Scale</c> instead and may be italic.</para>
    /// <para>Only valid inside the frame callback, on its render thread, like the other drawing calls.
    /// With <see cref="GameTextStyle.None"/> or an older native table (no <c>ui.text_styles</c> capability), calls the existing
    /// <see cref="Text(float, float, string, Color?, float, TextAlign, TextStyle, bool)"/> with its default white colour and
    /// shadow, preserving size and alignment. In that fallback, size is pixels (0 = the overlay's font size), not UI units.</para>
    /// </remarks>
    public void GameText(float x, float y, string text, GameTextStyle style, float size = 0, TextAlign align = TextAlign.Left)
    {
        if (T == null || string.IsNullOrEmpty(text)) return;
        var t = RenderNative.T4;
        if (style == GameTextStyle.None || t == null)
        {
            Text(x, y, text, size: size, align: align);
            return;
        }
        var utf8 = Utf8.Of(text);
        // Utf8.Of's pinned buffer uses GetMaxByteCount, leaving room for this C-string terminator.
        utf8.Ptr[utf8.Len] = 0;
        uint flags = align switch { TextAlign.Center => 4u, TextAlign.Right => 16u, _ => 0u };
        t->TextStyled((uint)style, x, y, utf8.Ptr, size, flags);
    }

    /// <summary>The size in pixels of <paramref name="text"/> at <paramref name="size"/> (0 = the overlay's font size); (0, 0) outside the handler.</summary>
    public (float Width, float Height) MeasureText(string text, float size = 0)
    {
        if (M == null) return (0, 0);
        float w, h;
        M->TextSize(Utf8.Of(text), size, &w, &h);
        return (w, h);
    }

    /// <summary>A character preview stretched over the rectangle through its kiln.ui image handle, or nothing before
    /// a completed frame exists. Same UVs and tint as <see cref="Image(UiImage, float, float, float, float, Color?)"/>. Since 0.2.0-dev.32.2.</summary>
    public void CharacterPreview(UiCharacterPreview preview, float x0, float y0, float x1, float y1, Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (T == null) return;
        var handle = preview.ImageHandle;
        if (handle != 0) T->Image(handle, x0, y0, x1, y1, 0, 0, 1, 1, (tint ?? Color.White).Rgba);
    }

    /// <summary>An image (<see cref="Ui.LoadImage(string)"/>, a PNG in your mod, or an item's icon from <see cref="Ui.ItemImage"/>)
    /// stretched over the rectangle. It shows from the frame after it was loaded (an item's icon: its placeholder until then).</summary>
    public void Image(UiImage image, float x0, float y0, float x1, float y1, Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        var handle = image.Item is { } item ? ItemIcons.Handle(item, Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)), out _, out _) : image.Handle;
        if (T == null || handle == 0) return;
        T->Image(handle, x0, y0, x1, y1, 0, 0, 1, 1, (tint ?? Color.White).Rgba);
    }

    /// <summary>An image over the rectangle like <see cref="Image(UiImage, float, float, float, float, Color?)"/>, but only
    /// its art (since 0.2.0-dev.29.16): the transparent margin is left out and the art fitted
    /// inside the rectangle, keeping its aspect ratio, centred. For the game's item icons (<see cref="Ui.ItemImage"/>).</summary>
    public void ImageTrimmed(UiImage image, float x0, float y0, float x1, float y1, Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        int iw = image.Width, ih = image.Height;
        var px = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        var handle = image.Item is { } item ? ItemIcons.Handle(item, ItemIcons.TrimmedPixels(item, px), out iw, out ih) : image.Handle;
        if (T == null || handle == 0) return;
        var q = UiNative.ImageOpaqueRect(handle, out var rx, out var ry, out var rw, out var rh)
            ? ImageTrim.Fit(rx, ry, rw, rh, iw, ih, x0, y0, x1, y1)
            : ImageTrim.Whole(x0, y0, x1, y1);
        T->Image(handle, q.X0, q.Y0, q.X1, q.Y1, q.U0, q.V0, q.U1, q.V1, (tint ?? Color.White).Rgba);
    }

    /// <summary>Part of an image over the rectangle (since 0.2.0-dev.29.16): (<paramref name="u0"/>, <paramref name="v0"/>)
    /// to (<paramref name="u1"/>, <paramref name="v1"/>) in texture coordinates, 0..1 across the image (u1 &lt; u0 flips
    /// it). A sprite sheet's cell, a crop of a picture.</summary>
    public void ImagePart(UiImage image, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        var span = Math.Max(Math.Max(Math.Abs(u1 - u0), Math.Abs(v1 - v0)), 1f / 256);
        var px = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)) / span;
        var handle = image.Item is { } item ? ItemIcons.Handle(item, px, out _, out _) : image.Handle;
        if (T == null || handle == 0) return;
        T->Image(handle, x0, y0, x1, y1, u0, v0, u1, v1, (tint ?? Color.White).Rgba);
    }

    /// <summary>An image centred on (x, y), <paramref name="width"/> x <paramref name="height"/> pixels (0 = its own
    /// size).</summary>
    public void ImageCentered(UiImage image, float x, float y, float width = 0, float height = 0, Color? tint = null)
    {
        var w = width > 0 ? width : image.Width;
        var h = height > 0 ? height : image.Height;
        Image(image, x - w / 2, y - h / 2, x + w / 2, y + h / 2, tint);
    }

    /// <summary>An image over any four-cornered area (since 0.2.0-dev.32.14): its top left, top right, bottom right and
    /// bottom left corners at <paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/> and <paramref name="d"/>
    /// (pixels). The picture is spread over the quad's two triangles without perspective: split a large slanted area into
    /// cells (as <see cref="WorldDraw.Image"/> does). Draws nothing without kiln.render v6 (<see cref="Render.WorldImageCapability"/>).</summary>
    public void ImageQuad(UiImage image, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color? tint = null) =>
        ImageQuad(image, a, b, c, d, new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1), tint);

    /// <summary><see cref="ImageQuad(UiImage, Vector2, Vector2, Vector2, Vector2, Color?)"/> with each corner's texture
    /// coordinates (0..1 across the image): part of an image on the quad. Since 0.2.0-dev.32.14.</summary>
    public void ImageQuad(UiImage image, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD,
        Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (T == null) return;
        var px = MathF.Max(Vector2.Distance(a, c), Vector2.Distance(b, d));
        var handle = image.Item is { } item ? ItemIcons.Handle(item, px, out _, out _) : image.Handle;
        if (handle != 0) Quad(handle, a, b, c, d, uvA, uvB, uvC, uvD, (tint ?? Color.White).Rgba);
    }

    internal void Quad(ulong handle, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD, uint rgba)
    {
        var t6 = T != null ? RenderNative.T6 : null;
        if (t6 == null || t6->ImageQuad == null) return;
        float* xy = stackalloc float[8] { a.X, a.Y, b.X, b.Y, c.X, c.Y, d.X, d.Y };
        float* uv = stackalloc float[8] { uvA.X, uvA.Y, uvB.X, uvB.Y, uvC.X, uvC.Y, uvD.X, uvD.Y };
        t6->ImageQuad(handle, xy, uv, rgba);
    }
}

/// <summary>Drawing at world positions (metres) with the frame's camera. Nothing is drawn while the camera is not valid,
/// and points behind the camera are skipped (lines and boxes are cut at the near plane). <see cref="RenderFrameEvent.World"/>
/// also draws nothing while a game menu covers the world (since 0.2.0-dev.31; the projection and the return values are the
/// same either way); <see cref="RenderFrameEvent.WorldOverMenus"/> draws there too.</summary>
[ClientOnly]
public sealed class WorldDraw
{
    private readonly RenderFrameEvent _frame;
    private readonly bool _overMenus;

    internal WorldDraw(RenderFrameEvent frame, bool overMenus = false)
    {
        _frame = frame;
        _overMenus = overMenus;
    }

    /// <summary>The game screens that cover the world: the in-game menus and the screens outside a world. Not the HUD, the
    /// text chat, a screen Kiln does not know (<see cref="ScreenKind.Other"/>) or no screen known (<see cref="ScreenKind.None"/>).</summary>
    internal static bool HiddenOn(ScreenKind kind) => kind is ScreenKind.Title or ScreenKind.MainMenu or ScreenKind.Loading or
        ScreenKind.Cinematic or ScreenKind.Credits or ScreenKind.PauseMenu or ScreenKind.Settings or ScreenKind.Inventory or
        ScreenKind.Map or ScreenKind.Journal or ScreenKind.Character or ScreenKind.Crafting or ScreenKind.SkillTree or
        ScreenKind.Storage or ScreenKind.Dialog;

    /// <summary>This view submits its primitives this frame (not hidden by a game menu).</summary>
    internal bool Submits => _overMenus || !_frame.OverGameMenu;

    private RenderDraw D => _frame.Draw;
    private RenderCamera Cam => _frame.Camera;

    /// <summary>The camera is known this frame.</summary>
    public bool Ready => _frame.Camera.Valid;

    /// <summary>Metres from the camera.</summary>
    public double DistanceTo(WorldPosition p) => Cam.Position.DistanceTo(p);

    /// <summary>Pixels of <paramref name="p"/>; false when it is behind the camera or there is no camera.</summary>
    public bool ToScreen(WorldPosition p, out Vector2 screen)
    {
        screen = default;
        return Ready && Cam.Project(p, _frame.Width, _frame.Height, out screen, out _);
    }

    /// <summary>Like <see cref="ToScreen"/>, but a point off screen or behind the camera is placed on the screen's edge
    /// (inset by <paramref name="margin"/> pixels) in its direction. Returns true when the point is on screen;
    /// <paramref name="angle"/> is the direction from the screen's centre (radians, 0 = right, pi/2 = down), for an
    /// arrow.</summary>
    public bool ToScreenClamped(WorldPosition p, float margin, out Vector2 screen, out float angle)
    {
        screen = new Vector2(_frame.Width / 2, _frame.Height / 2);
        angle = MathF.PI / 2;
        if (!Ready || !float.IsFinite(margin) || !float.IsFinite(_frame.Width) || !float.IsFinite(_frame.Height) ||
            _frame.Width <= 0 || _frame.Height <= 0) return false;
        var (x, y, z) = Cam.ToCameraSpace(p);
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return false;
        var front = RenderMath.ProjectCamera(Cam, x, y, z, _frame.Width, _frame.Height, out var s, out _);
        var c = new Vector2(_frame.Width / 2, _frame.Height / 2);
        margin = Math.Clamp(margin, 0, MathF.Min(c.X, c.Y));
        var half = new Vector2(c.X - margin, c.Y - margin);
        if (front && MathF.Abs(s.X - c.X) <= half.X && MathF.Abs(s.Y - c.Y) <= half.Y)
        {
            screen = s;
            var d0 = s - c;
            angle = d0.LengthSquared() > 1e-6f ? MathF.Atan2(d0.Y, d0.X) : MathF.PI / 2;
            return true;
        }
        // direction in pixel space (y down); behind the camera the camera-space x/y still say which side it lies on
        var length = Math.Max(Math.Abs(x), Math.Abs(y));
        var d = length > 1e-12 ? new Vector2((float)(x / length), (float)(-y / length)) : new Vector2(0, 1);
        var k = MathF.Min(half.X / MathF.Max(MathF.Abs(d.X), 1e-6f), half.Y / MathF.Max(MathF.Abs(d.Y), 1e-6f));
        screen = c + d * k;
        angle = MathF.Atan2(d.Y, d.X);
        return false;
    }

    /// <summary>A marker of <paramref name="size"/> pixels (times the UI scale) at <paramref name="p"/>.</summary>
    public bool Marker(WorldPosition p, Color color, float size = 10, MarkerShape shape = MarkerShape.Diamond, bool outline = true)
    {
        if (!ToScreen(p, out var s)) return false;
        if (Submits) DrawShape(s, color, size * _frame.Scale, shape, outline);
        return true;
    }

    internal void DrawShape(Vector2 s, Color color, float r, MarkerShape shape, bool outline)
    {
        var dark = new Color(0, 0, 0, (byte)(color.A * 3 / 4));
        switch (shape)
        {
            case MarkerShape.Circle:
                if (outline) D.FillCircle(s.X, s.Y, r + 1.5f, dark);
                D.FillCircle(s.X, s.Y, r, color);
                break;
            case MarkerShape.Square:
                if (outline) D.FillRect(s.X - r - 1.5f, s.Y - r - 1.5f, s.X + r + 1.5f, s.Y + r + 1.5f, dark);
                D.FillRect(s.X - r, s.Y - r, s.X + r, s.Y + r, color);
                break;
            case MarkerShape.Triangle:  // pointing down at the spot
            {
                var o = outline ? 2f : 0f;
                if (outline) D.FillTriangle(new(s.X - r - o, s.Y - 2 * r - o), new(s.X + r + o, s.Y - 2 * r - o), new(s.X, s.Y + o), dark);
                D.FillTriangle(new(s.X - r, s.Y - 2 * r), new(s.X + r, s.Y - 2 * r), new(s.X, s.Y), color);
                break;
            }
            case MarkerShape.Cross:
                if (outline)
                {
                    D.Line(s.X - r, s.Y - r, s.X + r, s.Y + r, dark, 4);
                    D.Line(s.X - r, s.Y + r, s.X + r, s.Y - r, dark, 4);
                }
                D.Line(s.X - r, s.Y - r, s.X + r, s.Y + r, color, 2);
                D.Line(s.X - r, s.Y + r, s.X + r, s.Y - r, color, 2);
                break;
            default:
            {
                Span<Vector2> q = [new(s.X, s.Y - r), new(s.X + r, s.Y), new(s.X, s.Y + r), new(s.X - r, s.Y)];
                if (outline)
                {
                    var o = r + 1.5f;
                    Span<Vector2> qo = [new(s.X, s.Y - o), new(s.X + o, s.Y), new(s.X, s.Y + o), new(s.X - o, s.Y)];
                    D.FillPolygon(qo, dark);
                }
                D.FillPolygon(q, color);
                break;
            }
        }
    }

    /// <summary>Text centred above <paramref name="p"/>, raised by <paramref name="offsetY"/> pixels (times the UI scale).</summary>
    public bool Label(WorldPosition p, string text, Color? color = null, float size = 0, float offsetY = 14,
        TextStyle style = TextStyle.Outline)
    {
        if (!ToScreen(p, out var s)) return false;
        if (Submits) D.Text(s.X, s.Y - offsetY * _frame.Scale, text, color, size, TextAlign.Center, style, middle: true);
        return true;
    }

    /// <summary>An image centred on <paramref name="p"/>, <paramref name="size"/> pixels wide (times the UI scale; the
    /// height follows the image).</summary>
    public bool Icon(WorldPosition p, UiImage image, float size = 32, Color? tint = null)
    {
        if (!ToScreen(p, out var s) || image.Width <= 0) return false;
        var w = size * _frame.Scale;
        var h = w * image.Height / image.Width;
        if (Submits) D.Image(image, s.X - w / 2, s.Y - h / 2, s.X + w / 2, s.Y + h / 2, tint);
        return true;
    }

    /// <summary>An image on a flat rectangle in the world (since 0.2.0-dev.32.14): centred on <paramref name="center"/>,
    /// <paramref name="width"/> metres along <paramref name="right"/> and <paramref name="height"/> metres along
    /// <paramref name="up"/> (directions, normalised here; the image's top edge is on the <paramref name="up"/> side, its
    /// left on the other side of <paramref name="right"/>). A <see cref="RenderTexture"/>'s image shows a captured picture
    /// there: a window to where it was taken. It is drawn in Kiln's overlay over the game's 3D view, so nothing in the
    /// world hides it, and split into cells (up to 16 x 16) so its perspective holds; cells reaching behind the camera
    /// are left out. Returns true when any of it was drawn or would have been (a game menu hides <see cref="RenderFrameEvent.World"/>);
    /// false without a camera, kiln.render v6 (<see cref="Render.WorldImageCapability"/>), a usable plane or anything in
    /// front of the camera.</summary>
    public bool Image(UiImage image, WorldPosition center, Vector3 right, Vector3 up, float width, float height, Color? tint = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!Ready || !RenderNative.HasImageQuad || !(width > 0) || !(height > 0) || !float.IsFinite(width) || !float.IsFinite(height)) return false;
        if (!(right.LengthSquared() > 1e-12f) || !(up.LengthSquared() > 1e-12f) || !float.IsFinite(right.LengthSquared()) ||
            !float.IsFinite(up.LengthSquared())) return false;
        var r = Vector3.Normalize(right) * width;
        var u = Vector3.Normalize(up) * height;
        var origin = new WorldPosition(center.X - r.X / 2 + u.X / 2, center.Y - r.Y / 2 + u.Y / 2, center.Z - r.Z / 2 + u.Z / 2);
        var cam = Cam;
        // the plane's corners on screen choose the cells: about one per 96 pixels of its longest side, 1..16
        Span<Vector2> corner = stackalloc Vector2[4];
        var front = 0;
        for (var i = 0; i < 4; i++)
        {
            float cu = i is 1 or 2 ? 1 : 0, cv = i >= 2 ? 1 : 0;
            if (Point(cam, origin, r, u, cu, cv, out corner[i])) front++;
        }
        if (front == 0) return false;
        var span = MathF.Max(MathF.Max(Vector2.Distance(corner[0], corner[2]), Vector2.Distance(corner[1], corner[3])), 1);
        var n = front < 4 ? 16 : Math.Clamp((int)MathF.Ceiling(span / 96), 1, 16);
        var handle = image.Item is { } item ? ItemIcons.Handle(item, span, out _, out _) : image.Handle;
        if (handle == 0) return false;
        Span<Vector2> grid = stackalloc Vector2[(n + 1) * (n + 1)];
        Span<bool> ok = stackalloc bool[(n + 1) * (n + 1)];
        for (var y = 0; y <= n; y++)
            for (var x = 0; x <= n; x++)
                ok[y * (n + 1) + x] = Point(cam, origin, r, u, (float)x / n, (float)y / n, out grid[y * (n + 1) + x]);
        var rgba = (tint ?? Color.White).Rgba;
        var drawn = false;
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                int i00 = y * (n + 1) + x, i10 = i00 + 1, i01 = i00 + n + 1, i11 = i01 + 1;
                if (!ok[i00] || !ok[i10] || !ok[i11] || !ok[i01]) continue;
                drawn = true;
                if (!Submits) continue;
                float u0 = (float)x / n, u1 = (float)(x + 1) / n, v0 = (float)y / n, v1 = (float)(y + 1) / n;
                D.Quad(handle, grid[i00], grid[i10], grid[i11], grid[i01], new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1),
                    new Vector2(u0, v1), rgba);
            }
        return drawn;
    }

    // a point of the plane (s along right, t along down from the top left) on screen; false behind the camera
    private bool Point(in RenderCamera cam, WorldPosition origin, Vector3 right, Vector3 up, float s, float t, out Vector2 screen)
    {
        var p = new WorldPosition(origin.X + right.X * s - up.X * t, origin.Y + right.Y * s - up.Y * t, origin.Z + right.Z * s - up.Z * t);
        var (x, y, z) = cam.ToCameraSpace(p);
        return RenderMath.ProjectCamera(cam, x, y, z, _frame.Width, _frame.Height, out screen, out _);
    }

    /// <summary>A line between two world points, cut where it passes behind the camera.</summary>
    public void Line(WorldPosition a, WorldPosition b, Color color, float thickness = 2)
    {
        if (!Ready || !Submits) return;
        var va = Cam.ToCameraSpace(a);
        var vb = Cam.ToCameraSpace(b);
        CameraLine(va, vb, color, thickness);
    }

    private void CameraLine((double X, double Y, double Z) a, (double X, double Y, double Z) b, Color color, float thickness)
    {
        if (RenderMath.ClipLine(Cam, a, b, _frame.Width, _frame.Height, out var sa, out var sb))
            D.Line(sa, sb, color, thickness);
    }

    /// <summary>The edges of an axis-aligned box between two corners.</summary>
    public void Box(WorldPosition min, WorldPosition max, Color color, float thickness = 2)
    {
        if (!Ready || !Submits) return;
        Span<(double X, double Y, double Z)> c = stackalloc (double, double, double)[8];
        for (var i = 0; i < 8; i++)
            c[i] = Cam.ToCameraSpace(new WorldPosition((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z));
        ReadOnlySpan<int> edges = [0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7];
        for (var e = 0; e < edges.Length; e += 2) CameraLine(c[edges[e]], c[edges[e + 1]], color, thickness);
    }

    /// <summary>A box of <paramref name="size"/> metres centred on <paramref name="center"/>.</summary>
    public void Box(WorldPosition center, Vector3 size, Color color, float thickness = 2) =>
        Box(new WorldPosition(center.X - size.X / 2, center.Y - size.Y / 2, center.Z - size.Z / 2),
            new WorldPosition(center.X + size.X / 2, center.Y + size.Y / 2, center.Z + size.Z / 2), color, thickness);

    /// <summary>A level ring of <paramref name="radius"/> metres around <paramref name="center"/> (on the ground at its
    /// height).</summary>
    public void Circle(WorldPosition center, double radius, Color color, float thickness = 2, int segments = 48)
    {
        if (!Ready || !Submits || radius <= 0) return;
        segments = Math.Clamp(segments, 8, 256);
        var prev = Cam.ToCameraSpace(new WorldPosition(center.X + radius, center.Y, center.Z));
        for (var i = 1; i <= segments; i++)
        {
            var a = i * 2 * Math.PI / segments;
            var cur = Cam.ToCameraSpace(new WorldPosition(center.X + Math.Cos(a) * radius, center.Y, center.Z + Math.Sin(a) * radius));
            CameraLine(prev, cur, color, thickness);
            prev = cur;
        }
    }
}

/// <summary>Render events, the game's camera and frame diagnostics (client).</summary>
[ClientOnly]
public static partial class Render
{
    /// <summary>Render events and drawing work in this process (a game client with Kiln's overlay).</summary>
    public static bool Available => RenderNative.Available && UiNative.Available;

    /// <summary>The game's camera is found on this build (world drawing works).</summary>
    public static bool CameraAvailable => RenderNative.ReadStatus() is { Camera: 1 };

    /// <summary>The latest camera. Any thread; inside a <see cref="RenderFrameEvent"/> use its <c>Camera</c>, which is the
    /// same for the whole frame.</summary>
    [AnyThread]
    public static RenderCamera Camera => new(RenderNative.ReadCamera());

    private static double _budgetMs = 2.0;

    /// <summary>Milliseconds a <see cref="RenderFrameEvent"/> handler may take per frame (0.1 to 100, default 2). Over it in
    /// most of the last 120 frames turns the handler off.</summary>
    public static double HandlerBudgetMs
    {
        get => Volatile.Read(ref _budgetMs);
        set
        {
            if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "The render budget must be finite");
            Volatile.Write(ref _budgetMs, Math.Clamp(value, 0.1, 100));
        }
    }

    private static bool _horizontal;

    /// <summary>Calibration: read the camera's field of view as horizontal instead of vertical. For checking the
    /// projection on a game build where markers drift towards the screen's edges; leave it off otherwise.</summary>
    public static bool FieldOfViewIsHorizontal { get => Volatile.Read(ref _horizontal); set => Volatile.Write(ref _horizontal, value); }

    /// <summary>Frame diagnostics.</summary>
    public static RenderStats Stats => RenderDispatch.Stats();
}

/// <summary><see cref="Render.Stats"/>: handlers, frames posted, the time all handlers took (last frame and the slowest),
/// handlers turned off, and the camera's state.</summary>
/// <param name="Handlers">How many <see cref="RenderFrameEvent"/> handlers are subscribed.</param>
/// <param name="Frames">Frames posted to them.</param>
/// <param name="LastFrameMs">The time all handlers took in the last frame, in milliseconds.</param>
/// <param name="MaxFrameMs">The longest time all handlers took in one frame, in milliseconds.</param>
/// <param name="Disabled">How many handlers were turned off (over budget, stalls or exceptions).</param>
/// <param name="Camera">The game's camera is found on this build (<see cref="Render.CameraAvailable"/>).</param>
/// <param name="CameraValid">A camera was written lately (<see cref="RenderCamera.Valid"/>).</param>
/// <param name="CameraFrames">Camera writes seen since the game started.</param>
public readonly record struct RenderStats(int Handlers, long Frames, double LastFrameMs, double MaxFrameMs, int Disabled,
    bool Camera, bool CameraValid, long CameraFrames);
