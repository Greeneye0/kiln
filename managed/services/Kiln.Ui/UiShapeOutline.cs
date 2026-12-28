// SPDX-License-Identifier: MIT
// Ui.World.ShapeOutline (1.0, GitHub issue #454 point 3): the shape of a model that need not be drawn anywhere, at a place in
// the world and seen through walls. No entity and no highlight group: Kiln draws the silhouette itself, as it draws an
// outline's (UiThroughWalls.cs), from the model's own bytes (UiMeshSilhouette.cs: read by a worker, one model at a time and
// at most eight waiting). An item's or a template's model is looked up on the game's tick thread (kiln.visuals' model_guid).
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How <see cref="Ui.World.ShapeOutline"/> draws a model's shape. Since 1.0.</summary>
public sealed record ShapeOutlineOptions
{
    private readonly float _glow = 1f, _scale = 1f;
    private readonly TimeSpan? _duration;

    /// <summary>The colour; its alpha must be above 0. Default: <see cref="Ui.World.DefaultOutlineColor"/> (gold). Since 1.0.</summary>
    public Color Color { get; init; } = Ui.World.DefaultOutlineColor;

    /// <summary>The colour breathes (a 1.2 s period, 40 % to 100 % brightness). Since 1.0.</summary>
    public bool Pulse { get; init; }

    /// <summary>How the model is turned; default: not at all. Since 1.0.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;

    /// <summary>How large the model is drawn: above 0, 1 (the default) is its own size. Since 1.0.</summary>
    /// <exception cref="ArgumentOutOfRangeException">0 or less, or not a finite number.</exception>
    public float Scale
    {
        get => _scale;
        init => _scale = ShapeOutlines.ScaleOr(value, nameof(Scale));
    }

    /// <summary>How strongly the shape glows, as a share of <see cref="Color"/>'s alpha: above 0 and at most 1 (the
    /// default). Since 1.0.</summary>
    /// <exception cref="ArgumentOutOfRangeException">0 or less, above 1, or not a number.</exception>
    public float GlowIntensity
    {
        get => _glow;
        init => _glow = value is > 0f and <= 1f ? value
            : throw new ArgumentOutOfRangeException(nameof(GlowIntensity), value, "GlowIntensity is above 0 and at most 1");
    }

    /// <summary>How long the shape stays; null (the default) = until you dispose it, your mod unloads or the player leaves
    /// the world. Since 1.0.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Zero or negative.</exception>
    public TimeSpan? Duration
    {
        get => _duration;
        init => _duration = value is { } d && d <= TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(Duration), d, "a shape's Duration is above zero (null: until disposed)")
            : value;
    }
}

/// <summary>Where a shape stands (<see cref="ShapeOutline.State"/>). Since 1.0.</summary>
public enum ShapeOutlineState
{
    /// <summary>The model is being looked up or read; nothing is drawn yet. Since 1.0.</summary>
    Reading = 0,

    /// <summary>Drawn in the latest frame. Since 1.0.</summary>
    Shown = 1,

    /// <summary>Not drawn in the latest frame: behind the camera, off the screen, or the camera isn't known. Since 1.0.</summary>
    NotInView = 2,

    /// <summary>The game has no such item or template, or it has no model. Kiln looks again now and then. Since 1.0.</summary>
    NoModel = 3,

    /// <summary>The model can't be read: the game doesn't have it, or its shape is stored in a way Kiln doesn't read. Kiln
    /// tries again now and then. Since 1.0.</summary>
    NoShape = 4,

    /// <summary>The player turned mod outlines off (kiln.json <c>"ui": {"outlines": "off"}</c>). Since 1.0.</summary>
    SwitchedOff = 5,

    /// <summary>The row <see cref="Ui.World.ShapeOutlineCapability"/> went off. Since 1.0.</summary>
    Unavailable = 6,

    /// <summary>Over: disposed, or <see cref="Ui.World.ClearShapeOutlines"/>. Since 1.0.</summary>
    Removed = 16,

    /// <summary>Over: the player left the world, or there was none. Since 1.0.</summary>
    WorldEnded = 18,

    /// <summary>Over: <see cref="ShapeOutlineOptions.Duration"/> ran out. Since 1.0.</summary>
    Expired = 19,

    /// <summary>Over: the mod that asked for it unloaded. Since 1.0.</summary>
    ModUnloaded = 20,
}

/// <summary>A model's shape shown at a place in this player's world (<see cref="Ui.World.ShapeOutline"/>). Dispose it to take
/// it away. Since 1.0.</summary>
/// <remarks>Every member works on any thread.</remarks>
[ClientOnly]
public sealed class ShapeOutline : IDisposable
{
    private readonly object _gate = new();
    private MeshPose _pose;
    private Color _color;
    private bool _pulse;
    private ShapeOutlineState _state;
    private Guid _modelId;

    internal ShapeOutline(GameModelRef model, WorldPosition position, ShapeOutlineOptions options, ModContext? mod, uint world, long now)
    {
        Model = model;
        Mod = mod;
        World = world;
        Glow = options.GlowIntensity;
        Ends = options.Duration is { } d ? now + (long)Math.Ceiling(Math.Min(d.TotalMilliseconds, long.MaxValue / 2)) : long.MaxValue;
        _pose = new MeshPose(position, options.Rotation, new Vector3(options.Scale));
        (_color, _pulse) = (options.Color, options.Pulse);
        _modelId = model.ModelId;
    }

    internal ModContext? Mod { get; }
    internal uint World { get; }
    internal float Glow { get; }
    internal long Ends { get; }
    /// <summary>The model's own GUID; empty until an item's or a template's is looked up.</summary>
    internal Guid ModelId
    {
        get { lock (_gate) return _modelId; }
        set { lock (_gate) _modelId = value; }
    }
    /// <summary>Nobody looked its model up yet (the tick thread's).</summary>
    internal volatile bool Fresh = true;

    /// <summary>The model it shows. Since 1.0.</summary>
    [AnyThread]
    public GameModelRef Model { get; }

    /// <summary>Where the model's origin (usually its foot) is. Since 1.0.</summary>
    [AnyThread]
    public WorldPosition Position { get { lock (_gate) return _pose.Position; } }

    /// <summary>How the model is turned. Since 1.0.</summary>
    [AnyThread]
    public Quaternion Rotation { get { lock (_gate) return _pose.Rotation; } }

    /// <summary>How large the model is drawn; 1 is its own size. Since 1.0.</summary>
    [AnyThread]
    public float Scale { get { lock (_gate) return _pose.Scale.X; } }

    /// <summary>Its colour now. Since 1.0.</summary>
    [AnyThread]
    public Color Color { get { lock (_gate) return _color; } }

    /// <summary>Whether its colour breathes now. Since 1.0.</summary>
    [AnyThread]
    public bool Pulse { get { lock (_gate) return _pulse; } }

    /// <summary>Whether it was drawn in the latest frame, and if not, why. Since 1.0.</summary>
    [AnyThread]
    public ShapeOutlineState State
    {
        get
        {
            ShapeOutlines.EndIfOver(this);
            lock (_gate) return _state;
        }
    }

    /// <summary>It is still there: <see cref="State"/> is below <see cref="ShapeOutlineState.Removed"/>. Since 1.0.</summary>
    [AnyThread]
    public bool Active => State < ShapeOutlineState.Removed;

    /// <summary>Puts the shape somewhere else, every frame if you like. Since 1.0.</summary>
    /// <param name="position">The new place.</param>
    /// <param name="rotation">How it is turned; null keeps it.</param>
    /// <param name="scale">How large it is drawn, above 0; null keeps it.</param>
    /// <returns>False when the shape is over.</returns>
    /// <exception cref="ArgumentException">A position or rotation that isn't finite, or a rotation of length 0.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scale"/> is 0 or less, or not finite.</exception>
    [AnyThread]
    public bool MoveTo(WorldPosition position, Quaternion? rotation = null, float? scale = null)
    {
        if (!ModContext.TryCaller("ShapeOutline.MoveTo", out _) || !Active) return false;
        ShapeOutlines.CheckPosition(position, nameof(position));
        if (rotation is { } q) rotation = ShapeOutlines.RotationOr(q, nameof(rotation));
        if (scale is { } s) ShapeOutlines.ScaleOr(s, nameof(scale));
        lock (_gate)
        {
            if (_state >= ShapeOutlineState.Removed) return false;
            _pose = new MeshPose(position, rotation ?? _pose.Rotation, scale is { } f ? new Vector3(f) : _pose.Scale);
            return true;
        }
    }

    /// <summary>Gives the shape another colour, every frame if you like. Since 1.0.</summary>
    /// <param name="color">The new colour; its alpha must be above 0.</param>
    /// <param name="pulse">Whether the colour breathes from now on; null keeps it as it is.</param>
    /// <returns>False when the shape is over.</returns>
    /// <exception cref="ArgumentException"><paramref name="color"/> has alpha 0.</exception>
    [AnyThread]
    public bool SetColor(Color color, bool? pulse = null)
    {
        if (!ModContext.TryCaller("ShapeOutline.SetColor", out _) || !Active) return false;
        if (color.A == 0) throw new ArgumentException("the shape's colour has alpha 0 (it would never show)", nameof(color));
        lock (_gate)
        {
            if (_state >= ShapeOutlineState.Removed) return false;
            _color = color;
            _pulse = pulse ?? _pulse;
            return true;
        }
    }

    /// <summary>Takes the shape away. Idempotent; never throws. Since 1.0.</summary>
    [AnyThread]
    public void Dispose() => ShapeOutlines.End(this, ShapeOutlineState.Removed);

    internal (MeshPose Pose, Color Color, bool Pulse) Look
    {
        get { lock (_gate) return (_pose, _color, _pulse); }
    }

    /// <summary>Sets the state; one that is over stays as it ended.</summary>
    internal void Set(ShapeOutlineState state)
    {
        lock (_gate)
            if (_state < ShapeOutlineState.Removed) _state = state;
    }
}

public static partial class Ui
{
    public static partial class World
    {
        /// <summary>The capability row of <see cref="ShapeOutline(GameModelRef, WorldPosition, ShapeOutlineOptions?)"/>: Kiln's overlay draws, the camera is known, and Kiln can
        /// read this game's models. Since 1.0.</summary>
        public const string ShapeOutlineCapability = "ui.world_outline.shape";

        /// <summary><see cref="ShapeOutline(GameModelRef, WorldPosition, ShapeOutlineOptions?)"/> works in this process: the row <see cref="ShapeOutlineCapability"/> is on.
        /// False on a dedicated server. Since 1.0.</summary>
        [AnyThread]
        public static bool ShapeOutlinesAvailable => Capabilities.Is(ShapeOutlineCapability);

        /// <summary>Shows a model's shape at a place in the world, in this player's game and through walls, also when nothing
        /// is drawn there now: a chest too far away to be loaded, the creature that will spawn, a building part before it is
        /// placed. It stays until you dispose it, <see cref="ShapeOutlineOptions.Duration"/> runs out, your mod unloads or
        /// the player leaves the world. Since 1.0.</summary>
        /// <remarks>
        /// <para>Kiln draws the shape's outer edge with a soft fill over the picture, as the silhouette of
        /// <see cref="OutlineOptions.ThroughWalls"/>. A creature stands in the pose its model was made in. An item shows its
        /// icon's model.</para>
        /// <para>The model is read once, by a worker: until then <see cref="ShapeOutline.State"/> says
        /// <see cref="ShapeOutlineState.Reading"/>. One model is read at a time and at most eight wait, so many new models at
        /// once show one after another. Outside a world the shape is over at once
        /// (<see cref="ShapeOutlineState.WorldEnded"/>).</para>
        /// </remarks>
        /// <param name="model">An item, a template or a model (<see cref="GameModelRef.Item"/>,
        /// <see cref="GameModelRef.Prop"/>, <see cref="GameModelRef.Model"/>).</param>
        /// <param name="position">Where the model's origin (usually its foot) goes.</param>
        /// <param name="options">Colour, pulse, rotation, scale and duration; null = gold, steady, unturned, its own size,
        /// until disposed.</param>
        /// <returns>The shape's handle: move it, recolour it, read its state, dispose it.</returns>
        /// <exception cref="ArgumentException">No portable model reference, a position or rotation that isn't finite, or a
        /// colour with alpha 0.</exception>
        /// <remarks>Returns an ended shape on a dedicated server, outside a world or while the mod is unloading.</remarks>
        /// <exception cref="KilnUnavailableException">The client row <see cref="ShapeOutlineCapability"/> is off.</exception>
        /// <exception cref="InvalidOperationException">Your mod shows 1024 shapes already.</exception>
        [ClientOnly, AnyThread, RequiresCapability(ShapeOutlineCapability)]
        public static ShapeOutline ShapeOutline(GameModelRef model, WorldPosition position, ShapeOutlineOptions? options = null) =>
            ShapeOutlines.Add(model, position, options);

        /// <summary>Takes every shape of your mod away. Never throws. Since 1.0.</summary>
        [ClientOnly, AnyThread]
        public static void ClearShapeOutlines()
        {
            if (UiModCalls.TryOwner("Ui.World.ClearShapeOutlines", out var mod)) ShapeOutlines.ClearOf(mod, ShapeOutlineState.Removed);
        }
    }
}

/// <summary>Ui.World's shapes: the live ones, their models, their drawing, and their end.</summary>
internal static unsafe class ShapeOutlines
{
    internal const int MaxPerMod = 1024, MaxPoints = 98;
    // kiln-game-value: not a game value: Kiln's own C ABI number (KilnRenderOutlineStatus.setting: off)
    private const uint SettingOff = 2;

    private static readonly object Gate = new();
    private static ShapeOutline[] _live = [];  // replaced, never changed: the render thread walks it without the lock
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly Action<UiDraw> DrawFn = Draw;
    private static bool _drawing;
    private static IDisposable? _lookup;
    private static uint _steps;

    /// <summary>The client world the player is in, 0 outside one.</summary>
    internal static Func<uint> World = PlayersWorld;
    private static uint PlayersWorld() => Client.Available && Client.InGame ? Client.ClientWorldSession : 0;

    /// <summary>The model of an item or a template on the game's tick thread: kiln.visuals' model_guid.</summary>
    internal static Func<GameModelRef, (int Rc, Guid Model)> ModelOf = AskVisuals;

    /// <summary>Some mod's shape is there.</summary>
    internal static bool Drawing => Volatile.Read(ref _live).Length != 0;

    internal static float ScaleOr(float scale, string name) => float.IsFinite(scale) && scale > 0 ? scale
        : throw new ArgumentOutOfRangeException(name, scale, "a scale is a finite number above 0");

    internal static Quaternion RotationOr(Quaternion q, string name)
    {
        var length = q.Length();
        return float.IsFinite(length) && length > 1e-6f ? Quaternion.Normalize(q)
            : throw new ArgumentException("a rotation is a finite quaternion with a length", name);
    }

    internal static void CheckPosition(WorldPosition p, string name)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
            throw new ArgumentException("a position is three finite numbers", name);
    }

    internal static ShapeOutline Add(GameModelRef model, WorldPosition position, ShapeOutlineOptions? options)
    {
        options ??= new ShapeOutlineOptions();
        // This is a new member. There is no earlier refusal to preserve for a retiring mod.
        var late = !UiModCalls.TryOwner("Ui.World.ShapeOutline", out var mod);
        if (late || UiCaps.DedicatedServer)
        {
            var ended = new ShapeOutline(model, position, options, null, 0, Environment.TickCount64);
            ended.Set(late ? ShapeOutlineState.ModUnloaded : ShapeOutlineState.WorldEnded);
            return ended;
        }
        if (!model.IsPortable) throw new ArgumentException("an item, a template or a model is needed", nameof(model));
        CheckPosition(position, nameof(position));
        if (options.Color.A == 0) throw new ArgumentException("the shape's colour has alpha 0 (it would never show)", nameof(options));
        options = options with { Rotation = RotationOr(options.Rotation, nameof(options)) };
        UiValueBridge.RequireCapability(Ui.World.ShapeOutlineCapability);
        var world = World();
        var shape = new ShapeOutline(model, position, options, mod, world, Environment.TickCount64);
        if (world == 0)
        {
            shape.Set(ShapeOutlineState.WorldEnded);
            return shape;
        }
        lock (Gate)
        {
            var mine = 0;
            foreach (var o in _live)
                if (ReferenceEquals(o.Mod, mod)) mine++;
            if (mine >= MaxPerMod)
                throw new InvalidOperationException(
                    "this mod shows 1024 shapes already: dispose the ones it no longer needs (or Ui.World.ClearShapeOutlines)");
            Volatile.Write(ref _live, [.. _live, shape]);
        }
        Update();
        if (!Watch(mod) || mod is { Gone: true }) End(shape, ShapeOutlineState.ModUnloaded);  // it unloaded in between
        return shape;
    }

    /// <summary>Ends one shape. Never throws.</summary>
    internal static void End(ShapeOutline shape, ShapeOutlineState why) => EndWhere(o => ReferenceEquals(o, shape), why, shape);

    internal static void ClearOf(ModContext? mod, ShapeOutlineState why) => EndWhere(o => ReferenceEquals(o.Mod, mod), why, null);

    private static void EndWhere(Predicate<ShapeOutline> which, ShapeOutlineState why, ShapeOutline? one)
    {
        one?.Set(why);
        lock (Gate)
        {
            if (!Array.Exists(_live, which)) return;
            foreach (var o in _live)
                if (which(o)) o.Set(why);
            Volatile.Write(ref _live, Array.FindAll(_live, o => !which(o)));
        }
        Update();
    }

    /// <summary>Ends it when its time is up or its world is gone.</summary>
    internal static void EndIfOver(ShapeOutline shape)
    {
        if (Over(shape, World(), Environment.TickCount64) is { } why) End(shape, why);
    }

    private static ShapeOutlineState? Over(ShapeOutline shape, uint world, long now) =>
        shape.World != world ? ShapeOutlineState.WorldEnded : now >= shape.Ends ? ShapeOutlineState.Expired : null;

    // Starts and stops the overlay handler and the model lookup with the shapes there are: without one nothing runs.
    // Both are Kiln's own, not the mod's whose call this is (a service tick has no mod).
    private static void Update()
    {
        var changed = false;
        if (Drawing) UiEngine.EnsureStarted();
        lock (Gate)
        {
            var draw = _live.Length != 0;
            var ask = Array.Exists(_live, static o => o.ModelId == Guid.Empty);
            if (draw != _drawing)
            {
                if (draw) ThroughWalls.AddOwnHandler(DrawFn);
                else UiEngine.FrameHandlers.Remove(DrawFn);
                _drawing = draw;
                changed = true;
            }
            if (ask && _lookup == null)
            {
                _steps = 0;
                _lookup = ServiceTick.Add("kiln shape outlines", static (in TickInfo _) => LookUp());
            }
            else if (!ask && _lookup != null)
            {
                _lookup.Dispose();
                _lookup = null;
            }
        }
        if (!changed) return;
        UiEngine.Recount();
        ThroughWalls.StopIfIdle();  // the last shape: the models read go when no outline needs them either
    }

    // The tick thread: the models of items and templates, at once and then once a second while the game has none.
    internal static void LookUp()
    {
        var retry = _steps++ % 60 == 0;
        var world = World();
        var now = Environment.TickCount64;
        var resolved = false;
        foreach (var o in Volatile.Read(ref _live))
        {
            if (Over(o, world, now) is { } end)
            {
                End(o, end);
                continue;
            }
            if (o.ModelId != Guid.Empty || (!retry && !o.Fresh)) continue;
            o.Fresh = false;
            var (rc, model) = ModelOf(o.Model);
            if (rc == UiValuesNative.Ok && model != Guid.Empty)
            {
                o.ModelId = model;
                resolved = true;
            }
            else if (rc is UiValuesNative.NotFound or UiValuesNative.InvalidArgument) o.Set(ShapeOutlineState.NoModel);
        }
        if (resolved) Update();
    }

    // kiln.visuals (native/core/abi/services/kiln_visuals.h): the table up to model_guid.
    [StructLayout(LayoutKind.Explicit, Size = 160)]
    private struct VisualsTable
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(152)] public delegate* unmanaged[Cdecl]<uint, NativeStr, byte*, int> ModelGuid;
    }

    private static (int, Guid) AskVisuals(GameModelRef model)
    {
        var t = Services.Get<VisualsTable>("kiln.visuals", 1);
        if (t == null || t->Header.Size < (uint)sizeof(VisualsTable) || t->ModelGuid == null) return (UiValuesNative.Unavailable, default);
        Span<byte> guid = stackalloc byte[16];
        var name = model.PropKeyUtf8 ?? [];
        fixed (byte* n = name)
        fixed (byte* g = guid)
        {
            var rc = t->ModelGuid(model.ItemId.Value, new NativeStr { Ptr = n, Len = (nuint)name.Length }, g);
            return (rc, rc == UiValuesNative.Ok ? new Guid(guid) : default);
        }
    }

    // render thread, inside kiln.ui's frame
    private static void Draw(UiDraw ui)
    {
        var t = RenderNative.T;
        var available = Ui.World.ShapeOutlinesAvailable && t != null;
        var off = available && RenderNative.ReadOutlineStatus() is { Setting: (byte)SettingOff };
        var cam = available && Render.CameraAvailable ? Render.Camera : default;
        Span<Vector2> points = stackalloc Vector2[MaxPoints];
        Span<Vector2> hull = stackalloc Vector2[MaxPoints + 1];
        var now = Environment.TickCount64;
        var world = World();
        foreach (var o in Volatile.Read(ref _live))
        {
            if (Over(o, world, now) is { } end)
            {
                End(o, end);
                continue;
            }
            if (!available || off)
            {
                o.Set(off ? ShapeOutlineState.SwitchedOff : ShapeOutlineState.Unavailable);
                continue;
            }
            if (o.ModelId == Guid.Empty)
            {
                // LookUp says NoModel; anything this frame left there before goes back to Reading
                if (o.State is not ShapeOutlineState.NoModel) o.Set(ShapeOutlineState.Reading);
                continue;
            }
            if (MeshShapes.OfModel(o.ModelId, out var why) is not { } support)
            {
                o.Set(why == SilhouetteReason.NoMeshShape ? ShapeOutlineState.NoShape : ShapeOutlineState.Reading);
                continue;
            }
            var (pose, color, pulse) = o.Look;
            var n = cam.Valid ? MeshShapes.Silhouette(cam, pose, support, ui.Width, ui.Height, points, hull) : 0;
            if (n >= 3) ThroughWalls.Paint(t, hull[..n], color, ThroughWalls.Alpha(pulse, now) * o.Glow, ui.Scale);
            o.Set(n >= 3 ? ShapeOutlineState.Shown : ShapeOutlineState.NotInView);
        }
    }

    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Watched)
        {
            if (Watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() =>
                {
                    lock (Watched) Watched.Remove(mod);
                    ClearOf(mod, ShapeOutlineState.ModUnloaded);
                }))
                return false;
            Watched.Add(mod);
            return true;
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate) Volatile.Write(ref _live, []);
        Update();
        lock (Watched) Watched.Clear();
        World = PlayersWorld;
        ModelOf = AskVisuals;
    }
}
