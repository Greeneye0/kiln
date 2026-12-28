// SPDX-License-Identifier: MIT
// A second view of the world (kiln.render view_set and view_read, 1.0; docs/kiln/render.md "A second view of the world").
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What the game draws in a second view of the world (<see cref="RenderViewQuality.Features"/>). The terrain, the
/// buildings on it and the sky are always there. Creatures, players, particle effects and flames are not. Since 1.0.</summary>
[Flags]
public enum RenderViewFeatures
{
    /// <summary>Terrain, buildings and sky, without any of the below.</summary>
    None = 0,
    /// <summary>The sun's and the moon's shadows (<see cref="RenderViewQuality.ShadowMaps"/>).</summary>
    Shadows = 1,
    /// <summary>The volumetric fog and the haze of the sky. Needs <see cref="Shadows"/>.</summary>
    Fog = 2,
    /// <summary>Ambient occlusion: the dark in corners.</summary>
    Occlusion = 4,
    /// <summary>Grass and small plants on the ground.</summary>
    Grass = 8,
    /// <summary>The grass moves.</summary>
    GrassMovement = 16,
    /// <summary>The fine shadows where things touch the ground. Needs <see cref="Shadows"/>.</summary>
    ContactShadows = 32,
    /// <summary>The glow around bright things.</summary>
    Bloom = 64,
    /// <summary>Water. Takes two more of the game's task queues and needs <see cref="Shadows"/>. Switching it makes the view
    /// anew, which takes some seconds.</summary>
    Water = 128,
    /// <summary>Reflections of what is in the picture.</summary>
    Reflections = 256,
    /// <summary>Snow on the ground.</summary>
    Snow = 512,
    /// <summary>Bounced light. <b>Graphics cards have hung with it in a second view</b>: the log warns.</summary>
    BouncedLight = 1024,
    /// <summary>The world's distance field. <b>Graphics cards have hung with it in a second view</b>: the log warns.</summary>
    WorldDistance = 2048,
    /// <summary>What a view has when its mod says nothing: shadows, fog, occlusion and grass.</summary>
    Standard = Shadows | Fog | Occlusion | Grass,
}

/// <summary>One of the game's own steps of quality. Since 1.0.</summary>
public enum RenderViewLevel
{
    /// <summary>The game's Low.</summary>
    Low = 0,
    /// <summary>The game's Medium.</summary>
    Medium = 1,
    /// <summary>The game's High.</summary>
    High = 2,
    /// <summary>The game's Ultra.</summary>
    Ultra = 3,
}

/// <summary>How a second view of the world is drawn. It has nothing to do with the player's own graphics settings, and starts
/// cheap: every row more costs frames on the player's graphics card. Changing a row while the view lives costs a cut in its
/// picture; <see cref="RenderViewFeatures.Water"/> makes it anew. Since 1.0.</summary>
public sealed record RenderViewQuality
{
    /// <summary>What is drawn at all.</summary>
    public RenderViewFeatures Features { get; init; } = RenderViewFeatures.Standard;
    /// <summary>Shadow maps, from near to far, 1..6. Each one draws the terrain once more.</summary>
    public int ShadowMaps { get; init; } = 3;
    /// <summary>Pixels a side of one shadow map, 256..4096.</summary>
    public int ShadowSize { get; init; } = 512;
    /// <summary>How soft the edges of shadows are, 0 (cheapest) .. 3.</summary>
    public int ShadowQuality { get; init; }
    /// <summary>Shadows of lamps and fires, 0 (none) .. 4.</summary>
    public int LightShadows { get; init; }
    /// <summary>The fog's step.</summary>
    public RenderViewLevel Fog { get; init; }
    /// <summary>The step of the ambient occlusion, 0 (cheapest) .. 2.</summary>
    public int Occlusion { get; init; }
    /// <summary>The ambient occlusion's part of the picture's width and height, 0.25..1.</summary>
    public float OcclusionScale { get; init; } = 0.5f;
    /// <summary>The step of the reflections.</summary>
    public RenderViewLevel Reflections { get; init; }
    /// <summary>The water's step.</summary>
    public RenderViewLevel Water { get; init; }
    /// <summary>Metres from the eye up to which the terrain has its finest shape.</summary>
    public float FinestDetail { get; init; } = 16;
    /// <summary>Metres up to which it has the next one, at least <see cref="FinestDetail"/>.</summary>
    public float FineDetail { get; init; } = 64;
    /// <summary>Metres up to which it has the one after that, at least <see cref="FineDetail"/>.</summary>
    public float CoarseDetail { get; init; } = 96;
}

/// <summary>An opening a second view is seen through: a door, a window, a screen on a wall. The corners lie in one plane, as the
/// eye that looks at the opening sees them. Since 1.0.</summary>
/// <param name="LowerLeft">The lower left corner, in the world.</param>
/// <param name="LowerRight">The lower right corner.</param>
/// <param name="UpperRight">The upper right corner.</param>
/// <param name="UpperLeft">The upper left corner.</param>
public readonly record struct ViewOpening(WorldPosition LowerLeft, WorldPosition LowerRight, WorldPosition UpperRight, WorldPosition UpperLeft);

/// <summary>What a second view shows from the loaded world. Larger numbers can cost more time and memory.
/// Kiln warns once when a setting exceeds its default. Since 1.0.</summary>
public sealed record RenderViewContent
{
    /// <summary>Show furniture, placed objects, props and plants.</summary>
    public bool Objects { get; init; } = true;
    /// <summary>Show players, villagers and creatures with their current poses.</summary>
    public bool Actors { get; init; } = true;
    /// <summary>Include the local player when drawing actors. If false, actors wait until Kiln can identify the player.</summary>
    public bool LocalPlayer { get; init; } = true;
    /// <summary>Maximum number of objects, excluding plant zones. At least one.</summary>
    public int MaxObjects { get; init; } = 256;
    /// <summary>Maximum number of actors. At least one.</summary>
    public int MaxActors { get; init; } = 96;
    /// <summary>Maximum number of model parts on a single actor. Larger actors are left out as a whole. At least one.</summary>
    public int MaxActorParts { get; init; } = 24;
    /// <summary>Distance in metres from the eye for adding objects. Positive and finite.</summary>
    public float ObjectRange { get; init; } = 160;
    /// <summary>Distance in metres from the eye for adding actors. Positive and finite.</summary>
    public float ActorRange { get; init; } = 120;
}

/// <summary>Everything a second view of the world is asked for besides its place. Since 1.0.</summary>
public sealed record RenderViewOptions
{
    /// <summary>Pixels across of the view's texture, 256..4096. Only read when the view is created.</summary>
    public int Width { get; init; } = 1024;
    /// <summary>Pixels down of the view's texture, 256..4096. Only read when the view is created.</summary>
    public int Height { get; init; } = 768;
    /// <summary>A name for logs and tools, or null. Only read when the view is created.</summary>
    public string? DisplayName { get; init; }
    /// <summary>The lens, up and down, 1.2..169 degrees. Not used while the view looks through an opening.</summary>
    public float FieldOfViewDegrees { get; init; } = 60;
    /// <summary>Metres from the eye to the first thing drawn; 0: the game's own.</summary>
    public float NearPlane { get; init; }
    /// <summary>Metres from the eye to the last thing drawn; 0: the game's own.</summary>
    public float FarPlane { get; init; }
    /// <summary>One drawing in this many of the game's frames, 1..600. An even number with three or more shadow maps puts the
    /// drawing onto the same frames as the player's own shadows; Kiln then moves one now and again.</summary>
    public int Every { get; init; } = 3;
    /// <summary>Milliseconds of graphics time the view may take on average for each of the game's frames, 0.05..1000. Above it,
    /// or when the player's frame has less to spare, Kiln makes the drawing smaller, then rarer, then lets the picture stand
    /// still for up to a second at a time.</summary>
    public float BudgetMilliseconds { get; init; } = 1.5f;  // kiln-game-value: not a game value: Kiln's own default
    /// <summary>The largest part of the texture's width and height that is drawn, 0.01..1. Never under 256 x 256 pixels.</summary>
    public float Scale { get; init; } = 1;
    /// <summary>Keep <see cref="Scale"/> and <see cref="Every"/> as they are asked for, whatever that costs.</summary>
    public bool Fixed { get; init; }
    /// <summary>Keep the view and do nothing for it: it costs no frame time. Its scene stays in memory, but when the player's own
    /// terrain has to wait for it, it goes and is made again when the view is shown.</summary>
    public bool Hidden { get; init; }
    /// <summary>How it is drawn.</summary>
    public RenderViewQuality Quality { get; init; } = new();
    /// <summary>What to show from the loaded world.</summary>
    public RenderViewContent Content { get; init; } = new();
}

/// <summary>How far a second view of the world is (<see cref="RenderView.Read"/>). Since 1.0.</summary>
public enum RenderViewState
{
    /// <summary>Not there yet. <see cref="RenderViewReading.Reason"/> says for what it waits.</summary>
    Waiting = 0,
    /// <summary>The game is making it.</summary>
    Making = 1,
    /// <summary>The terrain of its place is loading: no picture yet, or a coarse one after twenty seconds.</summary>
    Loading = 2,
    /// <summary>Its pictures arrive in its texture.</summary>
    Live = 3,
    /// <summary>It is over: disposed, its mod unloaded, its texture ended with the world, or there never was one.</summary>
    Ended = 4,
}

/// <summary>A second view of the world as it is now, and its last drawing (<see cref="RenderView.Read"/>). Since 1.0.</summary>
public sealed record RenderViewReading
{
    /// <summary>How far it is.</summary>
    public RenderViewState State { get; init; }
    /// <summary>What is in the way, if anything.</summary>
    public ViewRoomReason Reason { get; init; }
    /// <summary>The same in words. Empty when nothing is wrong.</summary>
    public string Detail { get; init; } = "";
    /// <summary>A short name for the state, for a log line or a debug window.</summary>
    public string DisplayName => Reason == ViewRoomReason.None ? State.ToString() : $"{State} ({Reason})";
    /// <summary>Drawings so far.</summary>
    public long Drawings { get; init; }
    /// <summary>Times it was its turn and it could not be drawn.</summary>
    public long Skipped { get; init; }
    /// <summary>The game's frames since the last drawing, or null before the first one.</summary>
    public long? Age { get; init; }
    /// <summary>Pixels across of the last drawing. The picture is always stretched over the whole texture.</summary>
    public int UsedWidth { get; init; }
    /// <summary>Pixels down of the last drawing.</summary>
    public int UsedHeight { get; init; }
    /// <summary>One drawing in this many of the game's frames, in use now.</summary>
    public int Every { get; init; }
    /// <summary>The part of the texture's width and height that is drawn, in use now.</summary>
    public float Scale { get; init; }
    /// <summary>Where the eye was in the last drawing.</summary>
    public WorldPosition Position { get; init; }
    /// <summary>How the camera stood in the last drawing. Through an opening it looks straight at the opening's plane.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;
    /// <summary>The lens of the last drawing, up and down. Through an opening it is the smallest straight lens around it.</summary>
    public float FieldOfViewDegrees { get; init; }
    /// <summary>Width over height of the last drawing.</summary>
    public float AspectRatio { get; init; }
    /// <summary>Metres to the first thing drawn.</summary>
    public float NearPlane { get; init; }
    /// <summary>Metres to the last thing drawn.</summary>
    public float FarPlane { get; init; }
    /// <summary>Where the lens' middle lies in the picture: zero in its middle, one at its right and upper edge. Not zero only
    /// through an opening seen from the side.</summary>
    public Vector2 LensShift { get; init; }
    /// <summary>Graphics time of one drawing, the average of the last ones; null when it is not known.</summary>
    public TimeSpan? DrawingTime { get; init; }
    /// <summary>The same spread over all of the game's frames; null when it is not known.</summary>
    public TimeSpan? AverageTime { get; init; }
    /// <summary>Processor time on the game's own thread for the last drawing: stepping the view's scene.</summary>
    public TimeSpan StepTime { get; init; }
    /// <summary>Processor time on the game's own thread for the last drawing: recording it.</summary>
    public TimeSpan RecordTime { get; init; }
    /// <summary>What it is drawn with now. After a change of <see cref="RenderViewQuality.Features"/> it differs until the game
    /// has taken it.</summary>
    public RenderViewFeatures Features { get; init; }
    /// <summary>How often the game made it: once more after each world and each change that needs another scene.</summary>
    public int TimesMade { get; init; }
}

/// <summary>A second view of the world, drawn by the game's own renderer from another place while the player plays on
/// (<see cref="Render.CreateView(WorldPosition, Quaternion, RenderViewOptions?)"/>). Its pictures go into <see cref="Texture"/>: show it on a model with
/// <see cref="SceneMesh.SetTexture"/> or on a panel with <see cref="RenderTexture.Image"/>. It belongs to the calling mod: its
/// unload disposes it, and it ends when the client world it was made in stops. Every member works on any thread. Since 1.0.</summary>
[ClientOnly]
public sealed unsafe class RenderView : IDisposable
{
    private readonly object _lock = new();
    private readonly ulong _owner;
    private readonly string _why;  // there never was one
    private ulong _handle;
    private RenderNative.View _wish;
    private RenderViewOptions _options;

    internal RenderView(ulong owner, RenderTexture texture, RenderViewOptions options, in RenderNative.View wish, string? why)
    {
        (_owner, Texture, _options, _wish, _why) = (owner, texture, options, wish, why ?? "");
        if (_why.Length != 0) return;
        _wish.Texture = texture.NativeHandle;
        _why = texture.State is RenderTextureState.Failed or RenderTextureState.Unavailable or RenderTextureState.Ended
            ? texture.Detail : Send(0, _wish) ?? "";
    }

    /// <summary>The name given at creation, or "Second view WxH". Never null.</summary>
    public string DisplayName => Texture.DisplayName;
    /// <summary>Where its pictures arrive. It is the view's own: disposing one ends the other, and a capture or picture a mod
    /// puts into it takes it away from the view.</summary>
    public RenderTexture Texture { get; }
    /// <summary>What it was asked for last (<see cref="Update"/>).</summary>
    public RenderViewOptions Options { get { lock (_lock) return _options; } }
    /// <summary>The opening it looks through, or null (<see cref="LookThrough"/>).</summary>
    public ViewOpening? Opening
    {
        get
        {
            lock (_lock)
            {
                if ((_wish.Flags & RenderNative.ViewCorners) == 0) return null;
                fixed (double* c = _wish.Corners)
                    return new(new(c[0], c[1], c[2]), new(c[3], c[4], c[5]), new(c[6], c[7], c[8]), new(c[9], c[10], c[11]));
            }
        }
    }

    /// <summary>Moves the eye. The next drawing is from there; one that was missed is not made up for.</summary>
    /// <param name="position">Where the eye is, in the world.</param>
    /// <param name="rotation">How the camera stands: it looks along its own +Z, with +Y up.</param>
    /// <param name="cut">This is another place, not a movement. Kiln takes a move of more than 8 metres as one anyway.</param>
    /// <returns>Null when taken, otherwise the reason; the view then stays as it was.</returns>
    [AnyThread]
    public string? Move(WorldPosition position, Quaternion rotation, bool cut = false)
    {
        if (!Mine(nameof(Move))) return UiModCalls.Unloaded;
        lock (_lock)
        {
            var next = _wish;
            Place(ref next, position, rotation);
            if (cut) next.Flags |= RenderNative.ViewCut;
            return Take(next);
        }
    }

    /// <summary>Looks through an opening: every point of the picture then belongs on the opening, however the eye stands to it.
    /// Put <see cref="Texture"/> on a model with the same four corners.</summary>
    /// <param name="eye">Where the eye is, in the world, on the near side of the opening.</param>
    /// <param name="opening">The opening's corners as this eye sees them.</param>
    /// <param name="cut">This is another place, not a movement.</param>
    /// <returns>Null when taken, otherwise the reason; the view then stays as it was. The eye in the opening's plane or behind it
    /// is a reason.</returns>
    [AnyThread]
    public string? LookThrough(WorldPosition eye, ViewOpening opening, bool cut = false)
    {
        if (!Mine(nameof(LookThrough))) return UiModCalls.Unloaded;
        lock (_lock)
        {
            var next = _wish;
            Place(ref next, eye, opening);
            if (cut) next.Flags |= RenderNative.ViewCut;
            return Take(next);
        }
    }

    /// <summary>Changes what it is asked for. Its size and name stay. New settings of <see cref="RenderViewOptions.Quality"/>
    /// arrive some frames later, with a cut in the picture; <see cref="RenderViewFeatures.Water"/> makes the view anew.</summary>
    /// <param name="options">All of the options: <c>view.Options with { Every = 5 }</c> changes one.</param>
    /// <returns>Null when taken, otherwise the reason; the view then stays as it was.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its range.</exception>
    [AnyThread]
    public string? Update(RenderViewOptions options)
    {
        Check(options, false);
        if (!Mine(nameof(Update))) return UiModCalls.Unloaded;
        lock (_lock)
        {
            var next = _wish;
            Fill(ref next, options);
            var why = Take(next);
            if (why == null) _options = options;
            return why;
        }
    }

    /// <summary>Whether it is hidden: kept, and nothing is done for it (<see cref="RenderViewOptions.Hidden"/>). Hide it whenever
    /// the player can't see its picture.</summary>
    public bool Hidden
    {
        get => Options.Hidden;
        set
        {
            var options = Options;
            if (options.Hidden != value) _ = Update(options with { Hidden = value });
        }
    }

    /// <summary>How it is now. Never waits.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public RenderViewReading Read()
    {
        if (!Mine("RenderView.Read", Assembly.GetCallingAssembly())) return Over(UiModCalls.Unloaded);
        RenderNative.ViewState s = new() { Size = (uint)sizeof(RenderNative.ViewState) };
        lock (_lock)
        {
            if (_handle == 0) return Over(_why.Length > 0 ? _why : "the view was disposed");
            var table = RenderNative.SecondViews;
            if (table == null || table->ViewRead(_owner, _handle, &s) != 0) return Over("the view has ended");
        }
        if (Texture.State == RenderTextureState.Ended) return Over("its texture ended: " + Texture.Detail) with { Reason = ViewRoomReason.Texture };
        return new()
        {
            State = (RenderViewState)s.State, Reason = (ViewRoomReason)s.Reason, Detail = RenderNative.Text(s.Detail, 200),
            Drawings = (long)s.Drawn, Skipped = (long)s.Skipped, Age = s.Age == ulong.MaxValue ? null : (long)s.Age,
            UsedWidth = (int)s.UsedWidth, UsedHeight = (int)s.UsedHeight, Every = (int)s.Every, Scale = s.Scale,
            Position = new(s.Position[0], s.Position[1], s.Position[2]),
            Rotation = s.Drawn == 0 ? Quaternion.Identity : new(s.Rotation[0], s.Rotation[1], s.Rotation[2], s.Rotation[3]),
            FieldOfViewDegrees = s.Fov * (180f / MathF.PI), AspectRatio = s.Aspect, NearPlane = s.NearPlane, FarPlane = s.FarPlane,
            LensShift = new(s.ShiftX, s.ShiftY), DrawingTime = Known(s.DrawingMs), AverageTime = Known(s.AverageMs),
            StepTime = Known(s.StepMs) ?? default, RecordTime = Known(s.RecordMs) ?? default,
            Features = (RenderViewFeatures)s.Features, TimesMade = (int)s.Made,
        };

        static RenderViewReading Over(string why) => new() { State = RenderViewState.Ended, Detail = why };
        static TimeSpan? Known(float ms) => ms >= 0 ? TimeSpan.FromMilliseconds(ms) : null;
    }

    /// <summary>What its last measured drawing cost, from the game's own time stamps, beside the whole frame. The first call
    /// starts the measuring; ask again in the next frames. Never waits for the graphics card.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public RenderViewCost ReadCost()
    {
        if (!Mine("RenderView.ReadCost", Assembly.GetCallingAssembly())) return new(false, 0, null, 0, Render.NoCost(UiModCalls.Unloaded), UiModCalls.Unloaded);
        ulong handle;
        RenderNative.ViewState s = new() { Size = (uint)sizeof(RenderNative.ViewState) };
        lock (_lock)
        {
            handle = _handle;
            var table = RenderNative.SecondViews;
            if (handle != 0 && table != null && table->ViewRead(_owner, handle, &s) != 0) s = default;
        }
        var frame = Render.CostOf(handle, out var w);
        var ready = handle != 0 && w.ViewFrame != 0;
        return new(ready, ready ? (long)w.ViewFrame : 0, ready && w.ViewGpuNs >= 0 ? Render.Span(w.ViewGpuNs) : null,
            ready ? (int)w.ViewPairs : 0, frame, handle == 0 ? "the view has ended" : frame.Detail)
        {
            ContentFrame = (long)s.ContentFrame, Objects = Count(s.Objects), Plants = Count(s.Plants), Actors = Count(s.Actors),
        };

        static RenderViewCount Count(RenderNative.ViewCount c) => new(TimeSpan.FromMilliseconds(c.Ms),
            (int)c.Shown, (int)c.Waiting, (int)c.Omitted, (int)c.Failed, (int)c.Removed, (RenderViewOmission)c.Reasons, (int)c.Scanned);
    }

    /// <summary>Ends the view and its texture now. The game takes its scene down a few frames later. Idempotent; also called when
    /// the mod unloads.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            var table = RenderNative.SecondViews;
            if (_handle != 0 && table != null) table->ViewRead(_owner, _handle, null);
            _handle = 0;
        }
        Texture.Dispose();
    }

    private bool Mine(string api, Assembly caller) =>
        ModContext.TryReader(api, caller, out var reader) && UiModCalls.OwnerId(reader) == _owner;

    private bool Mine(string method) => UiModCalls.TryOwner("RenderView." + method, out var mod) && UiModCalls.OwnerId(mod) == _owner;

    // Under the lock. What was refused leaves the wish as it was.
    private string? Take(in RenderNative.View next)
    {
        if (_handle == 0) return _why.Length > 0 ? _why : "the view was disposed";
        if (Send(_handle, next) is { } why) return why;
        _wish = next;
        _wish.Flags &= ~RenderNative.ViewCut;
        return null;
    }

    // Hands a wish to kiln.render; null when it took it.
    private string? Send(ulong handle, in RenderNative.View wish)
    {
        var table = RenderNative.SecondViews;
        if (table == null)
            return UiCaps.DedicatedServer ? "a dedicated server draws no world"
                : !RenderNative.Available ? "kiln.render is not here" : "this Kiln can't draw a second view (kiln.render is older than 1.0)";
        ulong got = 0;
        int rc;
        fixed (RenderNative.View* v = &wish) rc = table->ViewSet(_owner, handle, v, &got);
        if (rc == 0) _handle = got;
        return rc switch
        {
            0 => null,
            1 => (wish.Flags & RenderNative.ViewCorners) != 0
                ? "the eye has to be on the near side of the opening, and the corners have to be lower left, lower right, upper right, upper left as it sees them"
                : "the place or the lens is not one the game can draw",
            2 => handle == 0 ? "its texture ended" : "the view has ended",
            3 => "Kiln's overlay is not ready, or the game is closing",
            6 => UiModCalls.Unloaded,
            _ => $"kiln.render could not take the view (result {rc})",
        };
    }

    internal static void Place(ref RenderNative.View v, WorldPosition position, Quaternion rotation)
    {
        v.Flags &= ~RenderNative.ViewCorners;
        (v.Position[0], v.Position[1], v.Position[2]) = (position.X, position.Y, position.Z);
        (v.Rotation[0], v.Rotation[1], v.Rotation[2], v.Rotation[3]) = (rotation.X, rotation.Y, rotation.Z, rotation.W);
    }

    internal static void Place(ref RenderNative.View v, WorldPosition eye, ViewOpening opening)
    {
        v.Flags |= RenderNative.ViewCorners;
        (v.Position[0], v.Position[1], v.Position[2]) = (eye.X, eye.Y, eye.Z);
        ReadOnlySpan<WorldPosition> corners = [opening.LowerLeft, opening.LowerRight, opening.UpperRight, opening.UpperLeft];
        for (var i = 0; i < corners.Length; i++)
            (v.Corners[i * 3], v.Corners[i * 3 + 1], v.Corners[i * 3 + 2]) = (corners[i].X, corners[i].Y, corners[i].Z);
    }

    internal static void Fill(ref RenderNative.View v, RenderViewOptions o)
    {
        var q = o.Quality;
        v.Size = (uint)sizeof(RenderNative.View);
        v.Flags = (v.Flags & RenderNative.ViewCorners) | (o.Hidden ? RenderNative.ViewHidden : 0) | (o.Fixed ? RenderNative.ViewFixed : 0);
        v.Fov = o.FieldOfViewDegrees * (MathF.PI / 180f);
        (v.NearPlane, v.FarPlane) = (o.NearPlane, o.FarPlane);
        (v.Every, v.BudgetMs, v.Scale) = ((uint)o.Every, o.BudgetMilliseconds, o.Scale);
        v.Features = (uint)q.Features;
        (v.ShadowMaps, v.ShadowSize, v.ShadowQuality, v.LightShadows) = ((uint)q.ShadowMaps, (uint)q.ShadowSize, (uint)q.ShadowQuality, (uint)q.LightShadows);
        (v.Fog, v.Occlusion, v.OcclusionScale) = ((uint)q.Fog, (uint)q.Occlusion, q.OcclusionScale);
        (v.Reflections, v.Water) = ((uint)q.Reflections, (uint)q.Water);
        (v.Detail[0], v.Detail[1], v.Detail[2]) = (q.FinestDetail, q.FineDetail, q.CoarseDetail);
        var c = o.Content;
        v.Omit = (c.Objects ? 0u : 1u) | (c.Actors ? 0u : 2u) | (c.LocalPlayer ? 0u : 4u);
        (v.Objects, v.Actors, v.Parts) = ((uint)c.MaxObjects, (uint)c.MaxActors, (uint)c.MaxActorParts);
        (v.ObjectRange, v.ActorRange) = (c.ObjectRange, c.ActorRange);
    }

    // What kiln.render would refuse without a word, said by name.
    internal static void Check(RenderViewOptions o, bool size)
    {
        ArgumentNullException.ThrowIfNull(o);
        var q = o.Quality ?? throw new ArgumentNullException(nameof(RenderViewOptions.Quality));
        var c = o.Content ?? throw new ArgumentNullException(nameof(RenderViewOptions.Content));
        In(c.MaxObjects, 1, int.MaxValue, nameof(c.MaxObjects));
        In(c.MaxActors, 1, int.MaxValue, nameof(c.MaxActors));
        In(c.MaxActorParts, 1, int.MaxValue, nameof(c.MaxActorParts));
        In(c.ObjectRange, float.Epsilon, float.MaxValue, nameof(c.ObjectRange));
        In(c.ActorRange, float.Epsilon, float.MaxValue, nameof(c.ActorRange));
        if (size)
        {
            In(o.Width, 256, 4096, nameof(o.Width));
            In(o.Height, 256, 4096, nameof(o.Height));
        }
        In(o.FieldOfViewDegrees, 1.2f, 169f, nameof(o.FieldOfViewDegrees));
        if (o.NearPlane != 0) In(o.NearPlane, 0.001f, 100000f, nameof(o.NearPlane));
        if (o.FarPlane != 0) In(o.FarPlane, Math.Max(0.01f, MathF.BitIncrement(o.NearPlane)), 100000f, nameof(o.FarPlane));
        In(o.Every, 1, 600, nameof(o.Every));
        In(o.BudgetMilliseconds, 0.05f, 1000f, nameof(o.BudgetMilliseconds));
        In(o.Scale, 0.01f, 1f, nameof(o.Scale));
        const RenderViewFeatures all = (RenderViewFeatures)4095, lit = RenderViewFeatures.Fog | RenderViewFeatures.Water | RenderViewFeatures.ContactShadows;
        if ((q.Features & ~all) != 0) throw new ArgumentOutOfRangeException(nameof(q.Features), q.Features, "an unknown feature");
        if ((q.Features & lit) != 0 && (q.Features & RenderViewFeatures.Shadows) == 0)
            throw new ArgumentOutOfRangeException(nameof(q.Features), q.Features, "fog, water and contact shadows need Shadows");
        In(q.ShadowMaps, 1, 6, nameof(q.ShadowMaps));
        In(q.ShadowSize, 256, 4096, nameof(q.ShadowSize));
        In(q.ShadowQuality, 0, 3, nameof(q.ShadowQuality));
        In(q.LightShadows, 0, 4, nameof(q.LightShadows));
        In((int)q.Fog, 0, 3, nameof(q.Fog));
        In(q.Occlusion, 0, 2, nameof(q.Occlusion));
        In(q.OcclusionScale, 0.25f, 1f, nameof(q.OcclusionScale));
        In((int)q.Reflections, 0, 3, nameof(q.Reflections));
        In((int)q.Water, 0, 3, nameof(q.Water));
        In(q.FinestDetail, 1f, 10000f, nameof(q.FinestDetail));
        In(q.FineDetail, q.FinestDetail, 10000f, nameof(q.FineDetail));
        In(q.CoarseDetail, q.FineDetail, 10000f, nameof(q.CoarseDetail));

        static void In<T>(T v, T least, T most, string name) where T : IComparisonOperators<T, T, bool>
        {
            if (!(v >= least && v <= most)) throw new ArgumentOutOfRangeException(name, v, $"{name} is {least}..{most}");
        }
    }
}

public static partial class Render
{
    /// <summary>A second view of the world (<see cref="CreateView(WorldPosition, Quaternion, RenderViewOptions?)"/>): the sigdb feature that finds how the game makes, steps and
    /// draws one on this build. It also needs room, made while the game starts: <see cref="ViewRoom"/>. Since 1.0.</summary>
    public const string SecondViewCapability = "render.second_view";

    /// <summary><see cref="SecondViewCapability"/> is available now. Since 1.0.</summary>
    [AnyThread]
    public static bool SecondViewsAvailable => Capabilities.Is(SecondViewCapability) && RenderNative.HasSecondViews;

    /// <summary>A second view of the world for the calling mod: the game's own renderer draws the terrain, the buildings, the sky
    /// and the light of another place into <see cref="RenderView.Texture"/>, while the player plays on. The mod asks for room with
    /// <c>limits.sceneViews</c> in a content file. The place has to be one the player's game has loaded; its terrain needs some
    /// seconds until it is fine. Never null: <see cref="RenderView.Read"/> says how far it is and what is in the way. One view at a
    /// time is what this was tried with. Dispose it when done; the mod's unload does too. Client only. Since 1.0.</summary>
    /// <param name="position">Where the eye is, in the world.</param>
    /// <param name="rotation">How the camera stands: it looks along its own +Z, with +Y up.</param>
    /// <param name="options">Size, lens, rate and quality; null for Kiln's own, which are cheap.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its range.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static RenderView CreateView(WorldPosition position, Quaternion rotation, RenderViewOptions? options = null)
    {
        RenderNative.View v = default;
        RenderView.Place(ref v, position, rotation);
        return MakeView(v, options ?? new());
    }

    /// <summary><see cref="CreateView(WorldPosition, Quaternion, RenderViewOptions?)"/> through an opening: every point of the
    /// picture belongs on the opening, however the eye stands to it (<see cref="RenderView.LookThrough"/>). Since 1.0.</summary>
    /// <param name="eye">Where the eye is, in the world, on the near side of the opening.</param>
    /// <param name="opening">The opening's corners as this eye sees them.</param>
    /// <param name="options">Size, rate and quality; null for Kiln's own.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its range.</exception>
    /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
    [AnyThread]
    public static RenderView CreateView(WorldPosition eye, ViewOpening opening, RenderViewOptions? options = null)
    {
        RenderNative.View v = default;
        RenderView.Place(ref v, eye, opening);
        return MakeView(v, options ?? new());
    }

    private static RenderView MakeView(RenderNative.View wish, RenderViewOptions options)
    {
        RenderView.Check(options, true);
        RenderView.Fill(ref wish, options);
        var name = string.IsNullOrWhiteSpace(options.DisplayName) ? $"Second view {options.Width}x{options.Height}" : options.DisplayName;
        if (!UiModCalls.TryCaller("Render.CreateView", out var mod))
            return new(0, RenderTexture.OfUnloadedMod(options.Width, options.Height, name), options, wish, UiModCalls.Unloaded);
        var texture = CreateTexture(options.Width, options.Height, name);
        // the mod's unload ends the texture, and kiln.render ends the view of an owner that goes and of a texture that is gone
        var owner = UiModCalls.OwnerId(mod);
        return new(owner, texture, options, wish, owner == 0 ? "no mod is behind this call: make the view in your mod's own code" : null);
    }
}
