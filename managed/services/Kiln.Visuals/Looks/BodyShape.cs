// SPDX-License-Identifier: MIT
// BodyShape and CharacterBody (character editor phase 1B): a character's size, kept in Kiln's look
// layer beside the rest of its look (owner pick 2026-12-18), never in the game's bytes. The server keeps it with the look
// (CharacterLook.Shape, carried with a player's character), raises the look events for it, applies server colliders and
// step height through kiln.internal.body_physics without writing CurrentTransform.scale, and sends all six factors to Kiln
// clients on kiln:bodies (BodyShapeSync.cs). Each Kiln client draws the size and labels (body_scale.cpp) and applies client
// prediction step height and local 3C camera scaling (body_physics.cpp). Players without Kiln see the normal size.
using System.Globalization;

namespace Kiln;

/// <summary>
/// A character's body shape: the factors it is drawn and moves with. 1 is the game's size. Immutable; change it with
/// <c>with</c> (<c>shape with { Height = 1.2f }</c>) and apply it with <see cref="CharacterBody.Set"/> or
/// <see cref="Appearance.Set"/> (it is <see cref="CharacterLook.Shape"/>). Since 0.2.0-dev.33.18.
/// </summary>
/// <remarks>
/// <para>Factors must be finite and above 0. A null factor follows <see cref="Height"/>. If the game cannot represent
/// a squared length as a normal float, Kiln keeps the game's value for that calculation.</para>
/// <para><see cref="Height"/> scales the drawn body (with its worn gear and held items) and <see cref="Labels"/> scales the nameplate, health bar and interaction prompt heights on Kiln clients
/// (<see cref="CharacterBody.DrawnCapability"/>, <see cref="CharacterBody.LabelsCapability"/>). <see cref="Colliders"/>
/// scales server hit/push colliders and movement collider width/height (<c>visuals.body_colliders</c>,
/// <c>visuals.body_step</c>) without writing the game's transform scale so vanilla clients still draw the game's size.
/// <see cref="Step"/> scales step-up height on the server and Kiln client prediction (<c>visuals.body_step</c>), and
/// <see cref="Camera"/> scales the local Kiln client's 3C camera height, shoulder offset and distance
/// (<c>visuals.body_camera</c>). A mod that wants a drawn-only giant sets <see cref="Colliders"/>, <see cref="Step"/> and
/// <see cref="Camera"/> to 1.</para>
/// <para>Since 0.2.0-dev.33.34, <see cref="Width"/> and <see cref="Proportions"/> are drawn on top of the height, as the length
/// and thickness of the body's bones (<see cref="CharacterBody.ProportionsCapability"/>; not yet seen in a real game). They
/// have no physics effect: colliders, step height and camera follow the factors as before. The game's size of a preview is
/// the launcher's: it uses <see cref="Height"/> on all three axes.</para>
/// </remarks>
public sealed record BodyShape
{
    private readonly float _height = 1f;
    private readonly float? _width, _labels, _colliders, _step, _camera;
    private readonly BodyProportions? _proportions;

    /// <summary>The game's size: every factor 1.</summary>
    public static BodyShape Normal { get; } = new();

    /// <summary>A shape with every factor <paramref name="factor"/> (<see cref="Height"/> only; the rest follow it).</summary>
    /// <param name="factor">The factor, finite and above 0.</param>
    /// <returns>The shape.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is not finite or not above 0.</exception>
    public static BodyShape Uniform(float factor) => new() { Height = factor };

    /// <summary>The body's size factor: the drawn body, its worn gear and held items scale by it (on every axis, about the
    /// character's feet). 1 is the game's size. Applied on Kiln clients.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float Height
    {
        get => _height;
        init => _height = Check(value, nameof(Height));
    }

    /// <summary>How wide the body is, null following <see cref="Height"/>. Since 0.2.0-dev.33.34 it is drawn: what it differs
    /// from the height by is the thickness of every bone that <see cref="Proportions"/> gives no size of its own (saved
    /// widths show from this version on; not yet seen in a real game). It does not affect collision.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float? Width
    {
        get => _width;
        init => _width = CheckOpt(value, nameof(Width));
    }

    /// <summary>The factor of the heights the game draws a character's nameplate, health bar and interaction prompt at;
    /// null follows <see cref="Height"/>. Applied on Kiln clients.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float? Labels
    {
        get => _labels;
        init => _labels = CheckOpt(value, nameof(Labels));
    }

    /// <summary>The factor of the character's server hit/push colliders and movement collider width/height; null follows
    /// <see cref="Height"/>. Applied on the server (and client movement prediction) without writing the game's transform
    /// scale.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float? Colliders
    {
        get => _colliders;
        init => _colliders = CheckOpt(value, nameof(Colliders));
    }

    /// <summary>The factor of the height the character steps up over voxels and props; null follows <see cref="Height"/>.
    /// Applied on the server and Kiln client prediction.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float? Step
    {
        get => _step;
        init => _step = CheckOpt(value, nameof(Step));
    }

    /// <summary>The factor of the local player's 3C camera pivot height, local shoulder offset and distance; null follows
    /// <see cref="Height"/>. Applied on the local Kiln client.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a value that is not finite or not above 0.</exception>
    public float? Camera
    {
        get => _camera;
        init => _camera = CheckOpt(value, nameof(Camera));
    }

    /// <summary>The length and thickness of parts of the body and of single bones, on top of <see cref="Height"/>. Null: the
    /// game's (thickness: <see cref="Width"/>). Proportions that name nothing read back as null. Drawn on Kiln clients
    /// (<see cref="CharacterBody.ProportionsCapability"/>); colliders, step height and camera do not follow them. Since
    /// 0.2.0-dev.33.34 (not yet seen in a real game).</summary>
    public BodyProportions? Proportions
    {
        get => _proportions;
        init => _proportions = value is { IsEmpty: true } ? null : value;
    }

    /// <summary>True when every factor is 1 (as given, or through <see cref="Height"/>) and <see cref="Proportions"/> are the
    /// game's: the game's size.</summary>
    public bool IsNormal => _height == 1f && (_width ?? 1f) == 1f && (_labels ?? 1f) == 1f && (_colliders ?? 1f) == 1f &&
                            (_step ?? 1f) == 1f && (_camera ?? 1f) == 1f && (_proportions is null || _proportions.IsNormal);

    /// <summary>A short description, never null or empty: "Normal size", or the height, every factor given and the
    /// proportions ("Height 1.2, width 1.1").</summary>
    public string DisplayName
    {
        get
        {
            if (IsNormal) return "Normal size";
            var s = "Height " + F(_height);
            if (_width is { } w) s += ", width " + F(w);
            if (_labels is { } l) s += ", labels " + F(l);
            if (_colliders is { } c) s += ", colliders " + F(c);
            if (_step is { } st) s += ", step " + F(st);
            if (_camera is { } cam) s += ", camera " + F(cam);
            if (_proportions is { } p) s += ", " + p.DisplayName;
            return s;
        }
    }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;

    /// <summary>The sideways factor: <see cref="Width"/>, else <see cref="Height"/>. Against the height it is the bones'
    /// thickness (<see cref="BodyProportions.Rows"/>).</summary>
    internal float WidthFactor => _width ?? _height;

    /// <summary>The label factor: <see cref="Labels"/>, else <see cref="Height"/>.</summary>
    internal float LabelFactor => _labels ?? _height;

    /// <summary>The collider factor: <see cref="Colliders"/>, else <see cref="Height"/>.</summary>
    internal float ColliderFactor => _colliders ?? _height;

    /// <summary>The step-up factor: <see cref="Step"/>, else <see cref="Height"/>.</summary>
    internal float StepFactor => _step ?? _height;

    /// <summary>The camera factor: <see cref="Camera"/>, else <see cref="Height"/>.</summary>
    internal float CameraFactor => _camera ?? _height;

    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    internal static bool Valid(float v) => float.IsFinite(v) && v > 0f;

    private static float Check(float v, string name) =>
        Valid(v) ? v : throw new ArgumentOutOfRangeException(name, v, "a body shape factor is finite and above 0");

    private static float? CheckOpt(float? v, string name) => v is { } f ? Check(f, name) : null;
}

/// <summary>
/// A character's body shape (<see cref="BodyShape"/>) on the server world: read it, set it, put it back to normal. It is
/// <see cref="CharacterLook.Shape"/>, so it lives in Kiln's look layer (carried with a player's character; a villager's for
/// the session), a change goes through <see cref="CharacterLookChangingEvent"/> (cancel or edit it there) and
/// <see cref="CharacterLookChangedEvent"/>, and server character profiles can set it (<c>"appearance": {"set": {"shape":
/// {"height": 1.2}}}</c>). Kiln clients draw it; players without Kiln see the game's size (nothing is in the game's bytes).
/// Server or host, tick thread. Since 0.2.0-dev.33.18.
/// </summary>
/// <example><code>
/// CharacterBody.Set(player.Entity, BodyShape.Uniform(1.2f));                         // 20% taller, drawn on Kiln clients
/// CharacterBody.Set(player.Entity, new BodyShape { Height = 0.8f, Camera = 1f });   // shorter, camera at the game's height
/// CharacterBody.Reset(player.Entity);                                                // the game's size again
/// </code></example>
public static class CharacterBody
{
    /// <summary>The capability of drawing a body's size on this game: <c>visuals.body_scale</c> (a Kiln client, or a
    /// host's own client world). The body, its worn gear and held items follow <see cref="BodyShape.Height"/>
    /// (<see cref="BodyShape.Width"/> is drawn with <see cref="ProportionsCapability"/>). A dedicated server has no row: it
    /// keeps and sends shapes whatever this says.</summary>
    public const string DrawnCapability = "visuals.body_scale";

    /// <summary>The capability of moving a body's nameplate, health bar and prompt heights on this game:
    /// <c>visuals.body_labels</c> (<see cref="BodyShape.Labels"/>).</summary>
    public const string LabelsCapability = "visuals.body_labels";

    /// <summary>The capability of drawing a body's <see cref="BodyShape.Proportions"/> and <see cref="BodyShape.Width"/> on
    /// this game: <c>visuals.body_proportions</c> (a Kiln client, or a host's own client world). Since 0.2.0-dev.33.34 (not
    /// yet seen in a real game).</summary>
    public const string ProportionsCapability = "visuals.body_proportions";

    /// <summary>The character's body shape (<see cref="BodyShape.Normal"/> when Kiln holds none). Null when the entity has
    /// no character setup. During the character's <see cref="CharacterLookChangingEvent"/>: the shape before the change.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <returns>The shape, or null.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [ServerOnly, TickThreadOnly]
    public static BodyShape? Of(EntityId character) => Appearance.Of(character)?.Shape;

    /// <summary>Gives the character <paramref name="shape"/>, as <see cref="Appearance.Set"/> with the character's look and
    /// this shape: <see cref="CharacterLookChangingEvent"/> (source <see cref="LookChangeSource.Mod"/>), then the look layer,
    /// then <see cref="CharacterLookChangedEvent"/>. Called from a handler of the character's own
    /// <see cref="CharacterLookChangingEvent"/>, it edits that change's shape instead.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <param name="shape">The shape (<see cref="BodyShape.Normal"/>: the game's size).</param>
    /// <returns>False when the entity has no character setup, or a handler canceled the change.</returns>
    /// <exception cref="ArgumentException"><paramref name="character"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [ServerOnly, TickThreadOnly]
    public static bool Set(EntityId character, BodyShape shape) => AppearanceRuntime.SetShape(character, shape);

    /// <summary>Puts the character back to the game's size: <see cref="Set"/> with <see cref="BodyShape.Normal"/>.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <returns>As <see cref="Set"/>.</returns>
    [ServerOnly, TickThreadOnly]
    public static bool Reset(EntityId character) => Set(character, BodyShape.Normal);
}
