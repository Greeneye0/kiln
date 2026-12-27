/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp and layout_size, never an ABI promise.
 *
 * kiln.internal.rules v1 (Kiln 1.0): the single layered store inside kiln-rules.dll shared by
 * managed Kiln.Rules (Rules.Apply / Creative / NoClip / rules.json / client sync) and kiln-players.dll's playerState
 * Gate binder (playerState.rules.*), alongside native mods calling KilnRulesApi::set / set_by.
 *
 * Precedence (lowest to highest, before server policy and native hook availability):
 *   1. Game defaults
 *   2. Managed Kiln.Rules combined RuleSets (set_managed)
 *   3. Native mods' per-owner layers (KilnRulesApi::set / set_by; removed automatically on owner revoke)
 *   4. Gate playerState.rules.* per-field layer (set_gate_field / set_gate_layer; composed by the Gate core)
 * Server policy (rules.json, pushed via set_policy) and installed native hooks clamp/filter the composed result into
 * `effective` (what Rules.Of, Gate.Read and KilnRulesApi::get all read). The per-entity client prediction mask and
 * NoClip restoration hold then produce `hook_snapshot` for the server's game hooks.
 */
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kiln_api.h"
#include "services/kiln_rules.h"

#define KILN_RULES_INTERNAL_SERVICE "kiln.internal.rules"
#define KILN_RULES_INTERNAL_VERSION 1u

#ifdef __cplusplus
extern "C" {
#endif

/* Gate field indices 0..22 matching schema/registry/playerState.json rules.* */
enum {
    KILN_RULES_FIELD_FLY_ANYWHERE = 0,
    KILN_RULES_FIELD_BUILD_OUTSIDE_BASES = 1,
    KILN_RULES_FIELD_IGNORE_NO_BUILD_ZONES = 2,
    KILN_RULES_FIELD_IGNORE_ENEMIES = 3,
    KILN_RULES_FIELD_IGNORE_SHROUD = 4,
    KILN_RULES_FIELD_IGNORE_BASE_PERMISSIONS = 5,
    KILN_RULES_FIELD_IGNORE_TOO_FAR = 6,
    KILN_RULES_FIELD_IGNORE_OCCUPIED = 7,
    KILN_RULES_FIELD_IGNORE_SURFACE_ANGLE = 8,
    KILN_RULES_FIELD_IGNORE_TERRAIN_MATERIAL = 9,
    KILN_RULES_FIELD_IGNORE_WATER = 10,
    KILN_RULES_FIELD_SHROUD_FREEZE = 11,
    KILN_RULES_FIELD_GLIDE_UNLIMITED = 12,
    KILN_RULES_FIELD_GLIDE_BOOST = 13,
    KILN_RULES_FIELD_GLIDE_STEER = 14,
    KILN_RULES_FIELD_NO_GLIDER = 15,
    KILN_RULES_FIELD_FREE_CRAFTING = 16,
    KILN_RULES_FIELD_KEEP_CONSUMABLES = 17,
    KILN_RULES_FIELD_FLIGHT = 18,
    KILN_RULES_FIELD_NOCLIP = 19,
    KILN_RULES_FIELD_BUILD_COST = 20,
    KILN_RULES_FIELD_BUILD_REFUND = 21,
    KILN_RULES_FIELD_DIG_DAMAGE = 22,
    KILN_RULES_FIELD_BOOL_COUNT = 20,
    KILN_RULES_FIELD_COUNT = 23,
};

/* Flags for clear_entity_session. */
enum {
    KILN_RULES_CLEAR_ALL = 0u,       /* player left: wipe managed, native, client_mask, and projected Gate layer */
    KILN_RULES_CLEAR_KEEP_GATE = 1u, /* same-tick entity replacement: keep the incoming character's projected Gate layer */
};

/* Outcomes of set_gate_field: why the effective value differed from what the Gate asked. */
enum {
    KILN_RULES_GATE_OK = 0,
    KILN_RULES_GATE_POLICY_DENIED = 1,   /* rules.json forbids turning this boolean rule on */
    KILN_RULES_GATE_POLICY_CLAMPED = 2,  /* rules.json clamped this float (minBuildCost / maxDigDamage) */
    KILN_RULES_GATE_HOOK_UNAVAILABLE = 3 /* required native hook is not installed on this build */
};

/* Client prediction & NoClip restore mask pushed by Kiln.Rules per entity. */
enum {
    KILN_RULES_CLIENT_PREDICT = 1u << 0,       /* PredictsRules (Host / Kiln / Simulated) */
    KILN_RULES_CLIENT_FLIGHT = 1u << 1,        /* CanPredictFlight */
    KILN_RULES_CLIENT_NOCLIP = 1u << 2,        /* CanPredictNoClip */
    KILN_RULES_CLIENT_STEER = 1u << 3,         /* CanPredictSteer */
    KILN_RULES_CLIENT_FALL = 1u << 4,          /* CanPredictFall */
    KILN_RULES_CLIENT_LEVITATE = 1u << 5,      /* CanPredictLevitate */
    KILN_RULES_CLIENT_FLIGHT_SPEEDS = 1u << 6, /* CanPredictFlightSpeeds */
    KILN_RULES_CLIENT_NOCLIP_HOLD = 1u << 7,   /* NoClipTrack.Restoring: keep NOCLIP on in server hooks */
    KILN_RULES_CLIENT_AIR_JUMPS = 1u << 8,     /* CanPredictAirJumps */
    KILN_RULES_CLIENT_UPDRAFTS = 1u << 9,      /* CanPredictUpdrafts */
    KILN_RULES_CLIENT_LANDING_ROLL = 1u << 10, /* CanPredictLandingRoll */
    KILN_RULES_CLIENT_GLIDE_SHAPE = 1u << 11,  /* CanPredictGlideShape */
    KILN_RULES_CLIENT_GLIDE_TURN = 1u << 12,   /* CanPredictGlideTurn */
    KILN_RULES_CLIENT_GLIDE_DIVE = 1u << 13,   /* CanPredictGlideDive */
    KILN_RULES_CLIENT_ALL = 0x3F7Fu            /* all client prediction bits, without NOCLIP_HOLD */
};

/* Extra policy flags in KilnRulesPolicyNative.allow_extra. */
enum {
    KILN_RULES_POLICY_ALTAR_PLACEMENT = 1u << 0,
    KILN_RULES_POLICY_ALTAR_REMOVAL = 1u << 1,
    KILN_RULES_POLICY_MINE_ANY = 1u << 2,
    KILN_RULES_POLICY_GLIDE_SPEED_EXPLICIT = 1u << 3,
};

/* Extra native-only field presence bits in KilnRulesExternal.native_extra_mask. */
enum {
    KILN_RULES_EXT_SHROUD_FLOOR = 1u << 0,
    KILN_RULES_EXT_GLIDE_SINK = 1u << 1,
    KILN_RULES_EXT_GLIDE_BOOST_PARAMS = 1u << 2,
    KILN_RULES_EXT_GLIDE_STEER_LIMIT = 1u << 3,
    KILN_RULES_EXT_COMPASS = 1u << 4,
    KILN_RULES_EXT_NAMEPLATE = 1u << 5,
    KILN_RULES_EXT_NEAR = 1u << 6,
    KILN_RULES_EXT_FALL_SPEED = 1u << 7,
    KILN_RULES_EXT_ALTAR_PLACEMENT = 1u << 8,
    KILN_RULES_EXT_ALTAR_REMOVAL = 1u << 9,
    KILN_RULES_EXT_DIG_RADIUS = 1u << 10,
    KILN_RULES_EXT_RAKE_RADIUS = 1u << 11,
    KILN_RULES_EXT_OVERGROWTH_RADIUS = 1u << 12,
    KILN_RULES_EXT_DECAY_RADIUS = 1u << 13,
    KILN_RULES_EXT_MINE_ANY = 1u << 14,
    KILN_RULES_EXT_FLIGHT_BASE_ONLY = 1u << 15,
    KILN_RULES_EXT_FLIGHT_POSE = 1u << 16,
    KILN_RULES_EXT_FLIGHT_SPEEDS = 1u << 17,
    KILN_RULES_EXT_AIR_JUMPS = 1u << 18,
    KILN_RULES_EXT_AIR_JUMP_SPEED = 1u << 19,
    KILN_RULES_EXT_UPDRAFTS = 1u << 20,
    KILN_RULES_EXT_NO_LANDING_ROLL = 1u << 21,
    KILN_RULES_EXT_GLIDE_TURN = 1u << 22,
};

/* Server policy limits mirrored from Kiln.Rules' rules.json (RulesLimits). */
typedef struct KilnRulesPolicyNative {
    uint32_t size;          /* sizeof(KilnRulesPolicyNative) (40) */
    uint32_t allow_flags;   /* bitmask of allowed KILN_RULES_* bool bits */
    float min_build_cost;   /* floor >= 0 (default 0) */
    float max_dig_damage;   /* cap >= 0 (default 1000) */
    float max_glide_speed;  /* cap 0..120 (default 60) */
    float max_glide_steer;  /* cap 0..85 (default 85) */
    float max_tool_radius;  /* cap 1..4 (default 4) */
    float max_shroud_floor; /* cap 0..1 (default 1) */
    uint32_t allow_extra;   /* KILN_RULES_POLICY_* */
    uint32_t reserved;
} KilnRulesPolicyNative;

/* External (Native + Gate) contribution for one entity, read by Kiln.Rules during Combine(). */
typedef struct KilnRulesExternal {
    uint32_t size;              /* sizeof(KilnRulesExternal) (164) */
    uint32_t present_flags;     /* KILN_RULES_* bits (among the 20 bool rules) present in Native or Gate */
    uint32_t flag_values;       /* effective external values for bits in present_flags */
    uint32_t gate_bool_mask;    /* subset of present_flags coming from the Gate layer (can override managed true to false) */
    uint32_t float_mask;        /* bit 0: build_cost, bit 1: build_refund, bit 2: dig_damage */
    uint32_t native_extra_mask; /* KILN_RULES_EXT_* for non-23 fields contributed by native set / set_by */
    KilnRulesPlayer values;     /* float values + native-only extra fields */
} KilnRulesExternal;

/* Whole Gate layer snapshot for one entity / character projection. */
typedef struct KilnRulesGateLayer {
    uint32_t size;             /* sizeof(KilnRulesGateLayer) (48) */
    uint32_t present_mask;     /* bit i (0..22): field i is present in the Gate layer */
    uint32_t hold_mask;        /* bit i (0..22): field i was written by a Gate hold (invalidated if below changes) */
    uint32_t bool_values;      /* bit i (0..19): bool value when present */
    uint32_t saved_bool_below; /* bit i (0..19): below value recorded when the Gate layer was written */
    float floats[3];           /* 0: buildCost, 1: buildRefund, 2: digDamage */
    float saved_float_below[3];
    uint32_t owner_handle;     /* connection handle (KilnPlayer::handle) that owns this projected Gate layer (0: unknown) */
} KilnRulesGateLayer;

typedef struct KilnRulesInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnRulesInternalApi), KILN_RULES_INTERNAL_VERSION } */
    uint32_t layout_size;     /* sizeof(KilnRulesInternalApi) (112) */
    uint32_t reserved;
    /* Managed Kiln.Rules pushes its combined RuleSets (before Gate/native overlay and before client prediction
     * stripping) and the entity's current client prediction / NoClip-restore mask. managed == NULL clears the managed
     * layer (leaving Gate and native layers intact). */
    KilnResult(KILN_CALL* set_managed)(KilnEntity entity, const KilnRulesPlayer* managed, uint32_t client_mask);
    /* Managed Kiln.Rules calls this in Leave(s) when a player leaves or a connection is replaced: clears managed,
     * entity-scoped native layers, client_mask, and the projected Gate layer. With KILN_RULES_CLEAR_KEEP_GATE, the
     * projected Gate layer is kept ONLY when incoming_handle != 0 and matches layer.owner_handle, so a departing
     * player's Gate rules can never remain on a newcomer who took the same entity id. */
    KilnResult(KILN_CALL* clear_entity_session)(KilnEntity entity, uint32_t flags, uint32_t incoming_handle);
    /* Managed Kiln.Rules mirrors rules.json here at startup and on every config reload. Marks managed as connected. */
    KilnResult(KILN_CALL* set_policy)(const KilnRulesPolicyNative* policy);
    /* Lock-free monotonic counter incremented whenever any Gate or native layer changes (or policy invalidates one). */
    uint64_t(KILN_CALL* external_revision)(void);
    /* Reads the composed external (Native + Gate) contribution for `entity` (before policy/hooks). */
    KilnResult(KILN_CALL* get_external)(KilnEntity entity, KilnRulesExternal* out);
    /* Lists entities that currently have any active external (Native or Gate) layer. */
    KilnResult(KILN_CALL* list_external_entities)(KilnEntity* out, uint32_t capacity, uint32_t* out_count);
    /* Authoritative effective rules (Managed + Native + Gate, after policy and hooks; before client prediction strip). */
    KilnResult(KILN_CALL* get_effective)(KilnEntity entity, KilnRulesPlayer* out);
    /* Effective rules beneath the Gate layer (Managed + Native, after policy and hooks). */
    KilnResult(KILN_CALL* get_below_gate)(KilnEntity entity, KilnRulesPlayer* out);
    /* Gate binder updates one of the 23 playerState.rules.* fields on `entity`. Checks policy and hooks, writes the
     * effective/clamped value (or clears when present == 0), tags owner_handle, updates hook_snapshot, and reports
     * after + status. */
    KilnResult(KILN_CALL* set_gate_field)(KilnEntity entity, uint32_t field, uint32_t present, uint32_t from_hold,
                                          double value, double saved_below, uint32_t owner_handle, double* out_after,
                                          uint32_t* out_status);
    /* Gate binder projects a character's whole Gate layer onto `entity` on rejoin (or NULL to detach on leave). */
    KilnResult(KILN_CALL* set_gate_layer)(KilnEntity entity, const KilnRulesGateLayer* layer);
    /* Gate binder reads back `entity`'s current projected Gate layer (e.g. before detaching on leave). */
    KilnResult(KILN_CALL* get_gate_layer)(KilnEntity entity, KilnRulesGateLayer* out);
    /* Null context: probe (null clock), or current server clock on its tick thread. Otherwise only
     * from a resolve_actor_collider stage. Zero connection on prediction. No pointers retained. */
    KilnResult(KILN_CALL* air_step)(void* ctx, void* actor, uint32_t entity, uint32_t connection, uint64_t step,
                                  uint32_t* clock, uint32_t* ticks);
} KilnRulesInternalApi;

#ifdef __cplusplus
}  // extern "C"

static_assert(sizeof(KilnRulesPolicyNative) == 40 && offsetof(KilnRulesPolicyNative, min_build_cost) == 8 &&
                  offsetof(KilnRulesPolicyNative, allow_extra) == 32,
              "KilnRulesPolicyNative v1 (Kiln-internal)");
static_assert(sizeof(KilnRulesExternal) == 164 && offsetof(KilnRulesExternal, values) == 24,
              "KilnRulesExternal v1 (Kiln-internal)");
static_assert(sizeof(KilnRulesGateLayer) == 48 && offsetof(KilnRulesGateLayer, floats) == 20 &&
                  offsetof(KilnRulesGateLayer, saved_float_below) == 32 &&
                  offsetof(KilnRulesGateLayer, owner_handle) == 44,
              "KilnRulesGateLayer v1 (Kiln-internal)");
static_assert(sizeof(KilnRulesInternalApi) == 112 && offsetof(KilnRulesInternalApi, set_managed) == 16 &&
                  offsetof(KilnRulesInternalApi, get_gate_layer) == 96,
              "KilnRulesInternalApi v1 (Kiln-internal)");
#endif
