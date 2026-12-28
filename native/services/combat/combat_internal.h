// SPDX-License-Identifier: MIT
// kiln.combat internals: engine layouts and guarded engine calls (engine.cpp), shared with combat.cpp.
// Layouts are for svn 1285601 and resolved through sigdb/symbols/server.d/combat.json; evidence in docs/re/combat.md.
#pragma once
#include <cstdint>
#include <cstring>

#include "hold_filter.h"
#include "kiln_api.h"

namespace kc {

constexpr uint32_t fnv1a(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
constexpr uint32_t kHealthHash = fnv1a("keen::ecs::Health");                      // 0xDC101091
constexpr uint32_t kActorHash = fnv1a("keen::ecs::Actor");                        // 0x009E8B34
constexpr uint32_t kFactionHash = fnv1a("keen::ecs::Faction");
constexpr uint32_t kCurrentTransformHash = fnv1a("keen::ecs::CurrentTransform");  // 0x027AC564
constexpr uint32_t kPlayerStateHash = fnv1a("keen::ecs::PlayerState");
static_assert(kHealthHash == 0xDC101091u && kCurrentTransformHash == 0x027AC564u && kActorHash == 0x009E8B34u);

// Attribute ids (HashKey32 from the attribute resources; immediates in the game code, docs/re/combat.md).
constexpr uint32_t kAttrHealth = 0x8EB84995u;
constexpr uint32_t kAttrHealthMax = 0xDC8358BEu;

// HitCandidate (keen::ecs::HitCandidate, 0x150 B on svn 1285601; the first 0xF8 B are the HitEvent). Offsets that the
// code depends on are captured (kind, flags, healthChange, size and, since 0.2.0-dev.32.16, the entity ids of HitFields:
// hold_filter.h); the rest are from EMF's layout, re-read in applyHitToEntity / the conclusion (docs/re/combat.md).
// Kiln's damage requests take the record's two transforms from the build's reflection (reflected_hit.h DamageLayout).
struct HitOffsets : HitFields {
    int64_t size = 0x150, kind = 0x144, flags = 0x98, health_change = 0xBC;
    static constexpr int64_t position = 0x6C, normal = 0x78, direction = 0x84,
                             permission_source = 0xA8, stamina_change = 0xC0, aggro = 0xC8,
                             weapon_category = 0xD8, damage_types = 0xDC, attack_category = 0xDF, reaction = 0xE0,
                             push_back = 0xE2, target_faction = 0xF0, mana_cost = 0x140,
                             send_hit_event = 0x14C, ignore_consecutive = 0x14D;
};
extern HitOffsets H;
constexpr size_t kMaxHit = 0x200;

// The keen::ecs::HitEventFlags bits Kiln sets or tests (since 0.2.0-dev.32.16 by name from the build's reflection at
// on_ready: WasKillingBlow, WasHealing, ForceInterrupt; 0 = the name is not on this build). reflected_hit.h hit_bits.
struct HitBits {
    uint32_t killing_blow = 0, healing = 0, force_interrupt = 0;
};
extern HitBits HB;

// keen::ecs::HitEvent as the blocks program reads it from its events-in queue (since Kiln 1.0, kiln.types at on_ready:
// reflected_hit.h blocked_layout). Offsets inside the record; blocked and broken are HitEventFlags bits. rec -1: no block
// is read.
struct BlockedLayout {
    int64_t rec = -1, flags = -1, root_target = -1, target = -1, root_source = -1, source = -1, stamina = -1, impact = -1,
            material_a = -1, material_b = -1, weapon = -1, attack = -1, position = -1;
    uint32_t blocked = 0, broken = 0;
};
// keen::ecs::ParryEvent, as the parries program reads it (parry_layout).
struct ParryLayout {
    int64_t rec = -1, attacker = -1, blocker = -1, stamina = -1;
};

// Kiln's view of keen::WorldTransform (the game's GetEntityTransform result; keen::ecs::CurrentTransform holds one).
// Since 0.2.0-dev.32.16 its layout is checked against the build's reflection at on_ready (reflected_hit.h
// check_transform_layout): size, position, orientation (x, y, z, w) and scale; on a mismatch transform() answers
// nothing (E.transform_ok), so damage requests and event positions refuse instead of misreading.
struct Quat {
    float x, y, z, w;
};
#pragma pack(push, 8)
struct WorldTransform {
    int64_t pos[3];      // 32.32 fixed point metres
    Quat rot;
    float scale[3];
    uint32_t pad;
};
#pragma pack(pop)

struct Slice {
    void* ptr;
    uint64_t size;
};
struct AttrFindResult {
    uint8_t err;
    uint8_t pad[3];
    uint32_t zero;
    const uint8_t* info;  // +0 u32 rootId, + Engine::attr_slot u16 index into the component's values
};

struct Engine {
    KilnOwner owner = 0;
    int64_t hits_pool = -1, hits_count = -1;  // ImpactSystem: primary pending array {data +pool, count +count}
    int64_t actor_state = -1;                 // Actor u64 state bits; bit 7 = dead
    // The game's state test (combat/ActorStateTest): with Actor[actor_flags] bit 0 set, a state bit counts from
    // (state | on) & ~off (an override layer), otherwise from state alone. -1 = unresolved: the raw bits are used.
    int64_t actor_flags = -1, actor_on = -1, actor_off = -1;
    int64_t evq_first = -1, evq_blocks = -1, evq_count = -1, evq_next = -1, evq_shift = -1;  // event-in queue
    // keen::ecs::EntityDiedEvent: the queue's record size and deadEntityId (kiln.types at on_ready, since 0.2.0-dev.32.16;
    // reflected_hit.h died_layout). -1: no death is read.
    int64_t died_rec = -1, died_entity = -1;
    // keen::ecs::RevivedPlayerEvent: the record size, targetEntityId and sourceEntityId (kiln.types at on_ready, since
    // 0.2.0-dev.33.23; reflected_hit.h revived_layout). -1: no revive is read.
    int64_t revived_rec = -1, revived_target = -1, revived_source = -1;
    BlockedLayout blocked;  // since Kiln 1.0
    ParryLayout parry;      // since Kiln 1.0
    // The AttributeComponent and the attribute descriptor as the game's add-to-attribute reads them (sigdb
    // @combat/AttrAdd.layout, since 0.2.0-dev.32.16; inputs of combat.health): the descriptor's u16 index at
    // info + attr_slot; the component's u16 storage offset at + attr_storage, its flags byte (bit 0 initialised) at
    // + attr_flags, its value count (u8) at + attr_count; attr_min = the bytes that covers. -1: no attribute is read.
    int64_t attr_slot = -1, attr_storage = -1, attr_flags = -1, attr_count = -1, attr_min = -1;
    // fall_damage_infliction layout (docs/re/combat.md "Fall damage")
    int64_t fall_frame = 0;   // rbp-relative slot of the DynamicFallDamage pointer (signed)
    int64_t fall_pct = -1;    // DynamicFallDamage.detectedFallDamagePercentage (+0xC); distance is pct - 4
    // WorldTransform matches the build's reflection (reflected_hit.h check_transform_layout at on_ready): transform() reads
    // nothing until then, nor ever on a build where it differs
    bool transform_ok = false;
};
extern Engine E;

// ---- guarded engine access (engine.cpp). World/registry pointers come from the caller. ----
// The entity's per-entity component (NULL when absent or on a fault).
void* component(uintptr_t world, uint32_t hash, uint32_t entity, uint64_t* size = nullptr);
// Health attribute slot pointers of a Health component (false if the component is not initialised or the ids do not
// belong to it).
bool health_slots(const void* registry, uint8_t* comp, int32_t** cur, int32_t** max);
bool read_health(uintptr_t world, const void* registry, uint32_t entity, int32_t* cur, int32_t* max);
// current += delta through the game's attrAdd (formulas re-run). false on a fault.
bool add_health(const void* registry, uint8_t* comp, int32_t delta);
bool transform(uintptr_t world, uint32_t entity, WorldTransform* out);

// ---- any attribute component (kiln.combat v2 attributes; docs/re/combat.md "Attributes") ----
// attrFind of `id`: the root id of the component group it belongs to and its slot index. false: not an id of the
// registry (or a fault).
bool attr_lookup(const void* registry, uint32_t id, uint32_t* root, uint16_t* slot);
// The int32 slots of an attribute component {u32 rootId, u16 storageOffset, u8 flags, u8 count, ...}: false unless it is
// set up (flags bit 0), its rootId is `root` and its storage lies inside the component's `size` bytes.
bool attr_values(const uint8_t* comp, uint64_t size, uint32_t root, int32_t** values, uint8_t* count);
bool read_i32(const int32_t* p, int32_t* out);
// current += delta of attribute `id` through the game's attrAdd (formulas re-run, so a clamp in them applies).
bool attr_add_id(const void* registry, uint8_t* comp, int32_t delta, uint32_t id);

// An Actor's state words, read like the game's state test reads them.
struct ActorStates {
    uint64_t state = 0, on = 0, off = 0;
    bool overrides = false;  // the override layer applies (Actor[actor_flags] bit 0)
    bool layer_known = false;  // false when the reader had to fall back to raw state
};
constexpr unsigned kStateDead = 7, kStateDeathSequence = 12;  // the bits the death program tests
bool actor_states(uintptr_t world, uint32_t entity, ActorStates* out, bool* has_actor);
// The game's test of `bit` (0x3b7a0 on the server, svn 1287369), over `state` in place of the actor's own.
inline bool state_has(const ActorStates& s, uint64_t state, unsigned bit) {
    const uint64_t m = 1ull << bit;
    const uint64_t v = s.overrides ? (state | s.on) & ~s.off : state;
    return (v & m) == m;
}
// The dead mark right now (state 7 through the game's test): what the death program and the game's consumers see.
bool actor_dead(uintptr_t world, uint32_t entity, bool* has_actor);
// The dead mark as the game's death program will leave it at its next run, given the entity's current health: it
// clears the mark once Health >= 1 and sets it while Health < 1 (unless the actor already counts as dead or is in its
// death sequence, state 12). Kiln's own health writes (heal, set_health, god mode) therefore read back consistently
// in the same step.
bool actor_dead_after_check(uintptr_t world, uint32_t entity, int32_t health, bool* has_actor);
uint8_t* alloc_hit(void* impact_system);
// The conclusion's repeat-hit test for hits with ignoreConsecutive set (false when unknown).
bool already_hit(void* impact_system, uint32_t impact_id, uint32_t target);
bool read_u8(const void* p, uint8_t* out);
bool copy_bytes(void* dst, const void* src, size_t n);
bool move_bytes(void* dst, const void* src, size_t n);
bool read_u32(const void* p, uint32_t* out);
// ImpactSystem's primary pending-hit array: data pointer and count (records of H.size bytes).
bool read_list(const void* impact_system, uint8_t** data, uint64_t* count);
bool write_count(void* impact_system, uint64_t count);
// EntityDiedEvent queue walk: writes up to cap dead entity ids (record stride 0x10, entity at +8). false on a fault.
bool walk_died_queue(const uint8_t* queue, uint32_t* out, uint32_t cap, uint32_t* count);
// RevivedPlayerEvent queue walk (since 0.2.0-dev.33.23): writes up to cap (revived player, reviver) pairs. false on a
// fault or without a layout.
struct RevivePair {
    uint32_t target, source;
};
bool walk_revived_queue(const uint8_t* queue, RevivePair* out, uint32_t cap, uint32_t* count);
// HitEvent queue walk (since Kiln 1.0): the hits a guard took, and only those; every other record costs one flags read.
// Writes up to cap (at most kMaxBlockedHits); the levels of one hit (a weak spot and its creature) come as one, the first. false on a fault or
// without a layout.
inline constexpr uint32_t kMaxBlockedHits = 256;
struct BlockedHit {
    uint32_t target, part, attacker, source;
    uint32_t flags, impact, material_a, material_b, weapon;
    int32_t stamina;  // what the hit took (the record's staminaChange, negated)
    float position[3];
    uint8_t attack;
    bool broken;
};
bool walk_blocked_queue(const uint8_t* queue, BlockedHit* out, uint32_t cap, uint32_t* count, bool* dropped = nullptr);
// ParryEvent queue walk (since Kiln 1.0).
struct Parry {
    uint32_t attacker, blocker;
    int32_t stamina;
};
bool walk_parry_queue(const uint8_t* queue, Parry* out, uint32_t cap, uint32_t* count, bool* dropped = nullptr);

inline double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }

}  // namespace kc
