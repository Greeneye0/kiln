// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_rules.h (kiln.rules v1, the 100-byte player struct). Blittable only; the native side static_asserts the sizes.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class RulesNative
{
    public const string Service = "kiln.rules";
    public const uint Version = 1;

    // KilnRulesPlayer.flags
    public const uint FlyAnywhere = 0x01, BuildOutsideBases = 0x02, IgnoreNoBuildZones = 0x04, IgnoreEnemies = 0x08,
        IgnoreShroud = 0x10, IgnoreBasePermissions = 0x20, ShroudFreeze = 0x40, GlideUnlimited = 0x80, GlideBoost = 0x100,
        FreeCrafting = 0x200, KeepConsumables = 0x400, CharacterFlight = 0x800, FlightBaseOnly = 0x1000, GlideSteer = 0x2000,
        NoClip = 0x4000;  // since 0.2.0-dev.27
    // since 0.2.0-dev.32.2: more build-cursor refusals (EMBER #12)
    public const uint IgnoreTooFar = 0x8000, IgnoreOccupied = 0x10000, IgnoreSurfaceAngle = 0x20000, IgnoreTerrainMaterial = 0x40000,
        IgnoreWater = 0x80000;
    public const uint NoGlider = 0x100000;  // since 0.2.0-dev.32.12. kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)

    public const uint IgnoreActiveAltarRemoval = 0x200000; // kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    public const uint MineAny = 0x400000;  // since 0.2.0-dev.32.16. kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    // since 0.2.0-dev.32.17: GlideBoost's values are a Creative boost strength's (over x1); natively held at 1750 m/s and 5000 m/s²
    // instead of 120 m/s and 100 m/s². kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    public const uint GlideStrength = 0x800000;
    // since 0.2.0-dev.32.37: CharacterFlight takes off by the player's flight key (FlightKey), armed while FlightOn.
    // kiln-game-value: not a game value: Kiln's own C ABI flag bits (kiln_rules.h)
    public const uint FlightKey = 0x1000000, FlightOn = 0x2000000;
    // since 0.2.0-dev.32.37: how a character in Kiln's flight looks, a two-bit field (0 = Superman; FlightPose).
    // kiln-game-value: not a game value: Kiln's own C ABI flag bits (kiln_rules.h)
    public const uint FlightPoseMask = 0xC000000, FlightPoseHover = 0x4000000, FlightPoseNone = 0x8000000,
        FlightPoseLevitate = FlightPoseMask;
    // since 1.0: AirJumps counts (with a count of 0 the character has no jump in the air at all)
    public const uint AirJumps = 0x10000000; // kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    public const uint Updrafts = 0x20000000; // kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    public const uint NoLandingRoll = 0x40000000; // kiln-game-value: not a game value: Kiln's own C ABI flag bit (kiln_rules.h)
    // KilnRulesStatus.hooks2 (since 1.0): the first word's bits are all taken
    public const uint Hook2AirJumps = 0x01; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    public const uint Hook2Updrafts = 0x02; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    public const uint Hook2LandingRoll = 0x04; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    public const uint Hook2GlideTurn = 0x08; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    public const uint Hook2GlideDive = 0x10; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)

    // KilnRulesPlayer.glide_options (since 1.0)
    public const uint GlideDiveOnHeld = 0x1; // kiln-game-value: not a game value: Kiln's own C ABI option bit (kiln_rules.h)
    public const uint GlideTurnSet = 0x2; // kiln-game-value: not a game value: Kiln's own C ABI option bit (kiln_rules.h)
    public const uint GlidePullUpSet = 0x4; // kiln-game-value: not a game value: Kiln's own C ABI option bit (kiln_rules.h)
    public const uint GlideTurnBackSet = 0x8; // kiln-game-value: not a game value: Kiln's own C ABI option bit (kiln_rules.h)

    // KilnRulesStatus.hooks
    public const uint HookFly = 0x01, HookCursor = 0x02, HookCosts = 0x04, HookDig = 0x08, HookZone = 0x10, HookShroud = 0x20,
        HookGlide = 0x40, HookMap = 0x80, HookCraft = 0x100, HookCraftUi = 0x200, HookConsume = 0x400, HookConsumeBuff = 0x800, HookFlight = 0x1000,
        HookGlideSteer = 0x2000, HookNoClip = 0x4000,
        HookCursorOccupied = 0x10000, HookCursorReported = 0x20000,
        HookPlayerCompass = 0x40000, HookPlayerNameplate = 0x80000, HookPlayerNear = 0x100000, HookPlayerNearExtra = 0x200000;  // since 0.2.0-dev.32.2
    public const uint HookNoGlider = 0x400000, HookFallSpeed = 0x800000;  // since 0.2.0-dev.32.12. kiln-game-value: not a game value: Kiln's own C ABI status bits (kiln_rules.h)

    public const uint HookActiveAltarPlacement = 0x1000000, HookActiveAltarRemoval = 0x2000000; // kiln-game-value: not a game value: Kiln's own C ABI status bits (kiln_rules.h)
    public const uint HookToolRadius = 0x4000000, HookMineAny = 0x8000000;  // since 0.2.0-dev.32.16. kiln-game-value: not a game value: Kiln's own C ABI status bits (kiln_rules.h)

    // since 0.2.0-dev.32.17: the landing read is on (not a hook), and KilnRulesLanding.flags
    public const uint HookLanding = 0x10000000; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    // since 0.2.0-dev.32.37: character flight's hooks read FlightKey and FlightOn (only ever with HookFlight)
    public const uint HookFlightKey = 0x20000000; // kiln-game-value: not a game value: Kiln's own C ABI status bit (kiln_rules.h)
    // since 0.2.0-dev.32.37: character flight's look (locomotion_animation) and its ranged weapon (the readiness test)
    public const uint HookFlightPose = 0x40000000, HookFlightRanged = 0x80000000; // kiln-game-value: not a game value: Kiln's own C ABI status bits (kiln_rules.h)
    public const uint LandingReadyKnown = 0x1, LandingReady = 0x2, LandingTeleportsKnown = 0x4; // kiln-game-value: not a game value: Kiln's own C ABI flags (kiln_rules.h)

    // The pose hooks also exist on builds without the upright animation. Both worlds must qualify.
    internal const string LevitateCapability = "rules.flight_levitate";
    internal static bool SupportsLevitate(uint hooks, bool measured) =>
        measured && (hooks & (HookFlight | HookFlightPose)) == (HookFlight | HookFlightPose);

    // map_reveal modes
    public const uint MapDefault = 0, MapRadius = 1, MapWhole = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Creative
    {
        public uint Size;
        public uint MapMode;
        public float MapRadius;
        public uint MapRevealed;
        public ulong MapCalls;
        public ulong CraftsFree;
        public ulong CraftUi;
        public ulong ConsumesKept;
        public ulong Faults;
        public ulong FlightTakeoffs;
        public ulong FlightLandings;
        public ulong FlightEnds;
        // since 0.2.0-dev.32.37 (size 96)
        public ulong FlightPoses;
        public ulong FlightRanged;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Player
    {
        public uint Size;
        public uint Flags;
        public float BuildCost;
        public float BuildRefund;
        public float DigDamage;
        public uint Reserved;
        public float ShroudFloor;
        public float GlideSink;
        public float GlideThrust;
        public float GlideMaxSpeed;
        public float GlideLift;
        public float GlideCoast;
        public float GlideClimb;
        public float GlideSteerLimit;  // since 0.2.0-dev.24 (was reserved, 0): degrees
        public float PlayerCompassDistance;  // since 0.2.0-dev.32.2; metres, 0 = vanilla
        public float PlayerNameplateDistance;
        public float PlayerNearDistance;
        public float FallSpeed;  // since 0.2.0-dev.32.12; x the game's fall, 1 = the game's
        public uint ActiveAltarPlacement;
        public float DigRadius;  // since 0.2.0-dev.32.16; x the game's radius per kind of terraforming edit, 1 = the game's
        public float RakeRadius;
        public float OvergrowthRadius;
        public float DecayRadius;
        public float FlightVerticalSpeed;  // since 0.2.0-dev.33.23 (size 100); m/s up or down, 8 = the earlier speed
        public float FlightVerticalSprint;  // x with sprint held, 2.5 = the earlier factor
        public uint AirJumps;  // since 1.0 (size 108); jumps in the air, read only with the AirJumps flag
        public float AirJumpSpeed;  // m/s, least upward speed of a jump from a fall; 0 = the game's own
        public uint Updrafts;  // since 1.0 (size 112); updrafts per flight, read only with the Updrafts flag
        public float GlideMinSpeed;  // since 1.0 (size 124); the boost's shape, read with GlideBoost; 0 = none
        public float GlideDiveThrust;
        public float GlideDiveMax;
        public float GlidePullUp;  // since 1.0 (size 128); x the steered glider's pull-up rate, with GlidePullUpSet
        public float GlideTurn;  // since 1.0 (size 136); x the glider's turn rate, with GlideTurnSet
        public uint GlideOptions;  // GlideDiveOnHeld, GlideTurnSet, GlidePullUpSet and GlideTurnBackSet
        public float GlideTurnBack;  // since 1.0 (size 140); x the glider's turn rate while Back is held, with GlideTurnBackSet
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public uint Hooks;
        public uint Players;
        public uint LocalFlags;
        public ulong FlyAllowed;
        public ulong CursorCleared;
        public ulong CostsScaled;
        public ulong RefundsScaled;
        public ulong DigsScaled;
        public ulong Faults;
        public fixed byte Detail[160];
        public ulong ZoneForced;
        public ulong ShroudHeld;
        public ulong GlideChanged;
        public ulong GlideSteered;  // since 0.2.0-dev.24 (was reserved, 0)
        public ulong ToolsScaled;  // since 0.2.0-dev.32.16
        public ulong ToolsSkipped;
        public ulong MineAny;
        public uint Hooks2;  // since 1.0 (size 288): Hook2AirJumps
        public uint Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, Player*, int> Set;
        public delegate* unmanaged[Cdecl]<void> Clear;
        public delegate* unmanaged[Cdecl]<uint, Player*, int> Get;
        public delegate* unmanaged[Cdecl]<Player*, int> SetLocal;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    /// <summary>The same table with the functions added in 0.2.0-dev.16 (an older kiln.rules has no such table).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreativeTable
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<uint, float, int> MapReveal;
        public delegate* unmanaged[Cdecl]<Creative*, int> GetCreative;
    }

    /// <summary>KilnRulesNoClip: what the NoClip hook did for one entity (since 0.2.0-dev.27).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NoClipState
    {
        public uint Size;
        public uint Active;
        public ulong Skipped;
        public ulong Total;
        public ulong Faults;
    }

    /// <summary>The table with the function added in 0.2.0-dev.27 (an older kiln.rules has no such table).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NoClipTable
    {
        public CreativeTable V2;
        public delegate* unmanaged[Cdecl]<uint, NoClipState*, int> GetNoClip;
    }

    /// <summary>KilnRulesLanding: what landing() read for one character (since 0.2.0-dev.32.17).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Landing
    {
        public uint Size;
        public uint Flags;
        public uint Entity;
        public uint WorldKind;
        public uint Teleports;
        public uint Hooks;
        public uint RulesFlags;
        public float FallSpeed;
    }

    /// <summary>The table with the functions added in 0.2.0-dev.32 (set_by, not used here) and 0.2.0-dev.32.17 (an older
    /// kiln.rules has no such table).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LandingTable
    {
        public NoClipTable V3;
        public nint SetBy;
        public delegate* unmanaged[Cdecl]<uint, Landing*, int> GetLanding;
    }

    private static LandingTable* _l;
    public static LandingTable* L => _l != null ? _l : (_l = Services.Get<LandingTable>(Service, Version));

    /// <summary>landing() for <paramref name="entity"/> (on a game's client thread 0 is the local player); false without
    /// the read or when it refused (wrong thread, no such character, off on this build).</summary>
    public static bool LandingOf(uint entity, out Landing landing)
    {
        landing = new Landing { Size = (uint)sizeof(Landing) };
        if (L == null) return false;
        fixed (Landing* p = &landing) return L->GetLanding(entity, p) == 0;
    }

    private static NoClipTable* _n;
    public static NoClipTable* N => _n != null ? _n : (_n = Services.Get<NoClipTable>(Service, Version));

    /// <summary>What the NoClip hook did for <paramref name="entity"/> (0: the totals); false without the hook.</summary>
    public static bool NoClipOf(uint entity, out NoClipState state)
    {
        state = new NoClipState { Size = (uint)sizeof(NoClipState) };
        if (N == null) return false;
        fixed (NoClipState* p = &state) return N->GetNoClip(entity, p) == 0;
    }

    private static CreativeTable* _c;
    public static CreativeTable* C => _c != null ? _c : (_c = Services.Get<CreativeTable>(Service, Version));
    public static bool HasCreative => C != null;

    /// <summary>The installed hooks (0 without the service).</summary>
    public static uint Hooks => BothHooks.Hooks;

    /// <summary>The installed hooks of both words (KilnRulesStatus.hooks and hooks2), read once.</summary>
    public static (uint Hooks, uint Hooks2) BothHooks
    {
        get
        {
            if (T == null) return (0, 0);
            var st = new Status { Size = (uint)sizeof(Status) };
            return T->GetStatus(&st) == 0 ? (st.Hooks, st.Hooks2) : (0u, 0u);
        }
    }

    public static bool CreativeStatus(out Creative c)
    {
        c = new Creative { Size = (uint)sizeof(Creative) };
        if (!HasCreative) return false;
        fixed (Creative* p = &c) return C->GetCreative(p) == 0;
    }

    private static Table* _t;
    public static Table* T => _t != null ? _t : (_t = Services.Get<Table>(Service, Version));

    public static Player Of(in RulesNativePart p) => new()
    {
        Size = (uint)sizeof(Player), Flags = p.Flags, BuildCost = p.BuildCost, BuildRefund = p.BuildRefund, DigDamage = p.DigDamage,
        ShroudFloor = p.ShroudFloor, GlideSink = p.GlideSink, GlideThrust = p.GlideThrust, GlideMaxSpeed = p.GlideMaxSpeed,
        GlideLift = p.GlideLift, GlideCoast = p.GlideCoast, GlideClimb = p.GlideClimb, GlideSteerLimit = p.GlideSteerLimit,
        PlayerCompassDistance = p.PlayerCompassDistance ?? 0, PlayerNameplateDistance = p.PlayerNameplateDistance ?? 0,
        PlayerNearDistance = p.PlayerNearDistance ?? 0, FallSpeed = p.FallSpeed, ActiveAltarPlacement = (uint)p.ActiveAltarPlacement,
        DigRadius = p.DigRadius, RakeRadius = p.RakeRadius, OvergrowthRadius = p.OvergrowthRadius, DecayRadius = p.DecayRadius,
        FlightVerticalSpeed = p.FlightVerticalSpeed, FlightVerticalSprint = p.FlightVerticalSprint,
        AirJumps = (uint)Math.Max(p.AirJumps, 0), AirJumpSpeed = p.AirJumpSpeed, Updrafts = (uint)Math.Max(p.Updrafts, 0),
        GlideMinSpeed = p.GlideMinSpeed, GlideDiveThrust = p.GlideDiveThrust, GlideDiveMax = p.GlideDiveMax,
        GlidePullUp = p.GlidePullUp, GlideTurn = p.GlideTurn, GlideOptions = p.GlideOptions, GlideTurnBack = p.GlideTurnBack,
    };

    public static string Text(byte* p, int max)
    {
        var n = 0;
        while (n < max && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }
}

/// <summary>Mirror of <c>native/services/rules/kiln_rules_internal.h</c> (<c>kiln.internal.rules</c> v1): Kiln-internal
/// layered store shared by <see cref="RulesRuntime"/> and the Gate's <c>playerState</c> binder.</summary>
internal static unsafe class RulesInternalNative
{
    public const string Service = "kiln.internal.rules";
    public const uint Version = 1;

    // ClearEntitySession flags
    public const uint ClearAll = 0u, ClearKeepGate = 1u;

    // Client prediction & NoClip restore mask
    public const uint ClientPredict = 1u << 0, ClientFlight = 1u << 1, ClientNoClip = 1u << 2, ClientSteer = 1u << 3,
        ClientFall = 1u << 4, ClientLevitate = 1u << 5, ClientFlightSpeeds = 1u << 6, ClientNoClipHold = 1u << 7,
        ClientAirJumps = 1u << 8, ClientUpdrafts = 1u << 9, ClientLandingRoll = 1u << 10, ClientGlideShape = 1u << 11,
        ClientGlideTurn = 1u << 12, ClientGlideDive = 1u << 13, ClientAll = 0x3F7Fu;

    // Policy extra flags
    public const uint PolicyAltarPlacement = 1u << 0, PolicyAltarRemoval = 1u << 1, PolicyMineAny = 1u << 2,
        PolicyGlideSpeedExplicit = 1u << 3;

    // Native-only external field bits (KilnRulesExternal.native_extra_mask)
    public const uint ExtShroudFloor = 1u << 0, ExtGlideSink = 1u << 1, ExtGlideBoostParams = 1u << 2,
        ExtGlideSteerLimit = 1u << 3, ExtCompass = 1u << 4, ExtNameplate = 1u << 5, ExtNear = 1u << 6,
        ExtFallSpeed = 1u << 7, ExtAltarPlacement = 1u << 8, ExtAltarRemoval = 1u << 9, ExtDigRadius = 1u << 10,
        ExtRakeRadius = 1u << 11, ExtOvergrowthRadius = 1u << 12, ExtDecayRadius = 1u << 13, ExtMineAny = 1u << 14,
        ExtFlightBaseOnly = 1u << 15, ExtFlightPose = 1u << 16, ExtFlightSpeeds = 1u << 17,
        ExtAirJumps = 1u << 18, ExtAirJumpSpeed = 1u << 19, ExtUpdrafts = 1u << 20,
        ExtNoLandingRoll = 1u << 21, ExtGlideTurn = 1u << 22;

    [StructLayout(LayoutKind.Sequential)]
    public struct Policy
    {
        public uint Size;
        public uint AllowFlags;
        public float MinBuildCost;
        public float MaxDigDamage;
        public float MaxGlideSpeed;
        public float MaxGlideSteer;
        public float MaxToolRadius;
        public float MaxShroudFloor;
        public uint AllowExtra;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct External
    {
        public uint Size;
        public uint PresentFlags;
        public uint FlagValues;
        public uint GateBoolMask;
        public uint FloatMask;
        public uint NativeExtraMask;
        public RulesNative.Player Values;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GateLayer
    {
        public uint Size;
        public uint PresentMask;
        public uint HoldMask;
        public uint BoolValues;
        public uint SavedBoolBelow;
        public float Float0, Float1, Float2;
        public float SavedFloat0, SavedFloat1, SavedFloat2;
        public uint OwnerHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Api
    {
        public ServiceHeader Header;
        public uint LayoutSize;
        public uint Reserved;
        public delegate* unmanaged[Cdecl]<uint, RulesNative.Player*, uint, int> SetManaged;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, int> ClearEntitySession;
        public delegate* unmanaged[Cdecl]<Policy*, int> SetPolicy;
        public delegate* unmanaged[Cdecl]<ulong> ExternalRevision;
        public delegate* unmanaged[Cdecl]<uint, External*, int> GetExternal;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint*, int> ListExternalEntities;
        public delegate* unmanaged[Cdecl]<uint, RulesNative.Player*, int> GetEffective;
        public delegate* unmanaged[Cdecl]<uint, RulesNative.Player*, int> GetBelowGate;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, uint, double, double, uint, double*, uint*, int> SetGateField;
        public delegate* unmanaged[Cdecl]<uint, GateLayer*, int> SetGateLayer;
        public delegate* unmanaged[Cdecl]<uint, GateLayer*, int> GetGateLayer;
        public delegate* unmanaged[Cdecl]<void*, void*, uint, uint, ulong, uint*, uint*, int> AirStep;
    }

    private static Api* _t;
    private static bool _looked;
    public static Api* T
    {
        get
        {
            if (_t != null || _looked) return _t;
            var t = Services.Get<Api>(Service, Version);
            _looked = true;
            if (t != null && t->LayoutSize == (uint)sizeof(Api)) _t = t;
            return _t;
        }
    }
}

/// <summary>Seam over <c>kiln.internal.rules</c> so managed tests can exercise the full one-truth pipeline without native DLLs.</summary>
internal interface IRulesExternalBridge
{
    ulong ExternalRevision { get; }
    void SetPolicy(in RulesInternalNative.Policy policy);
    void SetManaged(uint entity, in RulesNative.Player? managed, uint clientMask);
    void ClearEntitySession(uint entity, bool keepGate = false, uint incomingHandle = 0);
    bool TryGetExternal(uint entity, out RulesInternalNative.External external);
}

internal sealed unsafe class NativeRulesExternalBridge : IRulesExternalBridge
{
    public static readonly NativeRulesExternalBridge Instance = new();

    public ulong ExternalRevision => RulesInternalNative.T is var t && t != null ? t->ExternalRevision() : 0UL;

    public void SetPolicy(in RulesInternalNative.Policy policy)
    {
        var t = RulesInternalNative.T;
        if (t == null) return;
        var p = policy;
        t->SetPolicy(&p);
    }

    public void SetManaged(uint entity, in RulesNative.Player? managed, uint clientMask)
    {
        var t = RulesInternalNative.T;
        if (t == null) return;
        if (managed is { } m) t->SetManaged(entity, &m, clientMask);
        else t->SetManaged(entity, null, clientMask);
    }

    public void ClearEntitySession(uint entity, bool keepGate = false, uint incomingHandle = 0)
    {
        var t = RulesInternalNative.T;
        if (t != null) t->ClearEntitySession(entity, keepGate ? RulesInternalNative.ClearKeepGate : RulesInternalNative.ClearAll, incomingHandle);
    }

    public bool TryGetExternal(uint entity, out RulesInternalNative.External external)
    {
        external = new RulesInternalNative.External { Size = (uint)sizeof(RulesInternalNative.External) };
        var t = RulesInternalNative.T;
        if (t == null) return false;
        fixed (RulesInternalNative.External* p = &external) return t->GetExternal(entity, p) == 0;
    }
}

/// <summary>The part of a player's rules the native hooks apply (and a Kiln client gets).</summary>
internal readonly record struct RulesNativePart(uint Flags, float BuildCost, float BuildRefund, float DigDamage,
    float ShroudFloor = 0f, float GlideSink = 1f, float GlideThrust = 0f, float GlideMaxSpeed = 0f, float GlideLift = 0f,
    float GlideCoast = 0f, float GlideClimb = 0f, float GlideSteerLimit = 0f, float SkillCost = 1f, int SkillDiscount = 0,
    float? PlayerCompassDistance = null, float? PlayerNameplateDistance = null, float? PlayerNearDistance = null,
    float FallSpeed = 1f, ActiveAltarPlacementRules ActiveAltarPlacement = ActiveAltarPlacementRules.None,
    float DigRadius = 1f, float RakeRadius = 1f, float OvergrowthRadius = 1f, float DecayRadius = 1f, uint Landing = 0,
    float FlightVerticalSpeed = RulesNativePart.DefaultFlightVerticalSpeed,
    float FlightVerticalSprint = RulesNativePart.DefaultFlightVerticalSprint, int AirJumps = 0, float AirJumpSpeed = 0f,
    int Updrafts = 0, float GlideMinSpeed = 0f, float GlideDiveThrust = 0f, float GlideDiveMax = 0f,
    float GlidePullUp = 0f, float GlideTurn = 0f, uint GlideOptions = 0, float GlideTurnBack = 0f)
{
    // since 0.2.0-dev.33.23: the flight's vertical speed (m/s) and sprint factor before the rule (flight_math.h kClimb, kFast)
    public const float DefaultFlightVerticalSpeed = 8f, DefaultFlightVerticalSprint = 2.5f;

    public static readonly RulesNativePart Default = new(0, 1f, 1f, 1f);
    public bool IsDefault => this == Default;

    // Every glide flag the player's game predicts: one missing here would reach a server-world hook while the game it
    // is held back from (no rules channel) glides without it.
    private const uint GlideFlags = RulesNative.GlideUnlimited | RulesNative.GlideBoost | RulesNative.GlideSteer | RulesNative.GlideStrength;

    /// <summary>Changes the glide (which the player's game predicts).</summary>
    public bool HasGlide => (Flags & GlideFlags) != 0 || GlideSink != 1f || HasGlideTurn || HasGlideDive;

    public RulesNativePart WithoutGlide => this with
    {
        Flags = Flags & ~GlideFlags, GlideSink = 1f, GlideThrust = 0f, GlideMaxSpeed = 0f, GlideLift = 0f, GlideCoast = 0f,
        GlideClimb = 0f, GlideSteerLimit = 0f, GlideMinSpeed = 0f, GlideDiveThrust = 0f, GlideDiveMax = 0f,
        GlidePullUp = 0f, GlideTurn = 0f, GlideOptions = 0, GlideTurnBack = 0f,
    };

    /// <summary>The glide's 1.0 values: the boost's lowest speed and dive speed, the steered glider's pull-up factor (which
    /// the player's game predicts).</summary>
    public bool HasGlideShape => GlideMinSpeed > 0f || GlideDiveThrust > 0f || GlideDiveMax > 0f || HasGlidePullUp;
    public bool HasGlidePullUp => (GlideOptions & RulesNative.GlidePullUpSet) != 0;  // any number, 0 and below too

    /// <summary>Without them: for a game that does not read them (its prediction would fly without them while the server's
    /// character does not). Since 1.0.</summary>
    public RulesNativePart WithoutGlideShape => this with
    {
        GlideMinSpeed = 0f, GlideDiveThrust = 0f, GlideDiveMax = 0f, GlidePullUp = 0f,
        GlideOptions = GlideOptions & ~RulesNative.GlidePullUpSet,
    };

    /// <summary>Without glider steering: for a game that has not confirmed it predicts the steering hook, the glide
    /// (GlideBoost's plane path included) runs as before steering existed. GlideTurn and DiveOnHeldForward stay.</summary>
    public RulesNativePart WithoutSteer => this with
    {
        Flags = Flags & ~RulesNative.GlideSteer, GlideSteerLimit = 0f, GlidePullUp = 0f,
        GlideOptions = GlideOptions & ~RulesNative.GlidePullUpSet,
    };

    /// <summary>The glider's turn factors (plain and while Back is held), and its dive on a held forward (each a hook of
    /// its own, which the player's game predicts). Since 1.0.</summary>
    public bool HasGlideTurn => (GlideOptions & (RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet)) != 0;  // any number, 0 and below too
    public bool HasGlideTurnFactor => (GlideOptions & RulesNative.GlideTurnSet) != 0;
    public bool HasGlideTurnBack => (GlideOptions & RulesNative.GlideTurnBackSet) != 0;
    public bool HasGlideDive => (GlideOptions & RulesNative.GlideDiveOnHeld) != 0;

    /// <summary>Without them: for a game that has not confirmed the hook (it would turn, or ignore the held forward, while
    /// the server's character does not).</summary>
    public RulesNativePart WithoutGlideTurn => this with
    {
        GlideTurn = 0f, GlideTurnBack = 0f,
        GlideOptions = GlideOptions & ~(RulesNative.GlideTurnSet | RulesNative.GlideTurnBackSet),
    };
    public RulesNativePart WithoutGlideDive => this with { GlideOptions = GlideOptions & ~RulesNative.GlideDiveOnHeld };

    private const uint FlightFlags = RulesNative.CharacterFlight | RulesNative.FlightBaseOnly | RulesNative.FlightKey | RulesNative.FlightOn |
                                     RulesNative.FlightPoseMask;
    public RulesNativePart WithoutFlight => WithoutFlightSpeeds with { Flags = Flags & ~FlightFlags };

    /// <summary>The flight's vertical speed or sprint factor differs from the earlier 8 m/s and x2.5 (only ever with a
    /// flight: CharacterFlight or NoClip). Since 0.2.0-dev.33.23.</summary>
    public bool HasFlightSpeeds => FlightVerticalSpeed != DefaultFlightVerticalSpeed || FlightVerticalSprint != DefaultFlightVerticalSprint;

    /// <summary>The flight at the earlier 8 m/s and x2.5: for a game that has not confirmed it reads the speeds (its
    /// prediction would climb at 8 m/s while the server's character does not).</summary>
    public RulesNativePart WithoutFlightSpeeds => this with
    {
        FlightVerticalSpeed = DefaultFlightVerticalSpeed, FlightVerticalSprint = DefaultFlightVerticalSprint,
    };

    /// <summary>Without NoClip: for a game that has not confirmed its collision hook (its prediction would collide
    /// while the server's character does not). Only a separate character flight can keep the pose.</summary>
    public RulesNativePart WithoutNoClip => ((Flags & RulesNative.CharacterFlight) == 0 ? WithoutFlightSpeeds : this) with
    {
        Flags = Flags & ~(RulesNative.NoClip | ((Flags & RulesNative.CharacterFlight) == 0 ? RulesNative.FlightPoseMask : 0)),
    };

    /// <summary>Changes how fast the character falls (which the player's game predicts). Since 0.2.0-dev.32.12.</summary>
    public bool HasFallSpeed => FallSpeed != 1f;

    /// <summary>Without the fall speed: for a game that has not confirmed its fall-speed hook (its prediction would fall
    /// at the game's speed while the server's character does not).</summary>
    public RulesNativePart WithoutFallSpeed => this with { FallSpeed = 1f };

    /// <summary>Changes the jumps in the air (which the player's game predicts). Since 1.0.</summary>
    public bool HasAirJumps => (Flags & RulesNative.AirJumps) != 0 || AirJumpSpeed > 0f;

    /// <summary>Without them: for a game that has not confirmed its air jump hooks (its prediction would take the game's
    /// own double jump while the server's character does not).</summary>
    public RulesNativePart WithoutAirJumps => this with { Flags = Flags & ~RulesNative.AirJumps, AirJumps = 0, AirJumpSpeed = 0f };

    /// <summary>Changes the updrafts per flight (which the player's game predicts). Since 1.0.</summary>
    public bool HasUpdrafts => (Flags & RulesNative.Updrafts) != 0;

    /// <summary>Without them: for a game that has not confirmed its updraft hooks. Since 1.0.</summary>
    public RulesNativePart WithoutUpdrafts => this with { Flags = Flags & ~RulesNative.Updrafts, Updrafts = 0 };

    /// <summary>No roll when a glide ends on the ground (the player's game predicts it). Since 1.0.</summary>
    public bool HasNoLandingRoll => (Flags & RulesNative.NoLandingRoll) != 0;

    /// <summary>Without it: for a game that has not confirmed its landing-roll hooks. Since 1.0.</summary>
    public RulesNativePart WithoutNoLandingRoll => this with { Flags = Flags & ~RulesNative.NoLandingRoll };

    /// <summary>Rules the player's game predicts (the glide, character flight, NoClip, the fall speed, the jumps in the
    /// air, the updrafts, the landing roll): held back from a game without Kiln's rules channel, which would fight the server every step. NoGlider is not among them: the
    /// server's answer stands for every game (one without the hook predicts the glider opening and is corrected).</summary>
    public bool HasPredicted => HasGlide || HasFallSpeed || HasAirJumps || HasUpdrafts || HasNoLandingRoll ||
        (Flags & (FlightFlags | RulesNative.NoClip)) != 0;

    public RulesNativePart WithoutPredicted => WithoutGlide with
    {
        Flags = Flags & ~(GlideFlags | FlightFlags | RulesNative.NoClip | RulesNative.AirJumps | RulesNative.Updrafts |
            RulesNative.NoLandingRoll),
        FallSpeed = 1f, AirJumps = 0, AirJumpSpeed = 0f, Updrafts = 0,
        FlightVerticalSpeed = DefaultFlightVerticalSpeed, FlightVerticalSprint = DefaultFlightVerticalSprint,
    };

    // The generated record formatter would recursively format the computed WithoutGlide property.
    public override string ToString() =>
        $"flags 0x{Flags:x}, build cost x{BuildCost}, refund x{BuildRefund}, dig x{DigDamage}, Shroud floor {ShroudFloor}, " +
        $"glide sink x{GlideSink}, thrust {GlideThrust}, max speed {GlideMaxSpeed}, lift {GlideLift}, coast {GlideCoast}, climb {GlideClimb}, " +
        $"steer limit {GlideSteerLimit}, fall speed x{FallSpeed}, dig radius x{DigRadius}, rake radius x{RakeRadius}, " +
        $"overgrowth radius x{OvergrowthRadius}, decay radius x{DecayRadius}" +
        (HasFlightSpeeds ? $", flight vertical {FlightVerticalSpeed} m/s x{FlightVerticalSprint} with sprint" : "") +
        ((Flags & RulesNative.AirJumps) != 0 ? $", jumps in the air {AirJumps}" : "") +
        (AirJumpSpeed > 0f ? $", a jump from a fall at {AirJumpSpeed} m/s" : "") +
        (HasUpdrafts ? $", updrafts per flight {Updrafts}" : "") +
        (GlideMinSpeed > 0f || GlideDiveThrust > 0f || GlideDiveMax > 0f
            ? $", glide at least {GlideMinSpeed} m/s, dive {GlideDiveThrust} m/s² up to {GlideDiveMax} m/s" : "") +
        (HasGlidePullUp ? $", pull-up x{GlidePullUp}" : "") +
        (HasGlideTurnFactor ? $", turn x{GlideTurn}" : "") +
        (HasGlideTurnBack ? $", turn while back x{GlideTurnBack}" : "") +
        (HasGlideDive ? ", a held forward dives" : "") +
        (HasNoLandingRoll ? ", no landing roll" : "") +
        (Landing != 0 ? $", protected teleport {Landing}" : "");
}
