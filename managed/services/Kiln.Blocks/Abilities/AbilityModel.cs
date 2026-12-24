// SPDX-License-Identifier: MIT
// Perks, abilities, talents, and the deliveries beyond a projectile: C# records, and the same shape in blocks/*.json. docs/kiln/modding/blocks.md.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

// ------------------------------------------------------------------------------------------------- deliveries -----

/// <summary>A delivery that is not a flight. It happens where it is placed, facing where the caster aims, and finds who it reaches when it happens: no collider, so it runs with or without a player near.
/// A spell's staff or a wand places it at the hand; an ability at the caster.</summary>
public abstract record PlacedDelivery : IDeliveryBlock
{
    /// <summary>On a spell, what shows in the hand.</summary>
    public ProjectileLook Look { get; init; } = ProjectileLook.IceBolt;
    /// <summary>A VFX where it happens, facing where it goes. A zone's or an around's game VFX with a <c>radius</c> parameter draws at the delivery's radius unless its parameters
    /// say otherwise (since 0.2.0-dev.32.37; by name only when the reference sets something else too); <see cref="VfxRef.Size"/>, <see cref="VfxRef.Tint"/> and <see cref="VfxRef.Parameters"/> set the rest.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
    /// <summary>Game fields this block does not cover, set on the template it is placed as. It wins over what the block sets.</summary>
    [JsonConverter(typeof(TemplateTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>Only the caster: a buff, a heal, a dash.</summary>
public sealed record SelfBlock : PlacedDelivery
{
    /// <summary>What happens to the caster.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
}

/// <summary>Everyone around the caster.</summary>
public sealed record AroundBlock : PlacedDelivery
{
    /// <summary>Metres.</summary>
    public required float Radius { get; init; }
    /// <summary>Whom it reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>What each one around the caster gets.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
}

/// <summary>Everyone in a cone in front of the caster.</summary>
public sealed record ConeBlock : PlacedDelivery
{
    /// <summary>Metres.</summary>
    public float Range { get; init; } = 8;
    /// <summary>The cone's whole aperture, in degrees: more than 0 and at most 360. 360 reaches all around, with no aim test: with
    /// <see cref="Affects"/> friends it reaches the caster too, as <see cref="AroundBlock"/> does. Below 360 the caster is never in its own cone.</summary>
    public float Angle { get; init; } = 60;
    /// <summary>Whom it reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>Where its <see cref="PlacedDelivery.Vfx"/> shows, in metres along the aim from the hand (0 to <see cref="Range"/>), facing the aim.
    /// Null: the cone's middle for a game VFX that draws at a radius of its own (an area VFX, drawn at the cone's half-width there), else the
    /// hand. A breath, a spray or a beam-like VFX suits the hand; an area VFX (a storm, a pool) needs to be put out in the cone, or it plays on
    /// the caster. Since 0.2.0-dev.32.37.</summary>
    public float? VfxAhead { get; init; }
    /// <summary>What each one in the cone gets.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
}

/// <summary>Everyone along a line in front of the caster. It goes through what it hits, and through walls.
/// <para>On a spell with <see cref="CastBlock.Channel"/> it is the game's own channel beam (Shroud Beam's) instead: it lasts while the cast is held, goes
/// where the player's camera aims (an NPC's: at its combat target), stops at the first wall, and hits what the beam touches, each one once every
/// <see cref="TickEvery"/>. Its VFX goes from the staff to the beam's end, as the game's beams do. Since 0.2.0-dev.32.37.</para></summary>
public sealed record BeamBlock : PlacedDelivery
{
    /// <summary>Metres. On a channel, the longest the beam gets (the game's Shroud Beam: 20).</summary>
    public float Range { get; init; } = 20;
    /// <summary>Metres across. On a channel, the width of what the beam touches.</summary>
    public float Width { get; init; } = 1;
    /// <summary>Whom it reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>What each one along the line gets, at every hit.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
    /// <summary>How long it keeps hitting, turning with the caster. 0: one hit, along the aim it was cast at. A channel lasts while it is held: leave it 0.</summary>
    public double Seconds { get; init; }
    /// <summary>Seconds between hits while it lasts.</summary>
    public double TickEvery { get; init; } = 0.25;
}

/// <summary>A place that keeps hitting whoever is in it: a circle (the default), a line or a ring, where it was put, moving on its own, or going with the caster.</summary>
public sealed record ZoneBlock : PlacedDelivery
{
    /// <summary>With <c>At = PlaceAt.Aim</c>: effects that run on the caster when there is no aim (the caster is no player, looked
    /// at the sky, nothing on the ground within reach). Then the zone does not happen at all (without it, it happens in front of
    /// the caster unless <see cref="GroundAim"/> is set); <c>[]</c> just refuses. They run on the server a step later; C# sees an <see cref="EffectFailedEvent"/>.
    /// Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EffectRef>? OnFail { get; init; }

    /// <summary>Metres: a circle's or a ring's. A line has <see cref="Length"/> and <see cref="Width"/> instead.</summary>
    public float Radius { get; init; }
    /// <summary>Its shape. Since 0.2.0-dev.32.37.</summary>
    public AreaShape Shape { get; init; } = AreaShape.Circle;
    /// <summary>A line's length in metres, from where it is put along where it faces (a wall of fire ahead of the caster), or with <see cref="Across"/>
    /// from side to side, centred on where it is put. Since 0.2.0-dev.32.37.</summary>
    public float Length { get; init; }
    /// <summary>A line's width in metres. Since 0.2.0-dev.32.37.</summary>
    public float Width { get; init; } = 2;
    /// <summary>A line runs across where it faces (its <see cref="Length"/> from side to side), centred on where it is put: a wall at the aim
    /// (<c>At = PlaceAt.Aim</c>, <see cref="GroundAim"/>) or <see cref="Ahead"/> of the caster. False (the default): from where it is put on along
    /// where it faces. A line's only. Since 0.2.0-dev.33.23.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Across { get; init; }
    /// <summary>Which way it faces: where the caster aims, up or down too (<see cref="ZoneFacing.Aim"/>, the default), or that heading
    /// alone (<see cref="ZoneFacing.Level"/>): aiming up or down tilts neither the zone, its <see cref="Ahead"/> nor its VFX. A line that
    /// <see cref="FollowsGround"/> faces level whatever this says. Since 0.2.0-dev.33.23.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ZoneFacing Facing { get; init; } = ZoneFacing.Aim;
    /// <summary>A line puts each stretch (each copy of its <see cref="PlacedDelivery.Vfx"/>, and whom it hits there) on the ground under it,
    /// found once where the line is put, up to <see cref="MaxGroundOffset"/> metres above or below the line; a stretch with no ground
    /// within that stays at the line's height. It faces <see cref="ZoneFacing.Level"/>. A stationary line's only (no
    /// <see cref="Moves"/>, no <see cref="FollowsCaster"/>). Since 0.2.0-dev.33.23.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FollowsGround { get; init; }
    /// <summary>With <see cref="FollowsGround"/>: how far above or below the line, in metres, the ground under a stretch is looked for
    /// (known to work from 0.5 to 32, at most 254.75; null: <see cref="DefaultGroundOffset"/>). Since 0.2.0-dev.33.23.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? MaxGroundOffset { get; init; }
    /// <summary>The metres above or below a line that follows the ground it looks for the ground, when <see cref="MaxGroundOffset"/> is not given.
    /// Since 0.2.0-dev.33.23.</summary>
    public const float DefaultGroundOffset = 4;  // kiln-game-value: not a game value: Kiln's own API default reach in metres for a line that follows the ground
    /// <summary>A ring's inside, in metres from its middle: who stands closer than this is not in it. Less than <see cref="Radius"/>. Since 0.2.0-dev.32.37.</summary>
    public float Inner { get; init; }
    /// <summary>Metres between copies of its <see cref="PlacedDelivery.Vfx"/>: a line shows one at the middle of each stretch this long (null: its
    /// <see cref="Width"/>, at least 1 m), so a wall of fire burns all along; a ring shows them around its middle circle, and a circle given a spacing
    /// around its edge (null on a ring: one in the middle drawn at its radius when the VFX has a <c>radius</c> parameter, else copies its width apart).
    /// At most 16, spread evenly; each lives as long as the zone. Since 0.2.0-dev.32.37.</summary>
    public float? VfxSpacing { get; init; }
    /// <summary>It goes with the caster, at their place and facing theirs (<see cref="Ahead"/> in front of them) at each hit: an aura. Since 0.2.0-dev.32.37.</summary>
    public bool FollowsCaster { get; init; }
    /// <summary>It moves while it lasts: on along where it faces, or after the nearest enemy. Null: it stays. Since 0.2.0-dev.32.37.</summary>
    public ZoneMotion? Moves { get; init; }
    /// <summary>What each one in it gets when it starts, at its first hit, before that hit's <see cref="Effects"/>: a storm's first blow, then what lingers.
    /// Since 0.2.0-dev.32.37.</summary>
    public IReadOnlyList<EffectRef>? OnStart { get; init; }
    /// <summary>How long the place keeps hitting, in seconds.</summary>
    public required double Seconds { get; init; }
    /// <summary>Seconds between hits on whoever is in it.</summary>
    public double TickEvery { get; init; } = 1;
    /// <summary>Metres in front of the caster. 0: at the caster.</summary>
    public float Ahead { get; init; }
    /// <summary>Where it is put: in front of the caster (<see cref="PlaceAt.Here"/>, <see cref="Ahead"/>), or at the point the caster aims at
    /// (<see cref="PlaceAt.Aim"/>, within <see cref="AimRange"/>; in front of the caster when there is no aim on the ground, or
    /// with <see cref="OnFail"/> or <see cref="GroundAim"/> it is skipped). Since 0.2.0-dev.32.37.</summary>
    public PlaceAt At { get; init; } = PlaceAt.Here;
    /// <summary>For a stationary zone at <see cref="PlaceAt.Aim"/>, place its hits and visuals together on the floor
    /// below the checked ground ring or voxel aim, ignoring creatures as in <see cref="Players.GroundAimPoint"/>.
    /// Both the aim and floor must be within <see cref="AimRange"/> plus 2 m of the caster's chest. If no floor
    /// is known, skip the zone and its onCast effects and run <see cref="OnFail"/> when set. <see cref="Ahead"/>
    /// is ignored. A direct onCast effect at the aim with the same range uses the same floor.
    /// Incompatible with <see cref="FollowsCaster"/> or <see cref="Moves"/>. Since 0.2.0-dev.32.38.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool GroundAim { get; init; }

    internal bool CanGroundAim => At == PlaceAt.Aim && !FollowsCaster && Moves is null;

    /// <summary>With <see cref="At"/> = aim: how far the caster's view reaches, in metres (more than 0, at most 200). Since 0.2.0-dev.32.37.</summary>
    public float AimRange { get; init; } = 50;
    /// <summary>Whom it reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>What each one in the place gets, at every hit.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
}

/// <summary>The shape of a <see cref="ZoneBlock"/>. Since 0.2.0-dev.32.37.</summary>
public enum AreaShape
{
    /// <summary>Everyone within <see cref="ZoneBlock.Radius"/> of its middle.</summary>
    Circle,
    /// <summary>Everyone on a line <see cref="ZoneBlock.Length"/> long and <see cref="ZoneBlock.Width"/> across, from where it is put along where it faces,
    /// or across that, centred on where it is put (<see cref="ZoneBlock.Across"/>): a wall.</summary>
    Line,
    /// <summary>Everyone within <see cref="ZoneBlock.Radius"/> of its middle and not within <see cref="ZoneBlock.Inner"/>.</summary>
    Ring,
}

/// <summary>Which way a <see cref="ZoneBlock"/> faces (<see cref="ZoneBlock.Facing"/>). Since 0.2.0-dev.33.23.</summary>
public enum ZoneFacing
{
    /// <summary>Where the caster aims, up or down too: a line aimed up rises, and its VFX tilt with it (as before 0.2.0-dev.33.23).</summary>
    Aim,
    /// <summary>The same heading, level: aiming up or down tilts neither the zone, the way it is put <see cref="ZoneBlock.Ahead"/>, its line nor
    /// its VFX.</summary>
    Level,
}

/// <summary>How a <see cref="ZoneBlock"/> moves while it lasts: a step at each of its hits. Since 0.2.0-dev.32.37.</summary>
public sealed record ZoneMotion
{
    /// <summary>Metres per second.</summary>
    public float Speed { get; init; } = 2;
    /// <summary>Where it goes.</summary>
    public ZoneToward Toward { get; init; } = ZoneToward.Forward;
    /// <summary>With <see cref="ZoneToward.NearestEnemy"/>: how far from it, in metres, it looks for the caster's enemies. Nobody there: it stays.</summary>
    public float SeekRange { get; init; } = 15;
    /// <summary>With <see cref="ZoneToward.Aim"/>: how far from the caster, in metres, their aim point is looked for (as <see cref="ZoneBlock.AimRange"/>).</summary>
    public float AimRange { get; init; } = 50;
}

/// <summary>Where a moving <see cref="ZoneBlock"/> goes. Since 0.2.0-dev.32.37.</summary>
public enum ZoneToward
{
    /// <summary>On, along where it was put facing.</summary>
    Forward,
    /// <summary>After the caster's nearest enemy (to the zone), at each hit; it stops on them.</summary>
    NearestEnemy,
    /// <summary>Toward where the caster aims now (their camera's aim point, <c>Players.AimPoint</c>), at each hit; it stops there. A caster with no aim
    /// (not a player): it stays.</summary>
    Aim,
}

/// <summary>From the first one in front of the caster, on to the next within reach of each, never the same one twice.</summary>
public sealed record ChainBlock : PlacedDelivery
{
    /// <summary>Metres to the first.</summary>
    public float Range { get; init; } = 15;
    /// <summary>How wide the caster looks for the first, in degrees.</summary>
    public float Angle { get; init; } = 120;
    /// <summary>How many more after the first: 0 to 8.</summary>
    public int Jumps { get; init; } = 2;
    /// <summary>Metres from one to the next.</summary>
    public float JumpRange { get; init; } = 6;
    /// <summary>Whom it reaches: enemies of the caster (the default) or its friends, as the game's own enemy and friend checks tell.</summary>
    public AreaAffects Affects { get; init; } = AreaAffects.Enemies;
    /// <summary>Whom it reaches, the caster included or not, in place of <see cref="Affects"/>: <see cref="DeliveryTargets.AllyOrSelf"/> heals the ally in front, or
    /// the caster when there is none. With <see cref="Jumps"/> 0 it is one target. Null: <see cref="Affects"/>. Since 0.2.0-dev.32.37.</summary>
    public DeliveryTargets? Targets { get; init; }
    /// <summary>What each one it reaches gets.</summary>
    public required IReadOnlyList<EffectRef> Effects { get; init; }
}

/// <summary>Whom a <see cref="ChainBlock"/> reaches first; the jumps after it go to the same kind (to allies, never the caster, after the caster or an
/// ally). Since 0.2.0-dev.32.37.</summary>
public enum DeliveryTargets
{
    /// <summary>An enemy of the caster in front of them.</summary>
    Enemy,
    /// <summary>A friend of the caster in front of them, never the caster.</summary>
    Ally,
    /// <summary>A friend of the caster in front of them; with none, the caster.</summary>
    AllyOrSelf,
    /// <summary>The caster.</summary>
    Self,
    /// <summary>Anyone in front of the caster, enemy or friend, never the caster.</summary>
    Any,
}

/// <summary>Something spawned in front of the caster: a <c>GameTemplates</c> constant or a template's GUID, as a child of the caster, at its level and of its faction
/// (or the <see cref="Side"/> it is given).</summary>
public sealed record SummonBlock : PlacedDelivery
{
    /// <summary>With <c>At = PlaceAt.Aim</c>: effects that run on the caster when there is no aim (the caster is no player, looked
    /// at the sky, nothing on the ground within reach). Then the summon does not happen at all (without it, it happens in front of
    /// the caster, as before); <c>[]</c> just refuses. They run on the server a step later; C# sees an <see cref="EffectFailedEvent"/>.
    /// Since 0.2.0-dev.32.37.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EffectRef>? OnFail { get; init; }

    /// <summary>What is spawned: a <c>GameTemplates</c> constant or a template's GUID.</summary>
    public required TemplateRef Template { get; init; }
    /// <summary>1 to 16, side by side.</summary>
    public int Count { get; init; } = 1;
    /// <summary>Metres in front of the caster.</summary>
    public float Ahead { get; init; } = 2;
    /// <summary>Where they are put: in front of the caster (<see cref="PlaceAt.Here"/>, <see cref="Ahead"/>), or at the point the caster aims at
    /// (<see cref="PlaceAt.Aim"/>, within <see cref="AimRange"/>; in front of the caster when there is no aim on the ground, or
    /// with <c>OnFail</c> not at all). Since 0.2.0-dev.32.37.</summary>
    public PlaceAt At { get; init; } = PlaceAt.Here;
    /// <summary>With <see cref="At"/> = aim: how far the caster's view reaches, in metres (more than 0, at most 200). Since 0.2.0-dev.32.37.</summary>
    public float AimRange { get; init; } = 50;
    /// <summary>Their lifetime: seconds until they are taken away. Null: they live until something else takes them (their caster, with
    /// <see cref="DespawnWith"/> = caster).</summary>
    public double? Seconds { get; init; }
    /// <summary>When Kiln takes them away with their caster: <see cref="SummonDespawn.Caster"/> (the default) when the caster dies or
    /// leaves, when the mod unloads and when the world ends; <see cref="SummonDespawn.Never"/> leaves them in the world, as before
    /// 0.2.0-dev.32.37. Kiln keeps the link (the <c>Summons</c> API): the game's own (DespawnLink) cannot name the caster from a delivery. Since 0.2.0-dev.32.37.</summary>
    public SummonDespawn DespawnWith { get; init; } = SummonDespawn.Caster;
    /// <summary>The most a caster has of this block's summons at once (at least <see cref="Count"/>). Null: no cap. Since 0.2.0-dev.32.37.</summary>
    public int? Max { get; init; }
    /// <summary>With <see cref="Max"/>: what a cast does when the caster has that many already. <see cref="SummonOverflow.ReplaceOldest"/>
    /// (the default): the oldest go; <see cref="SummonOverflow.Refuse"/>: this cast summons none (and places no VFX). Since 0.2.0-dev.32.37.</summary>
    public SummonOverflow OnMax { get; init; } = SummonOverflow.ReplaceOldest;
    /// <summary>A kill of them gives no experience and their bodies no loot (Kiln sets the creature's XP factor to 0 and turns its
    /// random loot off as they are summoned), so a caster cannot farm their own summons. Null (the default): true for a summon on
    /// <see cref="Faction.PlayerAlly"/>'s side, false otherwise (an enemy's summons drop as the game's). Since 0.2.0-dev.32.37.</summary>
    public bool? NoLoot { get; init; }
    /// <summary>Whose side they are on: a faction of the game's. <see cref="Kiln.Faction.PlayerAlly"/> fights on the players' side, whatever the template
    /// (an allied summon of a Vukah). Null: the caster's faction, as the summon is the caster's child. Since 0.2.0-dev.32.37.</summary>
    public Faction? Side { get; init; }
    /// <summary>A look of its own: the summon is a copy of <see cref="Template"/> with these changes, the template itself unchanged. Null: the template as it is.
    /// Since 0.2.0-dev.32.37.</summary>
    public SummonStyle? Style { get; init; }
}

/// <summary>How a <see cref="SummonBlock"/>'s copy of its template looks. Since 0.2.0-dev.32.37.</summary>
public sealed record SummonStyle
{
    /// <summary>Its size, as a factor of the template's (its <c>ScaleComponent.uniformScale</c>). Null: the template's.</summary>
    public double? Scale { get; init; }
    /// <summary>A VFX it carries while it lives, in place of the template's own (its <c>VfxComponentResource</c>): a template that has none can't take one.</summary>
    [ClientsModWhen(VfxRef.OwnName)]
    public VfxRef? Vfx { get; init; }
    /// <summary>Game fields of the copy this does not cover: another model (<c>ModelResource.model</c>), another material. It wins over what the style sets.</summary>
    [JsonConverter(typeof(TemplateTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
}

/// <summary>A projectile that turns toward what it was aimed at: what the game's own homing projectiles do.</summary>
public sealed record HomingBlock
{
    /// <summary>How fast it turns; the game's own run from 20 to 80.</summary>
    public float TurnSpeed { get; init; } = 20;
    /// <summary>Metres along its aim it looks for what to turn to, when it was given no target.</summary>
    public float SeekRange { get; init; } = 12;
    /// <summary>Seconds it flies straight first.</summary>
    public double Delay { get; init; }
}

// ------------------------------------------------------------------------------------------------------ perks -----

/// <summary>An enhancement on an item, in its <c>Perks</c>. The game's rule applies: it runs while the item is in an equipment slot, once a player has unlocked that enhancement at an upgrade.
/// A weapon's <see cref="WeaponBlock.OnHit"/> is the same effects with no unlock.</summary>
public sealed record PerkBlock : IBlock, ITweakable
{
    /// <summary>The perk's name, as players read it in its tooltip. Required.</summary>
    public required string Name { get; init; }
    /// <summary>The perk's description in its tooltip. Null: the stats <see cref="Modifies"/> changes when it has more than one, else none (not the starter's text).</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language, shown in its tooltip in each player's game language: <c>["fr"] = new ItemTexts { Name = "Gel profond", Description = "…" }</c>,
    /// <c>["de"] = …</c>. Only <see cref="ItemTexts.Name"/> and <see cref="ItemTexts.Description"/> are read. A language without its own text, and a text a
    /// language leaves out, show <see cref="Name"/> and <see cref="Description"/> (English). Keys as an item's: <c>"fr"</c>, <c>"pt-BR"</c>, <c>"*"</c>.
    /// Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>The number the tooltip shows in front of the name: <c>"5%"</c>, <c>"12"</c>, <c>"2.5"</c>, <c>"8s"</c>. Null or empty: no number
    /// (since 0.2.0-dev.32.37; before, a single <see cref="Modifies"/> entry's or on-hit chance's number was shown, which for a mod attribute
    /// could be any number, such as "+800%"). <c>kiln lint</c> warns (KL342) about a perk that changes a stat or has a chance and no value.</summary>
    public string? Value { get; init; }
    /// <summary>The icon, when it is not the starter's: a <c>GamePerks</c> constant, whose icon it takes, or a PNG in the mod's folder
    /// (<c>"icons/frost-edge.png"</c>, square, 256x256 as the game's; then <c>clients: mod</c>).</summary>
    [ClientsModWhen("(?i)\\.png$")]
    public string? Icon { get; init; }
    /// <summary>Stats changed on whoever wears or wields it: <c>Modifies = { [Stat.MaxHealth] = 40 }</c>.</summary>
    public IDictionary<Stat, double> Modifies { get; init; } = new Dictionary<Stat, double>();
    /// <summary>What every hit they land does to what was hit: the game's hits and, since 0.2.0-dev.32.37, every hit of a Kiln
    /// spell's or Kiln weapon's delivery (a zone's ticks, a projectile's hits), not only its main one. The hits of what a trigger
    /// does (this perk's own effects, a status it applies, an ability it casts) never run it.</summary>
    public HitsRef? OnHit { get; init; }
    /// <summary>What a hit that kills does to what it killed (the same hits as <see cref="OnHit"/>).</summary>
    public HitsRef? OnKill { get; init; }
    /// <summary>What every hit they take does to whoever dealt it.</summary>
    public HitsRef? OnHitTaken { get; init; }
    /// <summary>Game fields this block does not cover, set on the perk it makes. It wins over what the block sets.</summary>
    [JsonConverter(typeof(PerkTweakConverter))]
    public FieldValues Tweak { get; init; } = new();
    /// <summary>The name this block had before a rename. Ids come from the oldest name, so saves keep it.</summary>
    public string? Was { get; init; }
}

internal sealed class PerkTweakConverter() : TweakConverter("perks");

// -------------------------------------------------------------------------------------------------- abilities -----

/// <summary>Something a character casts that is no staff's: on a key, a chat command, an item, or from code with <see cref="Abilities.Cast"/>. It pays its costs, keeps its cooldown, and then does what its delivery says.
/// Its id is <c>&lt;mod&gt;:&lt;name&gt;</c>, also what <c>/cast</c> takes.</summary>
public sealed record AbilityBlock : IBlock
{
    /// <summary>The ability's name, as players read it. Required. Its id comes from the name it is defined under, not from this text.</summary>
    public required string Name { get; init; }
    /// <summary>What the ability does, as players read it. Null: none.</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language: <c>["fr"] = new ItemTexts { Name = "Boule de feu", Description = "…" }</c>, <c>["de"] = …</c>. A player's game shows them
    /// in its language (the Keys page, the cooldown line, a refused cast), and the server's chat replies to a cast answer in the caster's
    /// (<see cref="Players.LanguageOf"/>). Only <see cref="ItemTexts.Name"/> and <see cref="ItemTexts.Description"/> are read. A language without its own text,
    /// and a text a language leaves out, show <see cref="Name"/> and <see cref="Description"/> (English). Keys as an item's: <c>"fr"</c>, <c>"pt-BR"</c>, <c>"*"</c>.
    /// Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>The default key ("G", "Shift+F"); players remap it in the Kiln menu. Binding it needs the mod on the player's game. Null: no key.</summary>
    [ClientsModWhen(".")]
    public string? Key { get; init; }
    /// <summary>A chat command that casts it, without the prefix. <c>/cast &lt;id&gt;</c> always works.</summary>
    public string? Command { get; init; }
    /// <summary>An item that casts it when used. <see cref="CastBlock.Charges"/> is how many one cast takes of it: 0 keeps the item for ever. A cast that is refused gives back what it took.</summary>
    public ItemBlock? Item { get; init; }
    /// <summary>Costs, timing and motion. Without an <see cref="CastBlock.Animation"/> nothing plays and the delivery leaves from the caster's body.</summary>
    public CastBlock? Cast { get; init; }
    /// <summary>Special-ability charge, the bar that fills in combat.</summary>
    public int SpecialCost { get; init; }
    /// <summary>Seconds, per caster.</summary>
    public double Cooldown { get; init; }
    /// <summary>What it aims at: where the caster faces, or the nearest enemy within <see cref="Range"/> (and no enemy: no cast).</summary>
    public AbilityTargeting Aim { get; init; } = AbilityTargeting.Forward;
    /// <summary>Metres, for <see cref="Aim"/>.</summary>
    public double Range { get; init; } = 20;
    /// <summary>How it gets there. Null: only <see cref="OnCast"/>.</summary>
    public IDeliveryBlock? Delivery { get; init; }
    /// <summary>What happens to the caster the moment it leaves.</summary>
    public IReadOnlyList<EffectRef>? OnCast { get; init; }
    /// <summary>Keys and commands work for players only. From an effect or code, anything with what it costs can cast it.</summary>
    public bool PlayersOnly { get; init; } = true;
    /// <summary>The name this block had before a rename.</summary>
    public string? Was { get; init; }
}

/// <summary>An ability: what <see cref="Blocks.Define{T}"/> returned, its name in this mod, or <c>"other-mod:name"</c>.</summary>
/// <param name="Value">The ability as written: its name in this mod, or <c>"other-mod:name"</c>.</param>
[JsonConverter(typeof(AbilityRefConverter))]
public readonly record struct AbilityRef(string Value)
{
    /// <summary>An ability by name: its name in this mod, or <c>"other-mod:name"</c>.</summary>
    public static implicit operator AbilityRef(string value) => new(value);
    /// <summary>The ability that <see cref="Blocks.Define{T}"/> returned.</summary>
    public static implicit operator AbilityRef(BlockHandle<AbilityBlock> handle) => new(handle.ToString());
    /// <summary>The ability's name as written, the same as <see cref="Value"/>.</summary>
    public override string ToString() => Value;
}

internal sealed class AbilityRefConverter : JsonConverter<AbilityRef>
{
    public override AbilityRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString() ?? "");
    public override void Write(Utf8JsonWriter w, AbilityRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Value);
}

// ---------------------------------------------------------------------------------------------------- talents -----

/// <summary>A node of a skill tree: in the game's own tree with <see cref="Game"/>, or in a <see cref="TalentTreeBlock"/>'s <see cref="TalentTreeBlock.Nodes"/>. It works for as long as a character has it.
/// Either way every player's game has to build the same tree from the same files.</summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record TalentBlock : IBlock
{
    /// <summary>The talent's name, as players read it in the tree. Required: a blank name is an error.</summary>
    public required string Name { get; init; }
    /// <summary>Null: what <see cref="Modifies"/> says, per level.</summary>
    public string? Description { get; init; }
    /// <summary>Texts per language: <c>["de"] = new ItemTexts { Name = "…", Description = "…" }</c>.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }
    /// <summary>Points per level.</summary>
    public int Cost { get; init; } = 1;
    /// <summary>Levels. 1 is one unlock. The game's tree keeps at most 7.</summary>
    public int MaxLevel { get; init; } = 1;
    /// <summary>What leads here. In a tree: its node names. In the game's tree: talents of this mod by name, or game nodes by <c>"0x&lt;id&gt;"</c>.</summary>
    public IReadOnlyList<string>? Requires { get; init; }
    /// <summary>In a tree: all of <see cref="Requires"/>, not any one. The game's tree has only "any".</summary>
    public bool RequireAll { get; init; }
    /// <summary>In a tree: points spent in it first.</summary>
    public int PointsSpent { get; init; }
    /// <summary>In a tree: the character level needed.</summary>
    public int CharacterLevel { get; init; }
    /// <summary>Stats changed, per level: <c>Modifies = { [Stat.Strength] = 2 }</c> is +2 a level.</summary>
    public IDictionary<Stat, double> Modifies { get; init; } = new Dictionary<Stat, double>();
    /// <summary>What every hit they land does to what was hit. The same at every level.</summary>
    public HitsRef? OnHit { get; init; }
    /// <summary>What a hit that kills does to what it killed.</summary>
    public HitsRef? OnKill { get; init; }
    /// <summary>What every hit they take does to whoever dealt it.</summary>
    public HitsRef? OnHitTaken { get; init; }
    /// <summary>A status they have for as long as they have the talent.</summary>
    public StatusRef? Keeps { get; init; }
    /// <summary>What happens to them when it starts to work: at the unlock, and at each join.</summary>
    public IReadOnlyList<EffectRef>? OnStart { get; init; }
    /// <summary>An ability only those with this talent can cast.</summary>
    public AbilityRef? Unlocks { get; init; }
    /// <summary>A PNG in the mod's folder.</summary>
    public string? Icon { get; init; }
    /// <summary>In a tree: the grid cell. Null: worked out from what leads here.</summary>
    public int? Column { get; init; }
    /// <summary>In a tree: the grid row. Null: worked out from what leads here.</summary>
    public int? Row { get; init; }
    /// <summary>A place in the game's own tree. The game's screen draws it and its skill points pay for it. Past the game's room for nodes Kiln's shadow table carries it, and a node here is there from the next start of a dedicated server, which reads its tree before mods load.</summary>
    public GameTreePlace? Game { get; init; }
    /// <summary>The name this block had before a rename. Saves keep what comes from the oldest name.</summary>
    public string? Was { get; init; }
}

/// <summary>Where a talent sits in the game's own tree.</summary>
public sealed record GameTreePlace
{
    /// <summary>Game nodes by <c>"0x&lt;id&gt;"</c> that lead here, as well as what the talent's <see cref="TalentBlock.Requires"/> says. A node must hang on the tree.</summary>
    public IReadOnlyList<string>? From { get; init; }
    /// <summary>Links out of it, to game nodes.</summary>
    public IReadOnlyList<string>? To { get; init; }
    /// <summary>The screen's colour: Warrior, Mage, Ranger or Neutral.</summary>
    public string Class { get; init; } = "Neutral";
    /// <summary>[x, y] from the node it hangs on, in the tree's units. The game's links are about 140 long.</summary>
    public double[]? Offset { get; init; }
    /// <summary>[x, y] in the tree's units, about 1700 to 6500.</summary>
    public double[]? Position { get; init; }
}

/// <summary>A whole tree of its own, on Kiln's screen in the game's look, opened from the pause menu or a key. Kiln keeps each character's unlocks with the character; <c>/talents</c> works on any client.</summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record TalentTreeBlock : IBlock
{
    /// <summary>The tree's name, shown on its screen. Its entry in the pause menu too, unless <see cref="Menu"/> says another.</summary>
    public required string Name { get; init; }
    /// <summary>A text shown with the tree's name. Null: none.</summary>
    public string? Description { get; init; }
    /// <summary>Where its points come from. Null: 1, and 1 more per character level.</summary>
    public TalentPointsBlock? Points { get; init; }
    /// <summary>Its entry in the pause menu. Null: <see cref="Name"/>.</summary>
    public string? Menu { get; init; }
    /// <summary>A key that opens it. Null: none.</summary>
    public string? Key { get; init; }
    /// <summary>Everything can be given back for free. False: only one level at a time, last first.</summary>
    public bool Respec { get; init; } = true;
    /// <summary>Node name to talent, inline, by handle or by block name. Keep the names: saves hold them.</summary>
    public IDictionary<string, PartRef<TalentBlock>> Nodes { get; init; } = new Dictionary<string, PartRef<TalentBlock>>();
    /// <summary>The name this block had before a rename. Saves keep what comes from the oldest name.</summary>
    public string? Was { get; init; }
}

/// <summary>Where a tree's points come from.</summary>
public sealed record TalentPointsBlock
{
    /// <summary>What a level 1 character has.</summary>
    public int Start { get; init; } = 1;
    /// <summary>More per character level.</summary>
    public int PerLevel { get; init; } = 1;
    /// <summary>0..1: a share of the game's skill points instead. The game's tree keeps all of its own.</summary>
    public double? ShareOfGame { get; init; }
}

// --------------------------------------------------------------------------------------------- what players do -----

/// <summary>Something a player does or is, which any of the game's states and actions can say: a <see cref="PlayerStateId"/> in C#, the same name or the game's own in JSON
/// (<c>"Gliding"</c>, <c>"HangGliding"</c>, <c>"Glider"</c>). <see cref="PlayerStates.All"/> has every one the running game has, and docs/kiln/modding/player-states.md lists them.
/// Two more say what happens to a consumable: <see cref="Eating"/> and <see cref="Eaten"/>.</summary>
/// <param name="Name">The state as written: the game's name (<c>"Gliding"</c>), a state id as <c>0x</c> and four hex digits, <c>"eating"</c> or <c>"eaten"</c>.</param>
[JsonConverter(typeof(PlayerStateRefConverter))]
public readonly record struct PlayerStateRef(string Name)
{
    /// <summary>A player has started to use a consumable. It can still be stopped, by a rule or by a hit.</summary>
    public static readonly PlayerStateRef Eating = new("eating");
    /// <summary>The consumable has really gone.</summary>
    public static readonly PlayerStateRef Eaten = new("eaten");

    /// <summary>A state or action by name: the game's own (<c>"Gliding"</c>), <see cref="Eating"/> or <see cref="Eaten"/>.</summary>
    public static implicit operator PlayerStateRef(string name) => new(name);
    /// <summary>One of the game's states, by its id; the name it gets is the id as <c>0x</c> and four hex digits.</summary>
    public static implicit operator PlayerStateRef(PlayerStateId state) => new($"0x{(ushort)state:x4}");
    /// <summary>The state's name as written, the same as <see cref="Name"/>.</summary>
    public override string ToString() => Name;
}

internal sealed class PlayerStateRefConverter : JsonConverter<PlayerStateRef>
{
    public override PlayerStateRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString() ?? "");
    public override void Write(Utf8JsonWriter w, PlayerStateRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Name);
}

/// <summary>When a player can use a consumable. Refused, the sequence stops before it uses the item up: the item stays and gives nothing. An item whose sequence uses it up in its first moment cannot be
/// refused, and a rule on one is an error by name when content is ready.</summary>
public sealed record EatRule
{
    /// <summary>Only while the player is in one of these.</summary>
    public IReadOnlyList<PlayerStateRef>? When { get; init; }
    /// <summary>Not while the player is in any of these.</summary>
    public IReadOnlyList<PlayerStateRef>? Unless { get; init; }
    /// <summary>From code: your own check, on the tick thread. JSON has only <see cref="When"/> and <see cref="Unless"/>.</summary>
    [JsonIgnore]
    public Func<Player, bool>? If { get; init; }
    /// <summary>What happens to the player when it is refused.</summary>
    public IReadOnlyList<EffectRef>? OnRefused { get; init; }
}

/// <summary>Any state or action of a player drives effects. Nothing is watched until a mod has a trigger, and then only what triggers ask for.
/// Runs on the server world: a dedicated server, or a game's host.</summary>
[BlockClients(ClientsLevel.None)]
public sealed record TriggerBlock : IBlock
{
    /// <summary>A state entered, an action started, or <see cref="PlayerStateRef.Eating"/> and <see cref="PlayerStateRef.Eaten"/>.</summary>
    public required PlayerStateRef On { get; init; }
    /// <summary>Only with this item: what an action uses, what is eaten, and for a state what is in hand or worn. A <c>GameItems</c> constant, or an item of this mod.</summary>
    public ItemRef? Item { get; init; }
    /// <summary>Only while the player is in one of these.</summary>
    public IReadOnlyList<PlayerStateRef>? When { get; init; }
    /// <summary>Not while the player is in any of these.</summary>
    public IReadOnlyList<PlayerStateRef>? Unless { get; init; }
    /// <summary>From code: your own check, on the tick thread. JSON has only <see cref="When"/> and <see cref="Unless"/>.</summary>
    [JsonIgnore]
    public Func<Player, bool>? If { get; init; }
    /// <summary>Seconds, per player, before it can happen again.</summary>
    public double Cooldown { get; init; }
    /// <summary>What happens to the player.</summary>
    public IReadOnlyList<EffectRef>? Do { get; init; }
    /// <summary>What happens to the player when they leave the state. A state only: an action, or a meal, has no such moment here.</summary>
    public IReadOnlyList<EffectRef>? OnEnd { get; init; }
    /// <summary>Stops the action, or the eating. What it did in its first moment has happened; a state cannot be stopped.</summary>
    public bool Stop { get; init; }
    /// <summary>The name this block had before a rename. Only its programs' keys follow from it.</summary>
    public string? Was { get; init; }
}
