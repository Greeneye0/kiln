// SPDX-License-Identifier: MIT
// Creatures and NPCs as blocks: a body, how it moves, how it sees, what it does. Each part is a block of its own, inline or defined once and named, and
// the premades (Bodies.Vukah, Animations.Vukah, AIs.Vukah, Behaviours.VukahMelee) are plain instances of them. docs/kiln/modding/npc-blocks.md.
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>The blocks of a creature: what <see cref="Blocks.Define{T}"/> takes for them asks players' games for no more than the parts need.</summary>
public interface INpcBlock : IBlock { }

// ------------------------------------------------------------------------------------------------------- states -----

/// <summary>
/// A state of an animation graph: what a sequence, an attack or the AI names to make a body play something. The engine's own states are
/// members (<see cref="Idle"/>, <see cref="Walk"/>, ...); yours are names, <c>new AnimState("slam")</c>, with the id
/// <c>UUIDv5(&lt;mod&gt;:state:&lt;name&gt;)</c>, the same the cook gives the graph's state of that name. In JSON, a name.
/// A state of one of the game's graphs is <see cref="Game"/>.
/// </summary>
[JsonConverter(typeof(AnimStateConverter))]
public sealed class AnimState : IEquatable<AnimState>
{
    // The states the engine itself asks for (locomotion_animation's table), with the GUID the game's sequences use where one is known. docs/re/npc-internals.md 2.5.
    internal static readonly (string Name, uint Hash, Guid? Guid)[] Engine =
    [
        ("Idle", 0x1490BED7, new Guid("2e701760-3fb1-4e08-b14a-4e012cac15d0")), ("Walk", 0x1A8DBBBB, new Guid("a26eaa64-1902-496c-bc67-070c87a32303")),
        ("Run", 0x28689701, null), ("Sprint", 0x25369C6D, null), ("IdleCombat", 0x5D8FED2B, new Guid("3f4d9c3e-9ca3-45aa-8f84-7249920bc26b")),
        ("Fall", 0xDD657BE9, new Guid("979ffb20-6612-4c72-a443-b7d99cc25688")), ("IdleSneak", 0x30387ABB, null), ("Sneak", 0x230EE7D7, null),
        ("Dead", 0x5E840C07, new Guid("7e2728b2-32b2-4481-a470-5d5848409427")), ("Stun", 0xE5699BCD, new Guid("1477d689-8d8c-424c-bb5e-6f4cf42b2ac8")),
    ];

    /// <summary>A state of this mod's animation by its name, or the engine's (<c>"Idle"</c>), or one of the game's graphs (<c>"0x1490bed7"</c>, a GUID).</summary>
    public AnimState(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>What it was given as: a name, an engine state's name, a GUID or an id.</summary>
    public string Name { get; }

    /// <summary>The engine's idle state: standing still.</summary>
    public static AnimState Idle { get; } = new("Idle");
    /// <summary>The engine's walk state.</summary>
    public static AnimState Walk { get; } = new("Walk");
    /// <summary>The engine's run state.</summary>
    public static AnimState Run { get; } = new("Run");
    /// <summary>The engine's sprint state.</summary>
    public static AnimState Sprint { get; } = new("Sprint");
    /// <summary>The engine's idle state in combat.</summary>
    public static AnimState IdleCombat { get; } = new("IdleCombat");
    /// <summary>The engine's fall state.</summary>
    public static AnimState Fall { get; } = new("Fall");
    /// <summary>The engine's idle state while sneaking.</summary>
    public static AnimState IdleSneak { get; } = new("IdleSneak");
    /// <summary>The engine's sneak state.</summary>
    public static AnimState Sneak { get; } = new("Sneak");
    /// <summary>The engine's dead state.</summary>
    public static AnimState Dead { get; } = new("Dead");
    /// <summary>The engine's stun state.</summary>
    public static AnimState Stun { get; } = new("Stun");

    /// <summary>A state of one of the game's graphs, by the GUID its sequences name.</summary>
    public static AnimState Game(Guid id) => new(id.ToString());

    /// <summary>A state by its name: the same as <c>new AnimState(name)</c>. Throws for a null or blank name.</summary>
    public static implicit operator AnimState(string name) => new(name);

    /// <summary>The engine state this is, or null.</summary>
    internal string? EngineName => Engine.FirstOrDefault(e => string.Equals(e.Name, Name, StringComparison.OrdinalIgnoreCase)).Name;

    /// <summary>A state of the game's, named by its id or GUID.</summary>
    internal bool IsGame => Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || System.Guid.TryParse(Name, out _);

    /// <summary>The value the graph's state input holds for it.</summary>
    internal uint Hash(string mod)
    {
        if (EngineName is { } e) return Engine.First(x => x.Name == e).Hash;
        if (Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToUInt32(Name[2..], 16);
        return BlockIds.Fnv(Guid(mod) ?? default);
    }

    /// <summary>The GUID a sequence names it by; null for an engine state whose GUID is not known, and for one named by its id.</summary>
    internal Guid? Guid(string mod)
    {
        if (EngineName is { } e) return Engine.First(x => x.Name == e).Guid;
        if (System.Guid.TryParse(Name, out var g)) return g;
        if (Name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return null;
        return BlockIds.Derive(mod, "state", Name);
    }

    /// <summary>True when both are the same state. An engine state matches the engine state of the same name (any case); every other state matches by its name, compared exactly.</summary>
    public bool Equals(AnimState? other) => other is not null && (EngineName is { } e ? e == other.EngineName : string.Equals(Name, other.Name, StringComparison.Ordinal));
    /// <summary>True when <paramref name="obj"/> is an <see cref="AnimState"/> that <see cref="Equals(AnimState?)"/> accepts.</summary>
    public override bool Equals(object? obj) => obj is AnimState s && Equals(s);
    /// <summary>A hash that agrees with <see cref="Equals(AnimState?)"/>.</summary>
    public override int GetHashCode() => (EngineName ?? Name).GetHashCode(StringComparison.Ordinal);
    /// <summary>The engine state's name, or the name the state was given.</summary>
    public override string ToString() => EngineName ?? Name;
}

// -------------------------------------------------------------------------------------------------------- clips -----

/// <summary>What a state plays: an animation of the glTF by its name, or a blend of several (<see cref="Blends"/>). In JSON, the name, or
/// <c>{ "clip": "Slam", "speed": 1.2 }</c>.</summary>
[JsonConverter(typeof(ClipConverter))]
public sealed record Clip
{
    /// <summary>An empty clip: set <see cref="Name"/> or <see cref="Blend"/>.</summary>
    public Clip() { }

    /// <summary>The glTF animation by its name.</summary>
    public Clip(string name) => Name = name;

    /// <summary>The glTF animation. Null with <see cref="Blend"/>.</summary>
    [JsonPropertyName("clip")]
    public string? Name { get; init; }
    /// <summary>Several animations mixed by an input, such as the direction a creature walks.</summary>
    public BlendSpace? Blend { get; init; }
    /// <summary>Plays faster (above 1) or slower.</summary>
    public double? Speed { get; init; }
    /// <summary>Plays again from the start. The engine's moving and idle states loop unless this says otherwise; every other state plays once.</summary>
    public bool? Loop { get; init; }
    /// <summary>Moves on to this state of the same animation when its clip ends.</summary>
    public AnimState? Then { get; init; }
    /// <summary>The motion of the root joint moves the creature instead.</summary>
    public bool? RootMotion { get; init; }
    /// <summary>Seconds it blends in over.</summary>
    public double? BlendIn { get; init; }
    /// <summary>How the weight of the fade into this state goes over <see cref="BlendIn"/>, one of the engine's curves by its name: <c>Linear</c>
    /// (also without one), <c>SmoothStep</c>, <c>SmootherStep</c>, <c>CubicInOut</c>, <c>QuinticInOut</c>, <c>SineIn</c>, <c>SineOut</c>,
    /// <c>CubicIn</c>, <c>CubicOut</c>, <c>QuinticIn</c>, <c>QuinticOut</c>, <c>ExponentialIn</c>, <c>ExponentialOut</c>.
    /// Since 0.2.0-dev.33.28.</summary>
    public string? BlendCurve { get; init; }
    /// <summary>Takes over the place in the stride: the clip begins as far through as the state before it was through its own,
    /// instead of at its first picture. While the two are being faded, neither moves on, so use it with no fade or a very
    /// short one (<see cref="BlendIn"/> under about 0.1; without one it is 0.2). For gaits that change while the body keeps
    /// running, put them into one state with a blend and change its number. For clips that make the same steps in the same
    /// order. Since 0.2.0-dev.33.28.</summary>
    public bool? Sync { get; init; }
    /// <summary>On a state of <see cref="AnimationBlock.States"/>: the server's clock says where in its clip it is, so every screen shows the
    /// same place, and it can begin at the same moment as a player's pose. Only for a state that a sequence declared with
    /// <c>ActorAnimations.DefineTimedSequence</c> plays; played in another way it stands at the first picture of its clip. One clip, without
    /// <see cref="Speed"/>, <see cref="Then"/> or root motion. Since 0.2.0-dev.33.28.</summary>
    public bool? Timed { get; init; }
    /// <summary>On <see cref="AnimationBlock.Hit"/>: the animation whose pose it is relative to, so it adds to whatever plays. Without one it replaces it.</summary>
    public string? Reference { get; init; }
    /// <summary>On <see cref="AnimationBlock.Hit"/>: only these joints.</summary>
    public IReadOnlyList<string>? Bones { get; init; }

    /// <summary>The glTF animation by its name: the same as <c>new Clip(name)</c>.</summary>
    public static implicit operator Clip(string name) => new(name);

    /// <summary>The glTF animation's name, or <c>blend</c> for a blend.</summary>
    public override string ToString() => Name ?? "blend";
}

/// <summary>Animations mixed by an input: at each value of the input its animation, blended in between. A value may have a blend of its own instead
/// (<see cref="Nested"/>), so one picture follows two numbers, such as how sharp a creature turns and how fast it goes.</summary>
[JsonConverter(typeof(BlendSpaceConverter))]
public sealed record BlendSpace
{
    /// <summary>An input the engine fills (<c>moveDirection</c>, <c>hitDirection</c>, <c>lookYaw</c>, ...), or a name of your own a sequence sets.</summary>
    public string Input { get; init; } = "moveDirection";
    /// <summary>Value of the input -> the glTF animation that plays there.</summary>
    public IDictionary<string, string> Clips { get; init; } = new Dictionary<string, string>();
    /// <summary>Value of the input -> the blend that plays there, mixed by an input of its own. In JSON it stands among <c>clips</c>:
    /// <c>"-1": { "blend": { ... } }</c>. Since 0.2.0-dev.33.28.</summary>
    public IDictionary<string, BlendSpace> Nested { get; init; } = new Dictionary<string, BlendSpace>();
    /// <summary>The input wraps around, as a direction does (−180 is 180).</summary>
    public bool? Circular { get; init; }
    /// <summary>The engine's smoothing of the input, 0.2 without it; −1: none, for a number that already changes smoothly. Since 0.2.0-dev.33.28.</summary>
    public double? Smoothing { get; init; }
}

/// <summary>Blends for <see cref="AnimationBlock"/>'s states: <c>Walk = Blends.ByDirection("WalkF", "WalkB")</c>.</summary>
public static class Blends
{
    /// <summary>The engine's move direction picks the animation: forward at 0°, back at ±180°, left and right at −90° and 90° when given.</summary>
    public static Clip ByDirection(string forward, string back, string? left = null, string? right = null)
    {
        var clips = new Dictionary<string, string> { ["0"] = forward, ["-180"] = back, ["180"] = back };
        if (left != null) clips["-90"] = left;
        if (right != null) clips["90"] = right;
        return new Clip { Blend = new BlendSpace { Input = "moveDirection", Clips = clips } };
    }

    /// <summary>Any input, with an animation at each value.</summary>
    public static Clip On(string input, params (double At, string Clip)[] clips) =>
        new() { Blend = new BlendSpace { Input = input, Clips = clips.ToDictionary(x => Number(x.At), x => x.Clip) } };

    internal static string Number(double d) => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture) : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>An animation played over the states: always, each time an overlay fires (the engine fires <c>hit</c> on a hit reaction), or one of its own
/// per state (<see cref="States"/>).</summary>
public sealed record LayerBlock
{
    /// <summary>A name for the layer.</summary>
    public string? Name { get; init; }
    /// <summary><c>hit</c>, or a name of your own a sequence fires. Null: it always plays.</summary>
    public string? Overlay { get; init; }
    /// <summary>The glTF animation.</summary>
    [JsonPropertyName("clip")]
    public string? Clip { get; init; }
    /// <summary>Several animations mixed by an input, in place of <see cref="Clip"/>.</summary>
    public BlendSpace? Blend { get; init; }
    /// <summary>Plays faster (above 1) or slower.</summary>
    public double? Speed { get; init; }
    /// <summary>The animation whose pose it is relative to: then it adds to what plays. Without one it replaces it.</summary>
    public string? Reference { get; init; }
    /// <summary>Only these joints.</summary>
    public IReadOnlyList<string>? Bones { get; init; }
    /// <summary>How strongly the layer applies.</summary>
    public double? Weight { get; init; }
    /// <summary>Seconds it fades in over.</summary>
    public double? FadeIn { get; init; }
    /// <summary>Seconds it fades out over.</summary>
    public double? FadeOut { get; init; }
    /// <summary><c>override</c>: it replaces what plays; <c>additive</c>: it adds to it, and needs <see cref="Reference"/>. Without one: additive
    /// with a reference, else override. Since 0.2.0-dev.33.28.</summary>
    public string? Mode { get; init; }
    /// <summary>Plays again from the start when its animation ends. Without one it plays once. With <see cref="States"/> each entry says it
    /// itself. Since 0.2.0-dev.33.28.</summary>
    public bool? Loop { get; init; }
    /// <summary>An animation or blend of its own for states of this animation, in place of <see cref="Clip"/>, <see cref="Blend"/> and
    /// <see cref="Overlay"/>. A state that is not named shows what plays below the layer. The layer changes over when the body does, over that
    /// state's <see cref="Kiln.Clip.BlendIn"/> and <see cref="Kiln.Clip.BlendCurve"/>, or the entry's own where it says one. Since 0.2.0-dev.33.28.
    /// <code>new LayerBlock
    /// {
    ///     Name = "tail", Bones = ["tail_1", "tail_2"],
    ///     States = new Dictionary&lt;AnimState, Clip&gt;
    ///     {
    ///         [AnimState.Idle] = new Clip("tail_flick") { Loop = true },
    ///         ["slam"] = "tail_up",
    ///     },
    /// }</code></summary>
    public IDictionary<AnimState, Clip>? States { get; init; }
    // "events" of the layer's clip: the cook writes them into the clip, the game has no use for them here (as on a state's clip)
    [JsonInclude, JsonPropertyName("events")]
    internal System.Text.Json.JsonElement? Events { get; init; }
}

// -------------------------------------------------------------------------------------------------- animation -----

/// <summary>
/// How a body moves: the clips of a glTF, which of them the engine's states play, your own states, and what plays over them. Kiln's cook makes
/// the skeleton, the clips and a state machine graph from it when the mod builds, and nests machines past the engine's 34 transitions, so a list of
/// states is all you write. <see cref="Idle"/> is needed; <see cref="Walk"/> and <see cref="Run"/> when the creature moves; <see cref="IdleCombat"/>
/// and <see cref="Fall"/> stand as in Idle when left out.
/// <para>An animation with its own files is cooked from <c>blocks/*.json</c>; C# names it. The premades (<see cref="Animations"/>) are the game's
/// graphs.</para>
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record AnimationBlock : INpcBlock, IPremade
{
    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from.</summary>
    public string? Like { get; init; }
    /// <summary>The glTF file of the mod (its path in the mod's folder): its armature is the skeleton, its animations the clips. Players need the mod.</summary>
    [ClientsModWhen(".")]
    public string? Clips { get; init; }
    /// <summary>The skeleton's name: the file's name without its extension when left out. A body and an animation share a skeleton when they name the same one.</summary>
    public string? Skeleton { get; init; }
    /// <summary>The clips are authored on a rig of their own: play them on <see cref="Skeleton"/>, a body's, by pairing joints (<see cref="RetargetBlock"/>).</summary>
    public RetargetBlock? Retarget { get; init; }
    /// <summary>A game creature whose graph this is (the premades).</summary>
    public string? Template { get; init; }
    /// <summary>The game's own foot solver under the creature: its feet stand on the ground that is there (since 0.2.0-dev.33.28). The cook reads
    /// it into the graph, and the creature's template gets the solver's component by itself. Needs clips of your own.</summary>
    public FeetBlock? Feet { get; init; }

    /// <summary>The clip the engine's Idle state plays. Needed on an animation of your own.</summary>
    public Clip? Idle { get; init; }
    /// <summary>The clip the engine's Walk state plays.</summary>
    public Clip? Walk { get; init; }
    /// <summary>The clip the engine's Run state plays.</summary>
    public Clip? Run { get; init; }
    /// <summary>The clip the engine's Sprint state plays.</summary>
    public Clip? Sprint { get; init; }
    /// <summary>The clip the engine's IdleCombat state plays. Stands as in <see cref="Idle"/> when left out.</summary>
    public Clip? IdleCombat { get; init; }
    /// <summary>The clip the engine's Fall state plays. Stands as in <see cref="Idle"/> when left out.</summary>
    public Clip? Fall { get; init; }
    /// <summary>The clip the engine's IdleSneak state plays.</summary>
    public Clip? IdleSneak { get; init; }
    /// <summary>The clip the engine's Sneak state plays.</summary>
    public Clip? Sneak { get; init; }
    /// <summary>Plays when it dies, and holds its last frame.</summary>
    public Clip? Dead { get; init; }
    /// <summary>The clip the engine's Stun state plays. Defaults to <see cref="Stagger"/>.</summary>
    public Clip? Stun { get; init; }
    /// <summary>Plays over everything when it is hit (the engine's hit overlay).</summary>
    public Clip? Hit { get; init; }
    /// <summary>What a hit reaction, a stun or a parry plays over the whole body: the base creature's hit sequences play it. Default: <see cref="Hit"/>'s clip
    /// once, else Idle. <see cref="Stun"/> defaults to it, and <see cref="Dead"/> to Idle, held.</summary>
    public Clip? Stagger { get; init; }

    /// <summary>States of your own: what attacks, rules and sequences play by name.</summary>
    public IDictionary<AnimState, Clip> States { get; init; } = new Dictionary<AnimState, Clip>();
    /// <summary>Optional speed thresholds, slowest gait first, for a driven creature on this authored graph.</summary>
    public IReadOnlyList<AnimationGaitBlock>? Gaits { get; init; }
    /// <summary>Optional authored flight animation roles. A creature with them can fly: where its base didn't, the engine's flight
    /// component is added to it.</summary>
    public FlightRolesBlock? FlightRoles { get; init; }
    /// <summary>More animations over the states.</summary>
    public IReadOnlyList<LayerBlock>? Layers { get; init; }

    // the premades JSON names by key (ItemParts.Part reads this field)
    internal static readonly AnimationBlock[] All = Animations.All;
}

/// <summary>The game's graphs, as animations to give a creature of that body.</summary>
public static class Animations
{
    /// <summary>The game's Vukah animation graph (the Vukah melee creature's).</summary>
    public static readonly AnimationBlock Vukah = new() { Key = "vukah", Template = "Enemy_Vukah_Melee" };
    /// <summary>The game's scavenger animation graph (the scavenger melee creature's).</summary>
    public static readonly AnimationBlock Scavenger = new() { Key = "scavenger", Template = "Enemy_Scavenger_Melee01" };
    /// <summary>The game's fisher trader animation graph.</summary>
    public static readonly AnimationBlock Fisher = new() { Key = "fisher", Template = "NPC_Workshop_Fisher_Trader" };
    /// <summary>A villager's graph: the fisher trader's.</summary>
    public static readonly AnimationBlock Villager = Fisher with { Key = "villager" };
    internal static readonly AnimationBlock[] All = [Vukah, Scavenger, Fisher, Villager];
}

/// <summary>A creature's feet for the game's foot solver (<see cref="AnimationBlock.Feet"/>, since 0.2.0-dev.33.28). Kiln's cook reads it from
/// <c>blocks/*.json</c>; "Foot solvers" in the animation docs says what each word means and what a rig needs.</summary>
public sealed record FeetBlock
{
    /// <summary>Each leg: its joints from the one the solver starts with down to the foot, <c>["thigh_L", "shin_L", "toe_L"]</c>.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Legs { get; init; } = [];
    /// <summary>Joints that hang on a leg's joint and go where it goes, each with the joint it hangs on: <c>{ "hoof_L": "toe_L" }</c>.</summary>
    public IReadOnlyDictionary<string, string>? Along { get; init; }
    /// <summary>States in which the solver rests, such as a jump.</summary>
    public IReadOnlyList<string>? Off { get; init; }
    /// <summary>A number of your own that sets how much of the solver shows: 0 none, 1 all. A number nobody set reads 0, so set it when the
    /// creature appears. Left out: all of it, always.</summary>
    public string? Strength { get; init; }
    /// <summary>The game's <c>FeetIKSettings</c>, field by field; what you leave out is Kiln's for a four-legged creature.</summary>
    public JsonObject? Settings { get; init; }
}

// ------------------------------------------------------------------------------------------------------- bodies -----

/// <summary>A collision shape of a body, centred on its root.</summary>
public sealed record ColliderBlock
{
    /// <summary><c>capsule</c> or <c>sphere</c>.</summary>
    public string Shape { get; init; } = "capsule";
    /// <summary>The radius in metres.</summary>
    public double Radius { get; init; } = 0.5;
    /// <summary>A capsule's full height, its caps included.</summary>
    public double Height { get; init; } = 2;
}

/// <summary>A capsule standing on the ground.</summary>
public static class Capsule
{
    /// <summary>A capsule collider of this radius and height in metres.</summary>
    public static ColliderBlock Of(double radius, double height) => new() { Shape = "capsule", Radius = radius, Height = height };
}

/// <summary>A sphere.</summary>
public static class Sphere
{
    /// <summary>A sphere collider of this radius in metres.</summary>
    public static ColliderBlock Of(double radius) => new() { Shape = "sphere", Radius = radius, Height = radius * 2 };
}

/// <summary>
/// What a creature is: a model of yours on its skeleton (cooked when the mod builds), or a game creature's body (<see cref="Bodies"/>). The
/// game's renderer poses a model only by the skeleton its animation graph names, so a body of your own and its animation have to share one:
/// Kiln checks that at <c>Define</c>.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record BodyBlock : INpcBlock, IPremade
{
    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from.</summary>
    public string? Like { get; init; }
    /// <summary>A game creature whose body this is (the premades).</summary>
    public string? Template { get; init; }
    /// <summary>A skinned glTF of the mod (its path in the mod's folder). Players need the mod.</summary>
    [ClientsModWhen(".")]
    public string? Model { get; init; }
    /// <summary>The skeleton's name: the model file's name without its extension when left out.</summary>
    public string? Skeleton { get; init; }
    /// <summary>Its size for each creature that has it (1 = as modelled). Known to work up to 20; more is used as written, with a warning.</summary>
    public double? Scale { get; init; }
    /// <summary>Its collision: the first shape for hits, the second for what it bumps into; one shape is both. Every collider mode of the body gets them.</summary>
    public IReadOnlyList<ColliderBlock>? Colliders { get; init; }
    /// <summary>The game's attachment slots on the joints of its skeleton: where gear hangs and hits come from. <c>{ [Slot.HandR] = "hand_r" }</c>.</summary>
    public IDictionary<Slot, string>? Slots { get; init; }
    /// <summary>Named runtime points on this authored body's animation slots.</summary>
    public IReadOnlyList<BodyPointBlock>? AttachmentPoints { get; init; }
    /// <summary>Joint-attached combat hit shapes (boxes, capsules, spheres) on this authored body's skeleton, without consuming attachment slots. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public IReadOnlyList<HitShapeBlock>? HitShapes { get; init; }
    /// <summary>How much room it needs to walk: radius and height in metres, for paths and steps.</summary>
    public BodySize? Size { get; init; }
    /// <summary>Optional visual extents for framing this body, in unscaled root-local metres.</summary>
    public BodyVisualBounds? VisualBounds { get; init; }
    /// <summary>A game NPC's workshop: what a vendor on this body sells from (<c>0x…</c>).</summary>
    public string? Workshop { get; init; }
    /// <summary>The item that summons a roster NPC of this body, which a <see cref="RosterBlock"/>'s tool starts from.</summary>
    public string? Tool { get; init; }
    /// <summary>Primitives of <see cref="Model"/> the game simulates as cloth, cooked into the model when the mod builds (a body in blocks/*.json;
    /// one written in C# asks for what that build cooked). Needs the cook feature <c>modelcook.cloth</c> and scale 1.</summary>
    public IReadOnlyList<ModelClothBlock>? Cloth { get; init; }
    /// <summary>Joint chains of <see cref="Model"/>'s skeleton the game swings, cooked into the model when the mod builds. Needs the cook feature
    /// <c>modelcook.chains2</c> and scale 1.</summary>
    public IReadOnlyList<ModelChainBlock>? Chains { get; init; }

    // the premades JSON names by key (ItemParts.Part reads this field)
    internal static readonly BodyBlock[] All = Bodies.All;
}

/// <summary>How much room a body needs: what paths are searched with.</summary>
/// <param name="Radius">Half its width in metres, 0 or more. It is the path walker's horizontal radius and the movement collider's half width.</param>
/// <param name="Height">Its height in metres, above 0.</param>
public sealed record BodySize(double Radius, double Height);

/// <summary>The game's bodies.</summary>
public static class Bodies
{
    /// <summary>The Vukah's body.</summary>
    public static readonly BodyBlock Vukah = new() { Key = "vukah", Template = "Enemy_Vukah_Melee" };
    /// <summary>The scavenger's body.</summary>
    public static readonly BodyBlock Scavenger = new() { Key = "scavenger", Template = "Enemy_Scavenger_Melee01" };
    /// <summary>The fisher trader. Vendors on it sell at his workshop, which he keeps too.</summary>
    public static readonly BodyBlock Fisher = new() { Key = "fisher", Template = "NPC_Workshop_Fisher_Trader", Workshop = "0xc4acc104", Tool = "NPC_Townsfolk_Male_Villager_08_fisher_Trader" };
    /// <summary>A villager: the fisher's body.</summary>
    public static readonly BodyBlock Villager = Fisher with { Key = "villager" };
    internal static readonly BodyBlock[] All = [Vukah, Scavenger, Fisher, Villager];
}

// ----------------------------------------------------------------------------------------------------------- AI -----

/// <summary>
/// How it notices and chases: the game's tuning of a creature to start from (<see cref="AIs"/>), and what to change. Distances in metres. A body
/// of your own runs the AI of <see cref="Template"/>, the Vukah's by default; hundreds of its fields have no neutral value, so a premade is
/// where good values come from.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed partial record AIBlock : INpcBlock, IPremade
{
    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from.</summary>
    public string? Like { get; init; }
    /// <summary>The game creature whose AI this starts from.</summary>
    public string? Template { get; init; }
    /// <summary>How far it sees a target by day (the game's <c>combatCommitmentSetup.view.range</c>): less at night and in water, by the AI's
    /// <c>nightRangeFactor</c> (the Vukah's 0.6) and <c>waterRangeFactor</c>. A brain's own perception sees this far too.</summary>
    public double? Sight { get; init; }
    /// <summary>Half the angle of its view, in degrees (<c>combatCommitmentSetup.view.coneHalfAngle</c>).</summary>
    public double? SightAngle { get; init; }
    /// <summary>Within this distance a target it sees is engaged at once (<c>combatCommitmentSetup.gain.inRange.range</c>; the game's 0 is its
    /// combat distances + 0.5 m).</summary>
    public double? Aggro { get; init; }
    /// <summary>How far from its home it chases a target, in metres (the game's <c>EnemySettings.maxTargetDistanceToHomeZone</c>). It leaves a
    /// target farther out alone: it moves about near its home until the target comes back within the leash or is lost. 0: no limit. Not set:
    /// what its spawner gives it, which is no limit for most of the game's creatures. Home is where it spawned, or
    /// <see cref="CreatureRef.Home"/>. Where its walk home ends is another setting, <c>Tune["homeZoneSetup.radius"]</c>. A villager with
    /// <c>combat</c> has it in his orders' fights: from the post of a <c>Hold</c> (the shorter of this and the order's own leash) or an alarmed
    /// <c>Watch</c>, from the player on an <c>Escort</c>; an <c>Attack</c> has none.</summary>
    public double? Leash { get; init; }
    /// <summary>Its side: who it fights. Equal factions are friends, as are the players' side.</summary>
    public Faction? Faction { get; init; }
    /// <summary>False: it stands where it is (the game's Move, Roaming and Patrol off). Then Walk and Run aren't needed.</summary>
    public bool? Moves { get; init; }
    /// <summary>False: it does not fight (the game's Combat off).</summary>
    public bool? Fights { get; init; }
    /// <summary>Decides its combat target, on the tick thread, every <see cref="PickEvery"/> seconds: an entity, or <c>default</c> for the game's choice.
    /// In JSON a name: <c>Blocks.Target("name", npc =&gt; ...)</c>.</summary>
    [JsonIgnore]
    public Func<NpcView, EntityId>? PickTarget { get; init; }
    /// <summary>In JSON: a target picker registered by name with <c>Blocks.Target</c>.</summary>
    [JsonPropertyName("pickTarget")]
    public string? PickTargetName { get; init; }
    /// <summary>Seconds between the decisions of <see cref="PickTarget"/>, and of the behaviour's attack picker when <see cref="BehaviourBlock.PickEvery"/> is not set. Default 0.25.</summary>
    public double? PickEvery { get; init; }
    /// <summary>Any other AI field, by its path in the game's AI (<c>Enemy01BehaviorState</c> unless it names another component): <c>["combatSetup.circlingSetup.minRadius"] = "4"</c>.</summary>
    public IDictionary<string, string>? Tune { get; init; }
    /// <summary>How it flies: for a creature of yours that can fly, with <c>flightRoles</c> in its animation or a flying creature as its
    /// <see cref="Template"/>. A value of <see cref="Tune"/> for the same field wins.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public FlightBlock? Flight { get; init; }

    // the premades JSON names by key (ItemParts.Part reads this field)
    internal static readonly AIBlock[] All = AIs.All;
}

/// <summary>How a creature of yours flies (<see cref="AIBlock.Flight"/>). A field left out keeps what the body has.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
public sealed record FlightBlock
{
    /// <summary>How fast Kiln's hover and momentum flight change speed, in m/s². 40 for a body that gets its flight data from Kiln, else the
    /// flying creature's own. More than 0: with 0 the game's own flight could never change speed. A velocity order doesn't use it.</summary>
    public double? Acceleration { get; init; }
    /// <summary>True: it is in the air from its spawn. False or left out on a ground creature: it starts on the ground, however high it
    /// appears. Left out on a flying creature: its own.</summary>
    public bool? StartsFlying { get; init; }
    /// <summary>True: hits and stuns can take it out of the air. False: they never do. Left out: the flying creature's own, or never for a
    /// ground creature.</summary>
    public bool? FallsWhenHit { get; init; }
}

/// <summary>The game's AI tunings.</summary>
public static class AIs
{
    /// <summary>The Vukah: a melee fighter that sees 18 m by day (11 m at night) and keeps its distance while it waits.</summary>
    public static readonly AIBlock Vukah = new() { Key = "vukah", Template = "Enemy_Vukah_Melee" };
    /// <summary>The scavenger melee fighter.</summary>
    public static readonly AIBlock Scavenger = new() { Key = "scavenger", Template = "Enemy_Scavenger_Melee01" };
    /// <summary>A heavy fighter: the Vukah's AI that holds its ground: it chases no farther than 40 m from its home (<see cref="AIBlock.Leash"/>).</summary>
    public static readonly AIBlock Heavy = Vukah with { Key = "heavy", Leash = 40 };
    /// <summary>One that stands where it is put and never starts a fight: guards, townsfolk.</summary>
    public static readonly AIBlock Still = Vukah with { Key = "still", Moves = false, Fights = false };
    /// <summary>A companion that fights at your side: the game's own player-ally fighter (the necromancy gem's skeleton, 20 m sight,
    /// close engaged distances), running when it has to and turning when hit from behind (<see cref="EnemyFeatures.Investigate"/> on,
    /// without Awareness), without roaming, fleeing home, calling for help, taunting, prowling or idle turns. The brain of villager
    /// combat bodies (<see cref="VillagerCombatBlock.Brain"/>, since 0.2.0-dev.31.33).</summary>
    public static readonly AIBlock Companion = new()
    {
        Key = "companion", Template = "Player_Companion_Skeleton_Melee_GemOfNecromancy", CallsForHelp = false,
        Enable = EnemyFeatures.Run,
        Disable = EnemyFeatures.Roaming | EnemyFeatures.RunAround | EnemyFeatures.Patrol | EnemyFeatures.FleeHome |
                  EnemyFeatures.TriggerAlarm | EnemyFeatures.Interact | EnemyFeatures.UseTaunt | EnemyFeatures.Prowl | EnemyFeatures.IdleTurn |
                  EnemyFeatures.SearchForCover | EnemyFeatures.MoveToMarker,
    };
    internal static readonly AIBlock[] All = [Vukah, Scavenger, Heavy, Still, Companion];
}

// ---------------------------------------------------------------------------------------------------- behaviour -----

/// <summary>When the game considers an attack (<c>keen::enemy01::AttackStyle</c>).</summary>
public enum AttackStyle
{
    /// <summary>The game's Normal style, the default of an attack.</summary>
    Normal,
    /// <summary>The game's Retaliate style.</summary>
    Retaliate,
    /// <summary>The game's CounterAttack style.</summary>
    CounterAttack,
    /// <summary>The game's StunBreak style.</summary>
    StunBreak,
    /// <summary>The game's Special style.</summary>
    Special,
    /// <summary>The game's Initiate style.</summary>
    Initiate,
    /// <summary>The game's InitiateFollowUp style.</summary>
    InitiateFollowUp,
    /// <summary>The game's IgnoreThreat style.</summary>
    IgnoreThreat,
    /// <summary>The game's Flanking style.</summary>
    Flanking,
}

/// <summary>
/// One attack: the state it plays, how near it has to be, how often, and what its hit does. Kiln makes the sequence that plays it and the hit:
/// at <see cref="HitAt"/> everything in front within <see cref="Range"/> gets <see cref="OnHit"/>, or <see cref="Delivery"/> leaves.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record AttackBlock : INpcBlock
{
    /// <summary>What rules, <c>PickAttack</c> and <c>Act.Attack</c> call it. Default: its place in the list, <c>attack0</c>.</summary>
    public string? Name { get; init; }
    /// <summary>The state it plays: one the animation has. A state the graph lacks would play nothing and its hit would come from nowhere, so it is refused.</summary>
    public AnimState? Plays { get; init; }
    /// <summary>The longest distance to its target it starts from.</summary>
    public double Range { get; init; } = 2.5;
    /// <summary>The shortest.</summary>
    public double? MinRange { get; init; }
    /// <summary>Seconds after any attack of the creature before this one is chosen again.</summary>
    public double? Cooldown { get; init; }
    /// <summary>When the game considers it. Default: <see cref="AttackStyle.Normal"/>.</summary>
    public IReadOnlyList<AttackStyle>? Style { get; init; }
    /// <summary>0..1: how often it is chosen when it could be.</summary>
    public double? Chance { get; init; }
    /// <summary>Seconds into it that the hit happens.</summary>
    public double HitAt { get; init; } = 0.5;
    /// <summary>Seconds it lasts. Default: its clip's length at its speed.</summary>
    public double? Length { get; init; }
    /// <summary>The hit cone's whole aperture in degrees: more than 0 and at most 360. 360 reaches all around; 359 leaves a one-degree gap behind.</summary>
    public double Angle { get; init; } = 100;
    /// <summary>What a hit does, to everything in front within <see cref="Range"/>.</summary>
    public IReadOnlyList<EffectRef>? OnHit { get; init; }
    /// <summary>A ranged attack: what leaves at <see cref="HitAt"/>, as a spell's delivery. Then <see cref="OnHit"/> is not used.</summary>
    public IDeliveryBlock? Delivery { get; init; }
    /// <summary>A game sequence this attack plays as it is, on a game body: its GUID. Then Plays, OnHit and Delivery are not used.</summary>
    public Guid? Sequence { get; init; }
}

/// <summary>
/// A rule: on a trigger, every so often, when its conditions hold, do something. Conditions and actions are kiln.creatures' <see cref="Is"/> and
/// <see cref="Act"/>, and <c>Act.Effect</c> runs an effect. Code in <c>Is.Custom</c> and <c>Act.Custom</c> runs on the tick thread: a condition every
/// <see cref="Every"/> seconds, an action queued from the game's job thread to the next step.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record RuleBlock : INpcBlock
{
    /// <summary>What the rule is called. Default: the creature's name, <c>.rule</c> and the rule's place in the list (<c>tobin.rule0</c>).</summary>
    public string? Name { get; init; }
    /// <summary>When it is looked at: every <see cref="Every"/> seconds by default, or on entering a phase, starting an attack, ...</summary>
    public RuleMode On { get; init; } = RuleMode.OnUpdate;
    /// <summary>Seconds between looks at the conditions, more than 0 and at most 3600. Default 1.</summary>
    public double Every { get; init; } = 1;
    /// <summary>Seconds before it can fire again.</summary>
    public double Cooldown { get; init; }
    /// <summary>0..1.</summary>
    public double Chance { get; init; } = 1;
    /// <summary>All of these hold.</summary>
    [JsonConverter(typeof(RuleConditionsConverter))]
    public IReadOnlyList<RuleCondition> When { get; init; } = [];
    /// <summary>What it does when it fires, in order: kiln.creatures' <see cref="Act"/> actions. At least one.</summary>
    [JsonConverter(typeof(RuleActionsConverter))]
    public IReadOnlyList<RuleAction> Do { get; init; } = [];
}

/// <summary>
/// What a creature does: attacks and rules, on top of the game's combat AI (blocking, flanking, hit reactions stay). <see cref="PickAttack"/>
/// replaces one decision; <see cref="Brain"/> replaces all of them.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record BehaviourBlock : INpcBlock, IPremade
{
    /// <summary>How JSON names a premade.</summary>
    public string Key { get; init; } = "";
    /// <summary>In JSON, the premade this one starts from.</summary>
    public string? Like { get; init; }
    /// <summary>Keeps this game creature's attacks and rules; the block's come after them. Its sequences play that creature's states, so this needs its animation.</summary>
    public string? Template { get; init; }
    /// <summary>The attacks, each a block or the name of one defined once. At most 32, and no two with the same name.</summary>
    public IReadOnlyList<PartRef<AttackBlock>>? Attacks { get; init; }
    /// <summary>The rules, each a block or the name of one defined once. At most 32.</summary>
    public IReadOnlyList<PartRef<RuleBlock>>? Rules { get; init; }
    /// <summary>The phases its rules name. With a list, a rule naming another is refused.</summary>
    public IReadOnlyList<string>? Phases { get; init; }
    /// <summary>Decides the attack each time it would choose, on the tick thread: an attack's name, or null for the game's choice.</summary>
    [JsonIgnore]
    public Func<NpcView, string?>? PickAttack { get; init; }
    /// <summary>In JSON: an attack picker registered by name with <c>Blocks.AttackPicker</c>. In place of <see cref="PickAttack"/>.</summary>
    [JsonPropertyName("pickAttack")]
    public string? PickAttackName { get; init; }
    /// <summary>Seconds between the decisions of <see cref="PickAttack"/> and of the AI's target picker, more than 0 and at most 60. Default: <see cref="AIBlock.PickEvery"/>, else 0.25.</summary>
    public double? PickEvery { get; init; }
    /// <summary>Your code drives it instead of the game's AI: a new <see cref="NpcBrain"/> for each creature. The game's decisions and its perception
    /// stop for it; <see cref="NpcControl"/> sees for it. In JSON a name: <c>Blocks.Brain("name", () =&gt; new MyBrain())</c>.</summary>
    [JsonIgnore]
    public Func<NpcBrain>? Brain { get; init; }
    /// <summary>In JSON: a brain registered by name with <c>Blocks.Brain</c>. Not together with <see cref="Brain"/>.</summary>
    [JsonPropertyName("brain")]
    public string? BrainName { get; init; }
    /// <summary>How the brain sees: distance and faction (the default), or also voxel line of sight. Only with a
    /// <see cref="Brain"/>: the game's own AI sees as the game decides. Read when a creature is spawned.</summary>
    [AnyThread]
    public NpcPerceptionPolicy Perception { get; init; } = new();

    // the premades JSON names by key (ItemParts.Part reads this field)
    internal static readonly BehaviourBlock[] All = Behaviours.All;
}

/// <summary>The game's behaviours.</summary>
public static class Behaviours
{
    /// <summary>The Vukah's attacks and rules.</summary>
    public static readonly BehaviourBlock VukahMelee = new() { Key = "vukah-melee", Template = "Enemy_Vukah_Melee" };
    /// <summary>The scavenger's.</summary>
    public static readonly BehaviourBlock ScavengerMelee = new() { Key = "scavenger-melee", Template = "Enemy_Scavenger_Melee01" };
    /// <summary>Nothing of its own: no attacks, no rules. A start for a creature of your own.</summary>
    public static readonly BehaviourBlock None = new() { Key = "none" };
    internal static readonly BehaviourBlock[] All = [VukahMelee, ScavengerMelee, None];
}

// ---------------------------------------------------------------------------------------------------- creatures -----

/// <summary>What a creature is worth in a fight.</summary>
public sealed record CreatureStats
{
    /// <summary>1..60: its health and damage follow from it as the game scales them.</summary>
    public int? Level { get; init; }
    /// <summary>Its share of damage dealt, 1 as the game has it.</summary>
    public double? Damage { get; init; }
    /// <summary>Its share of experience given, 1 as the game has it.</summary>
    public double? Experience { get; init; }
    /// <summary>Damage it takes of a kind, 1 as normal, 0 immune. Known to work up to 10; more is used as written, with a warning. The game itself stops at 100 for
    /// physical, cutting, piercing and blunt damage.</summary>
    public IDictionary<DamageKind, double> Takes { get; init; } = new Dictionary<DamageKind, double>();
}

/// <summary>Where a creature turns up by itself: in place of the game's creatures of a template.</summary>
public sealed record SpawnBlock
{
    /// <summary>A game creature: <c>GameTemplates</c> constant or name.</summary>
    public required string Replaces { get; init; }
    /// <summary>0..1 of them.</summary>
    public double Chance { get; init; } = 1;
    /// <summary>Only at night. Not together with <see cref="DayOnly"/>.</summary>
    public bool NightOnly { get; init; }
    /// <summary>Only by day. Not together with <see cref="NightOnly"/>.</summary>
    public bool DayOnly { get; init; }
}

/// <summary>
/// A creature: its body, how it moves, how it sees, what it does. On a game body with a game animation it is the game's creature with a new mind,
/// which vanilla players watch with no mod (<c>clients: none</c>); a body or animation of your own makes a new template that every player's
/// game needs (<c>clients: mod</c>). Kiln works this out.
/// </summary>
[BlockClients(ClientsLevel.None)]
public sealed record CreatureBlock : INpcBlock
{
    /// <summary>Its name, for logs and Kiln players (vanilla players see the body's own).</summary>
    public string? Name { get; init; }
    /// <summary>The name before a rename: ids come from the oldest name.</summary>
    public string? Was { get; init; }
    /// <summary>The body: a premade (<see cref="Bodies"/>) or one of your own, as a block or the name of one defined once.</summary>
    public required PartRef<BodyBlock> Body { get; init; }
    /// <summary>Default: the body's own, for a game body.</summary>
    public PartRef<AnimationBlock>? Animation { get; init; }
    /// <summary>Default: the body's, for a game body; the Vukah's for one of your own.</summary>
    public PartRef<AIBlock>? AI { get; init; }
    /// <summary>Default: the body's, for a game body; none for one of your own.</summary>
    public PartRef<BehaviourBlock>? Behaviour { get; init; }
    /// <summary>What it is worth in a fight: its level, its damage and experience factors, and the damage it takes of each kind.</summary>
    public CreatureStats? Stats { get; init; }
    /// <summary>Where it turns up by itself, in place of the game's creatures. Without any, it appears only where you spawn it.</summary>
    public IReadOnlyList<SpawnBlock>? Spawns { get; init; }
    /// <summary>What it drops when it dies, besides what the game gives it: a <see cref="LootTableBlock"/> of this mod (<c>"other-mod:name"</c> for another's), or one written here.
    /// Kiln rolls it on the server where the creature dies, and drops the stacks as loose pickups. The game's own drops come from its death sequence, which runs only near a player;
    /// this runs wherever the death is reported.</summary>
    public PartRef<LootTableBlock>? Drops { get; init; }
    /// <summary>Components of the game's types (<c>"GenericFeetIKComponent"</c>) that the creature's own template gets, zeroed, when the creature it is
    /// made from has none of them; one it has already stays as it is. <see cref="Tweak"/> gives their fields values. Only for a body of your own: a
    /// game body's template is the game's. Since 0.2.0-dev.33.28.</summary>
    public IReadOnlyList<string>? AddComponents { get; init; }
    /// <summary>Game fields set on the creature's own template, by their <c>Component.field</c> path (<c>"ScaleComponent.uniformScale"</c>), written when
    /// content is ready, so it wins over what the blocks set. Only for a body of your own. Since 0.2.0-dev.33.28.</summary>
    [JsonConverter(typeof(TemplateTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
    /// <summary>Server-only horizontal replication visibility range in metres (since mod API 0.2.80 (0.2.0-dev.33.37)): how far from each player
    /// the server keeps this creature's template replicated. Unset or 0 leaves the game's own rule (100 m normal,
    /// 200 m with <c>farCulling</c>, infinite with <c>alwaysRelevant</c>). Works with older and unmodified clients
    /// (adds no client requirement). Kiln imposes no upper limit of its own; values above 400 m warn once and run as
    /// asked (see <c>docs/kiln/modding/limits.md</c> for 256 m cell unload around 258–620 m, volumetric fog around 350 m, and
    /// per-creature/per-player cost). A <c>creatures.visibilityRange</c> registry edit overrides this value.</summary>
    [RequiresCapability("world.relevance_range")]
    public double? VisibilityRange { get; init; }
}

// --------------------------------------------------------------------------------------------------------- NPCs -----

/// <summary>A price: so many of an item.</summary>
/// <param name="Item">The item asked for.</param>
/// <param name="Count">How many of it.</param>
public sealed record Price(ItemRef Item, int Count)
{
    /// <summary>A price of <paramref name="count"/> of <paramref name="item"/>. The count is 1 when left out.</summary>
    public static Price Of(ItemRef item, int count = 1) => new(item, count);
}

/// <summary>What an NPC sells: item -> its price. A recipe at its workshop each, which every NPC of that workshop shows.</summary>
public sealed record VendorBlock
{
    /// <summary>The wares: each item to its price, which becomes a recipe at the workshop. At least one; a price counts 1 or more.</summary>
    public IDictionary<ItemRef, Price> Sells { get; init; } = new Dictionary<ItemRef, Price>();
    /// <summary>How many one trade gives, per item; 1 when left out.</summary>
    public IDictionary<ItemRef, int>? Gives { get; init; }
    /// <summary>The workshop (<c>0x…</c>). Default: the body's.</summary>
    public string? Workshop { get; init; }
}

/// <summary>A place in the game's roster of NPCs: unlocked, summoned with a tool, given a bed. One per world. The game builds its roster at start, so
/// a roster NPC defined in code is there from the next start.</summary>
public sealed record RosterBlock
{
    /// <summary>A knowledge name of the mod's quests that unlocks it; null: always.</summary>
    public string? UnlockedBy { get; init; }
    /// <summary>What the tool that summons it is called under its name ("Tobin's Whistle").</summary>
    public string? SummonTool { get; init; }
    /// <summary>The roster page's text about it.</summary>
    public string? Description { get; init; }
    /// <summary>How far it wanders from where it is placed.</summary>
    public double? RoamingRange { get; init; }
    /// <summary>Gives this villager a crafting workshop of its own: its own workshop id and menu (listing only its recipes),
    /// its roster entry (<c>NpcResource.workshopId</c> / <c>workshopLabel</c>), and the cloned template's <c>CraftingInteraction</c>.
    /// Recipes target the villager by handle or block name (<see cref="RecipeBlock.Station"/>), and <see cref="NpcBlock.Vendor"/>
    /// wares use this workshop by default. The base villager (such as the Fisher) stays untouched. Not together with
    /// <see cref="Workshop"/>. Since 1.0.</summary>
    public bool? OwnWorkshop { get; init; }
    /// <summary>An existing game workshop's <c>"0x…"</c> id (such as a <c>GameWorkshops</c> constant) for this villager to share,
    /// instead of its body's default workshop. Not together with <see cref="OwnWorkshop"/> <c>true</c>. Since 1.0.</summary>
    public string? Workshop { get; init; }
    /// <summary>The villager's profession / workshop label (such as <c>"Baker"</c>, or one text per language:
    /// <c>{ "en": "Baker", "de": "Bäcker" }</c>), shown in the crafting menu, Survivors list, Summoning Staff tooltip, and
    /// "craftsman missing" recipe requirement text. Null: with <see cref="OwnWorkshop"/>, falls back to the villager's own name
    /// so it does not inherit the base body's label; otherwise keeps the base body's label. Since 1.0.</summary>
    [JsonConverter(typeof(StationMenuTextConverter))]
    public UiText? Profession { get; init; }
    /// <summary>The crafting menu for a villager with <see cref="OwnWorkshop"/>: tabs borrowed from a game workshop
    /// (<see cref="MenuBlock.Like"/> or <see cref="MenuBlock.Workshop"/>; default: the body's workshop) or the mod's own
    /// (<see cref="MenuBlock.Tabs"/>). Requires <see cref="OwnWorkshop"/> <c>true</c>. Since 1.0.</summary>
    public PartRef<MenuBlock>? Menu { get; init; }
    /// <summary>The preview model shown under the cursor while placing this villager with its summon tool
    /// (<c>equipment.cursorModel</c>): <c>"item:&lt;name&gt;"</c> (copies that item's placement preview),
    /// <c>"item:&lt;name&gt;.&lt;field&gt;"</c>, a model GUID, or a <c>.glb</c>/<c>.gltf</c> file in the mod's folder. Since 1.0.</summary>
    public string? PreviewModel { get; init; }
}

/// <summary>Where an NPC is put: next to the first player, or at a spot.</summary>
public sealed record NpcPlace
{
    /// <summary>The spot, as x, y and z. Without it the NPC is put near the first player, <see cref="Distance"/> metres away.</summary>
    public double[]? At { get; init; }
    /// <summary>Metres from the first player, between these two.</summary>
    public double[]? Distance { get; init; }
    /// <summary>Only the first time in a world.</summary>
    public bool Once { get; init; } = true;
    /// <summary>
    /// A base is fine (the default): a friendly NPC may stand in one, so it comes as near as <see cref="Distance"/> asks while the player is home.
    /// false keeps it 20 m outside every base zone, as a quest's places are.
    /// </summary>
    public bool InBase { get; init; } = true;
    /// <summary>Exactly <see cref="At"/>: no ground, no base check.</summary>
    public bool Exact { get; init; }
}

/// <summary>
/// A friendly NPC: a creature with a conversation (<see cref="Talk"/>, the quests' <see cref="DialogueDefinition"/>), wares and a place in the
/// roster. It is a new NPC of its own, one per world, on a game NPC's body. Players need the mod: the game builds NPCs and their lines at start.
/// </summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record NpcBlock : INpcBlock
{
    /// <summary>The name players read, in English; <see cref="Names"/> adds the other languages.</summary>
    public required string Name { get; init; }
    /// <summary>The name before a rename: ids come from the oldest name.</summary>
    public string? Was { get; init; }
    /// <summary>The body, as a block or the name of one defined once: a game NPC's (<see cref="Bodies.Villager"/>, <see cref="Bodies.Fisher"/>), or an authored roster body (a <see cref="BodyBlock.Model"/> of this mod on the Fisher chassis, with <see cref="Animation"/> and <see cref="Motions"/>), which needs the <c>blocks.npc_body</c> capability.</summary>
    public required PartRef<BodyBlock> Body { get; init; }
    /// <summary>Give this clone a combat body at startup. Needs a supported game villager,
    /// <c>boot: true</c>, <c>side: both</c> and <c>clients: mod</c>. The villager stays a civilian until ordered.
    /// A definition from code takes effect at the next start. See <see cref="NpcCombat"/>.</summary>
    public NpcCombat? Combat { get; init; }
    /// <summary>Only with an authored roster body (<see cref="BodyBlock.Model"/>): its cooked clips and graph. A game NPC body moves like the game's villagers and refuses it.</summary>
    public PartRef<AnimationBlock>? Animation { get; init; }
    /// <summary>The authored graph states for this roster body's sit, sleep, dialogue and navigation motions. Required with <see cref="BodyBlock.Model"/>.</summary>
    public PartRef<NpcMotionsBlock>? Motions { get; init; }
    /// <summary>How he behaves, as <see cref="AIBlock"/> says it for a creature. Every villager takes his <see cref="AIBlock.Faction"/>,
    /// <see cref="AIBlock.Moves"/>, how far from home he wanders (<see cref="AIBlock.Roam"/>), the features Move, Roaming and Interact, and
    /// <see cref="AIBlock.Tune"/> for the fields of his own components. Senses, targets, fleeing and the rest of a fighter need
    /// <see cref="Combat"/>; without it they are an error that names the field.
    /// With <see cref="Combat"/> it tunes the enemy brain of his combat body: values and feature switches apply when the server finds
    /// that body, and a field a fight order also writes waits while his order holds it. His faction and <see cref="AIBlock.PickTarget"/>
    /// apply while he fights. An explicit Attack order owns the target. The template is his brain's (<see cref="NpcCombat.Brain"/>). A motion
    /// his graph does not have is named in kiln.log until <see cref="AIBlock.Tune"/> gives it a sequence of his.
    /// Talk, work, sleep and routine stay his either way. Only the server runs it.
    /// See docs/kiln/modding/npc-blocks.md, "AI and behaviour for a villager".</summary>
    public PartRef<AIBlock>? AI { get; init; }
    /// <summary>Decides for him. Without <see cref="Combat"/> a <see cref="BehaviourBlock.Brain"/> drives him whenever nothing else wants
    /// him: a talk, a command, a Follow, a Stay or a WalkTo goes first, and a new brain starts afterwards. He has no attacks, rules or
    /// phases then: those are an error that names the field, as a brain together with <see cref="Routine"/> is.
    /// With <see cref="Combat"/> it decides while he fights: the brain drives him (moves, faces, attacks) from the moment a
    /// fight order is ready and his movement lease is active. Losing either ends its control. <see cref="BehaviourBlock.PickAttack"/>
    /// can name one of <see cref="BehaviourBlock.Attacks"/> when the game's brain asks for a move. Its attacks, rules and
    /// phases go on the arsenal of his fight order, after his fight style's moves, and its rules run while he fights. Only the server runs it.
    /// An attack without a <see cref="AttackBlock.Sequence"/> plays a game state of his graph. A template is refused:
    /// his arsenal starts from his fight style's moves.</summary>
    public PartRef<BehaviourBlock>? Behaviour { get; init; }
    /// <summary>What it says: a dialogue (<c>Dialogues.Define</c>), or the handle of a <see cref="DialogueBlock"/>: <c>Talk = Blocks.Define("tobin-talk", new DialogueBlock { ... })</c>.</summary>
    [JsonIgnore]
    public DialogueDefinition? Talk { get; init; }
    /// <summary>A dialogue by name, in JSON <c>"talk"</c>: a <see cref="DialogueBlock"/> of this mod by its block name, or one of the mod's
    /// <c>quests/*.json</c> by its id. Another mod's dialogue is not supported by the startup build.</summary>
    [JsonPropertyName("talk")]
    public string? TalkName { get; init; }
    /// <summary>What it sells, at its workshop.</summary>
    public VendorBlock? Vendor { get; init; }
    /// <summary>Its place in the game's roster of NPCs.</summary>
    public RosterBlock? Roster { get; init; }
    /// <summary>Where it is put in the world.</summary>
    public NpcPlace? Place { get; init; }
    /// <summary>Its names in other languages: <c>{ ["de"] = "Tobin der Wanderer" }</c>.</summary>
    public IDictionary<string, string>? Names { get; init; }
    /// <summary>Its day plan: a routine of this mod (a handle from <c>Blocks.Define</c>, or its name), or a plan written here, which
    /// becomes the block <c>&lt;this block's name&gt;.routine</c>. Only the server follows it: it asks nothing more of players' games.</summary>
    public PartRef<RoutineBlock>? Routine { get; init; }
}
