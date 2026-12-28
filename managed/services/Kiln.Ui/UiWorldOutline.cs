// SPDX-License-Identifier: MIT
// Ui.World.Outline (0.2.0-dev.30.3, GitHub issue #111): an entity's model outlined in this player's game with the game's
// own highlight. Native: kiln.render v2 (native/core/abi/services/kiln_render.h, "Outlines"): Kiln keeps the game's
// highlight groups Group1 and Group2 and colours them itself, and since 1.0 also Group3 and Group4 while no other tool uses
// them. 1.0 (GitHub issue #454): a new colour on a running outline, how many colours show at once, and a creature's living
// shape through walls (SilhouetteShape.Live). Per-mod handles end with the mod's unload. Usage: docs/kiln/render.md "Outlines".
using System.Collections.Concurrent;

namespace Kiln;

/// <summary>How <see cref="Ui.World.Outline"/> outlines an entity. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
public sealed record OutlineOptions
{
    private readonly TimeSpan? _duration;

    /// <summary>The outline's colour. Its alpha must be above 0 (<see cref="Ui.World.Outline"/> throws
    /// <see cref="ArgumentException"/> otherwise). Default: <see cref="Ui.World.DefaultOutlineColor"/> (gold).
    /// <see cref="WorldOutline.SetColor"/> changes it while the outline runs.
    /// Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    public Color Color { get; init; } = Ui.World.DefaultOutlineColor;

    /// <summary>The colour breathes (a 1.2 s period, 40 % to 100 % brightness). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    public bool Pulse { get; init; }

    /// <summary>Also seen through walls (default false; client only, like the outline). The game's highlight is drawn with
    /// the model and hidden by what stands in front, so Kiln adds its own silhouette on its UI layer every frame: the
    /// entity's projected bounds (a box about 1.2 m wide and high at the entity's position) as a hull outline with a soft
    /// fill, in <see cref="Color"/>, breathing with <see cref="Pulse"/> and ending with the outline
    /// (<see cref="Duration"/>, Dispose). It draws over everything, also where the model is in view (the game's highlight
    /// still shows there too), and not while the entity is not in this client's world or the camera is not known. Its own
    /// row: <see cref="Ui.World.ThroughWallsCapability"/>. Asking while it is off throws <see cref="KilnUnavailableException"/>
    /// with that row's reason. Only the native outline winner in <see cref="OutlineState.Shown"/> draws the silhouette:
    /// the player's off setting, competing requests and the game's or another tool's highlight suppress it too.
    /// Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public bool ThroughWalls { get; init; }

    /// <summary>The through-walls silhouette's shape (only with <see cref="ThroughWalls"/>; no effect without it).
    /// <see cref="SilhouetteShape.Auto"/> (the default) draws the hull of the entity's model as the game holds it
    /// (kiln.render reads the model instance, Kiln.Ui its positions) and the box while that shape is not known: still
    /// being read, a model Kiln cannot read, or the row <see cref="Ui.World.MeshSilhouetteCapability"/> off.
    /// <see cref="SilhouetteShape.Box"/> always draws the box (the look before 0.2.0-dev.32.13); since 0.2.0-dev.32.28 Kiln
    /// then also tells kiln.render (v9 or later) not to read the entity's model for the request, so a Box silhouette costs no
    /// model reads each client step. <see cref="SilhouetteShape.Mesh"/>
    /// draws only the model's shape, nothing while it is not known; asking for it while the row
    /// <see cref="Ui.World.MeshSilhouetteCapability"/> is off throws <see cref="KilnUnavailableException"/> with the row's
    /// reason. <see cref="SilhouetteShape.Live"/> (since 1.0) draws the model itself, moving as the entity moves; where that
    /// can't be, it is drawn as <see cref="SilhouetteShape.Auto"/>. <see cref="WorldOutline.SilhouetteShown"/> and <see cref="WorldOutline.SilhouetteReason"/> say what was drawn.
    /// Since 0.2.0-dev.32.13.</summary>
    public SilhouetteShape Silhouette { get; init; }

    private readonly float _glow = 1f;

    /// <summary>How strongly the through-walls silhouette glows: its fill, edge and halo are drawn at this share of
    /// <see cref="Color"/>'s alpha (pulsing with <see cref="Pulse"/>). Above 0 and at most 1; default 1. The game's own
    /// highlight on the model is not changed. Since 0.2.0-dev.32.13.</summary>
    /// <exception cref="ArgumentOutOfRangeException">0 or less, above 1, or not a number.</exception>
    public float GlowIntensity
    {
        get => _glow;
        init
        {
            if (!(value > 0f && value <= 1f))
                throw new ArgumentOutOfRangeException(nameof(GlowIntensity), value, "GlowIntensity is above 0 and at most 1");
            _glow = value;
        }
    }

    /// <summary>Among mods' outlines on the same entity the highest priority shows; on a tie the newest. The others wait
    /// (<see cref="OutlineReason.Outshone"/>) and take over when it ends. When more colours are in use than can show at
    /// once (<see cref="Ui.World.OutlineColors"/>), the colours of the highest-priority outlines keep a highlight group of
    /// their own and the others share them (<see cref="WorldOutline.ColorShared"/>). Default 0. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    public int Priority { get; init; }

    /// <summary>How long the outline lasts; null (the default) = until you dispose it, your mod unloads, the entity
    /// despawns or the client world ends. Otherwise above zero and at most <see cref="uint.MaxValue"/> milliseconds
    /// (about 49 days). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Zero, negative, or longer than <see cref="uint.MaxValue"/> ms.</exception>
    public TimeSpan? Duration
    {
        get => _duration;
        init
        {
            if (value is { } d && (d <= TimeSpan.Zero || d.TotalMilliseconds > uint.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(Duration), d,
                    "an outline's Duration is above zero and at most uint.MaxValue milliseconds (null: until disposed)");
            _duration = value;
        }
    }

    /// <summary>KilnRenderOutline.duration_ms: 0 = until removed; a part of a millisecond counts as one.</summary>
    internal uint DurationMs => _duration is { } d ? (uint)Math.Min(uint.MaxValue, Math.Ceiling(d.TotalMilliseconds)) : 0;
}

/// <summary>The shape of a through-walls silhouette (<see cref="OutlineOptions.Silhouette"/>,
/// <see cref="WorldOutline.SilhouetteShown"/>). Since 0.2.0-dev.32.13.</summary>
public enum SilhouetteShape
{
    /// <summary>The model's shape when Kiln knows it, else the box. Since 0.2.0-dev.32.13.</summary>
    Auto = 0,

    /// <summary>A box about 1.2 m wide and high at the entity's position. Since 0.2.0-dev.32.13.</summary>
    Box = 1,

    /// <summary>The hull of the entity's model, placed and turned as the game draws it. Since 0.2.0-dev.32.13.</summary>
    Mesh = 2,

    /// <summary>The living model: the game draws the entity's model a second time through the walls, in the same movement,
    /// so a creature walks and turns there as it does behind the wall. The copy goes when the creature dies or loses its
    /// model, and when the outline ends or doesn't show. The graphics card draws every copy like one more creature, and at
    /// most 32 are there at once: use it for a few. Equipment that is a model of its own (a held weapon) isn't copied.
    /// Where the copy can't be, the silhouette is drawn as <see cref="Auto"/> and <see cref="WorldOutline.SilhouetteReason"/>
    /// says why. Its row: <see cref="Ui.World.LiveSilhouetteCapability"/>. Since 1.0.</summary>
    Live = 3,
}

/// <summary>Why a through-walls silhouette was not drawn as asked in the latest overlay frame
/// (<see cref="WorldOutline.SilhouetteReason"/>). Since 0.2.0-dev.32.13.</summary>
public enum SilhouetteReason
{
    /// <summary>Drawn as asked (<see cref="SilhouetteShape.Auto"/>: in the model's shape). Since 0.2.0-dev.32.13.</summary>
    None = 0,

    /// <summary>The outline was not asked with <see cref="OutlineOptions.ThroughWalls"/>: no silhouette. Since 0.2.0-dev.32.13.</summary>
    NotThroughWalls = 1,

    /// <summary>The outline does not show now (it waits, the game's highlight shows, or it ended): no silhouette.
    /// Since 0.2.0-dev.32.13.</summary>
    OutlineNotShown = 2,

    /// <summary>The model's shape is still being read (a step or a few frames): <see cref="SilhouetteShape.Auto"/> draws
    /// the box meanwhile, <see cref="SilhouetteShape.Mesh"/> nothing. Since 0.2.0-dev.32.13.</summary>
    ShapePending = 3,

    /// <summary>Kiln cannot read this model's shape (its positions are not 21-bit quantized, its render data is not
    /// resident, or the instance could not be read): <see cref="SilhouetteShape.Auto"/> draws the box,
    /// <see cref="SilhouetteShape.Mesh"/> nothing. Since 0.2.0-dev.32.13.</summary>
    NoMeshShape = 4,

    /// <summary>The row <see cref="Ui.World.MeshSilhouetteCapability"/> is off: <see cref="SilhouetteShape.Auto"/> draws
    /// the box, <see cref="SilhouetteShape.Mesh"/> nothing. Since 0.2.0-dev.32.13.</summary>
    MeshUnavailable = 5,

    /// <summary>Nothing was drawn this frame: the camera or the position is not known, the shape is behind the camera or
    /// off the screen, or the row <see cref="Ui.World.ThroughWallsCapability"/> is off. Since 0.2.0-dev.32.13.</summary>
    NotInView = 6,

    /// <summary><see cref="SilhouetteShape.Live"/> only: the creature has died. Its outline stays while its body does; the
    /// shape through walls doesn't. Since 1.0.</summary>
    CreatureDead = 7,

    /// <summary><see cref="SilhouetteShape.Live"/> only: the game has no living copy of this model now (the row
    /// <see cref="Ui.World.LiveSilhouetteCapability"/> is off, or the game made none). It is drawn as
    /// <see cref="SilhouetteShape.Auto"/>. Since 1.0.</summary>
    LiveUnavailable = 8,

    /// <summary><see cref="SilhouetteShape.Live"/> only: as many living copies as there can be are there already. It is
    /// drawn as <see cref="SilhouetteShape.Auto"/> until one goes. Since 1.0.</summary>
    NoLiveRoom = 9,
}

/// <summary>How many outline colours can show at once now (<see cref="Ui.World.OutlineColors"/>). A colour with and the same
/// colour without <see cref="OutlineOptions.Pulse"/> count as two. Since 1.0.</summary>
/// <param name="Room">Different colours that can show at once now: up to 4, fewer while other tools use the game's
/// highlight groups, 0 while outlines are off or those tools use all of them.</param>
/// <param name="Used">Colours that show now, of every mod.</param>
/// <param name="Wanted">Different colours every mod's outlines ask for now. More than <paramref name="Room"/>: the ones with
/// the lowest priority show the nearest of the others (<see cref="WorldOutline.ColorShared"/>).</param>
/// <param name="TakenByOthers">Highlight groups another tool uses now. Kiln looks while more than two colours are asked
/// for, or while another tool colours the first two groups itself; 0 otherwise.</param>
/// <param name="Reason">Why there are never more than two on this version of the game, or why there are none; "" otherwise, never
/// null.</param>
public readonly record struct OutlineColors(int Room, int Used, int Wanted, int TakenByOthers, string Reason)
{
    private readonly string? _reason = Said(Reason);  // null for "", so that default equals a value made with ""

    /// <summary>Why there are never more than two on this version of the game, or why there are none; "" otherwise, never
    /// null.</summary>
    public string Reason
    {
        get => _reason ?? "";
        init => _reason = Said(value);
    }

    private static string? Said(string? reason) => string.IsNullOrEmpty(reason) ? null : reason;
}

/// <summary>Where an outline stands (<see cref="WorldOutline.State"/>; <see cref="WorldOutline.Reason"/> says why).
/// Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
public enum OutlineState
{
    /// <summary>Accepted, not shown now: <see cref="OutlineReason.Pending"/>, <see cref="OutlineReason.Outshone"/>,
    /// <see cref="OutlineReason.NoModel"/> or <see cref="OutlineReason.SwitchedOff"/>. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Waiting = 0,

    /// <summary>The entity's model shows this outline's colour. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Shown = 1,

    /// <summary>The game's own highlight (the building cursor's) or another tool's shows on the entity instead, for now.
    /// Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    GameHighlight = 2,

    /// <summary>Over for good; <see cref="WorldOutline.Reason"/> says why. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Ended = 3,
}

/// <summary>Why an outline waits or ended (<see cref="WorldOutline.Reason"/>). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
public enum OutlineReason
{
    /// <summary>Nothing to say: shown, or the game's highlight shows. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    None = 0,

    /// <summary>Waiting: not applied yet (it is at the next client step), or there is no client world now. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Pending = 1,

    /// <summary>Waiting: another outline on the entity wins (higher priority, or the same priority and newer). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Outshone = 2,

    /// <summary>Waiting: the entity has no model instance now (hidden, not streamed in, a voxel model or the terrain).
    /// Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    NoModel = 3,

    /// <summary>Waiting: the player turned mod outlines off (kiln.json <c>"ui": {"outlines": "off"}</c>). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    SwitchedOff = 4,

    /// <summary>Ended: disposed, or <see cref="Ui.World.ClearOutlines"/>. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Removed = 16,

    /// <summary>Ended: the entity is gone from the client world. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Despawned = 17,

    /// <summary>Ended: the client world ended (the player left the game or joined another). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    WorldEnded = 18,

    /// <summary>Ended: <see cref="OutlineOptions.Duration"/> ran out. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Expired = 19,

    /// <summary>Ended: the mod that asked for it unloaded. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    ModUnloaded = 20,

    /// <summary>Ended: Kiln's outline mechanism stopped (a hook or its stage failed; kiln.log says why). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    Failed = 21,
}

/// <summary>An outline on an entity's model in this player's game (<see cref="Ui.World.Outline"/>). Dispose it to take
/// the outline away. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
/// <remarks>Every member works on any thread. <see cref="State"/>, <see cref="Reason"/>, <see cref="Active"/> and
/// <see cref="ColorShared"/> ask kiln.render at each read.</remarks>
[ClientOnly]
public sealed class WorldOutline : IDisposable
{
    private readonly object _gate = new();
    private ulong _handle;
    private bool _ended;
    private OutlineReason _endReason;

    internal WorldOutline(ulong handle, EntityId entity, OutlineOptions options, ModContext? mod)
    {
        _handle = handle;
        Entity = entity;
        Options = options;
        Mod = mod;
        _shown = -1;
        _why = (int)(options.ThroughWalls ? SilhouetteReason.OutlineNotShown : SilhouetteReason.NotThroughWalls);
        _look = Pack(options.Color, options.Pulse);
    }

    private ulong _look;  // colour and pulse asked for now, in one word: the render thread reads both at once
    private static ulong Pack(Color color, bool pulse) => color.Rgba | (pulse ? 1ul << 32 : 0);

    /// <summary>What it asks for now, colour and pulse together.</summary>
    internal (Color Color, bool Pulse) Look
    {
        get
        {
            var look = Volatile.Read(ref _look);
            return (Color.FromRgba((uint)look), look >> 32 != 0);
        }
    }

    private int _shown, _why;  // the latest overlay frame's silhouette (ThroughWalls.Draw): -1 none, else a SilhouetteShape

    /// <summary>The render thread's verdict for this frame.</summary>
    internal void Drawn(SilhouetteShape? shape, SilhouetteReason why)
    {
        Volatile.Write(ref _shown, shape is { } s ? (int)s : -1);
        Volatile.Write(ref _why, (int)why);
    }

    /// <summary>The mod that asked (null: Kiln itself, a test).</summary>
    internal ModContext? Mod { get; }

    /// <summary>kiln.render's handle (0 once it ended here): the test kit's fake finds its record by it.</summary>
    internal ulong Handle
    {
        get { lock (_gate) return _handle; }
    }

    /// <summary>The outlined entity (in the client's world: the server's id of a replicated entity). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public EntityId Entity { get; }

    /// <summary>The options it was asked with; <see cref="SetColor"/> doesn't change them (<see cref="Color"/> and
    /// <see cref="Pulse"/> say what it asks for now). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public OutlineOptions Options { get; }

    /// <summary>The colour it asks for now: the options' colour, or the last <see cref="SetColor"/>. Since 1.0.</summary>
    [AnyThread]
    public Color Color => Look.Color;

    /// <summary>Whether its colour breathes now: the options' <see cref="OutlineOptions.Pulse"/>, or the last
    /// <see cref="SetColor"/>. Since 1.0.</summary>
    [AnyThread]
    public bool Pulse => Look.Pulse;

    /// <summary>The colour its model shows now, null while the outline doesn't show. Another colour than <see cref="Color"/>
    /// while it shares one (<see cref="ColorShared"/>). Asked of kiln.render at each read. Since 1.0.</summary>
    [AnyThread]
    public unsafe Color? ShownColor
    {
        get
        {
            var h = Handle;
            var t = RenderNative.Outlines;
            if (h == 0 || t == null) return null;
            RenderNative.OutlineColor c = default;
            c.Size = (uint)sizeof(RenderNative.OutlineColor);
            return t->GetColor(h, &c) == UiValuesNative.Ok && c.ShownRgba != 0 ? Color.FromRgba(c.ShownRgba) : null;
        }
    }

    /// <summary>Gives the running outline another colour, every frame if you like. The outline stays on without a gap, with
    /// the same place among the others, and the silhouette through walls takes the colour too. Outlines that shared a
    /// colour go apart when one of them changes. It shows from the next client step. Since 1.0.</summary>
    /// <param name="color">The new colour; its alpha must be above 0.</param>
    /// <param name="pulse">Whether the colour breathes from now on; null keeps it as it is.</param>
    /// <returns>True when it was taken; false when the outline has ended, or with an older kiln-core.</returns>
    /// <exception cref="ArgumentException"><paramref name="color"/> has alpha 0.</exception>
    [AnyThread]
    public unsafe bool SetColor(Color color, bool? pulse = null)
    {
        if (!ModContext.TryCaller("WorldOutline.SetColor", out _)) return false;
        var t = RenderNative.Outlines;
        if (t == null) return false;
        lock (_gate)  // two threads' changes reach kiln.render in the order Look keeps
        {
            if (_ended) return false;
            if (color.A == 0) throw new ArgumentException("the outline's colour has alpha 0 (it would never show)", nameof(color));
            var look = Pack(color, pulse ?? Look.Pulse);
            // Expiry, world end and despawn can all happen in the renderer before the next managed read.
            if (look == _look) return WorldOutlines.Info(_handle) is { State: not RenderNative.OutlineEnded };
            if (t->SetColor(_handle, color.Rgba, look >> 32 != 0 ? 1u : 0u) != UiValuesNative.Ok) return false;
            Volatile.Write(ref _look, look);
            return true;
        }
    }

    /// <summary>Where it stands now (asked of kiln.render at each read); <see cref="OutlineState.Ended"/> after
    /// <see cref="Dispose"/>. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public OutlineState State => Read().State;

    /// <summary>Why it waits or ended (<see cref="OutlineReason.None"/> while shown). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public OutlineReason Reason => Read().Reason;

    /// <summary><see cref="State"/> is not <see cref="OutlineState.Ended"/>: it shows or may show later. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public bool Active => Read().State != OutlineState.Ended;

    /// <summary>More colours are in use than can show at once (<see cref="Ui.World.OutlineColors"/>), and this one shows
    /// with the nearest other colour (<see cref="ShownColor"/>). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public bool ColorShared => Read().Merged;

    /// <summary>The through-walls silhouette drawn in the latest overlay frame: <see cref="SilhouetteShape.Mesh"/>,
    /// <see cref="SilhouetteShape.Box"/> or <see cref="SilhouetteShape.Live"/>, null when none was drawn (<see cref="SilhouetteReason"/> says why). Since 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public SilhouetteShape? SilhouetteShown => Volatile.Read(ref _shown) is var v and >= 0 && !EndedHere ? (SilhouetteShape)v : null;

    /// <summary>Why the silhouette was not drawn as <see cref="OutlineOptions.Silhouette"/> asks in the latest overlay frame
    /// (<see cref="Kiln.SilhouetteReason.None"/>: it was). Since 0.2.0-dev.32.13.</summary>
    [AnyThread]
    public SilhouetteReason SilhouetteReason => EndedHere
        ? (Options.ThroughWalls ? SilhouetteReason.OutlineNotShown : SilhouetteReason.NotThroughWalls)
        : (SilhouetteReason)Volatile.Read(ref _why);

    private bool EndedHere
    {
        get { lock (_gate) return _ended; }
    }

    /// <summary>Takes the outline away (kiln.render gives the entity's highlight back at the next client step).
    /// Idempotent; never throws; a no-op after the outline ended or your mod unloaded. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    [AnyThread]
    public void Dispose() => WorldOutlines.Remove(this, OutlineReason.Removed);

    internal (OutlineState State, OutlineReason Reason, bool Merged) Read()
    {
        ulong h;
        lock (_gate)
        {
            if (_ended) return (OutlineState.Ended, _endReason, false);
            h = _handle;
        }
        var info = WorldOutlines.Info(h);
        if (info is not { } i)
        {
            // kiln.render does not know the handle (any more): forgotten after its owner's clear, or the table is gone
            WorldOutlines.Forget(this, Mod is { Alive: false } ? OutlineReason.ModUnloaded : OutlineReason.Removed);
            return (OutlineState.Ended, EndReason, false);
        }
        var state = (OutlineState)i.State;
        var reason = (OutlineReason)i.Reason;
        if (state == OutlineState.Ended) WorldOutlines.Forget(this, reason);  // ended there: nothing to remove later
        return (state, reason, i.Merged != 0);
    }

    private OutlineReason EndReason
    {
        get { lock (_gate) return _endReason; }
    }

    /// <summary>Ends it here: the handle is forgotten. Returns the handle when this call ended it, else 0.</summary>
    internal ulong End(OutlineReason reason)
    {
        lock (_gate)
        {
            if (_ended) return 0;
            _ended = true;
            _endReason = reason;
            var h = _handle;
            _handle = 0;
            return h;
        }
    }
}

public static partial class Ui
{
    /// <summary>The game's world as this player's client draws it: outlines on entities with the game's own highlight
    /// (<see cref="Outline"/>). Client only. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
    /// <remarks>Not <c>Kiln.World</c> (the server's and the client's entity worlds): inside <see cref="Ui"/>'s own code
    /// the simple name <c>World</c> means this class.</remarks>
    public static partial class World
    {
        /// <summary>The capability row of <see cref="Outline"/>: a sigdb feature of the game client (kiln.render's palette
        /// hooks); kiln.render lowers it when its hooks or its stage fail, Kiln.Ui when kiln.render has no outlines (an
        /// older kiln-core). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
        public const string OutlineCapability = "ui.world_outline";

        /// <summary>The capability row of <see cref="OutlineOptions.ThroughWalls"/>: <see cref="OutlineCapability"/> on,
        /// kiln.render v3 (the entity's position for the silhouette), the camera (<c>render.camera</c>) and Kiln's overlay
        /// drawing. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
        public const string ThroughWallsCapability = "ui.world_outline.through_walls";

        /// <summary>The capability row of <see cref="SilhouetteShape.Mesh"/> silhouettes (and of <see cref="SilhouetteShape.Auto"/>'s
        /// model shape): a sigdb feature of the game client (where a render instance keeps its model and pose); Kiln.Ui
        /// lowers it when <see cref="ThroughWallsCapability"/> is off, kiln.render has no shapes (older than
        /// 0.2.0-dev.32.13) or kiln.types lacks the model's layout. Since 0.2.0-dev.32.13.</summary>
        public const string MeshSilhouetteCapability = "ui.world_outline.mesh";

        /// <summary>The capability row of <see cref="SilhouetteShape.Live"/>, a creature's living shape through walls: a sigdb
        /// feature of the game client; kiln.render lowers it when the copies stop, Kiln.Ui when
        /// <see cref="ThroughWallsCapability"/> is off or kiln-core is older than 1.0. Since 1.0.</summary>
        public const string LiveSilhouetteCapability = "ui.world_outline.live";

        /// <summary>The capability row of the third and fourth outline colour at once (<see cref="OutlineColors"/>): a sigdb
        /// feature of the game client. While it is off two colours show at once. Since 1.0.</summary>
        public const string OutlineColorsCapability = "ui.world_outline.colors";

        /// <summary><see cref="SilhouetteShape.Live"/> works in this process: the row <see cref="LiveSilhouetteCapability"/>
        /// is on. While it is off, Live is drawn as <see cref="SilhouetteShape.Auto"/>; nothing throws. Since 1.0.</summary>
        [AnyThread]
        public static bool LiveSilhouettesAvailable => RenderNative.HasOutlineControls && Capabilities.Is(LiveSilhouetteCapability);

        /// <summary>How many outline colours can show at once now, how many do, and how many the mods ask for. Another tool
        /// can take one or give it back at any time. Since 1.0.</summary>
        [ClientOnly, AnyThread]
        public static OutlineColors OutlineColors => WorldOutlines.Colors();

        /// <summary>Kiln draws through-walls silhouettes in the model's shape in this process: the row
        /// <see cref="MeshSilhouetteCapability"/> is on. Asking for <see cref="SilhouetteShape.Mesh"/> while it is off throws
        /// <see cref="KilnUnavailableException"/> with the row's reason; <see cref="SilhouetteShape.Auto"/> draws the box then.
        /// Since 0.2.0-dev.32.13.</summary>
        [AnyThread]
        public static bool MeshSilhouettesAvailable => Capabilities.Is(MeshSilhouetteCapability);

        /// <summary>Kiln draws through-walls silhouettes in this process: the row <see cref="ThroughWallsCapability"/> is on.
        /// Asking for <see cref="OutlineOptions.ThroughWalls"/> while it is off throws <see cref="KilnUnavailableException"/>
        /// with the row's reason. Existing requests draw no silhouette while it is off.
        /// Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
        [AnyThread]
        public static bool ThroughWallsAvailable => Capabilities.Is(ThroughWallsCapability);

        /// <summary>The colour of an outline whose options name none: gold, (255, 196, 64). Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
        public static Color DefaultOutlineColor { get; } = new(255, 196, 64);

        /// <summary>Outlines work in this process: the row <see cref="OutlineCapability"/> is on and kiln.render has its
        /// outline functions (v2). False on a dedicated server and offline. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
        [AnyThread]
        public static bool OutlinesAvailable => Capabilities.Is(OutlineCapability) && RenderNative.HasOutlines;

        /// <summary>Outlines <paramref name="entity"/>'s model with the game's own highlight, in this player's game, until
        /// you dispose the handle, your mod unloads, <see cref="OutlineOptions.Duration"/> runs out, the entity despawns
        /// or the client world ends. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
        /// <remarks>
        /// <para>The entity is one of the client world's (a replicated entity has the server's id): props, chests,
        /// stations, NPCs, creatures, dropped items, anything drawn with a model. Voxel models and the terrain cannot be
        /// outlined (they wait with <see cref="OutlineReason.NoModel"/>). The highlight is drawn with the model, so what
        /// stands in front of it hides it. <see cref="OutlineOptions.ThroughWalls"/> adds Kiln's own screen-space silhouette.</para>
        /// <para>Up to four colours (colour and pulse) show at once, each only while no other tool uses its highlight
        /// group (<see cref="OutlineColors"/>); one more shares the nearest one's (<see cref="WorldOutline.ColorShared"/>).
        /// <see cref="WorldOutline.SetColor"/> changes the colour of a running outline.
        /// On one entity the highest <see cref="OutlineOptions.Priority"/> wins, then the newest. The game's own highlight
        /// (the building cursor's) wins over mods unless the player's kiln.json says <c>"ui": {"outlines": "mods-first"}</c>;
        /// <c>"off"</c> keeps every mod outline waiting. Another tool's highlight (Greeneye's Quick Deposit and Find) always
        /// shows instead. It shows from the next client step.</para>
        /// </remarks>
        /// <param name="entity">The entity to outline (not <see cref="EntityId.None"/>).</param>
        /// <param name="options">Colour, pulse, priority and duration; null = gold, steady, priority 0, until disposed.</param>
        /// <returns>The outline's handle: its <see cref="WorldOutline.State"/>, and <see cref="WorldOutline.Dispose"/>.</returns>
        /// <exception cref="ArgumentException">Entity 0, a colour with alpha 0, or a <see cref="OutlineOptions.Silhouette"/>
        /// that is not a <see cref="SilhouetteShape"/>.</exception>
        /// <exception cref="KilnUnavailableException">The row <see cref="OutlineCapability"/> is off (a dedicated server,
        /// a game build where the highlight was not found, an older kiln-core, offline), or <see cref="OutlineOptions.ThroughWalls"/>
        /// was asked for while <see cref="ThroughWallsCapability"/> is off, or <see cref="SilhouetteShape.Mesh"/> while
        /// <see cref="MeshSilhouetteCapability"/> is off (the exception names that row and its reason).</exception>
        /// <exception cref="InvalidOperationException">Your mod holds 1024 outlines already, or it is unloading.</exception>
        [ClientOnly, AnyThread, RequiresCapability(OutlineCapability)]
        public static WorldOutline Outline(EntityId entity, OutlineOptions? options = null) => WorldOutlines.Add(entity, options);

        /// <summary>Takes every outline of your mod away (their handles end with <see cref="OutlineReason.Removed"/>).
        /// Never throws. Since 0.2.0-dev.30.3 (mod API 0.2.13).</summary>
        [ClientOnly, AnyThread]
        public static void ClearOutlines()
        {
            // a late call clears nothing: Kiln's own outlines (no mod) are not its
            if (UiModCalls.TryOwner("Ui.World.ClearOutlines", out var mod)) WorldOutlines.ClearOf(mod, OutlineReason.Removed);
        }
    }
}

/// <summary>Ui.World's outlines on kiln.render v2: the live handles per mod, and their end with the mod.</summary>
internal static unsafe class WorldOutlines
{
    private static readonly ConcurrentDictionary<WorldOutline, byte> Live = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);

    internal static WorldOutline Add(EntityId entity, OutlineOptions? options)
    {
        options ??= new OutlineOptions();
        if (entity.Value == 0) throw new ArgumentException("an entity is needed (not 0)", nameof(entity));
        if (options.Color.A == 0) throw new ArgumentException("the outline's colour has alpha 0 (it would never show)", nameof(options));
        UiValueBridge.RequireCapability(Ui.World.OutlineCapability);
        if (options.ThroughWalls) UiValueBridge.RequireCapability(Ui.World.ThroughWallsCapability);
        if (options.ThroughWalls && options.Silhouette == SilhouetteShape.Mesh)
            UiValueBridge.RequireCapability(Ui.World.MeshSilhouetteCapability);
        if (!Enum.IsDefined(options.Silhouette))
            throw new ArgumentException($"the silhouette shape {(int)options.Silhouette} is not a SilhouetteShape", nameof(options));
        var t = RenderNative.T2;
        if (t == null)
            throw new KilnUnavailableException(Ui.World.OutlineCapability, RenderNative.Available
                ? "kiln.render has no outlines (v1: an older kiln-core)"
                : Capabilities.Why(RenderNative.Service));
        // a late call (code of an unloaded mod, or no mod under its flow): no outline, not even as Kiln's own. The handle
        // it gets has ended as the outlines of an unloading mod end.
        if (!UiModCalls.TryCaller("Ui.World.Outline", out var mod))
            return OfUnloadedMod(entity, options, mod);
        UiModCalls.RequireAlive(mod);
        RenderNative.Outline o = new()
        {
            Size = (uint)sizeof(RenderNative.Outline), Rgba = options.Color.Rgba, Priority = options.Priority,
            Flags = (options.Pulse ? RenderNative.OutlinePulse : 0) |
                    (options.ThroughWalls ? RenderNative.OutlineThroughWalls : 0) |
                    // a Box silhouette uses no model shape: kiln.render (v9, 0.2.0-dev.32.28) then does not read the model for it.
                    // An older kiln-core refuses the flag, so it is sent only where the table says it is known.
                    (options.ThroughWalls && options.Silhouette == SilhouetteShape.Box && RenderNative.HasOutlineNoShapes
                        ? RenderNative.OutlineNoShapes : 0) |
                    // the living copy: only where the table has it, an older kiln-core refuses the flag
                    (options.ThroughWalls && options.Silhouette == SilhouetteShape.Live && RenderNative.Outlines != null
                        ? RenderNative.OutlineCopy : 0),
            DurationMs = options.DurationMs,
        };
        ulong h = 0;
        var rc = t->AddOutline(UiValueBridge.OwnerOf(mod), entity.Value, &o, &h);
        if (rc == UiValuesNative.Revoked && ModContext.FiledAsKilns(mod)) return OfUnloadedMod(entity, options, mod);
        if (rc != UiValuesNative.Ok || h == 0)
            throw rc switch
            {
                UiValuesNative.Unavailable => new KilnUnavailableException(Ui.World.OutlineCapability, Detail() is { Length: > 0 } d
                    ? $"kiln.render cannot outline now: {d}"
                    : "kiln.render cannot outline now (see kiln.log)"),
                UiValuesNative.InvalidArgument => new ArgumentException($"kiln.render refused the outline of entity {entity.Value}"),
                UiValuesNative.BufferTooSmall => new InvalidOperationException(
                    "this mod holds 1024 outlines already: dispose the ones it no longer needs (or Ui.World.ClearOutlines)"),
                UiValuesNative.Revoked => new InvalidOperationException("the mod is unloading"),
                _ => new InvalidOperationException($"kiln.render refused the outline ({rc})"),
            };
        var outline = new WorldOutline(h, entity, options, mod);
        Live[outline] = 0;
        if (options.ThroughWalls) ThroughWalls.Started();
        if (!Watch(mod) || mod is { Gone: true }) Remove(outline, OutlineReason.ModUnloaded);  // it unloaded in between
        return outline;
    }

    private static WorldOutline OfUnloadedMod(EntityId entity, OutlineOptions options, ModContext? mod)
    {
        var none = new WorldOutline(0, entity, options, mod);
        none.End(OutlineReason.ModUnloaded);
        return none;
    }

    internal static OutlineColors Colors()
    {
        if (!Ui.World.OutlinesAvailable) return new OutlineColors(0, 0, 0, 0, Capabilities.Why(Ui.World.OutlineCapability));
        var t = RenderNative.Outlines;
        if (t == null) return new OutlineColors(2, 0, 0, 0, "this kiln-core is older than 1.0 and shows two colours at once");
        RenderNative.OutlineColorCount c = default;
        c.Size = (uint)sizeof(RenderNative.OutlineColorCount);
        return t->GetColors(&c) == UiValuesNative.Ok
            ? new OutlineColors((int)c.Room, (int)c.Used, (int)c.Wanted, (int)c.Taken, RenderNative.Text(c.Detail, 160))
            : new OutlineColors(0, 0, 0, 0, "kiln.render gave no answer");
    }

    private static string Detail() => RenderNative.ReadOutlineStatus() is { } s ? RenderNative.DetailOf(s) : "";

    internal static RenderNative.OutlineInfo? Info(ulong handle)
    {
        var t = RenderNative.T2;
        if (t == null || handle == 0) return null;
        RenderNative.OutlineInfo i = default;
        i.Size = (uint)sizeof(RenderNative.OutlineInfo);
        return t->GetOutlineInfo(handle, &i) == UiValuesNative.Ok ? i : null;
    }

    /// <summary>Ends <paramref name="outline"/> here and asks kiln.render to remove it. Never throws.</summary>
    internal static void Remove(WorldOutline outline, OutlineReason reason)
    {
        try
        {
            var h = outline.Handle;
            // it may have ended there already (despawned, expired): keep that reason
            if (h != 0 && Info(h) is { State: RenderNative.OutlineEnded } i) reason = (OutlineReason)i.Reason;
            h = outline.End(reason);
            Live.TryRemove(outline, out _);
            var t = RenderNative.T2;
            if (h != 0 && t != null) t->RemoveOutline(h);
            ThroughWalls.StopIfIdle();
        }
        catch (Exception e)
        {
            try { UiEngine.Log(LogLevel.Warn, $"ui.world: outline remove: {e.Message}"); }
            catch { /* nothing left to say */ }
        }
    }

    /// <summary>An outline that ended in kiln.render (or that it forgot): ended here, nothing to remove.</summary>
    /// <summary>The live outlines with <see cref="OutlineOptions.ThroughWalls"/> (0.2.0-dev.30.5), for Kiln's silhouettes.</summary>
    internal static List<WorldOutline> LiveThroughWalls()
    {
        var list = new List<WorldOutline>();
        foreach (var o in Live.Keys)
            if (o.Options.ThroughWalls) list.Add(o);
        return list;
    }

    internal static void Forget(WorldOutline outline, OutlineReason reason)
    {
        if (reason == OutlineReason.WorldEnded && !ShapeOutlines.Drawing) MeshShapes.Clear();
        outline.End(reason);
        Live.TryRemove(outline, out _);
        ThroughWalls.StopIfIdle();
    }

    /// <summary>Ends every outline of <paramref name="mod"/> here and clears its owner in kiln.render. Never throws.</summary>
    internal static void ClearOf(ModContext? mod, OutlineReason reason)
    {
        try
        {
            var t = RenderNative.T2;
            foreach (var o in Live.Keys)
            {
                if (!ReferenceEquals(o.Mod, mod)) continue;
                var h = o.End(reason);
                Live.TryRemove(o, out _);
                if (h != 0 && t != null) t->RemoveOutline(h);  // also where the owner is shared (a mod without its own)
            }
            // the owner's clear also ends what this process does not hold (and forgets its ended requests)
            if (t != null && (mod is null || mod.Owner != 0)) t->ClearOutlines(UiValueBridge.OwnerOf(mod));
            ThroughWalls.StopIfIdle();
        }
        catch (Exception e)
        {
            try { UiEngine.Log(LogLevel.Warn, $"ui.world: clear outlines: {e.Message}"); }
            catch { /* nothing left to say */ }
        }
    }

    // The mod's unload ends its outlines. False when the mod is gone (the check and the subscription are under this lock).
    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Watched)
        {
            if (Watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() =>
                {
                    lock (Watched) Watched.Remove(mod);
                    ClearOf(mod, OutlineReason.ModUnloaded);
                }))
                return false;
            Watched.Add(mod);
            return true;
        }
    }

    /// <summary>Outlines held now (tests).</summary>
    internal static int LiveCount => Live.Count;

    internal static void ResetForTests()
    {
        Live.Clear();
        ThroughWalls.StopIfIdle();
        lock (Watched) Watched.Clear();
    }
}
