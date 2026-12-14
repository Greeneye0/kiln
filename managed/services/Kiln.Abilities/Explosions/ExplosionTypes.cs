// SPDX-License-Identifier: MIT
// The public types of Explosions.Explode (Kiln.Abilities) and Terrain.Damage (Kiln.Terrain), since 0.2.0-dev.32.37. They
// live here because Kiln.Terrain builds on Kiln.Abilities. Usage: docs/kiln/services/abilities.md "Explosions" and
// docs/kiln/services/terrain.md "Terrain damage". Evidence: docs/re/abilities.md "Explosions".
namespace Kiln;

/// <summary>What an explosion looks and sounds like: the game's own explosion it borrows. Every client shows it, also a
/// client without Kiln, because it is one of the game's own templates (Kiln never clones one for this).</summary>
public enum ExplosionLook
{
    /// <summary>A thrown bomb's blast (the game's TNT explosions, 2.5, 3 and 3.5 m).</summary>
    Tnt,
    /// <summary>An explosive barrel's blast (5 m).</summary>
    Barrel,
    /// <summary>The bomb crate of the starting cave, the game's widest blast (8 m).</summary>
    BombCrate,
    /// <summary>A Fireball's burst (the seven Fireball explosions, 2.6 to 6.2 m).</summary>
    Fireball,
    /// <summary>An Ice Bolt's burst (the seven Ice Bolt explosions, 1 to 2.8 m), with its frost zone.</summary>
    IceBolt,
    /// <summary>A meteor strike (3 m).</summary>
    Meteor,
    /// <summary>A scavenger mine going off (4 m).</summary>
    Mine,
    /// <summary>Nothing to see or hear: only the hits (and the crater, when one is asked for). Always exact
    /// (<see cref="ExplosionPath.Exact"/>).</summary>
    None,
}

/// <summary>Names of <see cref="ExplosionLook"/> for players.</summary>
public static class ExplosionLooks
{
    /// <summary>The look's name for players, in English, never null or empty ("TNT blast", "Fireball").</summary>
    public static string DisplayName(this ExplosionLook look) => look switch
    {
        ExplosionLook.Tnt => "TNT blast",
        ExplosionLook.Barrel => "Explosive barrel",
        ExplosionLook.BombCrate => "Bomb crate",
        ExplosionLook.Fireball => "Fireball",
        ExplosionLook.IceBolt => "Ice Bolt",
        ExplosionLook.Meteor => "Meteor strike",
        ExplosionLook.Mine => "Scavenger mine",
        ExplosionLook.None => "No effect",
        _ => look.ToString(),
    };
}

/// <summary>Whom an explosion hits.</summary>
public enum ExplosionTargets
{
    /// <summary>Everything in reach that is no friend of the owner, as the game's own bombs and spells (the default).
    /// An exact-radius explosion (<see cref="ExplosionSpec.ExactRadius"/>) with an owner hits the owner's enemies (the
    /// game's faction relations). Without an owner there are no friends: it hits everything, as the game's barrels.</summary>
    NotFriends,
    /// <summary>Everything in reach, friends too, as the game's barrels and mines.</summary>
    Everyone,
}

/// <summary>How hard a hit pushes what it hits back. The two <c>Pull</c> values pull it in.</summary>
public enum PushBack
{
    /// <summary>No push.</summary>
    None,
    /// <summary>A very small push.</summary>
    VerySmall,
    /// <summary>A small push (the game's explosions).</summary>
    Small,
    /// <summary>A normal push.</summary>
    Normal,
    /// <summary>A big push.</summary>
    Big,
    /// <summary>A very big push.</summary>
    VeryBig,
    /// <summary>A small pull.</summary>
    PullSmall,
    /// <summary>A normal pull.</summary>
    PullNormal,
}

/// <summary>Which way an explosion was made (<see cref="ExplosionResult.Path"/>).</summary>
public enum ExplosionPath
{
    /// <summary>The game's own explosion of the look whose size is closest to the radius asked for, with Kiln's values:
    /// it hits within its own radius (<see cref="ExplosionResult.HitRadius"/>), exactly as the game's.</summary>
    Carrier,
    /// <summary>Kiln's exact-radius program hits within the radius asked for; the look plays alongside as a show only.</summary>
    Exact,
}

/// <summary>Why an explosion or a terrain blast did not happen, or did only in part.</summary>
public enum TerrainRefusal
{
    /// <summary>Nothing refused it.</summary>
    None,
    /// <summary>A Kiln protection zone that denies terraforming reaches into the sphere (<see cref="Gameplay.Protect"/>,
    /// Kiln.Rules' <c>NoTerraforming</c>). Turn <see cref="TerrainDamageOptions.RespectKilnZones"/> off to dig anyway.</summary>
    KilnZone,
    /// <summary>The game refused it: the owner may not terraform, or the sphere is in a base the owner may not build
    /// in (the game's own check for an owned blast).</summary>
    GamePermission,
    /// <summary>The ground there did not load in time (nobody near it on a dedicated server).</summary>
    NotLoaded,
    /// <summary>The calling mod already has too many explosions or blasts waiting (<see cref="Explosions.QueueLimit"/>).</summary>
    Budget,
    /// <summary>The game did not run it (an error, or the world went away). <see cref="TerrainDamageResult.Reason"/>
    /// says what happened.</summary>
    Failed,
    /// <summary>An explicit choice this game cannot honour on the blast's path (since 0.2.0-dev.33.3): <see cref="ExplosionSpec.Blockable"/>
    /// set where the path's guard input is not verified (capability rows <see cref="Explosions.GuardExactCapability"/> and
    /// <see cref="Explosions.GuardCarrierCapability"/>). Nothing ran: no hit, no look, no crater.
    /// <see cref="ExplosionResult.Reason"/> says why. Leave the choice unset to get the path's own behaviour.</summary>
    Unsupported,
}

/// <summary>Names of <see cref="TerrainRefusal"/> for players (since 0.2.0-dev.33.3).</summary>
public static class TerrainRefusals
{
    /// <summary>The refusal's name for players, in English, never null or empty ("Kiln zone", "Not supported").</summary>
    [AnyThread]
    public static string DisplayName(this TerrainRefusal refusal) => refusal switch
    {
        TerrainRefusal.None => "Not refused",
        TerrainRefusal.KilnZone => "Kiln zone",
        TerrainRefusal.GamePermission => "Game permission",
        TerrainRefusal.NotLoaded => "Ground not loaded",
        TerrainRefusal.Budget => "Too many waiting",
        TerrainRefusal.Failed => "Failed",
        TerrainRefusal.Unsupported => "Not supported",
        _ => $"Refusal {(int)refusal}",
    };
}

/// <summary>How hard a terrain blast hits each hardness of material: the damage it deals to one cell of that hardness
/// (the game's <c>DamageTerraformingSetup</c>). A cell goes when the damage reaches its health (dirt 2 to 5, stone 5,
/// rough wood 150, rough stone 250, granite 1,000, iron 2,000, gold 5,000); the server's mining factor and the
/// material's wood, stone or metal modifier multiply it. Unbreakable materials never break. The presets are the game's
/// own blasts.</summary>
/// <param name="Soft">Damage to soft material (dirt, sand, snow).</param>
/// <param name="SlightlyHard">Damage to slightly hard material (rough wood).</param>
/// <param name="ModeratelyHard">Damage to moderately hard material (rough stone).</param>
/// <param name="Hard">Damage to hard material.</param>
/// <param name="VeryHard">Damage to very hard material (granite, iron, gold).</param>
public readonly record struct TerrainStrength(int Soft, int SlightlyHard, int ModeratelyHard, int Hard, int VeryHard)
{
    /// <summary>A first-tier bomb (TNT T1): 3000, 2500, 2000, 1500, 25.</summary>
    public static readonly TerrainStrength Tnt = new(3000, 2500, 2000, 1500, 25);
    /// <summary>A third-tier bomb (TNT T3): 3000, 2500, 2000, 1500, 50.</summary>
    public static readonly TerrainStrength TntT3 = new(3000, 2500, 2000, 1500, 50);
    /// <summary>A fourth-tier bomb (TNT T4): 3000, 2500, 2000, 1500, 75.</summary>
    public static readonly TerrainStrength TntT4 = new(3000, 2500, 2000, 1500, 75);
    /// <summary>An explosive barrel: 6000, 5500, 5000, 4500, 100.</summary>
    public static readonly TerrainStrength Barrel = new(6000, 5500, 5000, 4500, 100);
    /// <summary>A meteor (and an explosive arrow): 3000, 2500, 2000, 1500, 100.</summary>
    public static readonly TerrainStrength Meteor = new(3000, 2500, 2000, 1500, 100);
    /// <summary>A scavenger mine: 4000, 3500, 3000, 2500, 100.</summary>
    public static readonly TerrainStrength Mine = new(4000, 3500, 3000, 2500, 100);
    /// <summary>Soft ground only (a creature's small blast): 200, 100, 0, 0, 0.</summary>
    public static readonly TerrainStrength SoftOnly = new(200, 100, 0, 0, 0);

    /// <summary>The same strength with every damage multiplied by <paramref name="factor"/> (rounded half away from zero, at
    /// least 0).</summary>
    public TerrainStrength Scaled(double factor) => new(Mul(Soft, factor), Mul(SlightlyHard, factor), Mul(ModeratelyHard, factor),
        Mul(Hard, factor), Mul(VeryHard, factor));

    /// <summary>True when every damage is 0 or more.</summary>
    public bool IsValid => Soft >= 0 && SlightlyHard >= 0 && ModeratelyHard >= 0 && Hard >= 0 && VeryHard >= 0;

    private static int Mul(int v, double f) => (int)Math.Clamp(Math.Round(v * f, MidpointRounding.AwayFromZero), 0, int.MaxValue);

    internal byte[] ToBytes()
    {
        var b = new byte[20];
        BitConverter.TryWriteBytes(b.AsSpan(0), Soft);
        BitConverter.TryWriteBytes(b.AsSpan(4), SlightlyHard);
        BitConverter.TryWriteBytes(b.AsSpan(8), ModeratelyHard);
        BitConverter.TryWriteBytes(b.AsSpan(12), Hard);
        BitConverter.TryWriteBytes(b.AsSpan(16), VeryHard);
        return b;
    }
}

/// <summary>What a terrain blast does to the ground (the game's terraforming kinds). Lab 12-11: Remove digs and DecayAdd
/// is answered done; Flatten, FlattenHorizontal and OvergrowthAdd ran and changed nothing through a terrain blast (the
/// result's <see cref="TerrainDamageResult.Reason"/> says so).</summary>
public enum TerrainEdit
{
    /// <summary>Removes material (a crater). The default.</summary>
    Remove,
    /// <summary>Flattens the ground (the rake).</summary>
    Flatten,
    /// <summary>Flattens the ground to a level surface (the rake's other mode).</summary>
    FlattenHorizontal,
    /// <summary>Paints overgrowth on the ground (cosmetic).</summary>
    OvergrowthAdd,
    /// <summary>Removes overgrowth paint.</summary>
    OvergrowthRemove,
    /// <summary>Paints decay on the ground (cosmetic).</summary>
    DecayAdd,
    /// <summary>Removes decay paint.</summary>
    DecayRemove,
}

/// <summary>Options of <c>Terrain.Damage</c> (Kiln.Terrain).</summary>
public sealed record TerrainDamageOptions
{
    /// <summary>Who the blast is for. A player: the game checks that player's terraforming permission and their right
    /// to build in a base the sphere touches, and Kiln's zones allow it where they allow that player. None (or an
    /// entity that is no player): an unowned blast, which the game lets dig anywhere, bases included, and which no
    /// Kiln zone allows. Work that waits requires the same verified owner when it resumes (an entity without a spawn
    /// stamp: that it still exists, as <see cref="EntityRef.IsAlive"/>).</summary>
    public EntityId Owner { get; init; }

    /// <summary>What the blast does. Default <see cref="TerrainEdit.Remove"/>.</summary>
    public TerrainEdit Edit { get; init; } = TerrainEdit.Remove;

    /// <summary>Kiln's protection zones that deny terraforming refuse the blast when they reach into its sphere (true,
    /// the default; <see cref="TerrainRefusal.KilnZone"/>). False digs through them (the game's own permission check
    /// still runs for an owner).</summary>
    public bool RespectKilnZones { get; init; } = true;

    /// <summary>Keep the crater over restarts (<c>Build.Keep</c> over the sphere's box). Outside a base the game
    /// otherwise regrows it at the next restart. Default false.</summary>
    public bool Keep { get; init; }

    /// <summary>Lets the radius go past <see cref="Explosions.MaxRadius"/> up to <see cref="Explosions.LargeRadiusLimit"/>.
    /// The work grows with the cube of the radius (8 m: about 17,000 cells).</summary>
    public bool AllowLargeRadius { get; init; }

    /// <summary>How long to wait for the ground under the sphere to load before giving up
    /// (<see cref="TerrainRefusal.NotLoaded"/>). Default 10 seconds.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>What a terrain blast did.</summary>
/// <param name="Ran">The game's terraforming ran on the sphere.</param>
/// <param name="Refusal">Why it did not, or <see cref="TerrainRefusal.None"/>.</param>
public sealed record TerrainDamageResult(bool Ran, TerrainRefusal Refusal)
{
    /// <summary>The blast's impact entity (it removes itself after two seconds); none when nothing was spawned.</summary>
    public EntityId Impact { get; init; }

    /// <summary>The zone that refused it (<see cref="TerrainRefusal.KilnZone"/>), else 0.</summary>
    public uint ZoneId { get; init; }

    /// <summary>True when Kiln saw the game's answer (the terraforming call of the blast's impact). False: the blast was
    /// started but its answer was not seen in time (observing the game's natives is off on this build, or the world
    /// was busy); <see cref="Ran"/> is then true when it was started.</summary>
    public bool Confirmed { get; init; }

    /// <summary>What happened, in plain words, never null. A confirmed blast that ran says whether the game changed
    /// anything ("Remove done at ...") or not ("... but the game changed nothing there": nothing in reach its kind
    /// could change).</summary>
    public string Reason { get; init; } = "";
}

/// <summary>A crater for <see cref="ExplosionSpec.Terrain"/>: a terrain blast at the explosion's centre.</summary>
/// <param name="Radius">The crater's radius in metres (0.25 to <see cref="Explosions.MaxRadius"/>).</param>
/// <param name="Strength">How hard it hits each hardness of material (<see cref="TerrainStrength.Tnt"/> ...); not all 0
/// (a crater with no damage digs nothing: <see cref="ArgumentException"/>).</param>
public sealed record TerrainBlast(float Radius, TerrainStrength Strength)
{
    /// <summary>As <see cref="TerrainDamageOptions.RespectKilnZones"/>. Default true.</summary>
    public bool RespectKilnZones { get; init; } = true;

    /// <summary>As <see cref="TerrainDamageOptions.Keep"/>. Default false.</summary>
    public bool Keep { get; init; }
}

/// <summary>An explosion for <see cref="Explosions.Explode"/>. Every value has a default; set what you need.</summary>
public sealed record ExplosionSpec
{
    /// <summary>The damage a blast deals when the spec gives none: 150 explosion and 40 fire, about a first-tier bomb's
    /// hit.</summary>
    public static readonly DamageSetup DefaultDamage = new() { Explosion = 150, Fire = 40 };

    /// <summary>How far the blast reaches, in metres (0.5 to <see cref="Explosions.MaxRadius"/>, 2.5 by default). A
    /// <see cref="ExplosionPath.Carrier"/> blast hits within the radius of the game's explosion closest to it.</summary>
    public float Radius { get; init; } = 2.5f;  // kiln-game-value: not a game value: Kiln's own default radius for a mod's blast (an API default the mod sets)

    /// <summary>The damage of each hit (<see cref="DefaultDamage"/> by default), in points, not factors: with no item
    /// behind the blast, <c>Explosion = 150</c> deals 150 explosion damage (times the target's explosion susceptibility).
    /// Always written: an explosion Kiln makes has no item, and the game's own templates deal no damage without one. Set
    /// <c>default</c> for a harmless blast. <see cref="DamageSetup.Wood"/>, <c>Stone</c>, <c>Metal</c> and
    /// <c>Explosion</c> are whole numbers in the game (rounded).</summary>
    public DamageSetup Damage { get; init; } = DefaultDamage;

    /// <summary>Who caused it: kill credit, the friends it spares, and (for the crater) the base permissions it obeys.
    /// None: an unowned blast, as a barrel's. After a wait a blast or crater with an owner requires the same
    /// verified entity or player session: an owner that left or whose stamp changed fails the pending operation. An
    /// entity without a spawn stamp (one loaded from the save that Kiln did not spawn) is only checked to still exist,
    /// as <see cref="EntityRef.IsAlive"/>.</summary>
    public EntityId Owner { get; init; }

    /// <summary>Whom it hits. Default <see cref="ExplosionTargets.NotFriends"/>.</summary>
    public ExplosionTargets Targets { get; init; } = ExplosionTargets.NotFriends;

    /// <summary>The owner is hit too. Needs <see cref="ExactRadius"/> (the game's explosions never hit their own
    /// caster); Explode makes the blast exact when this is set.</summary>
    public bool HitsOwner { get; init; }

    /// <summary>How hard a hit pushes. Default <see cref="Kiln.PushBack.Small"/>.</summary>
    public PushBack PushBack { get; init; } = PushBack.Small;

    /// <summary>How a hit creature staggers. Default <see cref="HitReaction.Medium"/>.</summary>
    public HitReaction Reaction { get; init; } = HitReaction.Medium;

    /// <summary>How far creatures hear it, in metres (the game's explosions: 35).</summary>
    public float NoiseRange { get; init; } = 35f;  // kiln-game-value: kept: an API default chosen like the game's explosion templates (35 m); a mod sets its own, nothing reads the game's value here (rel3237 integrator)

    /// <summary>A buff each landed hit also applies (a buff GUID, as <see cref="Abilities.ApplyBuff"/> takes), or null.</summary>
    public Guid? Debuff { get; init; }

    /// <summary><see cref="Debuff"/> named by the game's buff id rather than a GUID (since 0.2.0-dev.32.37):
    /// <c>DebuffId = GameBuffs.Ids.Burning_25e2886a</c>, a <see cref="BuffId"/> from <c>BuffId.Parse("game:buff_25e2886a")</c> or
    /// <c>EntityBuff.Id</c>, for the game's buffs whose GUID nothing names. The game's applyBuff looks a buff reference up
    /// by its hash only, so the id is all it needs (as <c>Abilities.ApplyBuffById</c>). An id the game's buff table does not
    /// have is refused (<see cref="ArgumentException"/>) when the table can be read; set this or <see cref="Debuff"/>, not
    /// both.</summary>
    public BuffId? DebuffId { get; init; }

    /// <summary>How long <see cref="Debuff"/> (or <see cref="DebuffId"/>) lasts; zero = the game's 12 seconds.</summary>
    public TimeSpan DebuffDuration { get; init; }

    /// <summary>What it looks and sounds like. Default <see cref="ExplosionLook.Tnt"/>.</summary>
    public ExplosionLook Look { get; init; } = ExplosionLook.Tnt;

    /// <summary>Hit exactly within <see cref="Radius"/> with Kiln's program instead of the game's explosion closest in
    /// size (<see cref="ExplosionPath.Exact"/>). Default false.</summary>
    public bool ExactRadius { get; init; }

    /// <summary>A crater at the centre, or null for none (the default).</summary>
    public TerrainBlast? Terrain { get; init; }

    /// <summary>Lets <see cref="Radius"/> (and the crater's) go up to <see cref="Explosions.LargeRadiusLimit"/>.</summary>
    public bool AllowLargeRadius { get; init; }

    /// <summary>Whether a guarding target can block the hits (since 0.2.0-dev.33.3). <c>null</c>, the default, keeps each path as
    /// it was: an <see cref="ExplosionPath.Exact"/> blast can be blocked (a guarding target loses stamina, not health),
    /// a <see cref="ExplosionPath.Carrier"/> blast cannot (as the game's own bombs and spells). <c>false</c>: a guarding
    /// target takes the hit like anyone else. <c>true</c>: a guarding target may block it, also on the carrier path.
    /// The value goes to the game's own <c>canBeBlocked</c> input of each hit of this blast only; nothing else changes
    /// (radius, filters, owner, damage, crater). Where the path cannot pass it (<see cref="Explosions.GuardExactCapability"/>,
    /// <see cref="Explosions.GuardCarrierCapability"/>), Explode refuses the blast before anything happens
    /// (<see cref="TerrainRefusal.Unsupported"/>); it never switches path or radius for it.</summary>
    public bool? Blockable { get; init; }

    /// <summary>A name for players and logs, never null or empty: the look and the radius ("TNT blast, 2.5 m").</summary>
    public string DisplayName => $"{Look.DisplayName()}, {Radius.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} m";
}

/// <summary>What <see cref="Explosions.Explode"/> did.</summary>
/// <param name="Exploded">The blast was started.</param>
/// <param name="Path">How it was made.</param>
public sealed record ExplosionResult(bool Exploded, ExplosionPath Path)
{
    /// <summary>The blast's entity: the game's explosion (<see cref="ExplosionPath.Carrier"/>) or Kiln's program
    /// (<see cref="ExplosionPath.Exact"/>); none when it did not start.</summary>
    public EntityId Entity { get; init; }

    /// <summary>The look's entity for an <see cref="ExplosionPath.Exact"/> blast (a show only), else none.</summary>
    public EntityId LookEntity { get; init; }

    /// <summary>The game's explosion template it used, by its debug name ("Explosion_Player_Tool_TNT_T1"); empty for
    /// <see cref="ExplosionLook.None"/>.</summary>
    public string Carrier { get; init; } = "";

    private readonly string _displayName = "Explosion";

    /// <summary>The look's name for players (<see cref="ExplosionLooks.DisplayName"/>), or <c>Explosion</c> when unspecified.</summary>
    public string DisplayName
    {
        get => _displayName;
        init => _displayName = string.IsNullOrWhiteSpace(value) ? "Explosion" : value;
    }

    /// <summary>The radius the blast hits within, in metres.</summary>
    public float HitRadius { get; init; }

    /// <summary>The crater's result, or null when none was asked for.</summary>
    public TerrainDamageResult? Terrain { get; init; }

    /// <summary>Why it did not start. An unavailable explicit guard choice returns <see cref="TerrainRefusal.Unsupported"/>.
    /// Other failures return <see cref="TerrainRefusal.Budget"/> or <see cref="TerrainRefusal.Failed"/>.
    /// A started blast returns <see cref="TerrainRefusal.None"/>.</summary>
    public TerrainRefusal Refusal { get; init; }

    /// <summary>What happened, in plain words, never null.</summary>
    public string Reason { get; init; } = "";
}
