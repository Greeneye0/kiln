// SPDX-License-Identifier: MIT
// Reading the game's attributes (since 0.2.0-dev.32.37, docs/kiln/services/attributes.md):
//  - AttributeValues / Player.Attribute: any of the 307 attributes of any entity by id, through the game's registry lookup
//    (kiln.attributes, kiln-combat.dll). Server world only: the attribute components never leave the server.
//  - Player.Attributes: the game's Attributes screen, decoded from keen::ecs::NetworkPlayerAttributes (kiln.playerstate's
//    attributes_field / attributes_bytes): the only attribute data a joined client has.
using System.Buffers;
using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One attribute of an entity as the game holds it now (<see cref="AttributeValues.Read"/>,
/// <see cref="Player.Attribute"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="Attribute">The attribute.</param>
/// <param name="Value">The value: the slot after the game's formulas, so gear, skills, buffs and the Flame level are in it.</param>
/// <param name="Type">How the game stores it.</param>
/// <param name="Bits">The slot's four bytes as the game holds them.</param>
/// <param name="Group">The attribute's group root (its component's rootId).</param>
/// <param name="Slot">Its slot in the group's component.</param>
public readonly record struct AttributeValue(AttributeId Attribute, double Value, AttributeValueType Type, uint Bits, AttributeId Group, int Slot)
{
    /// <summary>The value as the game's Attributes screen shows it ("+25%", "0.5 s", "8 m/s"; <see cref="AttributeId.DisplayValue"/>).</summary>
    public string DisplayValue => Attribute.DisplayValue(Value);

    /// <summary>"Melee Critical Strike Chance: 5%".</summary>
    public override string ToString() => $"{Attribute.DisplayName}: {DisplayValue}";
}

/// <summary>What kiln.attributes says about itself (<see cref="AttributeValues.Status"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="Ready">Reads work: the game's attribute groups were read and its registry answers.</param>
/// <param name="Groups">Attribute groups read from the game.</param>
/// <param name="Attributes">Attributes in them (307 on game build 27234833).</param>
/// <param name="Detail">Why not ready; "" when ready.</param>
public sealed record AttributeValuesStatus(bool Ready, int Groups, int Attributes, string Detail);

/// <summary>
/// Any of the game's attributes (<see cref="GameAttributes"/>, all 307) of any entity, players and creatures alike, read
/// through the game's own attribute registry: the effective value, after the game's formulas (gear, skills, buffs, food and
/// the Flame level are in it). <c>AttributeValues.Read(player.Entity, GameAttributes.CritChance)</c>, or
/// <see cref="Player.Attribute"/>. Since 0.2.0-dev.32.37.
/// </summary>
/// <remarks>The server world's thread (the tick thread on a dedicated server and on a host). The game keeps its attribute
/// components on the server: a joined client gets null here, and reads <see cref="Player.Attributes"/> (the Attributes
/// screen's copy, which the game sends to every client) instead. Writes are not here: change attributes through a status, a
/// perk, a talent, an affix or gear (<c>Stat.Of</c>), so the game stacks and reverts them like its own; the pools' current
/// values have Kiln.Combat's <c>Attributes.Set</c>.</remarks>
public static unsafe class AttributeValues
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Read
        {
            public uint Size, Id, Root;
            public ushort Slot;
            public byte Type, Reserved;
            public uint Bits, Component;
            public double Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Status
        {
            public uint Size;
            public byte Ready, R1, R2, R3;
            public uint Groups, Attributes;
            public fixed byte Detail[160];
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Table
        {
            public ServiceHeader Header;
            public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
            public delegate* unmanaged[Cdecl]<uint, uint, Read*, int> ReadOne;
            public delegate* unmanaged[Cdecl]<uint, uint*, uint, Read*, uint*, int> ReadMany;
        }

        public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4;
    }

    private static Native.Table* _table;
    private static bool _looked;

    internal static Native.Table* T
    {
        get
        {
            if (_table != null || _looked) return _table;
            _looked = true;
            if (sizeof(Native.Read) != 32 || sizeof(Native.Status) != 176) return null;  // drift between this assembly and the header
            _table = Services.Get<Native.Table>("kiln.attributes", 1);
            return _table;
        }
    }

    /// <summary>True when reads work here now: kiln.attributes is loaded and a server world has read the game's attribute
    /// groups (false on a joined client). Any thread.</summary>
    [AnyThread]
    public static bool Available => Status.Ready;

    /// <summary>What kiln.attributes says about itself. Any thread.</summary>
    [AnyThread]
    public static AttributeValuesStatus Status
    {
        get
        {
            var t = T;
            if (t == null) return new AttributeValuesStatus(false, 0, 0, "kiln.attributes is not loaded (an older kiln-combat.dll)");
            Native.Status s = default;
            s.Size = (uint)sizeof(Native.Status);
            if (t->GetStatus(&s) != Native.Ok) return new AttributeValuesStatus(false, 0, 0, "kiln.attributes did not answer");
            return new AttributeValuesStatus(s.Ready != 0, (int)s.Groups, (int)s.Attributes, Marshal.PtrToStringUTF8((nint)s.Detail) ?? "");
        }
    }

    /// <summary>One attribute of an entity now; null when the entity does not carry the attribute's group (a creature
    /// without mana; on players: ThreatBonus, Durability, Fuel and ManaRechargeMod), when there is no such entity, or when
    /// reads do not work here (a joined client: <see cref="Available"/>).</summary>
    /// <exception cref="InvalidOperationException">Not on the server world's thread.</exception>
    /// <exception cref="ArgumentException">The game's registry does not know the id.</exception>
    [TickThreadOnly]
    public static AttributeValue? Read(EntityId entity, AttributeId attribute)
    {
        Game.AssertTickThread();  // the world's thread (Kiln.Analyzers' tick-thread table); kiln.attributes then wants the server's
        var t = T;
        if (t == null || attribute.IsNone || entity.IsNone) return null;
        Native.Read r = default;
        r.Size = (uint)sizeof(Native.Read);
        var rc = t->ReadOne(entity.Value, attribute.Value, &r);
        return rc switch
        {
            Native.Ok => From(in r),
            Native.WrongThread => throw new InvalidOperationException("AttributeValues.Read must run on the server world's thread (the tick thread)"),
            Native.InvalidArgument => throw new ArgumentException($"the game's attribute registry has no attribute {attribute}", nameof(attribute)),
            _ => null,
        };
    }

    /// <summary>Several attributes of one entity in one call: one entry per id, null where <see cref="Read"/> would give
    /// null or the registry does not know the id. The native side looks each group's component up once per call. Allocates
    /// the answer; <see cref="ReadMany(EntityId, ReadOnlySpan{AttributeId}, Span{AttributeValue?})"/> fills a span of yours
    /// instead (every tick, without allocating).</summary>
    /// <exception cref="InvalidOperationException">Not on the server world's thread.</exception>
    [TickThreadOnly]
    public static AttributeValue?[] ReadMany(EntityId entity, ReadOnlySpan<AttributeId> attributes)
    {
        var result = new AttributeValue?[attributes.Length];
        ReadMany(entity, attributes, result);
        return result;
    }

    /// <summary><see cref="ReadMany(EntityId, ReadOnlySpan{AttributeId})"/> into <paramref name="into"/>: entry i for
    /// attribute i, null where it could not be read. Allocates nothing (up to 64 attributes a call; more take pooled
    /// buffers). Since 0.2.0-dev.32.37.</summary>
    /// <returns>How many were read.</returns>
    /// <exception cref="ArgumentException"><paramref name="into"/> is shorter than <paramref name="attributes"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the server world's thread.</exception>
    [TickThreadOnly]
    public static int ReadMany(EntityId entity, ReadOnlySpan<AttributeId> attributes, Span<AttributeValue?> into)
    {
        Game.AssertTickThread();
        if (into.Length < attributes.Length) throw new ArgumentException("one entry per attribute", nameof(into));
        into[..attributes.Length].Clear();
        var t = T;
        if (t == null || attributes.Length == 0 || entity.IsNone) return 0;
        const int OnStack = 64;
        uint[]? idsRented = null;
        Native.Read[]? outsRented = null;
        Span<uint> ids = attributes.Length <= OnStack ? stackalloc uint[attributes.Length] : (idsRented = ArrayPool<uint>.Shared.Rent(attributes.Length));
        Span<Native.Read> outs = attributes.Length <= OnStack
            ? stackalloc Native.Read[attributes.Length]
            : (outsRented = ArrayPool<Native.Read>.Shared.Rent(attributes.Length));
        try
        {
            for (var i = 0; i < attributes.Length; i++)
            {
                ids[i] = attributes[i].Value;
                outs[i] = default;
                outs[i].Size = (uint)sizeof(Native.Read);
            }
            uint found = 0;
            int rc;
            fixed (uint* p = ids)
            fixed (Native.Read* o = outs)
                rc = t->ReadMany(entity.Value, p, (uint)attributes.Length, o, &found);
            if (rc == Native.WrongThread) throw new InvalidOperationException("AttributeValues.ReadMany must run on the server world's thread (the tick thread)");
            if (rc != Native.Ok) return 0;
            var n = 0;
            for (var i = 0; i < attributes.Length; i++)
                if (outs[i].Root != 0)
                {
                    into[i] = From(in outs[i]);
                    n++;
                }
            return n;
        }
        finally
        {
            if (idsRented is not null) ArrayPool<uint>.Shared.Return(idsRented);
            if (outsRented is not null) ArrayPool<Native.Read>.Shared.Return(outsRented);
        }
    }

    private static AttributeValue From(in Native.Read r) =>
        new(new AttributeId(r.Id), r.Value, r.Type switch { 1 => AttributeValueType.UInt32, 2 => AttributeValueType.Float32, _ => AttributeValueType.Int32 },
            r.Bits, new AttributeId(r.Root), r.Slot);
}

/// <summary>The tabs of the game's Attributes screen, and where a <see cref="AttributeRow"/> sits. Since 0.2.0-dev.32.37.</summary>
public enum AttributeTab
{
    /// <summary>The left panel: level and experience, health, mana, stamina, melee, ranged and magic damage, oxygen, time in
    /// the Shroud, body heat and the special ability.</summary>
    Overview = 0,
    /// <summary>Basics: the six primary attributes, regeneration, healing, revive, frost, wetness, movement and comfort.</summary>
    Basics = 1,
    /// <summary>Damage: critical strikes, special attacks, damage against enemy families, by weapon, by damage type.</summary>
    Damage = 2,
    /// <summary>Protection: block, parry, armour and resistances.</summary>
    Protection = 3,
    /// <summary>In the screen's data with no row of their own: the leech chances (the game never fills them), the revive state.</summary>
    Other = 4,
}

/// <summary>One row of the game's Attributes screen (<see cref="PlayerAttributeSheet"/>). Since 0.2.0-dev.32.37.</summary>
/// <param name="Key">The row's name in <see cref="PlayerAttributeSheet"/> ("CritChanceMelee").</param>
/// <param name="Label">The name players see, never null or empty: the attribute's display name (the game's screen label,
/// in its text language on a game client), else the screen's English label.</param>
/// <param name="Value">The number: the screen's value in game units (points, a factor, seconds, m/s); NaN when
/// <paramref name="IsKnown"/> is false.</param>
/// <param name="Format">How the screen shows it.</param>
/// <param name="Attribute">The attribute behind the row; <see cref="AttributeId.None"/> for a row the screen computes.</param>
/// <param name="Field">The keen::ecs::NetworkPlayerAttributes field it comes from; "" for a row that is not in it.</param>
/// <param name="Tab">The screen's tab.</param>
/// <param name="IsKnown">False when the row could not be read here: a field this game build lacks, or Block on a joined
/// client (Block is not in the screen's data).</param>
public readonly record struct AttributeRow(string Key, string Label, double Value, AttributeFormat Format, AttributeId Attribute, string Field,
    AttributeTab Tab, bool IsKnown)
{
    /// <summary>The value as the screen shows it ("+25%", "0.5 s", "4:00 min", "8 m/s"); "?" when not known.</summary>
    public string DisplayValue => IsKnown ? AttributeFormats.Display(Format, Value) : "?";

    /// <summary>"Melee Critical Strike Chance: 5%".</summary>
    public override string ToString() => $"{Label}: {DisplayValue}";
}

/// <summary>
/// Everything the game's Attributes screen shows for a player, at one moment (<see cref="Player.Attributes"/>): every row of
/// the left panel and of the Basics, Damage and Protection tabs as a typed <see cref="AttributeRow"/>, with the number in game
/// units and <see cref="AttributeRow.DisplayValue"/> formatted like the screen. Immutable: read it on any thread once you have
/// it. Since 0.2.0-dev.32.37.
/// </summary>
/// <remarks>
/// <para>The data is the game's keen::ecs::NetworkPlayerAttributes, which its program network_player_attributes fills from the
/// player's attribute components once a step on the server (and a host) and sends to every client. So it is the same on every
/// side, one step behind the server on a client, and <b>on a joined client it is all there is</b>: the attribute components
/// stay on the server, so <see cref="Player.Attribute"/> answers null there.</para>
/// <para>Encodings the game uses, undone here: percentages are sent as hundredths (1.25 as 125, capped at 655), the vitals
/// and armour as whole numbers clamped to 0..65535, the primary attributes as bytes; regeneration is the attribute times its
/// rate modifier (<c>Health_Recharge × HealthRechargeMod</c>), armour the points times their multiplier.</para>
/// <para>Rows the screen computes itself, outside this data (their formulas read in the game client's code, 27234833):
/// <see cref="FrostBuildUp"/> (<c>1 - bodyHeat / bodyHeatMax</c>) and <see cref="FrostResistanceDuration"/> (the game's frost
/// rule from frost resistance and the share of body heat left) on any side; <see cref="PassageLevel"/> (the world's Flame
/// level) on the server and a host; <see cref="Block"/>, which Kiln reads from the Block attribute on the server and a host
/// (the screen works its number out from the equipped shield's level and block quality, so the two can differ) and does not
/// know on a joined client. The screen's per-source breakdown (Intrinsic, Equipment, Food, Flame...) is not sent either; on the
/// server, the primaries' Flame-blessed part is <c>GameAttributes.Strength_Flame_Base</c> and the rest through
/// <see cref="Player.Attribute"/>.</para>
/// </remarks>
public sealed class PlayerAttributeSheet
{
    internal enum Enc : byte { Number, Hundredths, Derived, Server, Flame, FrostDuration }

    internal readonly record struct Def(string Key, AttributeTab Tab, string Field, Enc Enc, AttributeFormat Format, string? Attribute, string Label);

    // the screen's rows in its order (catalog of program network_player_attributes, docs/kiln/services/attributes.md)
    internal static readonly Def[] Defs =
    [
        new("Level", AttributeTab.Overview, "level", Enc.Number, AttributeFormat.Points, "Level", "Level"),
        new("Experience", AttributeTab.Overview, "experience", Enc.Number, AttributeFormat.Points, "Experience", "Experience"),
        new("ExperienceRequired", AttributeTab.Overview, "experienceRequired", Enc.Number, AttributeFormat.Points, "Experience_Required", "Experience Required"),
        new("Health", AttributeTab.Overview, "health", Enc.Number, AttributeFormat.Points, "Health", "Health"),
        new("HealthMax", AttributeTab.Overview, "healthMax", Enc.Number, AttributeFormat.Points, "Health_Max", "Maximum Health"),
        new("Mana", AttributeTab.Overview, "mana", Enc.Number, AttributeFormat.Points, "Mana", "Mana"),
        new("ManaMax", AttributeTab.Overview, "manaMax", Enc.Number, AttributeFormat.Points, "Mana_Max", "Maximum Mana"),
        new("Stamina", AttributeTab.Overview, "stamina", Enc.Number, AttributeFormat.Points, "Stamina", "Stamina"),
        new("StaminaMax", AttributeTab.Overview, "staminaMax", Enc.Number, AttributeFormat.Points, "Stamina_Max", "Maximum Stamina"),
        new("MeleeDamage", AttributeTab.Overview, "meleeDamageMod", Enc.Hundredths, AttributeFormat.Multiplier, "MeleeDamageMod", "Melee Damage"),
        new("RangedDamage", AttributeTab.Overview, "rangedDamageMod", Enc.Hundredths, AttributeFormat.Multiplier, "RangedDamageMod", "Ranged & Dagger Damage"),
        new("MagicDamage", AttributeTab.Overview, "magicDamageMod", Enc.Hundredths, AttributeFormat.Multiplier, "MagicDamageMod", "Magic Damage"),
        new("Oxygen", AttributeTab.Overview, "oxygen", Enc.Number, AttributeFormat.Seconds, "Oxygen", "Oxygen"),
        new("OxygenMax", AttributeTab.Overview, "oxygenMax", Enc.Number, AttributeFormat.Seconds, "Oxygen_Max", "Maximum Oxygen"),
        new("OxygenMaxReduction", AttributeTab.Overview, "oxygenMaxSubtract", Enc.Number, AttributeFormat.Seconds, "Oxygen_MaxSubstract", "Maximum Oxygen Reduction"),
        new("PassageLevel", AttributeTab.Overview, "", Enc.Flame, AttributeFormat.Points, null, "Passage Level"),
        new("ShroudTime", AttributeTab.Overview, "fogResistance", Enc.Number, AttributeFormat.Seconds, "FogResistance", "Time in the Shroud"),
        new("ShroudTimeMax", AttributeTab.Overview, "fogResistanceMax", Enc.Number, AttributeFormat.Seconds, "FogResistance_Max", "Maximum Time in the Shroud"),
        new("ShroudTimeReduction", AttributeTab.Overview, "fogResistanceMaxSubtract", Enc.Number, AttributeFormat.Seconds, "FogResistance_MaxSubstract", "Time in the Shroud Reduction"),
        new("BodyHeat", AttributeTab.Overview, "bodyHeat", Enc.Number, AttributeFormat.Points, "BodyHeat", "Body Heat"),
        new("BodyHeatMax", AttributeTab.Overview, "bodyHeatMax", Enc.Number, AttributeFormat.Points, "BodyHeat_Max", "Maximum Body Heat"),
        new("SpecialAbility", AttributeTab.Overview, "specialAbility", Enc.Number, AttributeFormat.Points, "SpecialAbility", "Special Ability Charge"),
        new("SpecialAbilityMax", AttributeTab.Overview, "specialAbilityMax", Enc.Number, AttributeFormat.Points, "SpecialAbility_Max", "Maximum Special Ability Charge"),

        new("Constitution", AttributeTab.Basics, "baseAttributes.constitution", Enc.Number, AttributeFormat.Points, "Constitution", "Constitution"),
        new("Spirit", AttributeTab.Basics, "baseAttributes.spirit", Enc.Number, AttributeFormat.Points, "Spirit", "Spirit"),
        new("Endurance", AttributeTab.Basics, "baseAttributes.endurance", Enc.Number, AttributeFormat.Points, "Endurance", "Endurance"),
        new("Strength", AttributeTab.Basics, "baseAttributes.strength", Enc.Number, AttributeFormat.Points, "Strength", "Strength"),
        new("Dexterity", AttributeTab.Basics, "baseAttributes.dexterity", Enc.Number, AttributeFormat.Points, "Dexterity", "Dexterity"),
        new("Intelligence", AttributeTab.Basics, "baseAttributes.intelligence", Enc.Number, AttributeFormat.Points, "Intelligence", "Intelligence"),
        new("HealthRegen", AttributeTab.Basics, "healthReg", Enc.Number, AttributeFormat.Points, "Health_Recharge", "Health Regeneration"),
        new("HealthRegenDelay", AttributeTab.Basics, "healthRegDelay", Enc.Number, AttributeFormat.Milliseconds, "Health_RechargeTimeout", "Health Regeneration Delay"),
        new("ManaRegen", AttributeTab.Basics, "manaReg", Enc.Number, AttributeFormat.Points, "Mana_Recharge", "Mana Regeneration"),
        new("ManaRegenDelay", AttributeTab.Basics, "manaRegDelay", Enc.Number, AttributeFormat.Milliseconds, "Mana_RechargeTimeout", "Mana Regeneration Delay"),
        new("StaminaRegen", AttributeTab.Basics, "staminaReg", Enc.Number, AttributeFormat.Points, "Stamina_Recharge", "Stamina Regeneration"),
        new("StaminaRegenDelay", AttributeTab.Basics, "staminaRegDelay", Enc.Number, AttributeFormat.Milliseconds, "Stamina_RechargeTimeout", "Stamina Regeneration Delay"),
        new("BodyHeatRegen", AttributeTab.Basics, "bodyHeatReg", Enc.Number, AttributeFormat.Points, "BodyHeat_Recharge", "Body Heat Regeneration"),
        new("BodyHeatRegenDelay", AttributeTab.Basics, "bodyHeatRegDelay", Enc.Number, AttributeFormat.Milliseconds, "BodyHeat_RechargeTimeout", "Body Heat Regeneration Delay"),
        new("Healing", AttributeTab.Basics, "healing", Enc.Hundredths, AttributeFormat.Multiplier, "HealingMod", "Healing"),
        new("ReviveDuration", AttributeTab.Basics, "reviveDuration", Enc.Number, AttributeFormat.Seconds, "Revive_Delay", "Revive Duration"),
        new("ReviveHealing", AttributeTab.Basics, "reviveHealth", Enc.Number, AttributeFormat.Percent, "Revive_Healing_Percentage", "Revive Healing"),
        new("FrostBuildUp", AttributeTab.Basics, "", Enc.Derived, AttributeFormat.Percent, null, "Frost Build-Up"),
        new("FrostResistance", AttributeTab.Basics, "freezingResistance", Enc.Number, AttributeFormat.Points, "FreezingResistance", "Frost Resistance"),
        new("FrostResistanceDuration", AttributeTab.Basics, "", Enc.FrostDuration, AttributeFormat.Seconds, null, "Frost Resistance Duration"),
        new("WetDurationReduction", AttributeTab.Basics, "wetDurationReduction", Enc.Number, AttributeFormat.Seconds, "WetDurationReduction", "Wet Duration Reduction"),
        new("NormalSpeed", AttributeTab.Basics, "movementNormal", Enc.Number, AttributeFormat.MetersPerSecond, "Movement_Run", "Normal Speed"),
        new("SprintSpeed", AttributeTab.Basics, "movementSprint", Enc.Number, AttributeFormat.MetersPerSecond, "Movement_Sprint", "Sprint Speed"),
        new("SneakSpeed", AttributeTab.Basics, "movementSneak", Enc.Number, AttributeFormat.MetersPerSecond, "Movement_Sneak", "Sneak Speed"),
        new("SwimSpeed", AttributeTab.Basics, "movementSwim", Enc.Number, AttributeFormat.MetersPerSecond, "Movement_SwimRun", "Swim Speed"),
        new("Comfort", AttributeTab.Basics, "comfortLevel", Enc.Number, AttributeFormat.Points, "Comfort", "Comfort"),
        new("ManaCost", AttributeTab.Basics, "manaCostMod", Enc.Hundredths, AttributeFormat.Multiplier, "ManaCostMod", "Mana Cost"),

        new("CritDamage", AttributeTab.Damage, "critDamageMod", Enc.Hundredths, AttributeFormat.Percent, "CritDamageMod", "Critical Strike Damage"),
        new("CritChance", AttributeTab.Damage, "critChance", Enc.Number, AttributeFormat.Percent, "CritChance", "Critical Strike Chance"),
        new("CritChanceMelee", AttributeTab.Damage, "critChanceMelee", Enc.Number, AttributeFormat.Percent, "CritChance_Adder_Melee", "Melee Critical Strike Chance"),
        new("CritChanceMagic", AttributeTab.Damage, "critChanceMagic", Enc.Number, AttributeFormat.Percent, "CritChance_Adder_Magic", "Magical Critical Strike Chance"),
        new("CritChanceRanged", AttributeTab.Damage, "critChanceRanged", Enc.Number, AttributeFormat.Percent, "CritChance_Adder_Ranged", "Ranged Critical Strike Chance"),
        new("SneakDamage", AttributeTab.Damage, "damageModSneak", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModSneak", "Sneak Attack Damage"),
        new("MercilessDamage", AttributeTab.Damage, "damageModMerciless", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModMerciless", "Merciless Attack Damage"),
        new("BackstabDamage", AttributeTab.Damage, "damageModBackstab", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModBackstab", "Backstab Damage"),
        new("SkillshotDamage", AttributeTab.Damage, "damageModSkillshot", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModSkillShot", "Skillshot Damage"),
        new("Damage", AttributeTab.Damage, "damageMod", Enc.Hundredths, AttributeFormat.Multiplier, "DamageMod", "Damage"),
        new("DamageVsMagical", AttributeTab.Damage, "magicalFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Mage", "Damage against Magical enemies"),
        new("DamageVsMelee", AttributeTab.Damage, "meleeFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Melee", "Damage against Melee enemies"),
        new("DamageVsRanged", AttributeTab.Damage, "rangedFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Ranged", "Damage against Ranged enemies"),
        new("DamageVsFlying", AttributeTab.Damage, "flyingFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Flying", "Damage against Flying enemies"),
        new("DamageVsHollow", AttributeTab.Damage, "skeletonFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Skeleton", "Damage against Hollow"),
        new("DamageVsDrak", AttributeTab.Damage, "drakFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Drak", "Damage against Drak"),
        new("DamageVsFell", AttributeTab.Damage, "foggerFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Fogger", "Damage against Fell"),
        new("DamageVsScavenger", AttributeTab.Damage, "scavengerFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Scavenger", "Damage against Scavenger"),
        new("DamageVsVukah", AttributeTab.Damage, "vukahFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Vukah", "Damage against Vukah"),
        new("DamageVsWildlife", AttributeTab.Damage, "wildbeastFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Wildlife_Wildbeast", "Damage against Wildlife"),
        new("DamageVsAncients", AttributeTab.Damage, "ancientsFoeDamage", Enc.Hundredths, AttributeFormat.Multiplier, "DamageModAgainst_Faction_Ancients", "Damage against Ancients"),
        new("OneHandedDamage", AttributeTab.Damage, "oneHandedDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Single", "One-Handed Melee Damage"),
        new("TwoHandedDamage", AttributeTab.Damage, "twoHandedDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_TwoHand", "Two-Handed Melee Damage"),
        new("GreatswordDamage", AttributeTab.Damage, "twoHandedGreatswordDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_GreatSword", "Greatsword Damage"),
        new("StaffDamage", AttributeTab.Damage, "staffDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Staff", "Staff Damage"),
        new("WandDamage", AttributeTab.Damage, "wandDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Wand", "Wand Damage"),
        new("BowDamage", AttributeTab.Damage, "bowDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Bow", "Bow Damage"),
        new("DaggerDamage", AttributeTab.Damage, "daggerDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Dagger", "Dagger Damage"),
        new("ThrowingDamage", AttributeTab.Damage, "throwableDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Throwable", "Throwing Damage"),
        new("UnarmedDamage", AttributeTab.Damage, "unarmedDamage", Enc.Hundredths, AttributeFormat.Multiplier, "WeaponCategoryDamageMod_Unarmed", "Unarmed Damage"),
        new("BluntDamage", AttributeTab.Damage, "meleeDamageBlunt", Enc.Hundredths, AttributeFormat.Multiplier, "MeleeDamageMod_Physical_Blunt", "Blunt Damage"),
        new("CuttingDamage", AttributeTab.Damage, "meleeDamageCut", Enc.Hundredths, AttributeFormat.Multiplier, "MeleeDamageMod_Physical_Cut", "Cutting Damage"),
        new("PiercingDamage", AttributeTab.Damage, "meleeDamagePierce", Enc.Hundredths, AttributeFormat.Multiplier, "MeleeDamageMod_Physical_Pierce", "Piercing Damage"),
        new("FireDamage", AttributeTab.Damage, "magicDamageFire", Enc.Hundredths, AttributeFormat.Multiplier, "MagicDamageMod_Magical_Fire", "Fire Damage"),
        new("IceDamage", AttributeTab.Damage, "magicDamageIce", Enc.Hundredths, AttributeFormat.Multiplier, "MagicDamageMod_Magical_Ice", "Ice Damage"),
        new("ShockDamage", AttributeTab.Damage, "magicDamageLightning", Enc.Hundredths, AttributeFormat.Multiplier, "MagicDamageMod_Magical_Lightning", "Shock Damage"),
        new("ShroudDamage", AttributeTab.Damage, "magicDamageFog", Enc.Hundredths, AttributeFormat.Multiplier, "MagicDamageMod_Magical_Fog", "Shroud Damage"),

        new("Block", AttributeTab.Protection, "", Enc.Server, AttributeFormat.Points, "Block", "Block"),
        new("ParryPower", AttributeTab.Protection, "parryProficiency", Enc.Hundredths, AttributeFormat.Percent, "ParryProficiency", "Parry Power"),
        new("PhysicalArmor", AttributeTab.Protection, "armorAttributes.physicalArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Physical", "Physical Armor"),
        new("PhysicalResistance", AttributeTab.Protection, "physicalBaseSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Physical", "Physical Resistance"),
        new("CuttingArmor", AttributeTab.Protection, "armorAttributes.cutArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Cut", "+ Cutting"),
        new("PiercingArmor", AttributeTab.Protection, "armorAttributes.pierceArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Pierce", "+ Piercing"),
        new("BluntArmor", AttributeTab.Protection, "armorAttributes.bluntArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Blunt", "+ Blunt"),
        new("CuttingResistance", AttributeTab.Protection, "cutSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Cut", "Cutting Resistance"),
        new("PiercingResistance", AttributeTab.Protection, "pierceSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Pierce", "Piercing Resistance"),
        new("BluntResistance", AttributeTab.Protection, "bluntSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Blunt", "Blunt Resistance"),
        new("MagicalArmor", AttributeTab.Protection, "armorAttributes.magicalArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Magical", "Magical Armor"),
        new("MagicalResistance", AttributeTab.Protection, "magicalBaseSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Magical_Base", "Magical Resistance"),
        new("FireArmor", AttributeTab.Protection, "armorAttributes.fireArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Fire", "+ Fire"),
        new("IceArmor", AttributeTab.Protection, "armorAttributes.iceArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Ice", "+ Ice"),
        new("ShockArmor", AttributeTab.Protection, "armorAttributes.lightningArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Lightning", "+ Shock"),
        new("ShroudArmor", AttributeTab.Protection, "armorAttributes.fogArmor", Enc.Number, AttributeFormat.Points, "ArmorPoints_Fog", "+ Shroud"),
        new("FireResistance", AttributeTab.Protection, "fireSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Fire", "Fire Resistance"),
        new("IceResistance", AttributeTab.Protection, "iceSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Ice", "Ice Resistance"),
        new("ShockResistance", AttributeTab.Protection, "lightningSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Lightning", "Shock Resistance"),
        new("ShroudResistance", AttributeTab.Protection, "shroudSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Fog", "Shroud Resistance"),
        new("PoisonResistance", AttributeTab.Protection, "poisonSusceptibility", Enc.Hundredths, AttributeFormat.Susceptibility, "DamageSusceptibility_Poison", "Poison Resistance"),
        new("PhysicalBlowthrough", AttributeTab.Protection, "armorAttributes.physicalBlowthrough", Enc.Number, AttributeFormat.Percent, "Armor_Physical_Blowthrough", "Physical Armor Blowthrough"),
        new("MagicalBlowthrough", AttributeTab.Protection, "armorAttributes.magicalBlowthrough", Enc.Number, AttributeFormat.Percent, "Armor_Magical_Blowthrough", "Magical Armor Blowthrough"),

        new("LifeLeech", AttributeTab.Other, "lifeSteal", Enc.Number, AttributeFormat.Number, null, "Life Leech"),
        new("ManaLeech", AttributeTab.Other, "manaSteal", Enc.Number, AttributeFormat.Number, null, "Mana Leech"),
        new("StaminaLeech", AttributeTab.Other, "staminaSteal", Enc.Number, AttributeFormat.Number, null, "Stamina Leech"),
        new("ReviveState", AttributeTab.Other, "revivieData.state", Enc.Number, AttributeFormat.Number, null, "Revive State"),
        new("ReviveTime", AttributeTab.Other, "revivieData.duration", Enc.Number, AttributeFormat.Seconds, null, "Revive Time"),
        new("ReviveTimeLeft", AttributeTab.Other, "revivieData.left", Enc.Number, AttributeFormat.Seconds, null, "Revive Time Left"),
    ];

    /// <summary>A field of the component on this build: where, how wide, and its reflected kind (KILN_TYPE_*).</summary>
    internal readonly record struct Slot(int Offset, int Width, int Kind);

    private static readonly FrozenDictionary<string, int> DefIndex = Defs.Select((d, i) => (d.Key, i)).ToFrozenDictionary(x => x.Key, x => x.i);

    /// <summary>Each row's attribute (<see cref="Defs"/>' names resolved once).</summary>
    private static readonly AttributeId[] DefAttributes =
        [.. Defs.Select(d => d.Attribute is null ? AttributeId.None : GameAttributes.Find(d.Attribute)?.Id ?? AttributeId.None)];

    private readonly AttributeRow[] _rows;
    private readonly byte[] _bytes;
    private readonly IReadOnlyDictionary<string, Slot> _layout;

    private PlayerAttributeSheet(EntityId player, PlayerStateOrigin origin, AttributeRow[] rows, byte[] bytes, IReadOnlyDictionary<string, Slot> layout)
    {
        Player = player;
        Origin = origin;
        _rows = rows;
        _bytes = bytes;
        _layout = layout;
    }

    /// <summary>The game's frost rule (client 27234833 0xeb16f0): a frost resistance of <c>r</c> lasts
    /// <c>((r + 1) × Factor - Offset) × BodyHeatFactor</c> seconds of cold from full body heat. Factor and Offset are the balancing
    /// table's freezeDurationFactor and freezeDurationOffset (95 and 75 on 27234833), BodyHeatFactor the world setting
    /// playerBodyHeatFactor (1 on the game's presets).</summary>
    internal readonly record struct FreezeRule(double Factor, double Offset, double BodyHeatFactor)
    {
        /// <summary>Seconds of cold a frost resistance lasts from full body heat.</summary>
        public double Seconds(double frostResistance) => ((frostResistance + 1) * Factor - Offset) * BodyHeatFactor;
    }

    /// <summary>Decodes the component's bytes by the build's field layout (field name to offset, width and kind). Pure: the
    /// tests feed it a captured layout and what lies outside the component: <paramref name="block"/> (the Block attribute where
    /// it could be read: the server), <paramref name="flameLevel"/> (the world's Flame level, the Passage Level row) and
    /// <paramref name="freeze"/> (the frost rule behind Frost Resistance Duration).</summary>
    internal static PlayerAttributeSheet Decode(EntityId player, PlayerStateOrigin origin, IReadOnlyDictionary<string, Slot> layout, byte[] bytes,
        double? block = null, int? flameLevel = null, FreezeRule? freeze = null)
    {
        var rows = new AttributeRow[Defs.Length];
        for (var i = 0; i < Defs.Length; i++)
        {
            var d = Defs[i];
            var attribute = DefAttributes[i];
            var label = attribute.IsNone ? d.Label : attribute.DisplayName;
            double? v = d.Enc switch
            {
                Enc.Number => Read(layout, bytes, d.Field),
                Enc.Hundredths => Read(layout, bytes, d.Field) / 100.0,
                Enc.Server => block,
                Enc.Flame => flameLevel,
                Enc.FrostDuration => FrostDurationOf(layout, bytes, freeze),
                _ => FrostBuildUpOf(layout, bytes),
            };
            rows[i] = new AttributeRow(d.Key, label, v ?? double.NaN, d.Format, attribute, d.Field, d.Tab, v is not null);
        }
        return new PlayerAttributeSheet(player, origin, rows, bytes, layout);
    }

    // Frost Build-Up, as the screen computes it (client 27234833 0xd36da8..0xd36e1d): 1 - bodyHeat / bodyHeatMax, 1 (100%) when
    // the maximum is 0.
    private static double? FrostBuildUpOf(IReadOnlyDictionary<string, Slot> layout, byte[] bytes)
    {
        var heat = Read(layout, bytes, "bodyHeat");
        var max = Read(layout, bytes, "bodyHeatMax");
        if (heat is not { } h || max is not { } m) return null;
        return m > 0 ? Math.Clamp(1 - h / m, 0, 1) : 1;
    }

    // Frost Resistance Duration, as the screen computes it (client 27234833: the HUD's freezing widget 0xdb6020 caches it for the
    // row 0xd36f1b): the frost rule's seconds for freezingResistance, times bodyHeat / bodyHeatMax (1 when the maximum is 0),
    // truncated to whole seconds.
    private static double? FrostDurationOf(IReadOnlyDictionary<string, Slot> layout, byte[] bytes, FreezeRule? freeze)
    {
        var resistance = Read(layout, bytes, "freezingResistance");
        var heat = Read(layout, bytes, "bodyHeat");
        var max = Read(layout, bytes, "bodyHeatMax");
        if (freeze is not { } rule || resistance is not { } r || heat is not { } h || max is not { } m) return null;
        return Math.Max(0, Math.Truncate(rule.Seconds(r) * (m > 0 ? h / m : 1)));
    }

    /// <summary>One field as a number by its reflected kind; null when the build has no such field or it is outside the bytes.</summary>
    internal static double? Read(IReadOnlyDictionary<string, Slot> layout, ReadOnlySpan<byte> bytes, string field)
    {
        if (field.Length == 0 || !layout.TryGetValue(field, out var s) || s.Offset < 0 || s.Width <= 0 || s.Offset + s.Width > bytes.Length) return null;
        var b = bytes.Slice(s.Offset, s.Width);
        switch (s.Kind)
        {
            case KindF32 when s.Width == 4: return BitConverter.ToSingle(b);
            case KindF64 when s.Width == 8: return BitConverter.ToDouble(b);
            case KindS8: return (sbyte)b[0];
            case KindS16 when s.Width == 2: return BitConverter.ToInt16(b);
            case KindS32 when s.Width == 4: return BitConverter.ToInt32(b);
            case KindS64 when s.Width == 8: return BitConverter.ToInt64(b);
        }
        switch (s.Width)
        {
            case 1: return b[0];
            case 2: return BitConverter.ToUInt16(b);
            case 4: return BitConverter.ToUInt32(b);
            case 8: return BitConverter.ToUInt64(b);
            default: return null;
        }
    }

    // kiln_types.h KILN_TYPE_* (the reflected kinds; the unsigned and enum kinds read by width)
    internal const int KindS8 = 3, KindS16 = 5, KindS32 = 7, KindS64 = 9, KindF32 = 10, KindF64 = 11;

    /// <summary>The player.</summary>
    public EntityId Player { get; }

    /// <summary>Where it was read: <see cref="PlayerStateOrigin.Server"/> (a dedicated server or a host: the server's own
    /// component) or <see cref="PlayerStateOrigin.Replicated"/> (a joined client: the copy the server sent).</summary>
    public PlayerStateOrigin Origin { get; }

    /// <summary>Every row, in the screen's order (tab by tab; <see cref="AttributeTab.Other"/> last).</summary>
    public IReadOnlyList<AttributeRow> Rows => _rows;

    /// <summary>The rows of one tab, in the screen's order.</summary>
    public IEnumerable<AttributeRow> RowsOf(AttributeTab tab) => _rows.Where(r => r.Tab == tab);

    /// <summary>A row by its key (a property's name: "CritChanceMelee"), any case; null for no such row.</summary>
    public AttributeRow? Row(string key)
    {
        foreach (var r in _rows)
            if (string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase)) return r;
        return null;
    }

    /// <summary>The row of an attribute the screen shows (<c>sheet.Row(GameAttributes.CritChance_Adder_Melee)</c>); null when no row
    /// shows it.</summary>
    public AttributeRow? Row(AttributeId attribute)
    {
        foreach (var r in _rows)
            if (r.Attribute == attribute && !attribute.IsNone) return r;
        return null;
    }

    /// <summary>Any field of keen::ecs::NetworkPlayerAttributes by the game's name (<c>"healthReg"</c>,
    /// <c>"armorAttributes.physicalArmor"</c>), as the game stores it (a percentage in hundredths, a bool as 0 or 1); null when this
    /// build has no such field. <see cref="FieldNames"/> lists them.</summary>
    public double? Field(string name) => Read(_layout, _bytes, name);

    /// <summary>The names of the component's fields on this build (118 on game build 27234833).</summary>
    public IEnumerable<string> FieldNames => _layout.Keys;

    private AttributeRow R(string key) => _rows[DefIndex[key]];

    /// <summary>"Level 12, Health 340/400, ...": the left panel in one line.</summary>
    public override string ToString() => string.Join(", ", RowsOf(AttributeTab.Overview).Select(r => r.ToString()));

    // ---- the left panel
    /// <summary>The level.</summary>
    public AttributeRow Level => R(nameof(Level));
    /// <summary>Experience toward the next level.</summary>
    public AttributeRow Experience => R(nameof(Experience));
    /// <summary>Experience the next level needs.</summary>
    public AttributeRow ExperienceRequired => R(nameof(ExperienceRequired));
    /// <summary>Health.</summary>
    public AttributeRow Health => R(nameof(Health));
    /// <summary>Maximum health.</summary>
    public AttributeRow HealthMax => R(nameof(HealthMax));
    /// <summary>Mana.</summary>
    public AttributeRow Mana => R(nameof(Mana));
    /// <summary>Maximum mana.</summary>
    public AttributeRow ManaMax => R(nameof(ManaMax));
    /// <summary>Stamina.</summary>
    public AttributeRow Stamina => R(nameof(Stamina));
    /// <summary>Maximum stamina.</summary>
    public AttributeRow StaminaMax => R(nameof(StaminaMax));
    /// <summary>Melee damage, a factor (1.25 shows "+25%").</summary>
    public AttributeRow MeleeDamage => R(nameof(MeleeDamage));
    /// <summary>Ranged and dagger damage, a factor.</summary>
    public AttributeRow RangedDamage => R(nameof(RangedDamage));
    /// <summary>Magic damage, a factor.</summary>
    public AttributeRow MagicDamage => R(nameof(MagicDamage));
    /// <summary>Oxygen left, in seconds.</summary>
    public AttributeRow Oxygen => R(nameof(Oxygen));
    /// <summary>Maximum oxygen, in seconds.</summary>
    public AttributeRow OxygenMax => R(nameof(OxygenMax));
    /// <summary>What lowers the maximum oxygen, in seconds.</summary>
    public AttributeRow OxygenMaxReduction => R(nameof(OxygenMaxReduction));
    /// <summary>Time left in the Shroud, in seconds (the game's FogResistance).</summary>
    public AttributeRow ShroudTime => R(nameof(ShroudTime));
    /// <summary>Passage Level, the level of the Shroud the player can enter: the world's Flame level (the screen shows the
    /// Mother Flame's level here; the game client reads it from its copy of the world's progress, not from this component). Known
    /// on the server and a host (the world's keen::ecs::NetworkServerProgress); not known on a joined client, where Kiln has no
    /// lookup of the world's progress entity yet. Since 0.2.0-dev.32.37.</summary>
    public AttributeRow PassageLevel => R(nameof(PassageLevel));
    /// <summary>The longest time in the Shroud, in seconds.</summary>
    public AttributeRow ShroudTimeMax => R(nameof(ShroudTimeMax));
    /// <summary>What lowers the longest time in the Shroud, in seconds.</summary>
    public AttributeRow ShroudTimeReduction => R(nameof(ShroudTimeReduction));
    /// <summary>Body heat.</summary>
    public AttributeRow BodyHeat => R(nameof(BodyHeat));
    /// <summary>Maximum body heat.</summary>
    public AttributeRow BodyHeatMax => R(nameof(BodyHeatMax));
    /// <summary>The special ability's charge.</summary>
    public AttributeRow SpecialAbility => R(nameof(SpecialAbility));
    /// <summary>The special ability's full charge.</summary>
    public AttributeRow SpecialAbilityMax => R(nameof(SpecialAbilityMax));

    // ---- Basics
    /// <summary>Constitution: personal points plus the Flame blessing.</summary>
    public AttributeRow Constitution => R(nameof(Constitution));
    /// <summary>Spirit: personal points plus the Flame blessing.</summary>
    public AttributeRow Spirit => R(nameof(Spirit));
    /// <summary>Endurance: personal points plus the Flame blessing.</summary>
    public AttributeRow Endurance => R(nameof(Endurance));
    /// <summary>Strength: personal points plus the Flame blessing.</summary>
    public AttributeRow Strength => R(nameof(Strength));
    /// <summary>Dexterity: personal points plus the Flame blessing.</summary>
    public AttributeRow Dexterity => R(nameof(Dexterity));
    /// <summary>Intelligence: personal points plus the Flame blessing.</summary>
    public AttributeRow Intelligence => R(nameof(Intelligence));
    /// <summary>Health regeneration: points every 5 seconds (Health_Recharge × HealthRechargeMod).</summary>
    public AttributeRow HealthRegen => R(nameof(HealthRegen));
    /// <summary>Health regeneration delay, in milliseconds.</summary>
    public AttributeRow HealthRegenDelay => R(nameof(HealthRegenDelay));
    /// <summary>Mana regeneration: points every 5 seconds (Mana_Recharge; ManaRechargeMod is not on players, so it counts as 1).</summary>
    public AttributeRow ManaRegen => R(nameof(ManaRegen));
    /// <summary>Mana regeneration delay, in milliseconds.</summary>
    public AttributeRow ManaRegenDelay => R(nameof(ManaRegenDelay));
    /// <summary>Stamina regeneration: points every 5 seconds (Stamina_Recharge × StaminaRechargeMod).</summary>
    public AttributeRow StaminaRegen => R(nameof(StaminaRegen));
    /// <summary>Stamina regeneration delay, in milliseconds.</summary>
    public AttributeRow StaminaRegenDelay => R(nameof(StaminaRegenDelay));
    /// <summary>Body heat regeneration, per second.</summary>
    public AttributeRow BodyHeatRegen => R(nameof(BodyHeatRegen));
    /// <summary>Body heat regeneration delay, in milliseconds.</summary>
    public AttributeRow BodyHeatRegenDelay => R(nameof(BodyHeatRegenDelay));
    /// <summary>Healing, a factor.</summary>
    public AttributeRow Healing => R(nameof(Healing));
    /// <summary>How long reviving an ally takes, in seconds.</summary>
    public AttributeRow ReviveDuration => R(nameof(ReviveDuration));
    /// <summary>The share of health a revived ally gets.</summary>
    public AttributeRow ReviveHealing => R(nameof(ReviveHealing));
    /// <summary>Frost build-up, how close hypothermia is (0 to 1; 1 is hypothermia): <c>1 - bodyHeat / bodyHeatMax</c>, computed
    /// the way the game's screen computes it (the formula was read in the game client's code: it is not in the screen's data),
    /// 1 when the maximum is 0. Any side.</summary>
    public AttributeRow FrostBuildUp => R(nameof(FrostBuildUp));
    /// <summary>Frost resistance.</summary>
    public AttributeRow FrostResistance => R(nameof(FrostResistance));
    /// <summary>Frost Resistance Duration: the seconds of cold left before hypothermia, computed as the game's screen computes it
    /// (it is not in the screen's data): <c>((FrostResistance + 1) × freezeDurationFactor - freezeDurationOffset) ×
    /// playerBodyHeatFactor × bodyHeat / bodyHeatMax</c>, whole seconds. The factors are the game's balancing table's (95 and 75 on
    /// 27234833: resistance 0 lasts 20 s, 1 lasts 115 s); playerBodyHeatFactor is the world's setting where Kiln reads it (the
    /// server and a host), else 1 (the game's presets; a joined client of a world with another setting shows its own number).
    /// Like the screen it scales by the share of body heat left, which is the real time left only at the base maximum of 10000.
    /// Not known when the balancing table could not be read. Since 0.2.0-dev.32.37.</summary>
    public AttributeRow FrostResistanceDuration => R(nameof(FrostResistanceDuration));
    /// <summary>Wet duration reduction, in seconds.</summary>
    public AttributeRow WetDurationReduction => R(nameof(WetDurationReduction));
    /// <summary>Normal (running) speed, metres per second.</summary>
    public AttributeRow NormalSpeed => R(nameof(NormalSpeed));
    /// <summary>Sprint speed, metres per second.</summary>
    public AttributeRow SprintSpeed => R(nameof(SprintSpeed));
    /// <summary>Sneak speed, metres per second.</summary>
    public AttributeRow SneakSpeed => R(nameof(SneakSpeed));
    /// <summary>Swim speed, metres per second.</summary>
    public AttributeRow SwimSpeed => R(nameof(SwimSpeed));
    /// <summary>The comfort level (rested duration bonus).</summary>
    public AttributeRow Comfort => R(nameof(Comfort));
    /// <summary>Mana cost, a factor (0.9 shows "-10%").</summary>
    public AttributeRow ManaCost => R(nameof(ManaCost));

    // ---- Damage
    /// <summary>Critical strike damage (1.5 shows "150%").</summary>
    public AttributeRow CritDamage => R(nameof(CritDamage));
    /// <summary>Critical strike chance with any weapon (capped at 75%).</summary>
    public AttributeRow CritChance => R(nameof(CritChance));
    /// <summary>Extra critical strike chance with melee weapons.</summary>
    public AttributeRow CritChanceMelee => R(nameof(CritChanceMelee));
    /// <summary>Extra critical strike chance with wands and staves.</summary>
    public AttributeRow CritChanceMagic => R(nameof(CritChanceMagic));
    /// <summary>Extra critical strike chance with bows.</summary>
    public AttributeRow CritChanceRanged => R(nameof(CritChanceRanged));
    /// <summary>Sneak attack damage, a factor.</summary>
    public AttributeRow SneakDamage => R(nameof(SneakDamage));
    /// <summary>Merciless attack damage, a factor.</summary>
    public AttributeRow MercilessDamage => R(nameof(MercilessDamage));
    /// <summary>Backstab damage, a factor.</summary>
    public AttributeRow BackstabDamage => R(nameof(BackstabDamage));
    /// <summary>Skillshot damage, a factor.</summary>
    public AttributeRow SkillshotDamage => R(nameof(SkillshotDamage));
    /// <summary>The general damage factor (DamageMod; no row of its own on the screen).</summary>
    public AttributeRow Damage => R(nameof(Damage));
    /// <summary>Damage against magical enemies, a factor.</summary>
    public AttributeRow DamageVsMagical => R(nameof(DamageVsMagical));
    /// <summary>Damage against melee enemies, a factor.</summary>
    public AttributeRow DamageVsMelee => R(nameof(DamageVsMelee));
    /// <summary>Damage against ranged enemies, a factor.</summary>
    public AttributeRow DamageVsRanged => R(nameof(DamageVsRanged));
    /// <summary>Damage against flying enemies, a factor.</summary>
    public AttributeRow DamageVsFlying => R(nameof(DamageVsFlying));
    /// <summary>Damage against the Hollow, a factor.</summary>
    public AttributeRow DamageVsHollow => R(nameof(DamageVsHollow));
    /// <summary>Damage against the Drak, a factor.</summary>
    public AttributeRow DamageVsDrak => R(nameof(DamageVsDrak));
    /// <summary>Damage against the Fell, a factor.</summary>
    public AttributeRow DamageVsFell => R(nameof(DamageVsFell));
    /// <summary>Damage against Scavengers, a factor.</summary>
    public AttributeRow DamageVsScavenger => R(nameof(DamageVsScavenger));
    /// <summary>Damage against the Vukah, a factor.</summary>
    public AttributeRow DamageVsVukah => R(nameof(DamageVsVukah));
    /// <summary>Damage against wildlife, a factor.</summary>
    public AttributeRow DamageVsWildlife => R(nameof(DamageVsWildlife));
    /// <summary>Damage against the Ancients, a factor (sent, but the screen has no row for it).</summary>
    public AttributeRow DamageVsAncients => R(nameof(DamageVsAncients));
    /// <summary>One-handed melee damage, a factor.</summary>
    public AttributeRow OneHandedDamage => R(nameof(OneHandedDamage));
    /// <summary>Two-handed melee damage, a factor.</summary>
    public AttributeRow TwoHandedDamage => R(nameof(TwoHandedDamage));
    /// <summary>Greatsword damage, a factor.</summary>
    public AttributeRow GreatswordDamage => R(nameof(GreatswordDamage));
    /// <summary>Staff damage, a factor.</summary>
    public AttributeRow StaffDamage => R(nameof(StaffDamage));
    /// <summary>Wand damage, a factor.</summary>
    public AttributeRow WandDamage => R(nameof(WandDamage));
    /// <summary>Bow damage, a factor.</summary>
    public AttributeRow BowDamage => R(nameof(BowDamage));
    /// <summary>Dagger damage, a factor.</summary>
    public AttributeRow DaggerDamage => R(nameof(DaggerDamage));
    /// <summary>Throwing damage, a factor.</summary>
    public AttributeRow ThrowingDamage => R(nameof(ThrowingDamage));
    /// <summary>Unarmed damage, a factor.</summary>
    public AttributeRow UnarmedDamage => R(nameof(UnarmedDamage));
    /// <summary>Blunt damage, a factor.</summary>
    public AttributeRow BluntDamage => R(nameof(BluntDamage));
    /// <summary>Cutting damage, a factor.</summary>
    public AttributeRow CuttingDamage => R(nameof(CuttingDamage));
    /// <summary>Piercing damage, a factor.</summary>
    public AttributeRow PiercingDamage => R(nameof(PiercingDamage));
    /// <summary>Fire damage, a factor.</summary>
    public AttributeRow FireDamage => R(nameof(FireDamage));
    /// <summary>Ice damage, a factor.</summary>
    public AttributeRow IceDamage => R(nameof(IceDamage));
    /// <summary>Shock damage, a factor.</summary>
    public AttributeRow ShockDamage => R(nameof(ShockDamage));
    /// <summary>Shroud damage, a factor.</summary>
    public AttributeRow ShroudDamage => R(nameof(ShroudDamage));

    // ---- Protection
    /// <summary>Block: the Block attribute (what gear and perks add) on the server and a host; not known on a joined client. Not in
    /// the screen's data: the screen works its own Block number out from the equipped shield's item level and block quality
    /// (and the balancing table), so it can differ from the attribute.</summary>
    public AttributeRow Block => R(nameof(Block));
    /// <summary>Parry power.</summary>
    public AttributeRow ParryPower => R(nameof(ParryPower));
    /// <summary>Physical armour (points × the physical armour multiplier).</summary>
    public AttributeRow PhysicalArmor => R(nameof(PhysicalArmor));
    /// <summary>Physical resistance: damage taken as a factor (0.8 shows "20%").</summary>
    public AttributeRow PhysicalResistance => R(nameof(PhysicalResistance));
    /// <summary>Extra armour against cutting damage.</summary>
    public AttributeRow CuttingArmor => R(nameof(CuttingArmor));
    /// <summary>Extra armour against piercing damage.</summary>
    public AttributeRow PiercingArmor => R(nameof(PiercingArmor));
    /// <summary>Extra armour against blunt damage.</summary>
    public AttributeRow BluntArmor => R(nameof(BluntArmor));
    /// <summary>Cutting resistance: damage taken as a factor.</summary>
    public AttributeRow CuttingResistance => R(nameof(CuttingResistance));
    /// <summary>Piercing resistance: damage taken as a factor.</summary>
    public AttributeRow PiercingResistance => R(nameof(PiercingResistance));
    /// <summary>Blunt resistance: damage taken as a factor.</summary>
    public AttributeRow BluntResistance => R(nameof(BluntResistance));
    /// <summary>Magical armour (points × the magical armour multiplier).</summary>
    public AttributeRow MagicalArmor => R(nameof(MagicalArmor));
    /// <summary>Magical resistance: damage taken as a factor.</summary>
    public AttributeRow MagicalResistance => R(nameof(MagicalResistance));
    /// <summary>Extra armour against fire.</summary>
    public AttributeRow FireArmor => R(nameof(FireArmor));
    /// <summary>Extra armour against ice.</summary>
    public AttributeRow IceArmor => R(nameof(IceArmor));
    /// <summary>Extra armour against shock.</summary>
    public AttributeRow ShockArmor => R(nameof(ShockArmor));
    /// <summary>Extra armour against the Shroud.</summary>
    public AttributeRow ShroudArmor => R(nameof(ShroudArmor));
    /// <summary>Fire resistance: damage taken as a factor.</summary>
    public AttributeRow FireResistance => R(nameof(FireResistance));
    /// <summary>Ice resistance: damage taken as a factor.</summary>
    public AttributeRow IceResistance => R(nameof(IceResistance));
    /// <summary>Shock resistance: damage taken as a factor.</summary>
    public AttributeRow ShockResistance => R(nameof(ShockResistance));
    /// <summary>Shroud resistance: damage taken as a factor.</summary>
    public AttributeRow ShroudResistance => R(nameof(ShroudResistance));
    /// <summary>Poison resistance: damage taken as a factor.</summary>
    public AttributeRow PoisonResistance => R(nameof(PoisonResistance));
    /// <summary>The share of physical damage that goes through armour.</summary>
    public AttributeRow PhysicalBlowthrough => R(nameof(PhysicalBlowthrough));
    /// <summary>The share of magical damage that goes through armour.</summary>
    public AttributeRow MagicalBlowthrough => R(nameof(MagicalBlowthrough));

    // ---- in the data, no row
    /// <summary>Life leech chance: the screen has the row's text, but the game never fills the field (always 0).</summary>
    public AttributeRow LifeLeech => R(nameof(LifeLeech));
    /// <summary>Mana leech chance: never filled by the game (always 0).</summary>
    public AttributeRow ManaLeech => R(nameof(ManaLeech));
    /// <summary>Stamina leech chance: never filled by the game (always 0).</summary>
    public AttributeRow StaminaLeech => R(nameof(StaminaLeech));
    /// <summary>The revive state (the game's ReviveState value; PlayerStateId.Revive* name them).</summary>
    public AttributeRow ReviveState => R(nameof(ReviveState));
    /// <summary>How long the running revive takes, in seconds.</summary>
    public AttributeRow ReviveTime => R(nameof(ReviveTime));
    /// <summary>How long the running revive has left, in seconds.</summary>
    public AttributeRow ReviveTimeLeft => R(nameof(ReviveTimeLeft));

    // ---- reading -----------------------------------------------------------------------------------------------------

    private static IReadOnlyDictionary<string, Slot>? _gameLayout;

    /// <summary>The component's layout on the running build (kiln.playerstate's attributes_field), read once.</summary>
    internal static unsafe IReadOnlyDictionary<string, Slot>? GameLayout()
    {
        if (_gameLayout is { } known) return known;
        var t = PlayerStates.T;
        if (t == null || !PlayerStates.Native.Has(t, &t->AttributesBytes) || t->AttributesField == null || t->AttributesBytes == null) return null;
        var map = new Dictionary<string, Slot>(StringComparer.Ordinal);
        for (uint i = 0; i < 1024; i++)
        {
            PlayerStates.Native.AttrField f = default;
            f.Size = (uint)sizeof(PlayerStates.Native.AttrField);
            if (t->AttributesField(i, &f) != PlayerStates.Native.Ok) break;
            var name = Marshal.PtrToStringUTF8((nint)f.Name);
            if (!string.IsNullOrEmpty(name)) map[name] = new Slot((int)f.Offset, (int)f.Width, (int)f.Kind);
        }
        if (map.Count == 0) return null;
        var frozen = map.ToFrozenDictionary(StringComparer.Ordinal);
        Interlocked.CompareExchange(ref _gameLayout, frozen, null);
        return _gameLayout;
    }

    /// <summary>Reads a player's sheet now (the world's thread); null when the entity has no Attributes screen component or
    /// kiln.playerstate cannot read it on this build.</summary>
    internal static unsafe PlayerAttributeSheet? ReadNow(EntityId player)
    {
        Game.AssertTickThread();  // the world's thread: the tick thread on a server or host, the main thread on a joined client
        var layout = GameLayout();
        if (layout is null || player.IsNone) return null;
        var t = PlayerStates.T;
        Span<byte> scratch = stackalloc byte[512];  // the component is 256 bytes on 27234833: one copy, then one array of its size
        byte[]? bytes = null;
        uint size = 0, world = 0;
        int rc;
        fixed (byte* b = scratch) rc = t->AttributesBytes(player.Value, b, (uint)scratch.Length, &size, &world);
        if (rc == PlayerStates.Native.BufferTooSmall && size is > 0 and <= 65536)
        {
            bytes = new byte[size];
            fixed (byte* b = bytes) rc = t->AttributesBytes(player.Value, b, (uint)bytes.Length, &size, &world);
        }
        if (rc == PlayerStates.Native.WrongThread)
            throw new InvalidOperationException("Player.Attributes must run on the world's thread (the tick thread on a server or host, the main thread on a joined client)");
        if (rc != PlayerStates.Native.Ok) return null;
        bytes ??= scratch[..(int)Math.Min(size, (uint)scratch.Length)].ToArray();
        if (size < bytes.Length) Array.Resize(ref bytes, (int)size);
        double? block = null;
        int? flame = null;
        double heatFactor = 1;
        if (world == 0)
        {
            if (AttributeValues.T != null)
                try
                {
                    block = AttributeValues.Read(player, GameAttributes.Block)?.Value;
                }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException)
                {
                    // Block stays unknown
                }
            flame = WorldFacts.FlameLevel();
            heatFactor = WorldFacts.BodyHeatFactor() ?? 1;
        }
        var freeze = WorldFacts.Freeze() is { } f ? new FreezeRule(f.Factor, f.Offset, heatFactor) : (FreezeRule?)null;
        return Decode(player, world == 0 ? PlayerStateOrigin.Server : PlayerStateOrigin.Replicated, layout, bytes, block, flame, freeze);
    }
}

/// <summary>What the Attributes screen shows that is not a player's: the world's Flame level, the world's body heat setting and
/// the balancing table's frost factors (docs/kiln/services/attributes.md). The server world's lookups go through kiln.world
/// (find once, then the entity's component), on the server world's thread only.</summary>
internal static unsafe class WorldFacts
{
    private static readonly uint ProgressHash = Hash("keen::ecs::NetworkServerProgress"), SettingsHash = Hash("keen::ecs::GameSettings");
    private static EntityId _progress, _settings;       // the server world's thread only
    private static long _progressRetry, _settingsRetry;  // after a find that found none: not before this (ms; a find scans)
    private static Tuple<double, double>? _freeze;        // any world's thread (a host has two): set once, read whole
    private static int _freezeTries;

    private static uint Hash(string name) => AttributeGuids.Fnv(System.Text.Encoding.ASCII.GetBytes(name));

    /// <summary>The world's Flame level: NetworkServerProgress.level of the world's progress entity; null where it cannot be read
    /// (a joined client, before the world runs, a build without the field).</summary>
    internal static int? FlameLevel()
    {
        var p = One(ProgressHash, ref _progress, ref _progressRetry, out var size);
        return p == null ? null : Field(p, size, "keen::ecs::NetworkServerProgress", "level") is { } v ? (int)v : null;
    }

    /// <summary>The world setting playerBodyHeatFactor (keen::ecs::GameSettings); null where it cannot be read.</summary>
    internal static double? BodyHeatFactor()
    {
        var p = One(SettingsHash, ref _settings, ref _settingsRetry, out var size);
        return p == null ? null : Field(p, size, "keen::ecs::GameSettings", "playerBodyHeatFactor") is { } v && v > 0 ? v : null;
    }

    /// <summary>The balancing table's freezeDurationFactor and freezeDurationOffset, read once (they change only with a
    /// restart); null when the table cannot be read here.</summary>
    internal static (double Factor, double Offset)? Freeze()
    {
        if (Volatile.Read(ref _freeze) is { } known) return (known.Item1, known.Item2);
        if (Interlocked.Increment(ref _freezeTries) > 3) return null;
        try
        {
            if (!ReflectedResources.Available) return null;
            var table = ReflectedResources.All("keen::BalancingTable").FirstOrDefault();
            if (table is null) return null;
            var factor = table.Get<double>("freezeDurationFactor");
            var offset = table.Get<double>("freezeDurationOffset");
            if (double.IsFinite(factor) && double.IsFinite(offset) && factor > 0) Volatile.Write(ref _freeze, Tuple.Create(factor, offset));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or KilnUnavailableException)
        {
            // stays unknown; tried again on the next sheets, three times at most
        }
        return Volatile.Read(ref _freeze) is { } read ? (read.Item1, read.Item2) : null;
    }

    // the component of the one entity that carries it in the server world: the cached entity's, else found (a scan of the
    // world's entities: after one that found none, not again for 10 s)
    private static byte* One(uint hash, ref EntityId cached, ref long retry, out uint size)
    {
        size = 0;
        var w = ReflectedValue.World;  // kiln.world's server-world table (Kiln.Api's component reads use it too)
        if (w == null || w->Header.Size < (uint)sizeof(WorldPrefix) || w->Find == null || w->Component == null) return null;
        uint sz = 0;
        if (!cached.IsNone && w->Component(cached.Value, hash, &sz) is var known && known != null)
        {
            size = sz;
            return (byte*)known;
        }
        cached = EntityId.None;
        var now = Environment.TickCount64;
        if (now < retry) return null;
        var found = stackalloc uint[4];
        uint count = 0;
        if (w->Find(hash, found, 4, &count) != 0 || count == 0)
        {
            retry = now + 10_000;
            return null;
        }
        var p = w->Component(found[0], hash, &sz);
        if (p == null) return null;
        cached = new EntityId(found[0]);
        size = sz;
        return (byte*)p;
    }

    // a number field of a component by the game's reflection (its offset and width on this build)
    private static double? Field(byte* p, uint size, string type, string field)
    {
        if (!GameTypes.Available || GameTypes.Find(type)?.Field(field) is not { } f || f.Offset < 0) return null;
        var t = f.Type.Resolved;  // keen::uint16 and keen::float32 are typedefs
        if ((uint)f.Offset + (uint)t.Size > size) return null;
        var at = p + f.Offset;
        return t.Kind switch
        {
            GameTypeKind.F32 => *(float*)at,
            GameTypeKind.U8 => *at,
            GameTypeKind.U16 => *(ushort*)at,
            GameTypeKind.S16 => *(short*)at,
            GameTypeKind.U32 => *(uint*)at,
            GameTypeKind.S32 => *(int*)at,
            _ => null,
        };
    }
}

public sealed partial record Player
{
    /// <summary>One of the game's attributes of this player now, after the game's formulas: gear, skills, buffs, food and the
    /// Flame level are in it. <c>player.Attribute(GameAttributes.CritChance)?.Value</c>. Null on a joined client (the game keeps
    /// attribute components on the server: read <see cref="Attributes"/> there) and for the four groups players lack
    /// (ThreatBonus, Durability, Fuel, ManaRechargeMod). Server world's thread (<see cref="AttributeValues.Read"/>). Since
    /// 0.2.0-dev.32.37.</summary>
    /// <exception cref="InvalidOperationException">Not on the server world's thread.</exception>
    /// <exception cref="ArgumentException">The game's attribute registry does not know the id.</exception>
    [TickThreadOnly]
    public AttributeValue? Attribute(AttributeId attribute) => AttributeValues.Read(Entity, attribute);

    /// <summary>Everything the game's Attributes screen shows for this player (<see cref="PlayerAttributeSheet"/>): the left
    /// panel and the Basics, Damage and Protection tabs, each row with its number and its text as the screen shows it. Any
    /// side: on a joined client this is all there is to read. Null when the player has no such component or this build cannot
    /// read it. The world's thread (the tick thread on a server or host, the main thread on a joined client); the sheet it
    /// gives is immutable and readable anywhere. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="InvalidOperationException">Not on the world's thread.</exception>
    [TickThreadOnly]
    public PlayerAttributeSheet? Attributes() => PlayerAttributeSheet.ReadNow(Entity);
}
