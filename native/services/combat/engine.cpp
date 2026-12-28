// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat's guarded engine access: health, attributes, hits)
// kiln.combat: guarded engine access. Every raw read or engine call that depends on a layout runs under structured
// exception handling, so a wrong layout on an unknown build turns into "no value", never a crash. No C++ object with
// a destructor lives in a __try frame.
#include <windows.h>

#include "combat_internal.h"
#include "game_functions/combat.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"

namespace kc {

namespace gf = kiln::gate::functions;

HitOffsets H;
HitBits HB;
Engine E;

namespace {

bool read_attr_header(const uint8_t* comp, uint32_t* root, uint16_t* off, uint8_t* count) {
    __try {
        if (!(comp[E.attr_flags] & 1)) return false;  // AttributeComponent.flags bit 0: initialised
        *root = *reinterpret_cast<const uint32_t*>(comp);
        *off = *reinterpret_cast<const uint16_t*>(comp + E.attr_storage);
        *count = comp[E.attr_count];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_attr_desc(const uint8_t* info, uint32_t* root, uint16_t* slot) {
    __try {
        *root = *reinterpret_cast<const uint32_t*>(info);
        *slot = *reinterpret_cast<const uint16_t*>(info + E.attr_slot);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace

void* component(uintptr_t world, uint32_t hash, uint32_t entity, uint64_t* size) {
    if (!world || !entity) return nullptr;
    Slice s{};
    if (!gf::world::getComponent::call(E.owner, &s, reinterpret_cast<void*>(world), hash, entity).ok()) return nullptr;
    if (size) *size = s.size;
    return s.ptr;
}

bool health_slots(const void* registry, uint8_t* comp, int32_t** cur, int32_t** max) {
    if (!registry || !comp || E.attr_min < 0) return false;
    uint32_t root = 0;
    uint16_t off = 0;
    uint8_t count = 0;
    if (!read_attr_header(comp, &root, &off, &count)) return false;
    AttrFindResult r{};
    if (!gf::items::attrFind::call(E.owner, &r, kAttrHealth, const_cast<void*>(registry)).ok() || r.err || !r.info) return false;
    uint32_t r_root = 0;
    uint16_t s_cur = 0;
    if (!read_attr_desc(r.info, &r_root, &s_cur) || r_root != root) return false;
    AttrFindResult m{};
    if (!gf::items::attrFind::call(E.owner, &m, kAttrHealthMax, const_cast<void*>(registry)).ok() || m.err || !m.info) return false;
    uint32_t m_root = 0;
    uint16_t s_max = 0;
    if (!read_attr_desc(m.info, &m_root, &s_max) || m_root != root) return false;
    if (s_cur >= count || s_max >= count) return false;
    *cur = reinterpret_cast<int32_t*>(comp + off + s_cur * 4u);
    *max = reinterpret_cast<int32_t*>(comp + off + s_max * 4u);
    return true;
}

bool read_health(uintptr_t world, const void* registry, uint32_t entity, int32_t* cur, int32_t* max) {
    auto* comp = static_cast<uint8_t*>(component(world, kHealthHash, entity));
    int32_t *pc = nullptr, *pm = nullptr;
    if (!comp || !health_slots(registry, comp, &pc, &pm)) return false;
    __try {
        *cur = *pc;
        *max = *pm;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool add_health(const void* registry, uint8_t* comp, int32_t delta) {
    return gf::combat::attrAdd::call(E.owner, comp, registry, delta, kAttrHealth).ok();
}

bool attr_lookup(const void* registry, uint32_t id, uint32_t* root, uint16_t* slot) {
    if (!registry || E.attr_min < 0) return false;
    AttrFindResult r{};
    if (!gf::items::attrFind::call(E.owner, &r, id, const_cast<void*>(registry)).ok() || r.err || !r.info) return false;
    return read_attr_desc(r.info, root, slot);
}

bool attr_values(const uint8_t* comp, uint64_t size, uint32_t root, int32_t** values, uint8_t* count) {
    if (!comp || E.attr_min < 0 || size < static_cast<uint64_t>(E.attr_min)) return false;
    __try {
        if (!(comp[E.attr_flags] & 1)) return false;  // AttributeComponent.flags bit 0: initialised
        if (*reinterpret_cast<const uint32_t*>(comp) != root) return false;
        const uint16_t off = *reinterpret_cast<const uint16_t*>(comp + E.attr_storage);
        const uint8_t n = comp[E.attr_count];
        if (n == 0 || static_cast<uint64_t>(off) + n * 4ull > size) return false;
        *values = reinterpret_cast<int32_t*>(const_cast<uint8_t*>(comp) + off);
        *count = n;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_i32(const int32_t* p, int32_t* out) {
    __try {
        *out = *p;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool attr_add_id(const void* registry, uint8_t* comp, int32_t delta, uint32_t id) {
    return gf::combat::attrAdd::call(E.owner, comp, registry, delta, id).ok();
}

bool transform(uintptr_t world, uint32_t entity, WorldTransform* out) {
    if (!world || !entity || !E.transform_ok) return false;
    const auto r = gf::world::getEntityTransform::call(E.owner, reinterpret_cast<void*>(world), entity);
    if (!r.ok() || !r.value) return false;
    return copy_bytes(out, r.value, sizeof(WorldTransform));
}

bool actor_states(uintptr_t world, uint32_t entity, ActorStates* out, bool* has_actor) {
    *has_actor = false;
    *out = ActorStates{};
    if (E.actor_state < 0) return false;
    uint64_t size = 0;
    auto* a = static_cast<const uint8_t*>(component(world, kActorHash, entity, &size));
    if (!a || size < static_cast<uint64_t>(E.actor_state) + 8) return false;
    const bool layer = E.actor_flags >= 0 && E.actor_on >= 0 && E.actor_off >= 0 &&
                       size > static_cast<uint64_t>(E.actor_flags) && size >= static_cast<uint64_t>(E.actor_on) + 8 &&
                       size >= static_cast<uint64_t>(E.actor_off) + 8;
    __try {
        *has_actor = true;
        out->layer_known = layer;
        out->state = *reinterpret_cast<const uint64_t*>(a + E.actor_state);
        if (layer && (a[E.actor_flags] & 1)) {
            out->overrides = true;
            out->on = *reinterpret_cast<const uint64_t*>(a + E.actor_on);
            out->off = *reinterpret_cast<const uint64_t*>(a + E.actor_off);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out = ActorStates{};
        return false;
    }
}

bool actor_dead(uintptr_t world, uint32_t entity, bool* has_actor) {
    ActorStates s;
    return actor_states(world, entity, &s, has_actor) && state_has(s, s.state, kStateDead);
}

bool actor_dead_after_check(uintptr_t world, uint32_t entity, int32_t health, bool* has_actor) {
    ActorStates s;
    if (!actor_states(world, entity, &s, has_actor)) return false;
    constexpr uint64_t kDeadBit = 1ull << kStateDead;
    uint64_t next = s.state;
    if (health >= 1)
        next &= ~kDeadBit;  // death: `and [actor+state], ~0x80`
    else if (!state_has(s, next, kStateDeathSequence) && !state_has(s, next, kStateDead))
        next |= kDeadBit;   // death: `or [actor+state], 0x80`
    return state_has(s, next, kStateDead);
}

uint8_t* alloc_hit(void* impact_system) {
    if (!impact_system) return nullptr;
    const auto r = gf::combat::allocPendingHit::call(E.owner, impact_system, 0);
    return r.ok() ? static_cast<uint8_t*>(r.value) : nullptr;
}

bool already_hit(void* impact_system, uint32_t impact_id, uint32_t target) {
    if (!impact_system || !target) return false;
    const auto r = gf::combat::alreadyHit::call(E.owner, impact_system, impact_id, target);
    return r.ok() && r.value;
}

bool read_u8(const void* p, uint8_t* out) {
    if (!p) return false;
    __try {
        *out = *static_cast<const uint8_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool copy_bytes(void* dst, const void* src, size_t n) {
    if (!dst || !src) return false;
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The events-in queue of a program (what the engine puts in the iterator slot; read the same way by
// trigger_knowledge_on_kill): u32 count at +evq_count, blocks of 1 << evq_shift bytes at *(+evq_blocks), first block
// index (1-based, u16) at +evq_first, next index at block+evq_next; records packed from block+8, a record never
// crossing the block end. Calls visit(record) for each; it runs under the guard, so it only reads and copies.
// Only a queue spanning several blocks needs the visited set. A block's index is a nonzero u16. Its
// last link is unspecified: a link back around is harmless unless count would make us follow it.
// Called inside walk_queue's fault guard, with no allocation or object needing unwinding.
template <class Visit>
static bool walk_blocks(const uint8_t* base, uint16_t idx, uint32_t n, uint32_t rec, uint32_t per_block,
                        uint64_t block_size, Visit visit) {
    uint64_t seen[1024] = {};
    for (;;) {
        const uint64_t bit = uint64_t{1} << (idx % 64);
        if (!idx || (seen[idx / 64] & bit)) return false;
        seen[idx / 64] |= bit;
        const uint8_t* block = base + (idx - 1) * block_size;
        const uint32_t take = n < per_block ? n : per_block;
        for (uint32_t i = 0; i < take; ++i) visit(block + 8 + i * rec);
        n -= take;
        if (!n) return true;
        std::memcpy(&idx, block + E.evq_next, sizeof idx);
    }
}

template <class Visit>
static bool walk_queue(const uint8_t* q, int64_t rec_size, Visit visit) {
    if (!q || E.evq_count < 0 || E.evq_blocks < 0 || E.evq_first < 0 || E.evq_next < 0 || E.evq_next > 6 ||
        E.evq_shift < 3 || E.evq_shift > 20 || rec_size <= 0) return false;
    const uint64_t block_size = 1ull << E.evq_shift;
    if (static_cast<uint64_t>(rec_size) > block_size - 8 || rec_size < 4) return false;  // a record inside a block
    const uint32_t rec = static_cast<uint32_t>(rec_size);
    __try {
        const uint32_t n = *reinterpret_cast<const uint32_t*>(q + E.evq_count);
        if (n == 0) return true;
        if (n > 100000) return false;
        const uint8_t* base = *reinterpret_cast<uint8_t* const*>(q + E.evq_blocks);
        uint16_t idx = *reinterpret_cast<const uint16_t*>(q + E.evq_first);
        if (!base || !idx) return false;
        const uint32_t per_block = static_cast<uint32_t>((block_size - 8) / rec);
        if (n > per_block) return walk_blocks(base, idx, n, rec, per_block, block_size, visit);
        const uint8_t* first = base + (idx - 1) * block_size + 8;
        for (uint32_t i = 0; i < n; ++i) visit(first + i * rec);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

template <class T>
static T field_at(const uint8_t* record, int64_t at) {
    T v;
    std::memcpy(&v, record + at, sizeof v);
    return v;
}

// The u32 at each of at[0..fields) of up to cap records, to out (fields per record).
static bool walk_queue_u32s(const uint8_t* q, int64_t rec_size, const int64_t* at, uint32_t fields, uint32_t* out,
                            uint32_t cap, uint32_t* count, bool* dropped = nullptr) {
    *count = 0;
    if (fields == 0) return false;
    for (uint32_t k = 0; k < fields; ++k)
        if (at[k] < 0 || at[k] > rec_size - 4) return false;  // each id inside the record
    return walk_queue(q, rec_size, [=](const uint8_t* record) {
        if (*count >= cap) {
            if (dropped) *dropped = true;
            return;
        }
        for (uint32_t k = 0; k < fields; ++k) out[*count * fields + k] = field_at<uint32_t>(record, at[k]);
        ++*count;
    });
}

// EntityDiedEvent: E.died_rec bytes, the dead entity id at + E.died_entity (kiln.types).
bool walk_died_queue(const uint8_t* q, uint32_t* out, uint32_t cap, uint32_t* count) {
    *count = 0;
    if (E.died_rec <= 0 || E.died_entity < 0) return false;
    const int64_t at[1] = {E.died_entity};
    return walk_queue_u32s(q, E.died_rec, at, 1, out, cap, count);
}

// RevivedPlayerEvent (since 0.2.0-dev.33.23): E.revived_rec bytes, the revived player at + E.revived_target and the
// reviver at + E.revived_source (kiln.types).
bool walk_revived_queue(const uint8_t* q, RevivePair* out, uint32_t cap, uint32_t* count) {
    *count = 0;
    if (E.revived_rec <= 0 || E.revived_target < 0 || E.revived_source < 0) return false;
    static_assert(sizeof(RevivePair) == 2 * sizeof(uint32_t));  // kiln-game-value: not a game value: Kiln's own pair of two ids
    const int64_t at[2] = {E.revived_target, E.revived_source};
    return walk_queue_u32s(q, E.revived_rec, at, 2, reinterpret_cast<uint32_t*>(out), cap, count);
}

// HitEvent (since Kiln 1.0): E.blocked (reflected_hit.h blocked_layout checked every offset against the record's size). The
// game writes one HitEvent for each level a hit reaches (a weak spot, then its creature), each naming the same root target
// and impact: the first is the hit.
bool walk_blocked_queue(const uint8_t* q, BlockedHit* out, uint32_t cap, uint32_t* count, bool* dropped) {
    *count = 0;
    if (dropped) *dropped = false;
    const BlockedLayout l = E.blocked;
    if (l.rec <= 0 || !l.blocked) return false;
    // Search kept hits even after the output filled. Index them by (impact, root), keeping output in
    // arrival order. At most 256 insertions, then at most nine comparisons even in a crowded queue.
    uint16_t order[kMaxBlockedHits];
    uint32_t used = 0;
    if (cap > kMaxBlockedHits) cap = kMaxBlockedHits;
    return walk_queue(q, l.rec, [=, &order, &used](const uint8_t* record) {
        const uint32_t flags = field_at<uint32_t>(record, l.flags);
        if (!(flags & l.blocked)) return;
        BlockedHit h{};
        h.part = field_at<uint32_t>(record, l.target);
        h.target = field_at<uint32_t>(record, l.root_target);
        if (!h.target) h.target = h.part;
        h.impact = field_at<uint32_t>(record, l.impact);
        const bool broken = l.broken && (flags & l.broken);
        if (h.impact) {
            uint32_t lo = 0, hi = used;
            while (lo < hi) {
                const uint32_t mid = (lo + hi) / 2;
                BlockedHit& prior = out[order[mid]];
                if (prior.impact == h.impact && prior.target == h.target) {
                    if (broken) prior.broken = true, prior.flags |= l.broken;  // whichever level broke the guard
                    return;
                }
                if (prior.impact < h.impact || (prior.impact == h.impact && prior.target < h.target)) lo = mid + 1;
                else hi = mid;
            }
            if (*count < cap) {
                for (uint32_t i = used; i > lo; --i) order[i] = order[i - 1];
                order[lo] = static_cast<uint16_t>(*count);
                ++used;
            }
        }
        if (*count >= cap) {
            if (dropped) *dropped = true;
            return;
        }
        h.attacker = field_at<uint32_t>(record, l.root_source);
        h.source = field_at<uint32_t>(record, l.source);
        h.flags = flags;
        h.material_a = field_at<uint32_t>(record, l.material_a);
        h.material_b = field_at<uint32_t>(record, l.material_b);
        h.weapon = field_at<uint32_t>(record, l.weapon);
        h.stamina = static_cast<int32_t>(0u - field_at<uint32_t>(record, l.stamina));
        std::memcpy(h.position, record + l.position, sizeof h.position);
        h.attack = record[l.attack];
        h.broken = broken;
        out[(*count)++] = h;
    });
}

// ParryEvent (since Kiln 1.0): E.parry (reflected_hit.h parry_layout).
bool walk_parry_queue(const uint8_t* q, Parry* out, uint32_t cap, uint32_t* count, bool* dropped) {
    *count = 0;
    if (dropped) *dropped = false;
    static_assert(sizeof(Parry) == 3 * sizeof(uint32_t));  // kiln-game-value: not a game value: Kiln's own two ids and a number
    const int64_t at[3] = {E.parry.attacker, E.parry.blocker, E.parry.stamina};
    if (E.parry.rec <= 0) return false;
    return walk_queue_u32s(q, E.parry.rec, at, 3, reinterpret_cast<uint32_t*>(out), cap, count, dropped);
}

}  // namespace kc

namespace kc {

bool move_bytes(void* dst, const void* src, size_t n) {
    if (!dst || !src) return false;
    __try {
        std::memmove(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_list(const void* sys, uint8_t** data, uint64_t* count) {
    if (!sys || E.hits_pool < 0 || E.hits_count < 0) return false;
    __try {
        const auto* p = static_cast<const uint8_t*>(sys);
        *data = *reinterpret_cast<uint8_t* const*>(p + E.hits_pool);
        *count = *reinterpret_cast<const uint64_t*>(p + E.hits_count);
        return *count == 0 || *data != nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool write_count(void* sys, uint64_t count) {
    __try {
        *reinterpret_cast<uint64_t*>(static_cast<uint8_t*>(sys) + E.hits_count) = count;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_u32(const void* p, uint32_t* out) {
    if (!p) return false;
    __try {
        *out = *static_cast<const uint32_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace kc
