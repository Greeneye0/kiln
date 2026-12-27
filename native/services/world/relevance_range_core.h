// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.world.relevance portable core: per-template horizontal visibility range arithmetic, lock-free entity snapshot, and sigdb-layout readers)
// kiln.world.relevance's portable core without the game (relevance_range.cpp binds it to sigdb, kiln.gate.functions
// and Windows SEH; tests/relevance_range_test.cpp runs it on the host under ASan/UBSan and TSan).
// Every engine struct offset comes through Layout (captured by sigdb); nothing here hardcodes a game address or offset.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <map>
#include <mutex>
#include <set>
#include <vector>

#include "ecs_lookup.h"
#include "services/kiln_world_relevance.h"

namespace kw_rel {

constexpr float kDefaultNormalMeters = 100.0f;
constexpr float kDefaultFarCullingMeters = 200.0f;
constexpr float kWarnAboveMeters = 400.0f;
constexpr uint32_t kWarnManyEntities = 50u;
constexpr uint32_t kWarnManyPairs = 400u;
constexpr uint32_t kMaxObservers = 16u;
constexpr uint32_t kSnapshotSlots = 8u;
constexpr size_t kBloomWords = 128u;  // 8,192 bits = 1 KiB (L1-resident)
constexpr size_t kKeepTableCap = 256u;
constexpr uint64_t kMaxEntityMapCap = 1ull << 24;
constexpr size_t kMaxSnapshotBuckets = static_cast<size_t>(kMaxEntityMapCap) * 2u;
constexpr uint64_t kMaxTemplateMapCap = 1ull << 20;

inline bool should_warn_many_creatures(size_t active_entities, uint32_t active_observers) noexcept {
    if (active_entities >= kWarnManyEntities) return true;
    return active_observers > 0 && active_entities * static_cast<size_t>(active_observers) >= kWarnManyPairs;
}

using Guid = std::array<uint8_t, 16>;

inline bool guid_zero(const uint8_t g[16]) noexcept {
    uint64_t a = 0, b = 0;
    std::memcpy(&a, g, 8);
    std::memcpy(&b, g + 8, 8);
    return (a | b) == 0;
}

inline Guid to_guid(const uint8_t g[16]) noexcept {
    Guid out{};
    std::memcpy(out.data(), g, 16);
    return out;
}

inline uint32_t hash_entity_id(uint32_t id) noexcept {
    // 32-bit finalizer mix (MurmurHash3 fmix32) for uniform Bloom/table spread across sequential entity IDs.
    id ^= id >> 16;
    id *= 0x85ebca6bu;
    id ^= id >> 13;
    id *= 0xc2b2ae35u;
    id ^= id >> 16;
    return id;
}

// Engine offsets resolved from sigdb by relevance_range.cpp.
struct Layout {
    // From sigdb/symbols/server.d/world-relevance.json
    int64_t track_flags = -1;
    int64_t relmasks_pred_inv = -1;
    int64_t observers_count = -1;
    int64_t observers_entries = -1;
    int64_t observer_slot = -1;
    int64_t observer_pos_z = -1;
    int64_t observer_hot_x = -1;
    int64_t observer_hot_z = -1;
    int64_t observer_stride = -1;
    int64_t observer_normal_radius = -1;

    // From kiln.world / spawn / gamedata sigdb
    int64_t storage_entities = -1;
    int64_t map_bits = -1;
    int64_t map_cap = -1;
    int64_t map_keys = -1;
    int64_t map_values = -1;
    int64_t map_count = -1;
    int64_t reg_template_map = -1;         // spawn/registry.template_map (Guid[16] -> TemplateInfo*)
    int64_t reg_template_map_cap = -1;     // spawn/registry.template_map_cap (cross-check)
    int64_t reg_template_map_values = -1;  // spawn/registry.template_map_values (cross-check)
    int64_t entity_id = -1;
    int64_t record_template = -1;

    // Optional (used for live get_entity readback of game-rule templates; -1 falls back to Normal when unavailable).
    int64_t tinfo_always_relevant = -1;
    int64_t tinfo_far_culling = -1;
};

struct StepTrace {
    const char* step = "init";
    uintptr_t addr = 0;
};

inline void trace_step(StepTrace* t, const char* step, uintptr_t addr) noexcept {
    if (t) {
        t->step = step;
        t->addr = addr;
    }
}

inline bool relevance_layout_ok(const Layout& l) noexcept {
    if (l.track_flags < 4 || l.relmasks_pred_inv < 2) return false;
    if (l.observers_entries < 4 || l.observer_stride < 0x20 || l.observer_stride > 0x200) return false;
    if (l.observers_count < l.observers_entries + static_cast<int64_t>(kMaxObservers) * l.observer_stride) return false;
    if (l.observer_pos_z <= 0 || l.observer_pos_z + 4 > l.observer_stride) return false;
    if (l.observer_hot_x <= 0 || l.observer_hot_x + 4 > l.observer_stride) return false;
    if (l.observer_hot_z <= 0 || l.observer_hot_z + 4 > l.observer_stride) return false;
    if (l.observer_slot < 0 || l.observer_slot >= l.observer_stride) return false;
    if (l.observer_normal_radius < 0 || l.observer_normal_radius + 4 > l.observer_stride) return false;
    if (l.storage_entities < 0 || l.reg_template_map < 0 || l.entity_id < 0 || l.record_template < 0) return false;
    if (l.map_bits < 0 || l.map_cap < 0 || l.map_keys < 0 || l.map_values < 0 || l.map_count < 0) return false;
    if (l.reg_template_map_cap != l.reg_template_map + l.map_cap) return false;
    if (l.reg_template_map_values != l.reg_template_map + l.map_values) return false;
    return true;
}

// Portable exact unsigned 128-bit arithmetic (avoids __int128 for MSVC compatibility and guarantees zero UB for
// arbitrary int32 world coordinates and finite float32 visibility ranges up to FLT_MAX).
struct U128 {
    uint64_t hi = 0;
    uint64_t lo = 0;
};

inline U128 mul_u64(uint64_t a, uint64_t b) noexcept {
    const uint64_t a_lo = a & 0xffffffffull, a_hi = a >> 32;
    const uint64_t b_lo = b & 0xffffffffull, b_hi = b >> 32;
    const uint64_t p0 = a_lo * b_lo;
    const uint64_t p1 = a_lo * b_hi;
    const uint64_t p2 = a_hi * b_lo;
    const uint64_t p3 = a_hi * b_hi;
    const uint64_t mid = (p0 >> 32) + (p1 & 0xffffffffull) + (p2 & 0xffffffffull);
    U128 out;
    out.lo = (p0 & 0xffffffffull) | (mid << 32);
    out.hi = p3 + (p1 >> 32) + (p2 >> 32) + (mid >> 32);
    return out;
}

inline U128 add_u128(U128 a, U128 b) noexcept {
    U128 out;
    out.lo = a.lo + b.lo;
    out.hi = a.hi + b.hi + (out.lo < a.lo ? 1ull : 0ull);
    return out;
}

inline bool u128_le(U128 a, U128 b) noexcept { return a.hi < b.hi || (a.hi == b.hi && a.lo <= b.lo); }
inline bool u128_ge(U128 a, U128 b) noexcept { return a.hi > b.hi || (a.hi == b.hi && a.lo >= b.lo); }

inline uint64_t abs_diff_i32(int32_t a, int32_t b) noexcept {
    const int64_t d = static_cast<int64_t>(a) - static_cast<int64_t>(b);
    return static_cast<uint64_t>(d < 0 ? -d : d);
}

inline U128 dist_sq_2d(int32_t x0, int32_t z0, int32_t x1, int32_t z1) noexcept {
    const uint64_t dx = abs_diff_i32(x0, x1);
    const uint64_t dz = abs_diff_i32(z0, z1);
    return add_u128(mul_u64(dx, dx), mul_u64(dz, dz));
}

template <typename T>
inline T read_raw(const uint8_t* base, int64_t offset) noexcept {
    T v{};
    std::memcpy(&v, base + offset, sizeof v);
    return v;
}

// Recomputes RelMasks.cur_main_inv (+0) for one entity with custom `range_meters` (> 0).
// Leaves `RelMasks.pred_inv` (+L.relmasks_pred_inv) and non-active player bits untouched.
// Preserves alwaysRelevant (`track_flags & 1`).
// Uses each observer's adaptive send factor (`normalRadius / 100.0f`), main position (posX, posZ),
// second streaming point (hotX, hotZ), and +-2 m enter/leave hysteresis against `prev_cur_mask`.
inline bool apply_custom_range(uint16_t prev_cur_mask, uint8_t* masks_base, uint8_t track_flags, const int32_t pos[3],
                               const uint8_t* observers_base, const Layout& l, float range_meters,
                               StepTrace* trace = nullptr) noexcept {
    if (!masks_base || !pos || !observers_base || !(range_meters > 0.0f) || !std::isfinite(range_meters)) return false;
    if ((track_flags & 1u) != 0) return false;  // alwaysRelevant: never restrict

    trace_step(trace, "rel.observers_count", reinterpret_cast<uintptr_t>(observers_base + l.observers_count));
    const uint8_t raw_count = read_raw<uint8_t>(observers_base, l.observers_count);
    const uint32_t count = raw_count < kMaxObservers ? static_cast<uint32_t>(raw_count) : kMaxObservers;
    if (count == 0) return false;

    trace_step(trace, "rel.masks_read", reinterpret_cast<uintptr_t>(masks_base));
    uint16_t mask = 0;
    std::memcpy(&mask, masks_base, sizeof mask);

    // Maximum possible horizontal Euclidean distance between two int32 coordinates is sqrt(2) * (2^32 - 1) ~ 6.074e9 m.
    constexpr double kUniverseDiagMeters = 6.1e9;

    const uint8_t* entry = observers_base + l.observers_entries;
    for (uint32_t i = 0; i < count; ++i, entry += l.observer_stride) {
        trace_step(trace, "rel.observer_entry", reinterpret_cast<uintptr_t>(entry));
        const uint8_t slot = read_raw<uint8_t>(entry, l.observer_slot);
        if (slot >= kMaxObservers) continue;
        const uint16_t bit = static_cast<uint16_t>(1u << slot);

        const float normal_r = read_raw<float>(entry, l.observer_normal_radius);
        const double factor = (std::isfinite(normal_r) && normal_r > 0.0f) ? (static_cast<double>(normal_r) / 100.0) : 0.0;
        const double scaled = static_cast<double>(range_meters) * factor;

        if (!std::isfinite(scaled) || scaled >= kUniverseDiagMeters) {
            mask &= static_cast<uint16_t>(~bit);  // bit 0 = relevant
            continue;
        }

        const uint64_t r = scaled > 0.0 ? static_cast<uint64_t>(std::floor(scaled)) : 0ull;
        const uint64_t enter = r > 2ull ? (r - 2ull) : 0ull;
        const uint64_t leave = r + 2ull;
        const U128 enter2 = mul_u64(enter, enter);
        const U128 leave2 = mul_u64(leave, leave);

        const int32_t px = read_raw<int32_t>(entry, 0);
        const int32_t pz = read_raw<int32_t>(entry, l.observer_pos_z);
        const int32_t hx = read_raw<int32_t>(entry, l.observer_hot_x);
        const int32_t hz = read_raw<int32_t>(entry, l.observer_hot_z);

        trace_step(trace, "rel.pos_read", reinterpret_cast<uintptr_t>(pos));
        const U128 d2_main = dist_sq_2d(pos[0], pos[2], px, pz);
        const U128 d2_hot = dist_sq_2d(pos[0], pos[2], hx, hz);

        const bool outside_leave = u128_ge(d2_main, leave2) && u128_ge(d2_hot, leave2);
        const bool inside_enter = u128_le(d2_main, enter2) || u128_le(d2_hot, enter2);

        if (outside_leave) {
            mask |= bit;  // bit 1 = not relevant
        } else if (inside_enter) {
            mask &= static_cast<uint16_t>(~bit);  // bit 0 = relevant
        } else {
            // Hysteresis deadband (enter < d < leave): preserve prior relevance bit for this player slot.
            mask = static_cast<uint16_t>((mask & static_cast<uint16_t>(~bit)) | (prev_cur_mask & bit));
        }
    }

    trace_step(trace, "rel.masks_write", reinterpret_cast<uintptr_t>(masks_base));
    std::memcpy(masks_base, &mask, sizeof mask);
    return true;
}

// ---- Template rule table (owner-layered direct/block rules + registry override) ------------------------------------

struct ActiveRule {
    Guid guid{};
    float range_meters = 0.0f;
};

class RuleTable {
public:
    struct OwnerLayer {
        KilnOwner owner = 0;
        float range_meters = 0.0f;
    };
    struct Entry {
        bool has_registry = false;
        float registry_meters = 0.0f;
        KilnOwner registry_owner = 0;
        std::vector<OwnerLayer> layers;  // oldest -> newest; back() wins when !has_registry

        float effective() const noexcept {
            if (has_registry) return registry_meters;
            return layers.empty() ? 0.0f : layers.back().range_meters;
        }
        bool empty() const noexcept { return !has_registry && layers.empty(); }
    };

    KilnResult set_template(KilnOwner owner, const uint8_t guid[16], float range_meters, bool* out_warn_large,
                            bool* out_need_hook) {
        if (out_warn_large) *out_warn_large = false;
        if (out_need_hook) *out_need_hook = false;
        if (!guid || guid_zero(guid) || !std::isfinite(range_meters) || range_meters < 0.0f) return KILN_ERR_INVALID_ARGUMENT;

        std::lock_guard lock(mu_);
        const Guid key = to_guid(guid);
        auto it = entries_.find(key);
        if (range_meters == 0.0f) {
            if (it != entries_.end()) {
                auto& v = it->second.layers;
                const size_t before = v.size();
                v.erase(std::remove_if(v.begin(), v.end(), [owner](const OwnerLayer& l) { return l.owner == owner; }), v.end());
                if (v.size() != before) {
                    if (it->second.empty()) entries_.erase(it);
                    recount_locked();
                }
            }
            if (out_need_hook) *out_need_hook = active_count_.load(std::memory_order_relaxed) > 0;
            return KILN_OK;
        }

        Entry& e = (it != entries_.end()) ? it->second : entries_[key];
        auto& v = e.layers;
        v.erase(std::remove_if(v.begin(), v.end(), [owner](const OwnerLayer& l) { return l.owner == owner; }), v.end());
        v.push_back(OwnerLayer{owner, range_meters});
        recount_locked();

        if (range_meters > kWarnAboveMeters && warned_owners_.insert(owner).second) {
            if (out_warn_large) *out_warn_large = true;
        }
        if (out_need_hook) *out_need_hook = active_count_.load(std::memory_order_relaxed) > 0;
        return KILN_OK;
    }

    KilnResult set_registry(const uint8_t guid[16], float range_meters, KilnOwner owner, bool* out_warn_large,
                            bool* out_need_hook) {
        if (out_warn_large) *out_warn_large = false;
        if (out_need_hook) *out_need_hook = false;
        if (!guid || guid_zero(guid) || std::isnan(range_meters) || std::isinf(range_meters)) return KILN_ERR_INVALID_ARGUMENT;

        std::lock_guard lock(mu_);
        const Guid key = to_guid(guid);
        auto it = entries_.find(key);
        if (range_meters < 0.0f) {
            // Sentinel (< 0): clear registry override; fall back to direct/block layers or game's rule.
            if (it != entries_.end() && it->second.has_registry) {
                it->second.has_registry = false;
                it->second.registry_meters = 0.0f;
                it->second.registry_owner = 0;
                if (it->second.empty()) entries_.erase(it);
                recount_locked();
            }
            if (out_need_hook) *out_need_hook = active_count_.load(std::memory_order_relaxed) > 0;
            return KILN_OK;
        }

        Entry& e = (it != entries_.end()) ? it->second : entries_[key];
        e.has_registry = true;
        e.registry_meters = range_meters;
        e.registry_owner = owner;
        recount_locked();

        if (range_meters > kWarnAboveMeters && warned_owners_.insert(owner).second) {
            if (out_warn_large) *out_warn_large = true;
        }
        if (out_need_hook) *out_need_hook = active_count_.load(std::memory_order_relaxed) > 0;
        return KILN_OK;
    }

    uint32_t clear_owner(KilnOwner owner) {
        std::lock_guard lock(mu_);
        uint32_t removed = 0;
        for (auto it = entries_.begin(); it != entries_.end();) {
            auto& v = it->second.layers;
            const size_t before = v.size();
            v.erase(std::remove_if(v.begin(), v.end(), [owner](const OwnerLayer& l) { return l.owner == owner; }), v.end());
            if (v.size() != before) ++removed;
            if (it->second.empty())
                it = entries_.erase(it);
            else
                ++it;
        }
        warned_owners_.erase(owner);
        if (removed) recount_locked();
        return removed;
    }

    void clear_registry_all() {
        std::lock_guard lock(mu_);
        bool changed = false;
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (it->second.has_registry) {
                it->second.has_registry = false;
                it->second.registry_meters = 0.0f;
                it->second.registry_owner = 0;
                changed = true;
            }
            if (it->second.empty())
                it = entries_.erase(it);
            else
                ++it;
        }
        if (changed) recount_locked();
    }

    void clear_all() {
        std::lock_guard lock(mu_);
        entries_.clear();
        warned_owners_.clear();
        active_count_.store(0, std::memory_order_release);
        revision_.fetch_add(1, std::memory_order_release);
    }

    void get_template(const uint8_t guid[16], KilnWorldRelevanceTemplateInfo* out) const {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(to_guid(guid));
        if (it == entries_.end()) {
            out->has_registry = 0;
            out->range_meters = 0.0f;
            out->registry_meters = 0.0f;
            out->owner_layers = 0;
            out->owner_meters = 0.0f;
            return;
        }
        const Entry& e = it->second;
        out->has_registry = e.has_registry ? 1u : 0u;
        out->range_meters = e.effective();
        out->registry_meters = e.has_registry ? e.registry_meters : 0.0f;
        out->owner_layers = static_cast<uint32_t>(e.layers.size());
        out->owner_meters = e.layers.empty() ? 0.0f : e.layers.back().range_meters;
    }

    float effective_for(const uint8_t guid[16]) const {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(to_guid(guid));
        return it == entries_.end() ? 0.0f : it->second.effective();
    }

    void active_rules(std::vector<ActiveRule>& out, uint64_t* out_rev) const {
        std::lock_guard lock(mu_);
        out.clear();
        for (const auto& [guid, e] : entries_) {
            const float r = e.effective();
            if (r > 0.0f) out.push_back(ActiveRule{guid, r});
        }
        if (out_rev) *out_rev = revision_.load(std::memory_order_relaxed);
    }

    uint32_t active_count() const noexcept { return active_count_.load(std::memory_order_acquire); }

    uint64_t revision() const noexcept { return revision_.load(std::memory_order_acquire); }

private:
    void recount_locked() noexcept {
        uint32_t n = 0;
        for (const auto& [_, e] : entries_)
            if (e.effective() > 0.0f) ++n;
        active_count_.store(n, std::memory_order_release);
        revision_.fetch_add(1, std::memory_order_release);
    }

    mutable std::mutex mu_;
    std::map<Guid, Entry> entries_;
    std::set<KilnOwner> warned_owners_;
    std::atomic<uint32_t> active_count_{0};
    std::atomic<uint64_t> revision_{0};
};

// ---- Lock-free 8-slot reader-counted per-step entity snapshot -------------------------------------------------------
// Writer: ObserverList After hook on the server world thread (rebuilt before RelevanceBatchWorker runs), plus clear()
// on rule removal, world stop, or fault. Serialized by publish_mu_.
// Readers: RelevanceScalar / RelevanceAvx2 hooks on concurrent worker threads (no mutex, no allocation).
//
// Correctness protocol:
//  - `current_` packs `(gen << 4) | (has_items << 3) | idx`: emptiness is atomic with generation and slot index.
//  - Each slot carries a per-slot even/odd `seq` counter: writers bump `seq` to odd (release) before mutating
//    `observers_ptr`/`bloom`/`table` (release) and to even (release) after; Bloom-miss readers load `observers_ptr`
//    and `bloom[word]` with acquire and re-verify `seq` (acquire) and `current_` (acquire), so any value read from a
//    concurrent refill synchronizes-with the writer and forces a retry (zero RMWs on misses, TSan-clean).
//  - Table readers pin `slots_[idx].readers` with `seq_cst` and re-check `current_` (`seq_cst`), pairing with writers'
//    `current_.store(..., seq_cst)` + `slots_[cand].readers.load(seq_cst)` (Dekker ordering) so `s.table` is never
//    mutated or freed while any reader probes it.
//  - `clear()` flips `has_items = 0` in `current_` without requiring a free slot (cannot fail even when slots are
//    pinned) and reclaims oversized `table` capacity from all idle slots.
struct EntityRange {
    uint32_t entity_id = 0;
    float range_meters = 0.0f;
};

class EntitySnapshot {
public:
    static constexpr uint64_t kIdxMask = kSnapshotSlots - 1u;
    static constexpr uint64_t kHasItemsBit = kSnapshotSlots;
    static constexpr uint32_t kGenShift = 4u;
    static_assert((kSnapshotSlots & (kSnapshotSlots - 1u)) == 0 && kSnapshotSlots == 8u);

    struct Bucket {
        uint32_t entity_id = 0;
        float range_meters = 0.0f;
    };

    // Publishes a new snapshot for `observers_ptr`. Serializes concurrent writers (ObserverList After, owner
    // retirement, world stop, fault clear) while keeping worker-thread readers 100% lock-free.
    // Returns false only if every non-current slot is simultaneously pinned by readers (clearing never fails).
    bool publish(uintptr_t observers_ptr, const EntityRange* items, size_t count) {
        std::lock_guard lock(publish_mu_);
        size_t valid_count = 0;
        if (observers_ptr && items && count > 0) {
            for (size_t i = 0; i < count; ++i) {
                if (items[i].entity_id != 0 && items[i].range_meters > 0.0f && std::isfinite(items[i].range_meters))
                    ++valid_count;
            }
        }

        const uint64_t cur_tag = current_.load(std::memory_order_acquire);
        const uint32_t cur = static_cast<uint32_t>(cur_tag & kIdxMask);
        const bool cur_has_items = (cur_tag & kHasItemsBit) != 0;

        if (valid_count == 0) {
            const uint64_t next_tag = (((cur_tag >> kGenShift) + 1ull) << kGenShift) | static_cast<uint64_t>(cur);
            current_.store(next_tag, std::memory_order_seq_cst);
            active_entities_.store(0, std::memory_order_release);
            reclaim_idle_slots_locked(kSnapshotSlots);
            return true;
        }

        uint32_t next = kSnapshotSlots;
        for (uint32_t offset = 1; offset < kSnapshotSlots; ++offset) {
            const uint32_t cand = (cur + offset) % kSnapshotSlots;
            if (slots_[cand].readers.load(std::memory_order_seq_cst) == 0) {
                next = cand;
                break;
            }
        }
        if (next == kSnapshotSlots && !cur_has_items && slots_[cur].readers.load(std::memory_order_seq_cst) == 0) {
            next = cur;
        }
        if (next == kSnapshotSlots) return false;

        const size_t capped = valid_count > (kMaxSnapshotBuckets / 2u) ? (kMaxSnapshotBuckets / 2u) : valid_count;
        size_t cap = 16;
        while (cap < capped * 2u && cap < kMaxSnapshotBuckets) cap <<= 1;

        Slot& s = slots_[next];
        const uint64_t seq0 = s.seq.load(std::memory_order_relaxed);
        s.seq.store(seq0 + 1ull, std::memory_order_release);

        s.observers_ptr.store(observers_ptr, std::memory_order_release);
        for (size_t w = 0; w < kBloomWords; ++w) s.bloom[w].store(0, std::memory_order_release);

        if (s.table.capacity() > kKeepTableCap && s.table.capacity() > cap * 4u) {
            std::vector<Bucket>().swap(s.table);
        }
        s.table.assign(cap, Bucket{0, 0.0f});
        s.mask = static_cast<uint32_t>(cap - 1u);

        uint32_t inserted = 0;
        for (size_t i = 0; i < count && inserted < capped; ++i) {
            const uint32_t id = items[i].entity_id;
            const float r = items[i].range_meters;
            if (!id || !(r > 0.0f) || !std::isfinite(r)) continue;
            const uint32_t h = hash_entity_id(id);
            const size_t word = (h >> 6) & (kBloomWords - 1u);
            const uint64_t bit = uint64_t{1} << (h & 63u);
            s.bloom[word].store(s.bloom[word].load(std::memory_order_relaxed) | bit, std::memory_order_release);
            uint32_t pos = h & s.mask;
            while (s.table[pos].entity_id != 0 && s.table[pos].entity_id != id) pos = (pos + 1u) & s.mask;
            if (s.table[pos].entity_id == 0) ++inserted;
            s.table[pos] = Bucket{id, r};
        }
        s.count = inserted;
        s.seq.store(seq0 + 2ull, std::memory_order_release);

        const uint64_t next_tag = (((cur_tag >> kGenShift) + 1ull) << kGenShift) | kHasItemsBit | static_cast<uint64_t>(next);
        current_.store(next_tag, std::memory_order_seq_cst);
        active_entities_.store(inserted, std::memory_order_release);
        reclaim_idle_slots_locked(next);
        return true;
    }

    void clear() {
        std::lock_guard lock(publish_mu_);
        const uint64_t cur_tag = current_.load(std::memory_order_acquire);
        const uint64_t next_tag = (((cur_tag >> kGenShift) + 1ull) << kGenShift) | (cur_tag & kIdxMask);
        current_.store(next_tag, std::memory_order_seq_cst);
        active_entities_.store(0, std::memory_order_release);
        reclaim_idle_slots_locked(kSnapshotSlots);
    }

    bool empty() const noexcept { return (current_.load(std::memory_order_acquire) & kHasItemsBit) == 0; }

    uint32_t active_entities() const noexcept { return active_entities_.load(std::memory_order_acquire); }

    size_t max_table_capacity() const {
        std::lock_guard lock(publish_mu_);
        size_t best = 0;
        for (const Slot& s : slots_) best = std::max(best, s.table.capacity());
        return best;
    }

    // Fast lock-free lookup on worker threads.
    // Returns true and sets *out_range (> 0) iff `observers_ptr` matches the server's active Observers*
    // and `entity_id` is in the snapshot.
    // The 99.9%+ miss path performs pure atomic loads only (zero atomic RMWs / zero cache-line bouncing).
    bool lookup(uintptr_t observers_ptr, uint32_t entity_id, float* out_range) const noexcept {
        if (!observers_ptr || !entity_id) return false;
        const uint32_t h = hash_entity_id(entity_id);
        const size_t word = (h >> 6) & (kBloomWords - 1u);
        const uint64_t bit = uint64_t{1} << (h & 63u);
        for (int attempt = 0; attempt < 1024; ++attempt) {
            const uint64_t tag = current_.load(std::memory_order_acquire);
            if ((tag & kHasItemsBit) == 0) return false;
            const uint32_t idx = static_cast<uint32_t>(tag & kIdxMask);
            const Slot& s = slots_[idx];
            const uint64_t seq1 = s.seq.load(std::memory_order_acquire);
            if ((seq1 & 1ull) != 0) continue;
            const bool bloom_hit = (s.observers_ptr.load(std::memory_order_acquire) == observers_ptr) &&
                                   ((s.bloom[word].load(std::memory_order_acquire) & bit) != 0);
            if (!bloom_hit) {
                if (s.seq.load(std::memory_order_acquire) != seq1 || current_.load(std::memory_order_acquire) != tag)
                    continue;
                return false;
            }
            s.readers.fetch_add(1, std::memory_order_seq_cst);
            if (current_.load(std::memory_order_seq_cst) != tag || s.seq.load(std::memory_order_acquire) != seq1) {
                s.readers.fetch_sub(1, std::memory_order_acq_rel);
                continue;
            }
            bool found = false;
            float range = 0.0f;
            if (s.observers_ptr.load(std::memory_order_relaxed) == observers_ptr && s.count > 0 && !s.table.empty()) {
                uint32_t pos = h & s.mask;
                for (uint32_t probe = 0; probe <= s.mask; ++probe) {
                    const Bucket& b = s.table[pos];
                    if (b.entity_id == 0) break;
                    if (b.entity_id == entity_id) {
                        found = true;
                        range = b.range_meters;
                        break;
                    }
                    pos = (pos + 1u) & s.mask;
                }
            }
            s.readers.fetch_sub(1, std::memory_order_acq_rel);
            if (found && out_range) *out_range = range;
            return found;
        }
        return false;
    }

#ifdef KILN_RELEVANCE_TEST_HOOKS
    uint32_t test_current_slot() const noexcept { return static_cast<uint32_t>(current_.load(std::memory_order_acquire) & kIdxMask); }
    void test_pin_slot(uint32_t idx) const noexcept { slots_[idx & kIdxMask].readers.fetch_add(1, std::memory_order_seq_cst); }
    void test_unpin_slot(uint32_t idx) const noexcept { slots_[idx & kIdxMask].readers.fetch_sub(1, std::memory_order_acq_rel); }
#endif

private:
    struct Slot {
        mutable std::atomic<uint32_t> readers{0};
        std::atomic<uint64_t> seq{0};
        std::atomic<uintptr_t> observers_ptr{0};
        uint32_t count = 0;
        uint32_t mask = 0;
        std::atomic<uint64_t> bloom[kBloomWords]{};
        std::vector<Bucket> table;
    };

    void reclaim_idle_slots_locked(uint32_t keep_idx) {
        for (uint32_t i = 0; i < kSnapshotSlots; ++i) {
            if (i == keep_idx) continue;
            Slot& s = slots_[i];
            if (s.table.capacity() <= kKeepTableCap) continue;
            if (s.readers.load(std::memory_order_seq_cst) != 0) continue;
            const uint64_t seq0 = s.seq.load(std::memory_order_relaxed);
            s.seq.store(seq0 + 1ull, std::memory_order_release);
            s.observers_ptr.store(0, std::memory_order_release);
            std::vector<Bucket>().swap(s.table);
            s.count = 0;
            s.mask = 0;
            s.seq.store(seq0 + 2ull, std::memory_order_release);
        }
    }

    mutable std::mutex publish_mu_;
    Slot slots_[kSnapshotSlots];
    std::atomic<uint64_t> current_{0};
    std::atomic<uint32_t> active_entities_{0};
};

// ---- Engine ECS storage walkers (run under SEH in relevance_range.cpp; host-tested directly) ------------------------

struct ResolvedTemplate {
    uintptr_t template_info = 0;
    float range_meters = 0.0f;
};

// Resolves each active custom-range GUID to its live TemplateInfo* from `registry + L.reg_template_map`
// (`spawn/registry.template_map`: HashMap<Guid[16], TemplateInfo*>). Compares the 16-byte key table first
// so non-matching templates never dereference their values, and verifies matching TemplateInfo* starts with
// the same 16-byte GUID. Returns false if the template map header or a matched TemplateInfo disagrees.
inline bool resolve_templates_in_registry(uintptr_t registry, const Layout& l, const ActiveRule* rules, size_t rule_count,
                                          std::vector<ResolvedTemplate>& out, uintptr_t* out_tmap_vals = nullptr,
                                          StepTrace* trace = nullptr) noexcept {
    out.clear();
    if (out_tmap_vals) *out_tmap_vals = 0;
    if (!registry || !rule_count) return true;
    const uintptr_t map_addr = registry + static_cast<uintptr_t>(l.reg_template_map);
    trace_step(trace, "tmap.header", map_addr);
    const auto* map = reinterpret_cast<const uint8_t*>(map_addr);
    const uint64_t cap = read_raw<uint64_t>(map, l.map_cap);
    const uint32_t cnt = read_raw<uint32_t>(map, l.map_count);
    const uintptr_t vals_ptr = read_raw<uintptr_t>(map, l.map_values);
    if (out_tmap_vals) *out_tmap_vals = vals_ptr;
    if (cnt == 0) return true;
    if (cap == 0 || (cap & (cap - 1)) != 0 || cap > kMaxTemplateMapCap) return false;
    const auto* bits = reinterpret_cast<const uint64_t*>(read_raw<uintptr_t>(map, l.map_bits));
    const auto* keys = reinterpret_cast<const uint8_t*>(read_raw<uintptr_t>(map, l.map_keys));
    const auto* vals = reinterpret_cast<const uintptr_t*>(vals_ptr);
    if (!bits || !keys || !vals) return false;

    const uint64_t words = (cap + 63ull) / 64ull;
    for (uint64_t w = 0; w < words; ++w) {
        trace_step(trace, "tmap.bits", reinterpret_cast<uintptr_t>(bits + w));
        uint64_t word = bits[w];
        while (word) {
            const uint64_t slot = (w << 6) + static_cast<uint64_t>(std::countr_zero(word));
            word &= word - 1;
            if (slot >= cap) break;
            const uint8_t* key = keys + slot * 16u;
            trace_step(trace, "tmap.key", reinterpret_cast<uintptr_t>(key));
            size_t matched_rule = rule_count;
            for (size_t r = 0; r < rule_count; ++r) {
                if (std::memcmp(key, rules[r].guid.data(), 16) == 0) {
                    matched_rule = r;
                    break;
                }
            }
            if (matched_rule == rule_count) continue;

            trace_step(trace, "tmap.val", reinterpret_cast<uintptr_t>(vals + slot));
            const uintptr_t ti = vals[slot];
            if (!ti) return false;
            trace_step(trace, "tmap.tinfo_guid", ti);
            if (std::memcmp(reinterpret_cast<const uint8_t*>(ti), key, 16) != 0) return false;
            out.push_back(ResolvedTemplate{ti, rules[matched_rule].range_meters});
            if (out.size() == rule_count) return true;
        }
    }
    return true;
}

// The entity map's arrays as they lie now. The game replaces them when the map grows.
struct EntityMapView {
    uintptr_t storage = 0;
    const uint64_t* bits = nullptr;
    const uint32_t* keys = nullptr;
    const uintptr_t* vals = nullptr;
    uint64_t cap = 0;

    bool operator==(const EntityMapView&) const = default;
    bool has(uint64_t slot) const noexcept { return ((bits[slot >> 6] >> (slot & 63u)) & 1u) != 0; }
};

// What one step read (host tests and benchmarks count with it).
struct WalkCost {
    uint64_t words = 0;    // words of the map's occupancy bits, 64 slots each
    uint64_t records = 0;  // entity records
    bool whole_map = false;
};

// The living entities of the templates with a range, kept from step to step. A dedicated server's entity map has 2^20
// slots, and reading all of it with every record each step took up to a millisecond in a world of 100,000 entities. So a
// step reads one part of the map for entities that are new, and looks the others up by their id. All of the map is read
// at once at the first step, when the caller says so (another range, another template, another world) and when the map's
// arrays are not the ones of the step before.
//
// An entity that is gone leaves the list in the same step. An id that the game gave to another entity follows that one's
// template in the same step: the template is read again every step, and only the template decides the range.
class EntityWalk {
public:
    static constexpr uint64_t kParts = 16;  // a new entity is normally found within this many steps

    // Runs once per server step, right before the game's relevance jobs. Returns false if the map is not what the layout
    // says it is; `out` is then not to be used.
    bool step(uintptr_t storage, const Layout& l, const ResolvedTemplate* targets, size_t target_count, bool whole_map,
              std::vector<EntityRange>& out, uint64_t* out_map_cap = nullptr, uint32_t* out_map_count = nullptr,
              StepTrace* trace = nullptr, WalkCost* cost = nullptr) noexcept {
        out.clear();
        if (out_map_cap) *out_map_cap = 0;
        if (out_map_count) *out_map_count = 0;
        if (!storage || !target_count) {
            forget();
            return true;
        }
        const uintptr_t map_addr = storage + static_cast<uintptr_t>(l.storage_entities);
        trace_step(trace, "emap.header", map_addr);
        const auto* map = reinterpret_cast<const uint8_t*>(map_addr);
        const uint32_t count = read_raw<uint32_t>(map, l.map_count);
        const EntityMapView now{storage, reinterpret_cast<const uint64_t*>(read_raw<uintptr_t>(map, l.map_bits)),
                                reinterpret_cast<const uint32_t*>(read_raw<uintptr_t>(map, l.map_keys)),
                                reinterpret_cast<const uintptr_t*>(read_raw<uintptr_t>(map, l.map_values)),
                                read_raw<uint64_t>(map, l.map_cap)};
        if (out_map_cap) *out_map_cap = now.cap;
        if (out_map_count) *out_map_count = count;
        if (count == 0) {
            forget();
            return true;
        }
        if (now.cap == 0 || (now.cap & (now.cap - 1)) != 0 || now.cap > kMaxEntityMapCap) return false;
        if (!now.bits || !now.keys || !now.vals) return false;

        const uint64_t words = (now.cap + 63ull) / 64ull;
        const uint64_t part = (words + kParts - 1ull) / kParts;
        Reader r{now, l, targets, target_count, trace, cost};
        if (whole_map || !(now == map_) || part + 1ull >= words) {
            known_.clear();
            next_ = 0;
            map_ = now;
            if (cost) cost->whole_map = true;
            read_words(r, 0, words);
        } else {
            // The word before the part too: when an entity goes, the game moves the ones behind it back, and one of them
            // may have moved out of this part since the last step. Before the first part that is the map's last word.
            const uint64_t first = next_, last = std::min(first + part, words);
            const uint64_t before = first ? first - 1ull : words - 1ull;
            next_ = last == words ? 0 : last;

            size_t kept = 0;
            for (const Known& k : known_) {
                uint64_t slot = k.slot;
                if (!find(r, k.entity_id, &slot)) continue;
                const uint64_t word = slot >> 6;
                if ((word >= first && word < last) || word == before) continue;  // read_words finds it below
                float range = 0.0f;
                if (range_of(r, slot, &range)) known_[kept++] = Known{slot, k.entity_id, range};
            }
            known_.resize(kept);
            read_words(r, before, before + 1ull);
            read_words(r, first, last);
        }
        for (const Known& k : known_) out.push_back(EntityRange{k.entity_id, k.range_meters});
        return true;
    }

    void forget() noexcept {
        std::vector<Known>().swap(known_);
        map_ = EntityMapView{};
        next_ = 0;
    }

private:
    struct Known {
        uint64_t slot = 0;
        uint32_t entity_id = 0;
        float range_meters = 0.0f;
    };
    struct Reader {
        const EntityMapView& map;
        const Layout& l;
        const ResolvedTemplate* targets;
        size_t target_count;
        StepTrace* trace;
        WalkCost* cost;
    };

    // Where the map holds `id` now: where it was, or else from its hash on, as the game looks it up.
    static bool find(const Reader& r, uint32_t id, uint64_t* slot) noexcept {
        const EntityMapView& m = r.map;
        trace_step(r.trace, "emap.known", reinterpret_cast<uintptr_t>(m.keys + *slot));
        if (m.has(*slot) && m.keys[*slot] == id) return true;
        uint64_t s = kw::ecs::engine::id_hash(id) & (m.cap - 1ull);
        const uint64_t probes = std::min<uint64_t>(m.cap, kw::ecs::engine::kMaxProbe);
        for (uint64_t n = 0; n < probes && m.has(s); ++n, s = (s + 1ull) & (m.cap - 1ull)) {
            trace_step(r.trace, "emap.probe", reinterpret_cast<uintptr_t>(m.keys + s));
            if (m.keys[s] == id) {
                *slot = s;
                return true;
            }
        }
        return false;
    }

    // Whether the entity in this occupied slot is of a template with a range.
    static bool range_of(const Reader& r, uint64_t slot, float* range) noexcept {
        trace_step(r.trace, "emap.val", reinterpret_cast<uintptr_t>(r.map.vals + slot));
        const uintptr_t rec = r.map.vals[slot];
        if (!rec) return false;
        if (r.cost) ++r.cost->records;
        trace_step(r.trace, "emap.rec_template", rec + static_cast<uintptr_t>(r.l.record_template));
        const uintptr_t ti = read_raw<uintptr_t>(reinterpret_cast<const uint8_t*>(rec), r.l.record_template);
        if (!ti) return false;
        for (size_t t = 0; t < r.target_count; ++t) {
            if (ti != r.targets[t].template_info) continue;
            trace_step(r.trace, "emap.key", reinterpret_cast<uintptr_t>(r.map.keys + slot));
            const uint32_t id = r.map.keys[slot];
            trace_step(r.trace, "emap.rec_id", rec + static_cast<uintptr_t>(r.l.entity_id));
            *range = r.targets[t].range_meters;
            return id != 0 && read_raw<uint32_t>(reinterpret_cast<const uint8_t*>(rec), r.l.entity_id) == id;
        }
        return false;
    }

    void read_words(const Reader& r, uint64_t first, uint64_t last) noexcept {
        if (r.cost) r.cost->words += last - first;
        for (uint64_t w = first; w < last; ++w) {
            trace_step(r.trace, "emap.bits", reinterpret_cast<uintptr_t>(r.map.bits + w));
            uint64_t word = r.map.bits[w];
            while (word) {
                const uint64_t slot = (w << 6) + static_cast<uint64_t>(std::countr_zero(word));
                word &= word - 1;
                if (slot >= r.map.cap) break;
                float range = 0.0f;
                if (range_of(r, slot, &range)) known_.push_back(Known{slot, r.map.keys[slot], range});
            }
        }
    }

    EntityMapView map_{};
    std::vector<Known> known_;
    uint64_t next_ = 0;  // the first word of the next part
};

// Looks up a single live entity's TemplateInfo* in `storage + L.storage_entities`.
// Returns false if the map header is invalid; sets *out_found = false if entity is absent.
inline bool find_entity_template(uintptr_t storage, const Layout& l, uint32_t entity_id, bool* out_found,
                                 uintptr_t* out_ti, StepTrace* trace = nullptr) noexcept {
    *out_found = false;
    *out_ti = 0;
    if (!storage || !entity_id) return true;
    const uintptr_t map_addr = storage + static_cast<uintptr_t>(l.storage_entities);
    trace_step(trace, "find.header", map_addr);
    const auto* map = reinterpret_cast<const uint8_t*>(map_addr);
    const uint64_t cap = read_raw<uint64_t>(map, l.map_cap);
    const uint32_t cnt = read_raw<uint32_t>(map, l.map_count);
    if (cnt == 0) return true;
    if (cap == 0 || (cap & (cap - 1)) != 0 || cap > kMaxEntityMapCap) return false;
    const auto* bits = reinterpret_cast<const uint64_t*>(read_raw<uintptr_t>(map, l.map_bits));
    const auto* keys = reinterpret_cast<const uint32_t*>(read_raw<uintptr_t>(map, l.map_keys));
    const auto* vals = reinterpret_cast<const uintptr_t*>(read_raw<uintptr_t>(map, l.map_values));
    if (!bits || !keys || !vals) return false;

    // Walking occupied bitset words directly is O(occupied_words) (~10 us) and never depends on the hash function.
    const uint64_t words = (cap + 63ull) / 64ull;
    for (uint64_t w = 0; w < words; ++w) {
        trace_step(trace, "find.bits", reinterpret_cast<uintptr_t>(bits + w));
        uint64_t word = bits[w];
        while (word) {
            const uint64_t slot = (w << 6) + static_cast<uint64_t>(std::countr_zero(word));
            word &= word - 1;
            if (slot >= cap) break;
            trace_step(trace, "find.key", reinterpret_cast<uintptr_t>(keys + slot));
            if (keys[slot] == entity_id) {
                trace_step(trace, "find.val", reinterpret_cast<uintptr_t>(vals + slot));
                const uintptr_t rec = vals[slot];
                if (!rec) return false;
                trace_step(trace, "find.rec_id", rec + static_cast<uintptr_t>(l.entity_id));
                if (read_raw<uint32_t>(reinterpret_cast<const uint8_t*>(rec), l.entity_id) != entity_id) return false;
                *out_found = true;
                trace_step(trace, "find.rec_template", rec + static_cast<uintptr_t>(l.record_template));
                *out_ti = read_raw<uintptr_t>(reinterpret_cast<const uint8_t*>(rec), l.record_template);
                return true;
            }
        }
    }
    return true;
}

// Computes KilnWorldRelevanceEntityInfo from an entity's TemplateInfo flags + configured custom range.
inline void fill_entity_info(bool has_template, const uint8_t guid[16], bool always_relevant, bool far_culling,
                             float custom_meters, bool available, bool hooked, KilnWorldRelevanceEntityInfo* out) noexcept {
    out->has_template = has_template ? 1u : 0u;
    out->hooked = hooked ? 1u : 0u;
    if (has_template && guid)
        std::memcpy(out->template_guid, guid, 16);
    else
        std::memset(out->template_guid, 0, 16);

    out->custom_meters = custom_meters > 0.0f ? custom_meters : 0.0f;
    if (always_relevant) {
        out->source = KILN_RELEVANCE_SOURCE_ALWAYS_RELEVANT;
        out->effective_meters = std::numeric_limits<float>::infinity();
    } else if (custom_meters > 0.0f && available) {
        out->source = KILN_RELEVANCE_SOURCE_CUSTOM;
        out->effective_meters = custom_meters;
    } else if (far_culling) {
        out->source = KILN_RELEVANCE_SOURCE_FAR_CULLING;
        out->effective_meters = kDefaultFarCullingMeters;
    } else {
        out->source = KILN_RELEVANCE_SOURCE_NORMAL;
        out->effective_meters = kDefaultNormalMeters;
    }
}

}  // namespace kw_rel
