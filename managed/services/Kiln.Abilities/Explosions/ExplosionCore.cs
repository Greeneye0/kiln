// SPDX-License-Identifier: MIT
// Explosions.Explode and Terrain.Damage (since 0.2.0-dev.32.37): the engine, on a world behind IExplosionWorld (the real
// one: Explosions.cs; the unit tests': a fake). It composes the game's own templates and natives and never writes a
// voxel or a health value itself (docs/re/abilities.md "Explosions"; the REA report of 12-11, client 27234833 / server
// 27235125):
//  - Carrier path: RunImpact of the vanilla Explosion_* template of the look whose collider is closest to the radius, with
//    Kiln's values (Damage1 always: an impact without an item deals none; push-back, reaction, noise, the debuff, the
//    friend filter) and the template's own crater child switched off (SpawnTemplate_Pre = no template, as the Fireball's).
//    Only vanilla templates: colliders are shared, and a cloned template would crash a vanilla client.
//  - Exact path: explosion_area (unset) or explosion_guard (explicit) hits each entity in range through the game's
//    applyDamage, but a creature's parts without health of their own (their hit would take the creature's: the game keeps
//    one per creature and impact); the look plays as the carrier with a WaitTime past its life, so it never reaches its
//    own hits.
//  - Terrain: RunImpact of Base_Terraform_Explosion (program ea4abbf1: getSelf, getTransform, terraforming once) with the
//    radius, the strength and the kind written in, rooted at the owner (its ImpactHierarchy root and permissionCheckId),
//    so the game applies its own permission check, hardness, loot and replication; Kiln's zones are asked over the
//    sphere first (and again by kiln.gameplay inside the game's call), the ground is loaded first, Keep adds a save
//    region. The game's answer (the terraforming call's error byte) comes back through kiln.abilities' native events.
//  - Budget: per mod and tick at most ExplosionsPerTick explosions and TerrainBlastsPerTick blasts start; the rest wait
//    in order (QueueLimit each, then TerrainRefusal.Budget).
//  - Guarding (ExplosionSpec.Blockable, 33.x): the game's applyDamage takes canBeBlocked in args[19]; unconnected it means
//    "can be blocked" (docs/kiln/services/blast-and-grapple.md "Guard input evidence": servers 27235125, clients 27234833). Null writes
//    nothing: the original exact program runs (args[19] unconnected) and the carrier keeps its template's value
//    (no carrier sets CanBeBlocked: unblockable). A value is written into this blast's own instance only (the exact
//    variant's CanBeBlocked, the carrier program 80a2448f's CanBeBlocked) after the path's guard input was
//    verified (IExplosionWorld.GuardInput); else TerrainRefusal.Unsupported before any spawn, hit or crater.
namespace Kiln;

/// <summary>A terraforming call's answer as the game gave it: its error byte (0 ran, 6 refused by permission, 0x18 an
/// argument missing, which is also what a Kiln zone answers) and its value byte.</summary>
internal readonly record struct TerrainAnswer(byte Error, byte Value);

/// <summary>What Explode and Damage need of the game. The real one is <see cref="ExplosionWorld"/>.</summary>
internal interface IExplosionWorld
{
    /// <summary>Null when explosions can run here (a server world with kiln.abilities), else why not.</summary>
    string? Unavailable();
    /// <summary>A separate budget for a scripted world. The game shares one across calls.</summary>
    ExplosionBudget? LocalBudget => null;
    /// <summary>Identity of this server world. Pending work cannot follow the mod into its next world.</summary>
    long Session => 0;
    /// <summary>A spawn or player-session stamp, or kiln.world's incarnation (1.0), for work that has to wait. Zero means
    /// absent or unverified; <see cref="ExplosionCore.Unstamped"/> means it exists without a stamp.</summary>
    ulong OwnerSerial(EntityId owner);
    /// <summary>The server step.</summary>
    ulong Step { get; }
    /// <summary>Continues at the next step (the calling mod's scheduler, else Kiln's service tick).</summary>
    Task NextTick();
    /// <summary>A template's GUID by its debug name; null when the game has none.</summary>
    Guid? Template(string name);
    /// <summary>Kiln's exact-radius program is in this world's ImpactRegistry: null, else why not.</summary>
    string? EnsureProgram(bool guarded);
    /// <summary>The guard input of <paramref name="path"/> can take an explicit ExplosionSpec.Blockable here (the exact
    /// variant's input in this world's registry; the carrier program's CanBeBlocked variable; the game's applyDamage
    /// with its canBeBlocked argument): null, else why not. Checked only for an explicit value, before admission and again if admission waited.</summary>
    string? GuardInput(ExplosionPath path, Guid? template, bool crater = false);
    /// <summary>Spawns an impact template bound to <paramref name="root"/> (none: no hierarchy) with these configs.</summary>
    (EntityId Entity, string? Error) RunImpact(Guid template, WorldPosition at, EntityId root, ImpactConfigs configs);
    /// <summary>Runs a program on the generic impact entity bound to <paramref name="root"/>.</summary>
    (EntityId Entity, string? Error) RunProgram(Guid program, WorldPosition at, EntityId root, ImpactConfigs configs);
    /// <summary>The game's number of a push-back (keen::impact::PushBackForce by name); null when it cannot be named here.</summary>
    uint? PushBackRaw(PushBack value);
    /// <summary>The game's number of a hit reaction (keen::impact::HitReactionType by name).</summary>
    uint? ReactionRaw(HitReaction value);
    /// <summary>The game's number of a terraforming kind (keen::TerraformingType by name).</summary>
    uint? EditRaw(TerrainEdit value);
    /// <summary>Kiln's zones can be asked (kiln.gameplay is here).</summary>
    bool ZonesHere { get; }
    /// <summary>The first Kiln zone that denies terraforming to <paramref name="actor"/> (a player, or
    /// <see cref="ExplosionCore.Unowned"/>) anywhere in the sphere; 0 none.</summary>
    uint ZoneDenies(EntityId actor, WorldPosition center, double radius);
    /// <summary>Kiln's zones let impact <paramref name="impact"/> terraform for <paramref name="steps"/> steps: null, else why not.</summary>
    string? Exempt(EntityId impact, int steps);
    /// <summary>Waits for the ground under the sphere to load: true loaded, false not in time, null kiln.build is not here.</summary>
    Task<bool?> Load(WorldPosition center, double radius, TimeSpan timeout);
    /// <summary>Keeps the sphere's box over restarts: null, else why not.</summary>
    string? Keep(WorldPosition center, double radius);
    /// <summary>Asks for the game's answers of the next blasts: true when they are seen from the coming step on, false
    /// when a blast started now would go unseen (wait a step first).</summary>
    bool ArmAnswers();
    /// <summary>The game's answer to the terraforming call of <paramref name="impact"/>; null when it was not seen in time.</summary>
    Task<TerrainAnswer?> Answer(object owner, EntityId impact, TimeSpan timeout);
}

/// <summary>A vanilla explosion template Explode can borrow.</summary>
/// <param name="Look">The look it belongs to.</param>
/// <param name="Name">The template's debug name.</param>
/// <param name="Radius">Its collider's radius in metres, as the game ships it.</param>
/// <param name="Crater">Its own child (SpawnTemplate) is a Terraform_* crater, which Kiln switches off.</param>
/// <param name="HitsFriends">Its own data turns the friend filter off (barrels, mines, the bomb crate).</param>
internal sealed record ExplosionCarrier(ExplosionLook Look, string Name, float Radius, bool Crater, bool HitsFriends);

/// <summary>Admission in order, per mod and kind: at most <c>limit</c> starts a step, the rest wait their turn.</summary>
internal sealed class ExplosionBudget
{
    private sealed class Lane
    {
        public long Session;
        public ulong Step = ulong.MaxValue;
        public int Used;
        public long Issued;  // tickets handed out
        public long Head;    // the next ticket to admit
    }

    private readonly Dictionary<(object Owner, int Kind), Lane> _lanes = [];
    private readonly object _gate = new();

    /// <summary>Takes a ticket; false (no ticket) when <paramref name="queueLimit"/> are waiting already.</summary>
    public bool TryEnter(object owner, int kind, int queueLimit, out long ticket, long session = 0)
    {
        lock (_gate)
        {
            var lane = LaneOf(owner, kind);
            if (lane.Session != session) _lanes[(owner, kind)] = lane = new Lane { Session = session };
            if (lane.Issued - lane.Head >= queueLimit)
            {
                ticket = -1;
                return false;
            }
            ticket = lane.Issued++;
            return true;
        }
    }

    /// <summary>True when <paramref name="ticket"/> is next and this step has room (it is then used); false: wait.</summary>
    public bool TryAdmit(object owner, int kind, long ticket, ulong step, int limit)
    {
        lock (_gate)
        {
            var lane = LaneOf(owner, kind);
            if (ticket != lane.Head) return false;
            if (lane.Step != step)
            {
                lane.Step = step;
                lane.Used = 0;
            }
            if (lane.Used >= limit) return false;
            lane.Used++;
            lane.Head++;
            return true;
        }
    }

    // The ticket was served, but preflight refused the blast. Leave room for the next ticket.
    public void Release(object owner, int kind, long session, ulong step)
    {
        lock (_gate)
            if (_lanes.TryGetValue((owner, kind), out var lane) && lane.Session == session && lane.Step == step && lane.Used > 0)
                lane.Used--;
    }

    /// <summary>How many of the owner's tickets of this kind wait.</summary>
    public long Waiting(object owner, int kind)
    {
        lock (_gate) return _lanes.TryGetValue((owner, kind), out var l) ? l.Issued - l.Head : 0;
    }

    /// <summary>Drops an owner's lanes (a mod unloading: its waiting work is gone with its scheduler).</summary>
    public void Forget(object owner)
    {
        lock (_gate)
            foreach (var k in _lanes.Keys.Where(k => ReferenceEquals(k.Owner, owner) || Equals(k.Owner, owner)).ToArray())
                _lanes.Remove(k);
    }

    private Lane LaneOf(object owner, int kind)
    {
        if (!_lanes.TryGetValue((owner, kind), out var lane)) _lanes[(owner, kind)] = lane = new Lane();
        return lane;
    }
}

/// <summary>The engine of <see cref="Explosions.Explode"/> and Terrain.Damage over an <see cref="IExplosionWorld"/>.</summary>
internal sealed class ExplosionCore(IExplosionWorld world)
{
    /// <summary>Kiln's exact-radius program (programs/explosion_area.kimp; fixed forever).</summary>
    internal static readonly Guid Program = new("6b696c6e-6578-706c-8000-000000000001");

    /// <summary>The exact variant with the guard input connected. Never replaces the original program.</summary>
    internal static readonly Guid GuardProgram = new("6b696c6e-6578-706c-8000-000000000002");

    /// <summary>The vanilla terraform impact a terrain blast runs (program ea4abbf1: terraforming at its own position).</summary>
    internal const string TerraformTemplate = "Base_Terraform_Explosion";

    /// <summary>The actor of something no player did (kiln.gameplay's KILN_GAMEPLAY_UNOWNED; <see cref="Gameplay.Unowned"/>).</summary>
    internal static readonly EntityId Unowned = new(uint.MaxValue);

    // the config the game's explosions (program 80a2448f) turn their friend filter off with (no alias: data of the barrels,
    // the mines and the bomb crate; its variable is impact_nodes.BoolValueNode::value, true by default)
    internal const string FriendFilterKey = "0x5bc6cb10";

    /// <summary>The program every carrier template runs (the game's generic explosion; all 21 carriers on servers 27235125
    /// and clients 27234833, kfc template decode): its <c>CanBeBlocked</c> variable feeds applyDamage's args[19].</summary>
    internal static readonly Guid CarrierProgram = new("80a2448f-945c-45f6-8fce-9b09ed61620c");

    /// <summary>The carrier program's variable for applyDamage's canBeBlocked (config <c>CanBeBlocked</c>,
    /// <see cref="CanBeBlockedConfig"/>; no carrier template sets it, so it stays false: unblockable).</summary>
    internal const string CanBeBlockedKey = "CanBeBlocked";

    /// <summary>The game's config id of the carrier program's <c>CanBeBlocked</c> variable (program 80a2448f's data; a
    /// game id, not a hash of the name).</summary>
    internal const uint CanBeBlockedConfig = 0xae79ac62;

    /// <summary>The game's applyDamage native: its hash (FNV-1a-32 of "ApplyDamage"), its argument count and its
    /// canBeBlocked argument.</summary>
    internal const uint ApplyDamageHash = 0xb04d0e7a;
    internal const int ApplyDamageArgc = 25, CanBeBlockedArg = 19;
    internal const int KindExplosion = 0, KindTerrain = 1;

    // How long the look of an exact blast waits before its own hits: far past any carrier's life (1 to 3 s), so the
    // template only shows itself. Kiln's own number.
    internal static readonly TimeSpan LookOnlyWait = TimeSpan.FromSeconds(60);
    // A Kiln zone exemption lasts at most this many steps: the blast's impact calls the game's terraforming in its first
    // step, and the exemption ends as soon as the game's answer is seen (an entity id may be reused after the impact).
    internal const int ExemptSteps = 300;
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    // kiln-game-value: kept: the vanilla explosion templates' collider radii (REA 12-11 on server 27235125 / client
    // 27234833, docs/re/abilities.md "Explosions"), used only to pick the closest carrier and to report HitRadius; the
    // game hits with the template's own collider (an impacts-registry radius edit changes it). Reviewed by the
    // explosions-api lane.
    internal static readonly ExplosionCarrier[] Carriers =
    [
        new(ExplosionLook.Tnt, "Explosion_Player_Tool_TNT_T1", 2.5f, true, false),
        new(ExplosionLook.Tnt, "Explosion_Player_Tool_TNT_T3", 3.0f, true, false),
        new(ExplosionLook.Tnt, "Explosion_Player_Tool_TNT_T4", 3.5f, true, false),
        new(ExplosionLook.Barrel, "Explosion_Prop_Explosive_Barrel_Explosion", 5.0f, true, true),
        new(ExplosionLook.BombCrate, "Explosion_Player_SmallBombCrate_StartcaveOnly", 8.0f, true, true),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_1", 2.6f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_2", 3.2f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_3", 3.8f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_4", 4.4f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_5", 5.0f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_6", 5.6f, false, false),
        new(ExplosionLook.Fireball, "Explosion_Player_Spell_Fireball_7", 6.2f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_1", 1.0f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_2", 1.3f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_3", 1.6f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_4", 1.9f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_5", 2.2f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_6", 2.5f, false, false),
        new(ExplosionLook.IceBolt, "Explosion_Player_Spell_IceBolt_7", 2.8f, false, false),
        new(ExplosionLook.Meteor, "Explosion_Player_Spell_Meteor_Explosion", 3.0f, true, false),
        new(ExplosionLook.Mine, "Explosion_Enemy_Scavenger_ProximityMine", 4.0f, true, true),
    ];

    private static readonly ExplosionBudget SharedBudget = new();
    internal ExplosionBudget Budget { get; init; } = world.LocalBudget ?? SharedBudget;

    /// <summary>The look's carrier whose radius is closest to <paramref name="radius"/> (the smaller one on a tie); null for
    /// <see cref="ExplosionLook.None"/>.</summary>
    internal static ExplosionCarrier? Pick(ExplosionLook look, float radius)
    {
        ExplosionCarrier? best = null;
        foreach (var c in Carriers)
        {
            if (c.Look != look) continue;
            if (best is null || Math.Abs(c.Radius - radius) < Math.Abs(best.Radius - radius)) best = c;
        }
        return best;
    }

    /// <summary>The path a spec takes.</summary>
    internal static ExplosionPath PathOf(ExplosionSpec s) =>
        s.ExactRadius || s.HitsOwner || s.Look == ExplosionLook.None ? ExplosionPath.Exact : ExplosionPath.Carrier;

    /// <summary>The configs of a carrier that does the hits (<see cref="ExplosionPath.Carrier"/>).</summary>
    internal ImpactConfigs CarrierConfigs(ExplosionSpec s, ExplosionCarrier c)
    {
        var cfg = new ImpactConfigs { ["Damage1"] = s.Damage, ["NoiseRange"] = s.NoiseRange };
        if (world.PushBackRaw(s.PushBack) is { } push) cfg["PushBackStrength"] = (int)push;
        if (world.ReactionRaw(s.Reaction) is { } reaction) cfg["hitReactionType"] = (int)reaction;
        if (c.Crater) cfg["SpawnTemplate_Pre"] = Guid.Empty;  // Kiln digs its own crater (Terrain), or none
        // the friend filter: an impact with no owner has no faction, and the game's filter then lets nothing through
        // (lab 12-11: an unowned TNT carrier hit nothing, an owned one both Vukahs), which is why the game's own
        // unowned blasts (barrels, mines) turn it off; so do unowned NotFriends blasts here: no owner, no friends
        if (s.Targets == ExplosionTargets.Everyone || s.Owner.IsNone) cfg[FriendFilterKey] = false;
        else if (c.HitsFriends) cfg[FriendFilterKey] = true;
        if (DebuffOf(s) is { } buff)
        {
            cfg["DebuffType"] = buff;
            if (s.DebuffDuration > TimeSpan.Zero) cfg["DebuffDuration"] = s.DebuffDuration;
        }
        if (s.Blockable is { } blockable) cfg[CanBeBlockedKey] = blockable;  // null: the template's own (unblockable)
        return cfg;
    }

    /// <summary>The configs of a carrier that only shows itself (<see cref="ExplosionPath.Exact"/>): no damage, push or
    /// noise, its crater off, and a wait past its life before its own hits.</summary>
    internal ImpactConfigs LookConfigs(ExplosionCarrier c)
    {
        var cfg = new ImpactConfigs { ["Damage1"] = default(DamageSetup), ["NoiseRange"] = 0f, ["WaitTime"] = LookOnlyWait };
        if (world.PushBackRaw(PushBack.None) is { } push) cfg["PushBackStrength"] = (int)push;
        if (world.ReactionRaw(HitReaction.None) is { } reaction) cfg["hitReactionType"] = (int)reaction;
        if (c.Crater) cfg["SpawnTemplate_Pre"] = Guid.Empty;
        return cfg;
    }

    /// <summary>The named variables of Kiln's exact programs. Only the guarded variant has CanBeBlocked.</summary>
    internal ImpactConfigs ProgramConfigs(ExplosionSpec s)
    {
        var cfg = new ImpactConfigs
        {
            ["Radius"] = s.Radius,
            ["Damage1"] = s.Damage,
            ["NoiseRange"] = s.NoiseRange,
            ["HasOwner"] = !s.Owner.IsNone,
            ["SkipFriends"] = s.Targets == ExplosionTargets.NotFriends,
            ["HitsOwner"] = s.HitsOwner,
            ["HasDebuff"] = DebuffOf(s) is not null,
        };
        if (world.PushBackRaw(s.PushBack) is { } push) cfg["PushBackStrength"] = (int)push;
        if (world.ReactionRaw(s.Reaction) is { } reaction) cfg["hitReactionType"] = (int)reaction;
        if (DebuffOf(s) is { } buff)
        {
            cfg["DebuffType"] = buff;
            if (s.DebuffDuration > TimeSpan.Zero) cfg["DebuffDuration"] = s.DebuffDuration;
        }
        if (s.Blockable is { } blockable) cfg[CanBeBlockedKey] = blockable;
        return cfg;
    }

    /// <summary>The configs of a terrain blast (Base_Terraform_Explosion's variables).</summary>
    internal static ImpactConfigs TerrainConfigs(float radius, TerrainStrength strength, uint edit) => new()
    {
        ["RangeTerraforming"] = radius,
        ["DamageTerraformingSetup"] = strength.ToBytes(),
        ["TerraformingType"] = (int)edit,
    };

    /// <summary>The buff reference a spec's hits apply: <see cref="ExplosionSpec.Debuff"/>, or <see cref="ExplosionSpec.DebuffId"/>'s
    /// (16 bytes with the id's FNV-1a, which the game's applyBuff hashes back to the id), or null.</summary>
    internal static Guid? DebuffOf(ExplosionSpec s) =>
        s.Debuff ?? (s.DebuffId is { IsNone: false } id ? Abilities.BuffRefOf(id.Value) : null);

    /// <summary>Checks a spec's values; throws <see cref="ArgumentException"/> naming the first wrong one.</summary>
    internal static void Validate(ExplosionSpec s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var limit = s.AllowLargeRadius ? Explosions.LargeRadiusLimit : Explosions.MaxRadius;
        if (!float.IsFinite(s.Radius) || s.Radius < Explosions.MinRadius || s.Radius > limit)
            throw new ArgumentException($"Radius {s.Radius} is outside {Explosions.MinRadius}..{limit} m" +
                (s.AllowLargeRadius ? "" : $" (AllowLargeRadius lifts it to {Explosions.LargeRadiusLimit})"), nameof(s));
        if (!float.IsFinite(s.NoiseRange) || s.NoiseRange < 0) throw new ArgumentException("NoiseRange must be 0 or more", nameof(s));
        if (s.DebuffDuration < TimeSpan.Zero) throw new ArgumentException("DebuffDuration must not be negative", nameof(s));
        if (s.DebuffId is { } debuff)
        {
            if (s.Debuff is not null) throw new ArgumentException("Debuff and DebuffId both name a buff: set one", nameof(s));
            if (debuff.IsNone) throw new ArgumentException("DebuffId is BuffId.None: name a buff (GameBuffs.Ids.X), or leave it null", nameof(s));
            if (GameBuffTypes.Known(debuff.Value) == false)
                throw new ArgumentException($"DebuffId: buff 0x{debuff.Value:x8} is not in the game's buff table (a typo, or a clone that is not registered yet); GameBuffs.Ids lists the game's", nameof(s));
        }
        if (!Enum.IsDefined(s.Look)) throw new ArgumentException($"Look {(int)s.Look} is not an ExplosionLook", nameof(s));
        if (!Enum.IsDefined(s.Targets)) throw new ArgumentException($"Targets {(int)s.Targets} is not an ExplosionTargets", nameof(s));
        if (!Enum.IsDefined(s.PushBack)) throw new ArgumentException($"PushBack {(int)s.PushBack} is not a PushBack", nameof(s));
        if (s.Terrain is { } t)
        {
            ValidateTerrain(t.Radius, t.Strength, s.AllowLargeRadius);
            ValidateEdit(TerrainEdit.Remove, t.Strength);
        }
    }

    internal static void ValidateTerrain(float radius, TerrainStrength strength, bool large)
    {
        var limit = large ? Explosions.LargeRadiusLimit : Explosions.MaxRadius;
        if (!float.IsFinite(radius) || radius < Explosions.MinTerrainRadius || radius > limit)
            throw new ArgumentException($"terrain radius {radius} is outside {Explosions.MinTerrainRadius}..{limit} m" +
                (large ? "" : $" (AllowLargeRadius lifts it to {Explosions.LargeRadiusLimit})"), nameof(radius));
        if (!strength.IsValid) throw new ArgumentException("a terrain strength has no negative damage", nameof(strength));
    }

    /// <summary>A Remove blast whose every damage is 0 can never dig (a <c>default</c> strength, most likely by
    /// mistake): <see cref="ArgumentException"/>. The paint and flatten kinds may carry no damage.</summary>
    internal static void ValidateEdit(TerrainEdit edit, TerrainStrength strength)
    {
        if (edit == TerrainEdit.Remove && strength == default)
            throw new ArgumentException("a Remove blast with every damage 0 digs nothing: give it a strength (TerrainStrength.Tnt ...)", nameof(strength));
    }

    // ------------------------------------------------------------------------------------------ admission ------------

    private const string WorldEnded = "the server world ended while the blast was waiting";

    private const string OwnerEnded = "the blast's original owner could not be verified after waiting";

    /// <summary><see cref="IExplosionWorld.OwnerSerial"/> of an owner that exists without a serial (an entity loaded from
    /// the save that Kiln did not spawn, while kiln.world has no incarnation for it): only its existence can be checked, as
    /// <see cref="EntityRef.IsAlive"/>. Never a real stamp: those keep their place + 1 (1 to 4) in bits 60 to 63.</summary>
    internal const ulong Unstamped = ulong.MaxValue;

    // Only a wait needs a stamp. A reused numeric id must never inherit a queued hit or crater. An unstamped owner can
    // only be checked for existence, as EntityRef.IsAlive.
    private ulong Capture(EntityId id, bool waiting) => id.IsNone || !waiting ? 0 : world.OwnerSerial(id);
    // An owner known by kiln.world's incarnation (1.0) that reads Unstamped at one of the two looks (kiln.world had no answer
    // then) is the same owner as far as anyone can tell, as EntityRef.IsAlive answers.
    private bool Changed(EntityId id, ulong stamp)
    {
        if (id.IsNone) return false;
        if (stamp == 0) return true;
        var now = world.OwnerSerial(id);
        return now == 0 || !IdentitySources.SameSerial(SerialOf(stamp), SerialOf(now));
    }

    private static ulong SerialOf(ulong ownerSerial) => ownerSerial == Unstamped ? 0 : ownerSerial;

    /// <summary>Waits for a turn of <paramref name="owner"/>'s lane: false when its queue is full.</summary>
    private async Task<bool> Admit(object owner, int kind, int limit, long session)
    {
        if (!Budget.TryEnter(owner, kind, Explosions.QueueLimit, out var ticket, session)) return false;
        while (session == world.Session && !Budget.TryAdmit(owner, kind, ticket, world.Step, limit)) await world.NextTick();
        return true;
    }

    // ------------------------------------------------------------------------------------------ explode --------------

    internal async Task<ExplosionResult> Explode(object owner, WorldPosition at, ExplosionSpec s)
    {
        var path = PathOf(s);
        var carrier = s.Look == ExplosionLook.None ? null : Pick(s.Look, s.Radius);
        var display = s.Look.DisplayName();
        ExplosionResult Fail(TerrainRefusal why, string reason) => new(false, path)
        {
            Refusal = why, Reason = reason, DisplayName = display, Carrier = carrier?.Name ?? "",
        };
        if (world.Unavailable() is { } off) return Fail(TerrainRefusal.Failed, off);
        Guid? selected = null;
        ExplosionResult? CheckChoice(bool choice)
        {
            selected = carrier is null ? null : world.Template(carrier.Name);
            if (path == ExplosionPath.Carrier && selected is null)
                return Fail(TerrainRefusal.Failed, $"the game has no template {carrier!.Name}");
            return world.GuardInput(path, selected, carrier?.Crater == true) is { } reason
                ? Fail(TerrainRefusal.Unsupported, GuardRefusal(choice, path, reason)) : null;
        }
        if (s.Blockable is { } choice && CheckChoice(choice) is { } refused) return refused;
        var session = world.Session;
        var admission = Admit(owner, KindExplosion, Explosions.ExplosionsPerTick, session);
        var waited = !admission.IsCompleted;
        var stamp = Capture(s.Owner, waited);
        if (!await admission)
            return Fail(TerrainRefusal.Budget, $"{Explosions.QueueLimit} explosions of this mod are waiting already");
        if (session != world.Session) return Fail(TerrainRefusal.Failed, WorldEnded);
        if (world.Unavailable() is { } gone) return Fail(TerrainRefusal.Failed, gone);
        if (waited && Changed(s.Owner, stamp))
        {
            Budget.Release(owner, KindExplosion, session, world.Step);
            return Fail(TerrainRefusal.Failed, OwnerEnded);
        }
        if (waited && s.Blockable is { } again && CheckChoice(again) is { } changed)
        {
            Budget.Release(owner, KindExplosion, session, world.Step);
            return changed;
        }
        EntityId entity, look = EntityId.None;
        float hitRadius;
        if (path == ExplosionPath.Carrier)
        {
            if ((selected ?? world.Template(carrier!.Name)) is not { } template)
                return Fail(TerrainRefusal.Failed, RunningGame.NoNamed("template", carrier!.Name));  // b-332
            var (e, err) = world.RunImpact(template, at, s.Owner, CarrierConfigs(s, carrier!));
            if (err is not null) return Fail(TerrainRefusal.Failed, $"{carrier!.Name} did not start: {err}");
            entity = e;
            hitRadius = carrier!.Radius;
        }
        else
        {
            var guarded = s.Blockable.HasValue;
            if (world.EnsureProgram(guarded) is { } why) return Fail(TerrainRefusal.Failed, why);
            var (e, err) = world.RunProgram(guarded ? GuardProgram : Program, at, s.Owner, ProgramConfigs(s));
            if (err is not null) return Fail(TerrainRefusal.Failed, $"Kiln's explosion program did not start: {err}");
            entity = e;
            hitRadius = s.Radius;
            if (carrier is not null && (guarded ? selected : world.Template(carrier.Name)) is { } template)
            {
                var (l, lookErr) = world.RunImpact(template, at, s.Owner, LookConfigs(carrier));
                if (lookErr is null) look = l;
            }
        }
        TerrainDamageResult? terrain = null;
        if (s.Terrain is { } blast)
            terrain = await Damage(owner, at, blast.Radius, blast.Strength, new TerrainDamageOptions
            {
                Owner = s.Owner, RespectKilnZones = blast.RespectKilnZones, Keep = blast.Keep, AllowLargeRadius = s.AllowLargeRadius,
            });
        var reason = path == ExplosionPath.Carrier
            ? $"{carrier!.Name} at {at}, hitting within {hitRadius} m"
            : $"exact blast at {at}, hitting within {hitRadius} m" + (carrier is null ? "" : $", looking like {carrier.Name}");
        if (s.Blockable is { } chosen) reason += chosen ? ", guarding can block it" : ", guarding cannot block it";
        if (terrain is not null) reason += $"; crater: {terrain.Reason}";
        return new ExplosionResult(true, path)
        {
            Entity = entity, LookEntity = look, Carrier = carrier?.Name ?? "", DisplayName = display, HitRadius = hitRadius,
            Terrain = terrain, Reason = reason,
        };
    }

    /// <summary>The reason of a refused explicit <see cref="ExplosionSpec.Blockable"/>.</summary>
    internal static string GuardRefusal(bool blockable, ExplosionPath path, string why) =>
        $"Blockable = {(blockable ? "true" : "false")} cannot be passed on the {(path == ExplosionPath.Exact ? "exact" : "carrier")} path: {why}; " +
        "nothing ran (leave Blockable unset for the path's own behaviour)";

    // ------------------------------------------------------------------------------------------ terrain --------------

    internal async Task<TerrainDamageResult> Damage(object owner, WorldPosition center, float radius, TerrainStrength strength,
        TerrainDamageOptions o)
    {
        if (world.Unavailable() is { } off) return new(false, TerrainRefusal.Failed) { Reason = off };
        var session = world.Session;
        var admission = Admit(owner, KindTerrain, Explosions.TerrainBlastsPerTick, session);
        var waited = !admission.IsCompleted;
        var stamp = Capture(o.Owner, waited);
        if (!await admission)
            return new(false, TerrainRefusal.Budget) { Reason = $"{Explosions.QueueLimit} terrain blasts of this mod are waiting already" };
        if (session != world.Session) return new(false, TerrainRefusal.Failed) { Reason = WorldEnded };
        if (world.Unavailable() is { } gone) return new(false, TerrainRefusal.Failed) { Reason = gone };
        if (waited && Changed(o.Owner, stamp))
        {
            Budget.Release(owner, KindTerrain, session, world.Step);
            return new(false, TerrainRefusal.Failed) { Reason = OwnerEnded };
        }
        var actor = o.Owner.IsPlayer ? o.Owner : Unowned;
        if (o.RespectKilnZones && world.ZonesHere && world.ZoneDenies(actor, center, radius) is var zone and not 0)
            return new(false, TerrainRefusal.KilnZone)
            {
                ZoneId = zone, Reason = $"Kiln zone {zone} denies terraforming within {radius} m of {center}",
            };
        var loading = world.Load(center, radius, o.LoadTimeout);
        var loadingWait = !loading.IsCompleted;
        stamp = Capture(o.Owner, loadingWait);
        if (await loading == false)
            return new(false, TerrainRefusal.NotLoaded) { Reason = $"the ground around {center} did not load within {o.LoadTimeout.TotalSeconds:0.#} s" };
        if (session != world.Session) return new(false, TerrainRefusal.Failed) { Reason = WorldEnded };
        if (loadingWait && Changed(o.Owner, stamp)) return new(false, TerrainRefusal.Failed) { Reason = OwnerEnded };
        if (world.EditRaw(o.Edit) is not { } edit)
            return new(false, TerrainRefusal.Failed) { Reason = $"this game build has no terraforming kind {o.Edit}" };
        if (world.Template(TerraformTemplate) is not { } template)
            return new(false, TerrainRefusal.Failed) { Reason = RunningGame.NoNamed("template", TerraformTemplate) };
        if (!world.ArmAnswers())
        {
            stamp = Capture(o.Owner, waiting: true);
            await world.NextTick();  // the answer of a blast started before native events are on would go unseen
            if (session != world.Session) return new(false, TerrainRefusal.Failed) { Reason = WorldEnded };
            if (Changed(o.Owner, stamp)) return new(false, TerrainRefusal.Failed) { Reason = OwnerEnded };
            if (world.Unavailable() is { } gone2) return new(false, TerrainRefusal.Failed) { Reason = gone2 };
        }
        var (impact, err) = world.RunImpact(template, center, o.Owner, TerrainConfigs(radius, strength, edit));
        if (err is not null) return new(false, TerrainRefusal.Failed) { Reason = $"the terrain blast did not start: {err}" };
        var notes = "";
        var exempted = false;
        if (!o.RespectKilnZones && world.ZonesHere)
        {
            if (world.Exempt(impact, ExemptSteps) is { } exemptWhy) notes += $" (Kiln's zones could not be told to let it through: {exemptWhy})";
            else exempted = true;
        }
        if (o.Keep && world.Keep(center, radius) is { } keepWhy) notes += $" (not kept: {keepWhy})";
        var answer = await world.Answer(owner, impact, AnswerTimeout);
        if (session != world.Session)
            return new(true, TerrainRefusal.None) { Impact = impact, Reason = $"started at {center}, {radius} m; {WorldEnded}" + notes };
        if (exempted && answer is not null) world.Exempt(impact, 0);  // its one call is done: the id may be reused
        if (answer is not { } a)
            return new(true, TerrainRefusal.None) { Impact = impact, Reason = $"started at {center}, {radius} m; the game's answer was not seen" + notes };
        return a.Error switch
        {
            // the value byte is the kernel's "something changed" (lab 12-11: 1 for every crater that dug, 0 for a Flatten
            // that left the ground as it was)
            0 => new(true, TerrainRefusal.None)
            {
                Impact = impact, Confirmed = true,
                Reason = (a.Value != 0 ? $"{o.Edit} done at {center}, {radius} m" : $"{o.Edit} ran at {center}, {radius} m, but the game changed nothing there") + notes,
            },
            6 => new(false, TerrainRefusal.GamePermission)
            {
                Impact = impact, Confirmed = true, Reason = $"the game refused it: {o.Owner} may not terraform there (a base, or no permission)" + notes,
            },
            0x18 => new(false, TerrainRefusal.KilnZone)
            {
                Impact = impact, Confirmed = true, Reason = "a Kiln zone refused it inside the game's call" + notes,
            },
            _ => new(false, TerrainRefusal.Failed) { Impact = impact, Confirmed = true, Reason = $"the game's terraforming answered error {a.Error}" + notes },
        };
    }
}
