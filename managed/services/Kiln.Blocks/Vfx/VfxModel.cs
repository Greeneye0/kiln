// SPDX-License-Identifier: MIT
// VfxBlock: an effect written from nothing, in C# and (the same shape) in the "vfx" section of blocks/*.json. kiln.vfx builds it into the game's
// VfxResource. Every field stays null until it is said, so that what reaches the builder is what was written and the defaults are the builder's alone.
// The shape: schema/kiln-vfx.schema.json, docs/kiln/services/vfx-cook.md.
using System.ComponentModel;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>
/// One effect: particles, a light, decals on the ground. Attach it with a <c>Vfx</c> field, or play it from code:
/// <code>
/// var burst = Blocks.Define("frost_burst", new VfxBlock
/// {
///     Particles = [new ParticleBlock { Burst = 24, Lifetime = (0.4f, 0.9f), Speed = (2f, 5f), Spread = Shape.Cone(35), Gravity = -4f,
///                                      Size = Curve.Linear(0.15f, 0f), Color = Gradient.Of("#ffffff", "#7fd4ff"), Alpha = Curve.Linear(1f, 0f),
///                                      Texture = "vfx/shard.png", Blend = Blend.Additive }],
///     Light = new LightBlock { Color = "#7fd4ff", Radius = 6f, Brightness = 4f, Lifetime = 0.6f, FadeOut = 0.5f },
/// });
/// Vfx.PlayAt(burst, position);
/// </code>
/// A mod with a new VFX needs <c>clients: "mod"</c>: the effect has to be on every player's game. The build works that out.
/// </summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record VfxBlock : IBlock
{
    /// <summary>What spawns and how it looks.</summary>
    public IReadOnlyList<ParticleBlock>? Particles { get; init; }
    /// <summary>A point light for the life of the effect.</summary>
    public LightBlock? Light { get; init; }
    /// <summary>Flat images on the ground, or on whatever lies under them: a blood pool, a scorch mark, a ring. Every player with Kiln near the effect sees them, and so does a player who comes later
    /// while they last. Capability <c>vfx.decals</c>. Since 1.0.</summary>
    public IReadOnlyList<DecalBlock>? Decals { get; init; }
    /// <summary>A sound's name. Not played yet: counted in the budget.</summary>
    public string? Sound { get; init; }
    /// <summary>Metres beyond which nothing is simulated or drawn: far, or <c>(near, far)</c>. Default (50, 75).</summary>
    public VfxRange? CullDistance { get; init; }
    /// <summary>The name this block had before a rename. Ids come from the oldest name.</summary>
    public string? Was { get; init; }

    /// <summary>Data files may say it. It is a diagnostic for the builder, and has no meaning in code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool GameSpriteModule { init { } }
    /// <inheritdoc cref="GameSpriteModule"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>What spawns and how it looks. It needs a <see cref="Burst"/> or a <see cref="Rate"/>.</summary>
public sealed record ParticleBlock
{
    /// <summary>Particles at the start, and at each loop, 64 a tick. More than 65535 warns, and a burst ends at 1048576.</summary>
    public int? Burst { get; init; }
    /// <summary>Particles per second. At most 64 spawn per tick: more than about 3840 a second warns.</summary>
    public float? Rate { get; init; }
    /// <summary>Seconds of emission. Without it a rate runs until the effect is stopped; a burst alone needs none.</summary>
    public float? Duration { get; init; }
    /// <summary>Seconds before the first spawn.</summary>
    public float? Delay { get; init; }
    /// <summary>Start again after the <see cref="Duration"/>, which must be above 0.</summary>
    public bool? Loop { get; init; }
    /// <summary>What the emitter's clock follows. <see cref="ParticleTime.Speed"/>: the play's <c>speed</c> parameter, so <see cref="Delay"/>, <see cref="Duration"/>, <see cref="Rate"/>,
    /// bursts and loops run at half pace at speed 0.5. How long a particle lives doesn't change. Default <see cref="ParticleTime.Real"/>. Since 1.0.</summary>
    public ParticleTime? Time { get; init; }
    /// <summary>Where a model or sprite moves after it spawns. <see cref="ParticleSpace.Local"/> keeps it with the effect's
    /// current position, rotation and scale, including a joint chosen with <see cref="Vfx.PlayOn"/>. Default <see cref="ParticleSpace.World"/>.
    /// A local layer cannot use <see cref="Shader"/>. Since 1.0.</summary>
    public ParticleSpace? Space { get; init; }
    /// <summary>Particles alive at once. Derived when left out, at most 4096 then. More than 4096 warns, and 798914 is the most the game has room for.</summary>
    public int? MaxCount { get; init; }
    /// <summary>Seconds a particle lives: a number, or <c>(min, max)</c>. Default 1.</summary>
    public VfxRange? Lifetime { get; init; }
    /// <summary>Metres per second at spawn: a number, or <c>(min, max)</c>. Default 1.</summary>
    public VfxRange? Speed { get; init; }
    /// <summary>Direction at spawn, around the effect's up. Default <see cref="Shape.Up"/>.</summary>
    public Shape? Spread { get; init; }
    /// <summary>Metres: start inside a sphere this big. The same as <c>Shape = SpawnShape.Sphere(r)</c>; say one or the other.</summary>
    public float? SpawnRadius { get; init; }
    /// <summary>Where particles start, in the effect's space: <see cref="SpawnShape.Sphere"/>, <see cref="SpawnShape.Shell"/>, <see cref="SpawnShape.Hemisphere"/>, <see cref="SpawnShape.Box(Vector3)"/>,
    /// <see cref="SpawnShape.Disc"/>, <see cref="SpawnShape.Ring"/>, <see cref="SpawnShape.Line"/>. Default: the effect's position. With <see cref="Shape.Outward"/> they fly away from its centre.</summary>
    public SpawnShape? Shape { get; init; }
    /// <summary><see cref="ParticleAlign.Velocity"/>: a camera-facing quad turns to point the way it moves (sparks, rain, streaks). Since 0.2.0-dev.33.28,
    /// <see cref="ParticleAlign.Ground"/> lays the quad flat and <see cref="ParticleAlign.Across"/> stands it across a direction. Default <see cref="ParticleAlign.Camera"/>.</summary>
    public ParticleAlign? Align { get; init; }
    /// <summary>With <see cref="ParticleAlign.Across"/>: the direction the quad stands across, in the effect's space. Without it, the way the particle moves
    /// (the effect's forward while it doesn't move). Since 0.2.0-dev.33.28.</summary>
    public Vector3? AlignAxis { get; init; }
    /// <summary>With <see cref="ParticleAlign.Velocity"/>: extra length in metres per metre per second of speed, 0 to 100.</summary>
    public float? Stretch { get; init; }
    /// <summary>Advanced: this mod's own particle hooks, a hook module built from HLSL with <c>kiln-vfxcook shader build</c> and linked into Kiln's sprite at start (docs/kiln/modding/shaders.md). If it can't be
    /// used (missing, built for another Kiln, refused by a check, shaders turned off) Kiln's own sprite draws the particle, so the effect still shows.</summary>
    public ParticleShader? Shader { get; init; }
    /// <summary>Metres per second squared on the y axis of <see cref="Space"/>. Negative pulls down, along the effect's own down in local space.</summary>
    public float? Gravity { get; init; }
    /// <summary>Metres per second squared in <see cref="Space"/>, added to <see cref="Gravity"/>.</summary>
    public Vector3? Acceleration { get; init; }
    /// <summary>Per second: velocity *= exp(-drag * dt).</summary>
    public float? Drag { get; init; }
    /// <summary>Degrees per second: a number, or <c>(min, max)</c>.</summary>
    public VfxRange? Spin { get; init; }
    /// <summary>Degrees at spawn: a number, or <c>(min, max)</c>.</summary>
    public VfxRange? Roll { get; init; }
    /// <summary>Metres over the particle's life. Default 0.25.</summary>
    public Curve? Size { get; init; }
    /// <summary>0 to 1 over the particle's life. Default 1.</summary>
    public Curve? Alpha { get; init; }
    /// <summary>sRGB over the particle's life. Default white.</summary>
    public Gradient? Color { get; init; }
    /// <summary>Multiplies the colour, which may then exceed 1.</summary>
    public float? Intensity { get; init; }
    /// <summary>A PNG in your mod's folder, power of two on both sides, 4 to 2048. Without one (and without a <see cref="Material"/>, a
    /// <see cref="Flipbook"/>, a shader or a mesh) the particle is a soft round glow, white fading out at its edge: the game's own glow
    /// texture (since 0.2.0-dev.32.37; before, a hard white square). <see cref="Color"/> tints it.</summary>
    public VfxTexture? Texture { get; init; }
    /// <summary>How the texture repeats. Default <see cref="Sampler.Wrap"/>.</summary>
    public Sampler? Sampler { get; init; }
    /// <summary>The texture is a grid of frames.</summary>
    public Flipbook? Flipbook { get; init; }
    /// <summary>Default <see cref="Blend.Alpha"/>.</summary>
    public Blend? Blend { get; init; }
    /// <summary>Take ambient and sun light through the fog volume.</summary>
    public bool? Lit { get; init; }
    /// <summary>Default <see cref="ParticleMesh.Quad"/>.</summary>
    public ParticleMesh? Mesh { get; init; }
    /// <summary>Turn the mesh to the camera. Default: true for a quad.</summary>
    public bool? FaceCamera { get; init; }
    /// <summary>Metres of soft fade against the scene.</summary>
    public float? DepthFade { get; init; }
    /// <summary>0 to 1: how much the colour follows the camera's exposure correction.</summary>
    public float? Emissive { get; init; }
    /// <summary>A material of this mod: its albedo as the <see cref="Texture"/>, its tint in the <see cref="Color"/>, and <see cref="Lit"/>, as far as the particle says nothing itself. A sprite draws with
    /// the game's transparent shaders, so the rest of a material doesn't apply.</summary>
    public MaterialRef? Material { get; init; }

    /// <summary>A game model to draw for each particle instead of a quad (since 0.2.0-dev.33.3): an item's model (<see cref="GameModelRef.Item"/>) or a
    /// template's (<see cref="GameModelRef.Prop"/>), drawn with the game's own materials. A data file gives its key: <c>"model": "item:0x1234abcd"</c> or
    /// <c>"model": "prop:Prop_Lantern_01"</c>. <see cref="Size"/> scales the model (default 1, its own size), <see cref="Color"/> tints it, <see cref="Alpha"/>
    /// fades it out if its material can dissolve (other models draw whole until alpha reaches 0), <see cref="Spin"/> and <see cref="Roll"/> turn it about
    /// <see cref="SpinAxis"/>, and <see cref="Orbit"/> moves it in a circle around its path. A model particle can't use the quad's look fields:
    /// <see cref="Texture"/>, <see cref="Sampler"/>, <see cref="Flipbook"/>, <see cref="Mesh"/>, <see cref="Material"/>, <see cref="Shader"/>, <see cref="Blend"/>,
    /// <see cref="Lit"/>, <see cref="FaceCamera"/>, <see cref="Align"/>, <see cref="Stretch"/>, <see cref="DepthFade"/> and <see cref="Emissive"/> are refused with it.
    /// Kiln learns a model in a loaded world and keeps it for this game build. Until the next start, or when no rigid model is available,
    /// a sprite draws in its place (see <see cref="FallbackTexture"/>). A live visual reference belongs to one
    /// entity and is refused here. Capability <c>vfx.model_particles</c>.</summary>
    [JsonConverter(typeof(ModelKeyConverter))]
    public GameModelRef? Model { get; init; }
    /// <summary>Optional PNG in the mod folder for the sprite drawn while <see cref="Model"/> is unavailable.
    /// Use the same format as <see cref="Texture"/>. The default is a soft round glow. The sprite faces the camera,
    /// follows the particle's path without the model's orbit, and uses its colour, alpha and size in metres.</summary>
    public VfxTexture? FallbackTexture { get; init; }
    /// <summary>A circle the model moves around, centred on the particle's path. Needs <see cref="Model"/>. Capability
    /// <c>vfx.model_particle_motion</c>.</summary>
    public ParticleOrbit? Orbit { get; init; }
    /// <summary>The axis that <see cref="Spin"/> and <see cref="Roll"/> turn the particle about, in the effect's space (y is the effect's up). Any
    /// length but zero. A positive angle turns clockwise, seen from the tip of the axis.
    /// <para>With a <see cref="Model"/>: default up, (0, 1, 0). The model turns about its own centre first, then moves on its <see cref="Orbit"/>.
    /// Capability <c>vfx.model_particle_motion</c>.</para>
    /// <para>Since 0.2.0-dev.33.28 also for a quad that doesn't face the camera (<see cref="ParticleMesh.QuadXz"/>, or <see cref="FaceCamera"/>
    /// false): give (0, 1, 0) and a circle on the ground turns like a wheel. Without it such a quad turns about its own z, which tips a flat one over,
    /// as it always did. A quad that faces the camera rolls around the view axis and refuses this.</para></summary>
    public Vector3? SpinAxis { get; init; }

    /// <inheritdoc cref="VfxBlock.Comment"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>A circle that a model particle moves around (since 0.2.0-dev.33.3): <see cref="ParticleBlock.Orbit"/>. The circle is centred on
/// the particle's simulated path, so speed, gravity and drag still move it. The circle lies in the effect's space and turns with the effect.</summary>
/// <param name="Axis">The circle's axis, in the effect's space. Any length but zero. A positive rate goes round clockwise,
/// seen from the tip of the axis.</param>
/// <param name="Radius">Metres from the path, 0 or more. Scales with the effect.</param>
/// <param name="DegreesPerSecond">How fast the model goes round: a number, or <c>(min, max)</c> picked for each particle. A negative rate goes the
/// other way.</param>
/// <param name="PhaseDegrees">Where on the circle each particle starts. 0 is the effect's x axis, flattened onto the circle's plane; for an
/// axis along x, the effect's z axis. Default 0.</param>
public sealed record ParticleOrbit([property: JsonRequired] Vector3 Axis, [property: JsonRequired] float Radius,
    [property: JsonRequired] VfxRange DegreesPerSecond, float PhaseDegrees = 0)
{
    // JsonRequired: a data file gives axis, radius and degreesPerSecond, as the native builder requires them (cook/define.cpp parse_model).

    /// <summary>A readable name, never null or empty, for example "Orbit 1.5 m at 180 to 360 degrees/s".</summary>
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var c = System.Globalization.CultureInfo.InvariantCulture;
            var rate = DegreesPerSecond.Min == DegreesPerSecond.Max
                ? DegreesPerSecond.Min.ToString("0.##", c)
                : $"{DegreesPerSecond.Min.ToString("0.##", c)} to {DegreesPerSecond.Max.ToString("0.##", c)}";
            return $"Orbit {Radius.ToString("0.##", c)} m at {rate} degrees/s";
        }
    }

    /// <inheritdoc cref="VfxBlock.Comment"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>One point light for the life of the effect.</summary>
public sealed record LightBlock
{
    /// <summary><c>#rrggbb</c>, sRGB. Default white.</summary>
    public string? Color { get; init; }
    /// <summary>Metres. Default 6.</summary>
    public float? Radius { get; init; }
    /// <summary>How bright the light is.</summary>
    public float? Brightness { get; init; }
    /// <summary>Seconds. Default 0: until the effect is stopped.</summary>
    public float? Lifetime { get; init; }
    /// <summary>Seconds it takes to come up at the start.</summary>
    public float? FadeIn { get; init; }
    /// <summary>Seconds, at the end of the lifetime or after the effect stops.</summary>
    public float? FadeOut { get; init; }
    /// <summary>0 to 1.</summary>
    public float? Flicker { get; init; }
    /// <summary>0 to 1: how much the light lights the game's volumetric fog. Default 1 (as every game light); 0: no glow in fog or mist. Surfaces are lit the same. Needs Kiln's fog patch, which is on by default.</summary>
    public float? Fog { get; init; }
    /// <summary>Metres, in the effect's space.</summary>
    public Vector3? Offset { get; init; }

    /// <inheritdoc cref="VfxBlock.Comment"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>One flat image laid on what is under the effect: the ground, a floor, a wall. The image's top is along the effect's forward (+z) and its right along +x, not mirrored; turn the effect to put it
/// on a wall. <see cref="Vfx"/> plays it as any other part of the effect: <c>color</c>, <c>size</c> and <c>brightness</c> apply to it. Where many lie on one spot the newest is on top. The game
/// draws 1,024 decals at once, its own included. Since 1.0.</summary>
public sealed record DecalBlock
{
    /// <summary>The image: a PNG with alpha in your mod's folder, power of two on both sides, 4 to 16384 (tested up to 4096; larger warns). Needed. Blocks that differ only in <see cref="Color"/> share it.</summary>
    public VfxTexture? Texture { get; init; }
    /// <summary>A normal map in your mod's folder: red points right and green to the image's top. Default flat.</summary>
    public VfxTexture? Normal { get; init; }
    /// <summary><c>#rrggbb</c>, sRGB, multiplied with the image. Default white.</summary>
    public string? Color { get; init; }
    /// <summary>0 to 1, multiplied with the image's alpha. Default 1.</summary>
    public float? Alpha { get; init; }
    /// <summary>Metres across, left to right. Default 1.</summary>
    public float? Size { get; init; }
    /// <summary>Metres from bottom to top. Default <see cref="Size"/>.</summary>
    public float? Length { get; init; }
    /// <summary>Metres the decal reaches above and below its plane, so that it still lies on uneven ground. Default half its longer side, at least 0.25.</summary>
    public float? Depth { get; init; }
    /// <summary>Seconds it stays, <see cref="FadeOut"/> included. 0, the default: as long as the effect, which for one with particles that end is as long as they take.</summary>
    public float? Lifetime { get; init; }
    /// <summary>Seconds it takes to appear. Default 0.</summary>
    public float? FadeIn { get; init; }
    /// <summary>Seconds it takes to disappear, at the end of the <see cref="Lifetime"/> or after the effect is stopped. Default 0.</summary>
    public float? FadeOut { get; init; }
    /// <summary>Degrees the image is turned about the surface's normal: a number, or <c>(min, max)</c>, picked from the place the decal starts at. Every player sees the same angle for a <c>PlayAt</c>; a <c>PlayOn</c> decal can differ between players.</summary>
    public VfxRange? Rotation { get; init; }
    /// <summary>Metres, in the effect's space.</summary>
    public Vector3? Offset { get; init; }
    /// <summary>0 (wet, mirror-like) to 1 (matt). Default 0.7; blood is about 0.2.</summary>
    public float? Roughness { get; init; }
    /// <summary>0 to 1. Default 0.</summary>
    public float? Metallic { get; init; }
    /// <summary>Degrees, 0 to 180 (tested 5 to 180; below 5 warns): how steep a surface may be, against the decal's plane, before nothing is painted on it. Default 66, as the game's; full strength up to about 37. 180: every side.</summary>
    public float? MaxSlope { get; init; }
    /// <summary>What it may paint. Default everything but <see cref="DecalSurfaces.Characters"/>.</summary>
    [JsonConverter(typeof(DecalSurfacesConverter))] // on the property: the options' converter for enums would win over one on the type
    public DecalSurfaces? Surfaces { get; init; }
    /// <summary>0 to 1: how far the grass under the painted part of the image goes down, so that it does not hide the decal. A pixel at least half opaque counts as painted. 1, the default, is as under the
    /// game's own boss decals: no grass is left there. 0 leaves the grass alone; it is the default when
    /// <see cref="Surfaces"/> leaves out <see cref="DecalSurfaces.Terrain"/>. It fades with the decal; <see cref="Alpha"/> does not change it.</summary>
    public float? FlattenGrass { get; init; }

    /// <inheritdoc cref="VfxBlock.Comment"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>What a decal may paint, by the game's own kinds of surface. In a data file: a name or a list of names, <c>["terrain", "buildings"]</c>. Since 1.0.</summary>
[Flags]
[JsonConverter(typeof(DecalSurfacesConverter))]
public enum DecalSurfaces
{
    /// <summary>The ground.</summary>
    Terrain = 1,
    /// <summary>What players build.</summary>
    Buildings = 2,
    /// <summary>Roofs.</summary>
    Roofs = 4,
    /// <summary>Things placed in the world.</summary>
    Props = 8,
    /// <summary>Players and creatures. Off unless asked for.</summary>
    Characters = 16,
    /// <summary>The small detail the game scatters over buildings.</summary>
    BuildingDecorations = 32,
    /// <summary>The small detail the game scatters over the ground: grass, pebbles.</summary>
    ScatterDecorations = 64,
    /// <summary>All of them.</summary>
    All = Terrain | Buildings | Roofs | Props | Characters | BuildingDecorations | ScatterDecorations,
}

/// <summary>A number, or a range to pick from: <c>0.5f</c>, <c>(0.4f, 0.9f)</c>.</summary>
/// <param name="Min">The lowest value.</param>
/// <param name="Max">The highest value.</param>
[JsonConverter(typeof(VfxRangeConverter))]
public readonly record struct VfxRange(float Min, float Max)
{
    /// <summary>A fixed value: the same minimum and maximum.</summary>
    public static implicit operator VfxRange(float value) => new(value, value);
    /// <summary>A range to pick from, as a tuple <c>(min, max)</c>.</summary>
    public static implicit operator VfxRange((float Min, float Max) range) => new(range.Min, range.Max);
}

/// <summary>The value of a named VFX parameter: a number (<c>3f</c>, a float), a colour (<c>"#ff0000"</c>, <c>"#ff000080"</c>), a <see cref="Vector3"/>, or <see cref="Int"/>. The game matches
/// the type as well as the name.</summary>
[JsonConverter(typeof(VfxValueConverter))]
public readonly record struct VfxValue
{
    internal object Value { get; private init; }

    /// <summary>A number, as a float.</summary>
    public static implicit operator VfxValue(float value) => new() { Value = value };
    /// <summary>A colour as a string: <c>#rrggbb</c> or <c>#rrggbbaa</c>.</summary>
    public static implicit operator VfxValue(string colour) => new() { Value = colour };
    /// <summary>A vector.</summary>
    public static implicit operator VfxValue(Vector3 value) => new() { Value = value };
    /// <summary>A colour, written as <c>#rrggbbaa</c>.</summary>
    public static implicit operator VfxValue(Color value) => new() { Value = $"#{value.R:x2}{value.G:x2}{value.B:x2}{value.A:x2}" };

    /// <summary>A whole-number parameter, as the game's <c>count</c>. A plain number is a float.</summary>
    public static VfxValue Int(int value) => new() { Value = value };
}

/// <summary>Where particles head at spawn: <see cref="Up"/>, <see cref="Sphere"/>, <see cref="Outward"/>, or <see cref="Cone"/>.</summary>
[JsonConverter(typeof(ShapeConverter))]
public sealed record Shape
{
    internal string? Word { get; private init; }
    internal float Degrees { get; private init; }

    /// <summary>Straight up along the effect's up.</summary>
    public static readonly Shape Up = new() { Word = "up" };
    /// <summary>In any direction.</summary>
    public static readonly Shape Sphere = new() { Word = "sphere" };
    /// <summary>Away from the centre of the <see cref="ParticleBlock.Shape"/>: out of a sphere, along a disc's plane, across a line. Up at the very centre.</summary>
    public static readonly Shape Outward = new() { Word = "outward" };
    /// <summary>A cone around up: half angle in degrees, 0 to 180.</summary>
    public static Shape Cone(float degrees) => new() { Degrees = degrees };
}

/// <summary>Where particles start, in the effect's space (its scale and rotation apply). Sizes in metres.</summary>
[JsonConverter(typeof(SpawnShapeConverter))]
public sealed record SpawnShape
{
    internal string Kind { get; private init; } = "point";
    internal float A { get; private init; }
    internal float? Inner { get; private init; }
    internal Vector3 Size { get; private init; }

    /// <summary>At the effect's position (the default).</summary>
    public static readonly SpawnShape Point = new();
    /// <summary>Inside a sphere; with <paramref name="inner"/>, outside that radius too.</summary>
    public static SpawnShape Sphere(float radius, float? inner = null) => new() { Kind = "sphere", A = radius, Inner = inner };
    /// <summary>On a sphere's surface.</summary>
    public static SpawnShape Shell(float radius) => new() { Kind = "shell", A = radius };
    /// <summary>Inside the upper half of a sphere.</summary>
    public static SpawnShape Hemisphere(float radius, float? inner = null) => new() { Kind = "hemisphere", A = radius, Inner = inner };
    /// <summary>Inside a box this big, centred.</summary>
    public static SpawnShape Box(Vector3 size) => new() { Kind = "box", Size = size };
    /// <summary>Inside a box this big, centred.</summary>
    public static SpawnShape Box(float x, float y, float z) => Box(new Vector3(x, y, z));
    /// <summary>On a flat disc in the effect's horizontal plane; with <paramref name="inner"/>, outside that radius too.</summary>
    public static SpawnShape Disc(float radius, float? inner = null) => new() { Kind = "disc", A = radius, Inner = inner };
    /// <summary>On a circle in the effect's horizontal plane.</summary>
    public static SpawnShape Ring(float radius) => new() { Kind = "ring", A = radius };
    /// <summary>On a line this long along the effect's x, centred.</summary>
    public static SpawnShape Line(float length) => new() { Kind = "line", A = length };
}

/// <summary>What the clock of a particle's emitter follows (<see cref="ParticleBlock.Time"/>). Since 1.0.</summary>
public enum ParticleTime
{
    /// <summary>The game's time, whatever the play's speed is.</summary>
    Real,
    /// <summary>The game's time times the play's <c>speed</c>. At 0 it stands still.</summary>
    Speed,
}

/// <summary>The axes a particle moves in after it spawns (<see cref="ParticleBlock.Space"/>). Since 1.0.</summary>
public enum ParticleSpace
{
    /// <summary>The particle continues from its place in the world, leaving a trail when the effect moves.</summary>
    World,
    /// <summary>The particle moves with the effect. Position, velocity, gravity and acceleration are relative to it.</summary>
    Local,
}

/// <summary>Which way a quad turns.</summary>
public enum ParticleAlign
{
    /// <summary>Upright to the camera, turned by <see cref="ParticleBlock.Roll"/> and <see cref="ParticleBlock.Spin"/>.</summary>
    Camera,
    /// <summary>Its up points the way it moves on screen; <see cref="ParticleBlock.Stretch"/> lengthens it with speed.</summary>
    Velocity,
    /// <summary>Flat in the world, seen from above and below alike, whatever the camera and the effect's tilt. The picture's top points where the
    /// effect does; <see cref="ParticleBlock.Spin"/> turns it clockwise seen from above. Since 0.2.0-dev.33.28.</summary>
    Ground,
    /// <summary>Across a direction: <see cref="ParticleBlock.AlignAxis"/>, or the way the particle moves. Seen from both sides; the picture's top
    /// points up. A ring around a flier in a dive. Since 0.2.0-dev.33.28.</summary>
    Across,
}

/// <summary>Advanced: a mod's own particle hooks (a hook module). <c>"shaders/build/swirl.spv"</c>, or with <see cref="Constants"/> that the hooks read as <c>c.user0</c> and <c>c.user1</c>.</summary>
/// <param name="File">The hook module in the mod's folder, built with <c>kiln-vfxcook shader build</c> (<c>"shaders/build/swirl.spv"</c>).</param>
/// <param name="Constants">Up to 8 finite numbers the hooks read as <c>c.user0</c> and <c>c.user1</c>. Null: none.</param>
[JsonConverter(typeof(ParticleShaderConverter))]
public sealed record ParticleShader(string File, IReadOnlyList<float>? Constants = null)
{
    /// <summary>A hook module by its file.</summary>
    public static implicit operator ParticleShader(string file) => new(file);
}

/// <summary>A number over a particle's life: a constant (<c>0.2f</c>), <see cref="Linear"/>, evenly spaced values (<see cref="Of"/>), or <see cref="Keys"/>.</summary>
[JsonConverter(typeof(CurveConverter))]
public sealed record Curve
{
    internal float? Constant { get; private init; }
    internal (float Start, float End)? Line { get; private init; }
    internal float[]? Values { get; private init; }
    internal (float T, float Value)[]? KeyList { get; private init; }

    /// <summary>From <paramref name="start"/> at the particle's birth to <paramref name="end"/> at the end of its life.</summary>
    public static Curve Linear(float start, float end) => new() { Line = (start, end) };
    /// <summary>The values evenly spaced over the particle's life.</summary>
    public static Curve Of(params float[] values) => new() { Values = values };
    /// <summary>Values at times from 0 to 1, growing.</summary>
    public static Curve Keys(params (float T, float Value)[] keys) => new() { KeyList = keys };
    /// <summary>A constant.</summary>
    public static implicit operator Curve(float value) => new() { Constant = value };
}

/// <summary>A colour over a particle's life: one (<c>"#7fd4ff"</c>), evenly spaced ones (<see cref="Of"/>), or <see cref="Keys"/>.</summary>
[JsonConverter(typeof(GradientConverter))]
public sealed record Gradient
{
    internal string? One { get; private init; }
    internal string[]? List { get; private init; }
    internal (float T, string Colour)[]? KeyList { get; private init; }

    /// <summary>The colours (<c>#rrggbb</c>) evenly spaced over the particle's life.</summary>
    public static Gradient Of(params string[] colours) => new() { List = colours };
    /// <summary>Colours at times from 0 to 1, growing.</summary>
    public static Gradient Keys(params (float T, string Colour)[] keys) => new() { KeyList = keys };
    /// <summary>One colour for the whole life.</summary>
    public static implicit operator Gradient(string colour) => new() { One = colour };
}

/// <summary>A PNG in the mod's folder. <see cref="Linear"/>: the image holds data, not colour.</summary>
/// <param name="File">The PNG's path in the mod's folder.</param>
/// <param name="Linear">True when the image holds data, not colour. Null: it holds colour.</param>
[JsonConverter(typeof(VfxTextureConverter))]
public sealed record VfxTexture(string File, bool? Linear = null)
{
    /// <summary>A PNG by its path in the mod's folder: the same as <c>new VfxTexture(file)</c>.</summary>
    public static implicit operator VfxTexture(string file) => new(file);
}

/// <summary>The texture is a grid of frames. Without <see cref="Fps"/> the grid plays once over a particle's life.</summary>
public sealed record Flipbook
{
    /// <summary>How many frames lie across the texture.</summary>
    public int? Columns { get; init; }
    /// <summary>How many frames lie down the texture.</summary>
    public int? Rows { get; init; }
    /// <summary>Frames per second. Without it the grid plays once over a particle's life.</summary>
    public float? Fps { get; init; }
}

/// <summary>How a particle blends with what is behind it.</summary>
public enum Blend
{
    /// <summary>Ordinary alpha blending. The default.</summary>
    Alpha,
    /// <summary>The particle's colour is added to the scene.</summary>
    Additive,
}
/// <summary>How a particle's texture repeats beyond its edges.</summary>
public enum Sampler
{
    /// <summary>The texture repeats.</summary>
    Wrap,
    /// <summary>The texture repeats, mirrored at each edge.</summary>
    Mirror,
    /// <summary>The edge pixels stretch beyond the texture.</summary>
    Clamp,
    /// <summary>Beyond the edge the sample is zero.</summary>
    ClampToZero,
}
/// <summary>What a particle is drawn as.</summary>
public enum ParticleMesh
{
    /// <summary>Faces the camera.</summary>
    Quad,
    /// <summary>Lies flat.</summary>
    [JsonStringEnumMemberName("quad-xz")] QuadXz,
}

/// <summary>What <see cref="Blocks.Define(string, VfxBlock)"/> gives back: a block's handle, which <see cref="Vfx"/>'s calls also take.</summary>
public sealed class VfxBlockHandle : BlockHandle<VfxBlock>
{
    internal VfxBlockHandle(string mod, string name, Guid guid, VfxBlock block, VfxBlockStatus status) : base(mod, name, guid, $"{mod}.{name}", block) => Status = status;

    /// <summary>Whether this game has it now.</summary>
    public VfxBlockStatus Status { get; internal set; }

    /// <summary>The effect's id, so a handle goes where <see cref="VfxId"/> does.</summary>
    public static implicit operator VfxId(VfxBlockHandle handle) => VfxId.Of(handle.Guid);
}

/// <summary>Whether a <see cref="VfxBlock"/> is in this game. The game lists its VFX once at start, so a definition from code that it has not seen yet is there from the next start.</summary>
public enum VfxBlockStatus
{
    /// <summary>The game has this block with this definition.</summary>
    Registered,
    /// <summary>Kept for the next start. Until then what names it shows nothing.</summary>
    Pending,
    /// <summary>Nothing draws here: a dedicated server, or kiln.vfx is off. What names it still carries its id, for the clients that have it.</summary>
    NotHere,
}

// ------------------------------------------------------------------------------------------------- the JSON shapes -----

internal sealed class Vec3Converter : JsonConverter<Vector3>
{
    public override Vector3 Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var a = JsonSerializer.Deserialize<float[]>(ref r, o);
        return a is { Length: 3 } ? new Vector3(a[0], a[1], a[2]) : throw new JsonException("takes [x, y, z]");
    }

    public override void Write(Utf8JsonWriter w, Vector3 v, JsonSerializerOptions o)
    {
        w.WriteStartArray();
        w.WriteNumberValue(v.X); w.WriteNumberValue(v.Y); w.WriteNumberValue(v.Z);
        w.WriteEndArray();
    }
}

internal sealed class QuatConverter : JsonConverter<Quaternion>
{
    public override Quaternion Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var a = JsonSerializer.Deserialize<float[]>(ref r, o);
        return a is { Length: 4 } ? new Quaternion(a[0], a[1], a[2], a[3]) : throw new JsonException("takes [x, y, z, w]");
    }

    public override void Write(Utf8JsonWriter w, Quaternion v, JsonSerializerOptions o)
    {
        w.WriteStartArray();
        w.WriteNumberValue(v.X); w.WriteNumberValue(v.Y); w.WriteNumberValue(v.Z); w.WriteNumberValue(v.W);
        w.WriteEndArray();
    }
}

// A model particle's model as its GameModelRef.Key: "item:0x1234abcd" (also "item:305441741"), "prop:<template name>". The native cook reads the
// same keys (cook/define.cpp model_key). "none" names no model, and a live visual reference is never written: it belongs to one entity in one session.
internal sealed class ModelKeyConverter : JsonConverter<GameModelRef?>
{
    private const string Shape = "takes a model key: \"item:0x1234abcd\" or \"prop:<template name>\"";

    public override GameModelRef? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType != JsonTokenType.String) throw new JsonException(Shape);
        var text = r.GetString();
        if (text == "live") throw new JsonException("a live model belongs to one entity and is never stored: give an item: or prop: key");
        if (!GameModelRef.TryParse(text, out var model) || model.Kind == GameModelRefKind.Model)
            throw new JsonException($"{Shape}, got \"{text}\"");
        if (model.IsNone) throw new JsonException("\"none\" names no model: leave \"model\" out for a quad");
        return model;
    }

    public override void Write(Utf8JsonWriter w, GameModelRef? v, JsonSerializerOptions o)
    {
        if (v is not { Kind: GameModelRefKind.Item or GameModelRefKind.Prop } model)
            throw new JsonException($"a model particle names an item or prop model; {v?.DisplayName ?? "no model"} has no key to write");
        w.WriteStringValue(model.Key);
    }
}

// A decal's surfaces as the native builder reads them (cook/define.cpp parse_surfaces): a name or a list of names. Written as a list of the set ones.
internal sealed class DecalSurfacesConverter : JsonConverter<DecalSurfaces>
{
    private static readonly (string Name, DecalSurfaces Value)[] Names =
    [
        ("terrain", DecalSurfaces.Terrain), ("buildings", DecalSurfaces.Buildings), ("roofs", DecalSurfaces.Roofs), ("props", DecalSurfaces.Props),
        ("characters", DecalSurfaces.Characters), ("buildingDecorations", DecalSurfaces.BuildingDecorations),
        ("scatterDecorations", DecalSurfaces.ScatterDecorations), ("all", DecalSurfaces.All),
    ];

    private static string Known => string.Join(", ", Names.Select(n => n.Name));

    public override DecalSurfaces Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return One(r.GetString());
        if (r.TokenType != JsonTokenType.StartArray) throw new JsonException($"expected a list of surfaces ({Known})");
        DecalSurfaces mask = 0;
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            mask |= One(r.TokenType == JsonTokenType.String ? r.GetString() : null);
        return mask != 0 ? mask : throw new JsonException($"expected a list of surfaces ({Known})");
    }

    private static DecalSurfaces One(string? name)
    {
        foreach (var (known, value) in Names)
            if (known == name) return value;
        throw new JsonException($"\"{name}\" is no surface; there are {Known}");
    }

    public override void Write(Utf8JsonWriter w, DecalSurfaces v, JsonSerializerOptions o)
    {
        w.WriteStartArray();
        if (v == DecalSurfaces.All) w.WriteStringValue("all");
        else
            foreach (var (name, value) in Names)
                if (value != DecalSurfaces.All && (v & value) != 0) w.WriteStringValue(name);
        w.WriteEndArray();
    }
}

internal sealed class VfxRangeConverter : JsonConverter<VfxRange>
{
    public override VfxRange Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        var a = JsonSerializer.Deserialize<float[]>(ref r, o);
        return a is { Length: 2 } ? new VfxRange(a[0], a[1]) : throw new JsonException("takes a number or [min, max]");
    }

    public override void Write(Utf8JsonWriter w, VfxRange v, JsonSerializerOptions o)
    {
        if (v.Min == v.Max)
        {
            w.WriteNumberValue(v.Min);
            return;
        }
        w.WriteStartArray();
        w.WriteNumberValue(v.Min); w.WriteNumberValue(v.Max);
        w.WriteEndArray();
    }
}

// a number (a float), "#rrggbb", [x, y, z], or {"int": n}
internal sealed class VfxValueConverter : JsonConverter<VfxValue>
{
    public override VfxValue Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        using var doc = JsonDocument.ParseValue(ref r);
        var e = doc.RootElement;
        if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 3) return new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("int", out var n) && n.TryGetInt32(out var i)) return VfxValue.Int(i);
        throw new JsonException("a parameter is a number, \"#rrggbb\", [x, y, z] or {\"int\": n}");
    }

    public override void Write(Utf8JsonWriter w, VfxValue v, JsonSerializerOptions o)
    {
        switch (v.Value)
        {
            case float f: w.WriteNumberValue(f); break;
            case string s: w.WriteStringValue(s); break;
            case Vector3 x:
                w.WriteStartArray();
                w.WriteNumberValue(x.X); w.WriteNumberValue(x.Y); w.WriteNumberValue(x.Z);
                w.WriteEndArray();
                break;
            case int i:
                w.WriteStartObject();
                w.WriteNumber("int", i);
                w.WriteEndObject();
                break;
            default: w.WriteNullValue(); break;
        }
    }
}

internal sealed class ShapeConverter : JsonConverter<Shape>
{
    public override Shape? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String)
            return r.GetString() switch
            {
                "up" => Shape.Up,
                "sphere" => Shape.Sphere,
                "outward" => Shape.Outward,
                var s => throw new JsonException($"\"{s}\" is not a spread; there are \"up\", \"sphere\", \"outward\" and {{\"cone\": degrees}}"),
            };
        using var doc = JsonDocument.ParseValue(ref r);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("cone", out var cone) && cone.ValueKind == JsonValueKind.Number)
            return Shape.Cone(cone.GetSingle());
        throw new JsonException("a spread is \"up\", \"sphere\", \"outward\" or {\"cone\": degrees}");
    }

    public override void Write(Utf8JsonWriter w, Shape v, JsonSerializerOptions o)
    {
        if (v.Word != null)
        {
            w.WriteStringValue(v.Word);
            return;
        }
        w.WriteStartObject();
        w.WriteNumber("cone", v.Degrees);
        w.WriteEndObject();
    }
}

// "point", {"sphere": r, "inner": r2}, {"shell": r}, {"hemisphere": r}, {"box": [x, y, z]}, {"disc": r}, {"ring": r}, {"line": length}: the builder's shape (cook/define.cpp)
internal sealed class SpawnShapeConverter : JsonConverter<SpawnShape>
{
    public override SpawnShape? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String)
            return r.GetString() == "point" ? SpawnShape.Point : throw new JsonException("a shape is \"point\" or one of {\"sphere\": r}, {\"shell\": r}, {\"hemisphere\": r}, {\"box\": [x, y, z]}, {\"disc\": r}, {\"ring\": r}, {\"line\": length}");
        using var doc = JsonDocument.ParseValue(ref r);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object) throw new JsonException("a shape is an object such as {\"sphere\": 2}");
        string? kind = null;
        JsonElement value = default;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Name is "inner" or "comment") continue;
            if (kind != null) throw new JsonException("one shape at a time");
            kind = p.Name;
            value = p.Value;
        }
        float Number(JsonElement x) => x.ValueKind == JsonValueKind.Number && x.TryGetSingle(out var n) && float.IsFinite(n)
            ? n : throw new JsonException("shape sizes must be finite numbers");
        float? inner = e.TryGetProperty("inner", out var i) ? Number(i) : null;
        if (inner != null && kind is not ("sphere" or "hemisphere" or "disc"))
            throw new JsonException("inner applies only to sphere, hemisphere or disc");
        return kind switch
        {
            "sphere" => SpawnShape.Sphere(Number(value), inner),
            "shell" => SpawnShape.Shell(Number(value)),
            "hemisphere" => SpawnShape.Hemisphere(Number(value), inner),
            "disc" => SpawnShape.Disc(Number(value), inner),
            "ring" => SpawnShape.Ring(Number(value)),
            "line" => SpawnShape.Line(Number(value)),
            "box" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3
                => SpawnShape.Box(Number(value[0]), Number(value[1]), Number(value[2])),
            _ => throw new JsonException("a shape needs one of sphere, shell, hemisphere, box, disc, ring, line"),
        };
    }

    public override void Write(Utf8JsonWriter w, SpawnShape v, JsonSerializerOptions o)
    {
        if (v.Kind == "point")
        {
            w.WriteStringValue("point");
            return;
        }
        w.WriteStartObject();
        if (v.Kind == "box")
        {
            w.WriteStartArray("box");
            w.WriteNumberValue(v.Size.X); w.WriteNumberValue(v.Size.Y); w.WriteNumberValue(v.Size.Z);
            w.WriteEndArray();
        }
        else w.WriteNumber(v.Kind, v.A);
        if (v.Inner is { } inner) w.WriteNumber("inner", inner);
        w.WriteEndObject();
    }
}

internal sealed class ParticleShaderConverter : JsonConverter<ParticleShader>
{
    public override ParticleShader? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        using var doc = JsonDocument.ParseValue(ref r);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("file", out var file) || file.GetString() is not { } path)
            throw new JsonException("a shader is the path of a compiled .spv, or {\"file\": path, \"constants\": [up to 8 numbers]}");
        foreach (var p in e.EnumerateObject())
            if (p.Name is not ("file" or "constants" or "comment")) throw new JsonException($"\"{p.Name}\" is not part of a shader; it takes file and constants");
        return new ParticleShader(path, e.TryGetProperty("constants", out var c) ? c.EnumerateArray().Select(x => x.GetSingle()).ToArray() : null);
    }

    public override void Write(Utf8JsonWriter w, ParticleShader v, JsonSerializerOptions o)
    {
        if (v.Constants is not { Count: > 0 })
        {
            w.WriteStringValue(v.File);
            return;
        }
        w.WriteStartObject();
        w.WriteString("file", v.File);
        w.WriteStartArray("constants");
        foreach (var x in v.Constants) w.WriteNumberValue(x);
        w.WriteEndArray();
        w.WriteEndObject();
    }
}

internal sealed class CurveConverter : JsonConverter<Curve>
{
    public override Curve? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        if (r.TokenType == JsonTokenType.StartArray) return Curve.Of(JsonSerializer.Deserialize<float[]>(ref r, o)!);
        using var doc = JsonDocument.ParseValue(ref r);
        var e = doc.RootElement;
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("linear", out var l) && l.GetArrayLength() == 2)
            return Curve.Linear(l[0].GetSingle(), l[1].GetSingle());
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("keys", out var k))
            return Curve.Keys(k.EnumerateArray().Select(x => (x[0].GetSingle(), x[1].GetSingle())).ToArray());
        throw new JsonException("a curve is a number, a list of values, {\"linear\": [start, end]} or {\"keys\": [[t, value], ...]}");
    }

    public override void Write(Utf8JsonWriter w, Curve v, JsonSerializerOptions o)
    {
        if (v.Constant is { } c) w.WriteNumberValue(c);
        else if (v.Line is { } l)
        {
            w.WriteStartObject();
            w.WriteStartArray("linear");
            w.WriteNumberValue(l.Start); w.WriteNumberValue(l.End);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        else if (v.KeyList is { } keys)
        {
            w.WriteStartObject();
            w.WriteStartArray("keys");
            foreach (var (time, value) in keys)
            {
                w.WriteStartArray();
                w.WriteNumberValue(time); w.WriteNumberValue(value);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        else
        {
            w.WriteStartArray();
            foreach (var x in v.Values ?? []) w.WriteNumberValue(x);
            w.WriteEndArray();
        }
    }
}

internal sealed class GradientConverter : JsonConverter<Gradient>
{
    public override Gradient? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        if (r.TokenType == JsonTokenType.StartArray) return Gradient.Of(JsonSerializer.Deserialize<string[]>(ref r, o)!);
        using var doc = JsonDocument.ParseValue(ref r);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("keys", out var k))
            return Gradient.Keys(k.EnumerateArray().Select(x => (x[0].GetSingle(), x[1].GetString() ?? "")).ToArray());
        throw new JsonException("a gradient is a colour, a list of colours or {\"keys\": [[t, \"#rrggbb\"], ...]}");
    }

    public override void Write(Utf8JsonWriter w, Gradient v, JsonSerializerOptions o)
    {
        if (v.One != null) w.WriteStringValue(v.One);
        else if (v.KeyList is { } keys)
        {
            w.WriteStartObject();
            w.WriteStartArray("keys");
            foreach (var (time, colour) in keys)
            {
                w.WriteStartArray();
                w.WriteNumberValue(time); w.WriteStringValue(colour);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        else
        {
            w.WriteStartArray();
            foreach (var x in v.List ?? []) w.WriteStringValue(x);
            w.WriteEndArray();
        }
    }
}

internal sealed class VfxTextureConverter : JsonConverter<VfxTexture>
{
    public override VfxTexture? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        using var doc = JsonDocument.ParseValue(ref r);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.String || file.GetString() is not { } path)
            throw new JsonException("a texture is a path to a PNG, or {\"file\": path, \"linear\": true}");
        foreach (var p in e.EnumerateObject())
            if (p.Name is not ("file" or "linear")) throw new JsonException($"\"{p.Name}\" is not part of a texture; it takes file and linear");
        bool? linear = null;
        if (e.TryGetProperty("linear", out var l))
        {
            if (l.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("a texture's \"linear\" must be true or false");
            linear = l.GetBoolean();
        }
        return new VfxTexture(path, linear);
    }

    public override void Write(Utf8JsonWriter w, VfxTexture v, JsonSerializerOptions o)
    {
        if (v.Linear == null)
        {
            w.WriteStringValue(v.File);
            return;
        }
        w.WriteStartObject();
        w.WriteString("file", v.File);
        w.WriteBoolean("linear", v.Linear.Value);
        w.WriteEndObject();
    }
}
