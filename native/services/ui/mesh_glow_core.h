// SPDX-License-Identifier: MIT
// kiln.ui: pure C++20 host-testable core for held-weapon mesh glow (kiln#325).
// No windows.h, no game memory, no Vulkan: tested directly on Linux/WSL under sanitizers.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <utility>
#include <vector>

#include "mesh_glow_patch.h"
#include "services/kiln_render.h"

namespace kui::mglow {

// Kiln's own table sizes and freshness windows (in client steps).
// kiln-game-value: not a game value: Kiln's own lock-free table capacities and step windows
constexpr uint32_t kLinkCap = 1024;
constexpr uint32_t kHandCap = 512;
constexpr uint32_t kUploadCap = 256;
constexpr uint64_t kFreshSteps = 3;
constexpr uint64_t kKeepSteps = 8;

struct PackedGlow {
    uint16_t rgb565 = 0;
    uint8_t intensity7 = 0;

    bool active() const noexcept { return intensity7 != 0; }
    bool operator==(const PackedGlow& o) const noexcept { return rgb565 == o.rgb565 && intensity7 == o.intensity7; }
    bool operator!=(const PackedGlow& o) const noexcept { return !(*this == o); }

    uint32_t to_u32() const noexcept { return (uint32_t(rgb565) << 8) | uint32_t(intensity7); }
    static PackedGlow from_u32(uint32_t w) noexcept {
        return PackedGlow{static_cast<uint16_t>((w >> 8) & 0xFFFFu), static_cast<uint8_t>(w & 0x7Fu)};
    }

    void apply_to_words(uint32_t& member3, uint32_t& member4) const noexcept {
        if (intensity7 == 0) return;
        member3 = (member3 & ~mesh_glow::kMember3GlowMask) | (uint32_t(rgb565) << mesh_glow::kMember3GlowShift);
        member4 = (member4 & ~mesh_glow::kMember4GlowMask) | (uint32_t(intensity7) << mesh_glow::kMember4GlowShift);
    }
};

// Pack 0x00RRGGBB sRGB into RGB565 (R5 in bits 11..15, G6 in bits 5..10, B5 in bits 0..4), matching mesh_glow_patch.cpp.
inline uint16_t pack_rgb565(uint32_t rgb) noexcept {
    const uint32_t r8 = (rgb >> 16) & 0xFFu;
    const uint32_t g8 = (rgb >> 8) & 0xFFu;
    const uint32_t b8 = rgb & 0xFFu;
    const uint32_t r5 = (r8 * 31u + 127u) / 255u;
    const uint32_t g6 = (g8 * 63u + 127u) / 255u;
    const uint32_t b5 = (b8 * 31u + 127u) / 255u;
    return static_cast<uint16_t>((r5 << 11) | (g6 << 5) | b5);
}

// Nonlinear 7-bit HDR intensity encoding: inverse of shader `(u / 127.0)^2 * 16.0`.
// Any finite intensity > 0 maps to at least 1 (never silently disables a faint glow); >= 16.0 clamps to 127.
inline uint8_t pack_intensity7(float intensity) noexcept {
    if (!std::isfinite(intensity) || intensity <= 0.0f) return 0;
    const float clamped = std::min(intensity, mesh_glow::kMaxHdrIntensity);
    const float t = std::sqrt(clamped / mesh_glow::kMaxHdrIntensity);
    const int u = static_cast<int>(std::lround(t * float(mesh_glow::kMember4GlowMax)));
    return static_cast<uint8_t>(std::clamp(u, 1, int(mesh_glow::kMember4GlowMax)));
}

inline float decode_intensity7(uint8_t u) noexcept {
    if (u == 0) return 0.0f;
    const float t = float(u & mesh_glow::kMember4GlowMax) / float(mesh_glow::kMember4GlowMax);
    return t * t * mesh_glow::kMaxHdrIntensity;
}

inline float evaluate_intensity(float base, float pulse_speed, float pulse_min_factor, uint64_t now_ms) noexcept {
    if (!std::isfinite(base) || base <= 0.0f) return 0.0f;
    if (!std::isfinite(pulse_speed) || pulse_speed <= 0.0f || pulse_min_factor >= 1.0f) return base;
    const float min_f = std::clamp(pulse_min_factor, 0.0f, 1.0f);
    constexpr double kTwoPi = 6.28318530717958647692;
    const double cycles = (static_cast<double>(now_ms) * 0.001) * static_cast<double>(pulse_speed);
    const double frac = cycles - std::floor(cycles);
    const float wave = 0.5f + 0.5f * static_cast<float>(std::sin(frac * kTwoPi));
    return base * (min_f + (1.0f - min_f) * wave);
}

inline bool validate_glow(const KilnRenderGlow* g) noexcept {
    if (!g || g->size < sizeof(KilnRenderGlow)) return false;
    if (g->entity == 0) return false;
    if ((g->rgb & 0xFF000000u) != 0) return false;
    if (!std::isfinite(g->intensity) || g->intensity <= 0.0f) return false;
    if (!std::isfinite(g->pulse_speed) || g->pulse_speed < 0.0f) return false;
    if (!std::isfinite(g->pulse_min_factor) || g->pulse_min_factor < 0.0f || g->pulse_min_factor > 1.0f) return false;
    if (g->flags != KILN_RENDER_GLOW_FLAG_NONE || g->reserved != 0) return false;
    return true;
}

struct GlowSpec {
    uint32_t rgb = 0;
    float intensity = 0.0f;
    float pulse_speed = 0.0f;
    float pulse_min_factor = 1.0f;

    PackedGlow pack(uint64_t now_ms) const noexcept {
        const float eff = evaluate_intensity(intensity, pulse_speed, pulse_min_factor, now_ms);
        const uint8_t i7 = pack_intensity7(eff);
        if (i7 == 0) return PackedGlow{};
        return PackedGlow{pack_rgb565(rgb), i7};
    }
};

// Owner-scoped per-entity request book (protected externally by caller mutex).
class GlowBook {
public:
    struct Key {
        KilnOwner owner;
        KilnEntity entity;
        bool operator==(const Key& o) const noexcept { return owner == o.owner && entity == o.entity; }
    };
    struct KeyHash {
        size_t operator()(const Key& k) const noexcept {
            return std::hash<uint64_t>{}(k.owner) ^ (std::hash<uint32_t>{}(k.entity) * 0x9e3779b97f4a7c15ull);
        }
    };

    void set(KilnOwner owner, const KilnRenderGlow& g) {
        entries_[Key{owner, g.entity}] = GlowSpec{g.rgb, g.intensity, g.pulse_speed, g.pulse_min_factor};
        rebuild_effective();
    }

    bool clear(KilnOwner owner, KilnEntity entity) {
        if (!entries_.erase(Key{owner, entity})) return false;
        rebuild_effective();
        return true;
    }

    bool clear_owner(KilnOwner owner) {
        const size_t n = std::erase_if(entries_, [&](const auto& kv) { return kv.first.owner == owner; });
        if (!n) return false;
        rebuild_effective();
        return true;
    }

    void clear_all() {
        entries_.clear();
        effective_.clear();
    }

    uint32_t target_count() const noexcept { return static_cast<uint32_t>(effective_.size()); }
    bool empty() const noexcept { return effective_.empty(); }

    const std::unordered_map<KilnEntity, GlowSpec>& effective() const noexcept { return effective_; }

private:
    void rebuild_effective() {
        effective_.clear();
        std::unordered_map<KilnEntity, KilnOwner> best_owner;
        for (const auto& [k, spec] : entries_) {
            auto it = best_owner.find(k.entity);
            if (it == best_owner.end() || k.owner >= it->second) {
                best_owner[k.entity] = k.owner;
                effective_[k.entity] = spec;
            }
        }
    }

    std::unordered_map<Key, GlowSpec, KeyHash> entries_;
    std::unordered_map<KilnEntity, GlowSpec> effective_;
};

// Lock-free open-addressing map for (childEntity -> parentEntity, step), written concurrently by worker slices of
// local_visual_equipment_hide and read on the world thread by dynamic_render_model.
template <uint32_t Cap>
class LinkTable {
    static_assert((Cap & (Cap - 1)) == 0, "Cap must be power of two");
    static constexpr uint32_t kTombstone = 0xFFFFFFFFu;
    struct Slot {
        std::atomic<uint32_t> child{0};
        std::atomic<uint32_t> parent{0};
        std::atomic<uint64_t> step{0};
    };
    Slot slots_[Cap];
    std::atomic<bool> has_entries_{false};

    static uint32_t hash(uint32_t x) noexcept {
        x ^= x >> 16;
        x *= 0x7feb352du;
        x ^= x >> 15;
        return x & (Cap - 1);
    }

public:
    bool has_any() const noexcept { return has_entries_.load(std::memory_order_acquire); }

    void clear() noexcept {
        for (auto& s : slots_) {
            s.child.store(0, std::memory_order_relaxed);
            s.parent.store(0, std::memory_order_relaxed);
            s.step.store(0, std::memory_order_relaxed);
        }
        has_entries_.store(false, std::memory_order_release);
    }

    void put(uint32_t child, uint32_t parent, uint64_t step) noexcept {
        if (!child || child == kTombstone || !parent) return;
        const uint64_t enc = step + 1;  // 0 is reserved for unwritten / cleared slots
        const uint32_t h = hash(child);
        uint32_t reuse = Cap;
        for (uint32_t p = 0; p < 32; ++p) {
            const uint32_t idx = (h + p) & (Cap - 1);
            Slot& s = slots_[idx];
            uint32_t cur = s.child.load(std::memory_order_acquire);
            if (cur == child) {
                s.parent.store(parent, std::memory_order_relaxed);
                s.step.store(enc, std::memory_order_release);
                has_entries_.store(true, std::memory_order_release);
                return;
            }
            if (cur == kTombstone) {
                if (reuse == Cap) reuse = idx;
                continue;
            }
            if (cur == 0) {
                if (reuse != Cap) {
                    uint32_t exp = kTombstone;
                    if (slots_[reuse].child.compare_exchange_strong(exp, child, std::memory_order_acq_rel)) {
                        slots_[reuse].parent.store(parent, std::memory_order_relaxed);
                        slots_[reuse].step.store(enc, std::memory_order_release);
                        has_entries_.store(true, std::memory_order_release);
                        return;
                    }
                }
                if (s.child.compare_exchange_strong(cur, child, std::memory_order_acq_rel)) {
                    s.parent.store(parent, std::memory_order_relaxed);
                    s.step.store(enc, std::memory_order_release);
                    has_entries_.store(true, std::memory_order_release);
                    return;
                }
                if (cur == child) {
                    s.parent.store(parent, std::memory_order_relaxed);
                    s.step.store(enc, std::memory_order_release);
                    has_entries_.store(true, std::memory_order_release);
                    return;
                }
            }
        }
        if (reuse != Cap) {
            uint32_t exp = kTombstone;
            if (slots_[reuse].child.compare_exchange_strong(exp, child, std::memory_order_acq_rel)) {
                slots_[reuse].parent.store(parent, std::memory_order_relaxed);
                slots_[reuse].step.store(enc, std::memory_order_release);
                has_entries_.store(true, std::memory_order_release);
            }
        }
    }

    uint32_t parent_of(uint32_t child, uint64_t step, uint64_t fresh) const noexcept {
        if (!child || child == kTombstone || !has_entries_.load(std::memory_order_acquire)) return 0;
        const uint32_t h = hash(child);
        for (uint32_t p = 0; p < 32; ++p) {
            const Slot& s = slots_[(h + p) & (Cap - 1)];
            const uint32_t cur = s.child.load(std::memory_order_acquire);
            if (cur == 0) return 0;
            if (cur == child) {
                const uint64_t enc = s.step.load(std::memory_order_acquire);
                if (enc == 0) return 0;
                const uint64_t st = enc - 1;
                const uint64_t diff = st <= step ? step - st : st - step;
                if (diff <= fresh) return s.parent.load(std::memory_order_relaxed);
                return 0;
            }
        }
        return 0;
    }

    void purge(uint64_t step, uint64_t keep) noexcept {
        if (!has_entries_.load(std::memory_order_acquire)) return;
        uint32_t live = 0, dead = 0;
        for (auto& s : slots_) {
            const uint32_t c = s.child.load(std::memory_order_relaxed);
            if (c == 0) continue;
            if (c == kTombstone) {
                ++dead;
                continue;
            }
            const uint64_t enc = s.step.load(std::memory_order_acquire);
            if (enc == 0 || (enc - 1 <= step && step - (enc - 1) > keep)) {
                s.parent.store(0, std::memory_order_relaxed);
                s.step.store(0, std::memory_order_relaxed);
                s.child.store(kTombstone, std::memory_order_release);
                ++dead;
            } else {
                ++live;
            }
        }
        if (live == 0) {
            if (dead > 0) clear();
            else has_entries_.store(false, std::memory_order_release);
        } else if (dead > Cap / 4) {
            struct Live { uint32_t c, p; uint64_t st; };
            std::vector<Live> keep_live;
            keep_live.reserve(live);
            for (const auto& s : slots_) {
                const uint32_t c = s.child.load(std::memory_order_relaxed);
                const uint64_t enc = s.step.load(std::memory_order_relaxed);
                if (c != 0 && c != kTombstone && enc != 0)
                    keep_live.push_back({c, s.parent.load(std::memory_order_relaxed), enc - 1});
            }
            clear();
            for (const auto& e : keep_live) put(e.c, e.p, e.st);
        }
    }
};

// Lock-free set of entities currently attached to HandR or HandL (written by slot_attachment workers, read by dynamic_render_model).
template <uint32_t Cap>
class HandSlotTable {
    static_assert((Cap & (Cap - 1)) == 0, "Cap must be power of two");
    static constexpr uint32_t kTombstone = 0xFFFFFFFFu;
    struct Slot {
        std::atomic<uint32_t> entity{0};
        std::atomic<uint64_t> step{0};
    };
    Slot slots_[Cap];
    std::atomic<bool> has_entries_{false};

    static uint32_t hash(uint32_t x) noexcept {
        x ^= x >> 16;
        x *= 0x846ca68bu;
        x ^= x >> 16;
        return x & (Cap - 1);
    }

public:
    bool has_any() const noexcept { return has_entries_.load(std::memory_order_acquire); }

    void clear() noexcept {
        for (auto& s : slots_) {
            s.entity.store(0, std::memory_order_relaxed);
            s.step.store(0, std::memory_order_relaxed);
        }
        has_entries_.store(false, std::memory_order_release);
    }

    void mark(uint32_t entity, uint64_t step) noexcept {
        if (!entity || entity == kTombstone) return;
        const uint64_t enc = step + 1;  // 0 is reserved for unwritten / unmarked slots
        const uint32_t h = hash(entity);
        uint32_t reuse = Cap;
        for (uint32_t p = 0; p < 32; ++p) {
            const uint32_t idx = (h + p) & (Cap - 1);
            Slot& s = slots_[idx];
            uint32_t cur = s.entity.load(std::memory_order_acquire);
            if (cur == entity) {
                s.step.store(enc, std::memory_order_release);
                has_entries_.store(true, std::memory_order_release);
                return;
            }
            if (cur == kTombstone) {
                if (reuse == Cap) reuse = idx;
                continue;
            }
            if (cur == 0) {
                if (reuse != Cap) {
                    uint32_t exp = kTombstone;
                    if (slots_[reuse].entity.compare_exchange_strong(exp, entity, std::memory_order_acq_rel)) {
                        slots_[reuse].step.store(enc, std::memory_order_release);
                        has_entries_.store(true, std::memory_order_release);
                        return;
                    }
                }
                if (s.entity.compare_exchange_strong(cur, entity, std::memory_order_acq_rel)) {
                    s.step.store(enc, std::memory_order_release);
                    has_entries_.store(true, std::memory_order_release);
                    return;
                }
                if (cur == entity) {
                    s.step.store(enc, std::memory_order_release);
                    has_entries_.store(true, std::memory_order_release);
                    return;
                }
            }
        }
        if (reuse != Cap) {
            uint32_t exp = kTombstone;
            if (slots_[reuse].entity.compare_exchange_strong(exp, entity, std::memory_order_acq_rel)) {
                slots_[reuse].step.store(enc, std::memory_order_release);
                has_entries_.store(true, std::memory_order_release);
            }
        }
    }

    // Wait-free unmark when an entity moves off HandR/HandL (e.g. holstered to Back): zeros step without breaking probe chains.
    void unmark(uint32_t entity) noexcept {
        if (!entity || entity == kTombstone || !has_entries_.load(std::memory_order_acquire)) return;
        const uint32_t h = hash(entity);
        for (uint32_t p = 0; p < 32; ++p) {
            Slot& s = slots_[(h + p) & (Cap - 1)];
            const uint32_t cur = s.entity.load(std::memory_order_acquire);
            if (cur == 0) return;
            if (cur == entity) {
                s.step.store(0, std::memory_order_release);
                return;
            }
        }
    }

    bool is_hand(uint32_t entity, uint64_t step, uint64_t fresh) const noexcept {
        if (!entity || entity == kTombstone || !has_entries_.load(std::memory_order_acquire)) return false;
        const uint32_t h = hash(entity);
        for (uint32_t p = 0; p < 32; ++p) {
            const Slot& s = slots_[(h + p) & (Cap - 1)];
            const uint32_t cur = s.entity.load(std::memory_order_acquire);
            if (cur == 0) return false;
            if (cur == entity) {
                const uint64_t enc = s.step.load(std::memory_order_acquire);
                if (enc == 0) return false;
                const uint64_t st = enc - 1;
                const uint64_t diff = st <= step ? step - st : st - step;
                return diff <= fresh;
            }
        }
        return false;
    }

    void purge(uint64_t step, uint64_t keep) noexcept {
        if (!has_entries_.load(std::memory_order_acquire)) return;
        uint32_t live = 0, dead = 0;
        for (auto& s : slots_) {
            const uint32_t e = s.entity.load(std::memory_order_relaxed);
            if (e == 0) continue;
            if (e == kTombstone) {
                ++dead;
                continue;
            }
            const uint64_t enc = s.step.load(std::memory_order_acquire);
            if (enc == 0 || (enc - 1 <= step && step - (enc - 1) > keep)) {
                s.step.store(0, std::memory_order_relaxed);
                s.entity.store(kTombstone, std::memory_order_release);
                ++dead;
            } else {
                ++live;
            }
        }
        if (live == 0) {
            if (dead > 0) clear();
            else has_entries_.store(false, std::memory_order_release);
        } else if (dead > Cap / 4) {
            struct Live { uint32_t e; uint64_t st; };
            std::vector<Live> keep_live;
            keep_live.reserve(live);
            for (const auto& s : slots_) {
                const uint32_t e = s.entity.load(std::memory_order_relaxed);
                const uint64_t enc = s.step.load(std::memory_order_relaxed);
                if (e != 0 && e != kTombstone && enc != 0)
                    keep_live.push_back({e, enc - 1});
            }
            clear();
            for (const auto& l : keep_live) mark(l.e, l.st);
        }
    }
};

// Walk up to 2 DespawnLink hops (direct HandR/HandL weapon -> player, or dual-wield blade -> wrapper -> player).
template <uint32_t Cap, typename Pred>
inline KilnEntity resolve_glow_owner(const LinkTable<Cap>& links, uint32_t entity, uint64_t step, uint64_t fresh,
                                     Pred&& is_target) noexcept {
    const uint32_t p1 = links.parent_of(entity, step, fresh);
    if (!p1) return 0;
    if (is_target(p1)) return p1;
    const uint32_t p2 = links.parent_of(p1, step, fresh);
    if (p2 && is_target(p2)) return p2;
    return 0;
}

// Serialized-writer (world/main/clear threads), lock-free multi-reader (render thread) 4-slot ring table mapping
// (renderer, index) -> PackedGlow.
struct UploadEntry {
    uintptr_t renderer = 0;
    uint32_t index = 0;
    uint32_t packed = 0;  // PackedGlow::to_u32()
};

template <uint32_t Cap>
class UploadTable {
    static constexpr uint32_t kSlots = 4;

public:
    void clear() noexcept { publish(nullptr, 0); }

    void publish(const UploadEntry* src, uint32_t count) noexcept {
        std::lock_guard<std::mutex> lk(write_mu_);
        const uint32_t n = std::min(count, Cap);
        const uint64_t next = gen_.load(std::memory_order_relaxed) + 1;
        Slot& dst = slots_[next & (kSlots - 1)];
        dst.count.store(n, std::memory_order_relaxed);
        for (uint32_t i = 0; i < n; ++i) {
            dst.entries[i].renderer.store(src[i].renderer, std::memory_order_relaxed);
            dst.entries[i].index.store(src[i].index, std::memory_order_relaxed);
            dst.entries[i].packed.store(src[i].packed, std::memory_order_relaxed);
        }
        gen_.store(next, std::memory_order_release);
        fast_count_.store(n, std::memory_order_release);
    }

    bool empty_fast() const noexcept { return fast_count_.load(std::memory_order_relaxed) == 0; }

    // Lock-free lookup on render thread; 4-slot ring guarantees slots_[g1 & 3] is untouched until g1 + 4.
    PackedGlow lookup(uintptr_t renderer, uint32_t index) const noexcept {
        if (fast_count_.load(std::memory_order_acquire) == 0) return PackedGlow{};
        for (int attempt = 0; attempt < 8; ++attempt) {
            const uint64_t g1 = gen_.load(std::memory_order_acquire);
            if (g1 == 0) return PackedGlow{};
            const Slot& src = slots_[g1 & (kSlots - 1)];
            const uint32_t n = std::min(src.count.load(std::memory_order_acquire), Cap);
            uint32_t found = 0;
            for (uint32_t i = 0; i < n; ++i) {
                if (src.entries[i].index.load(std::memory_order_acquire) == index &&
                    src.entries[i].renderer.load(std::memory_order_acquire) == renderer) {
                    found = src.entries[i].packed.load(std::memory_order_acquire);
                    break;
                }
            }
            // Acquire loads above prevent g2 from being reordered ahead of reading `src` (and keep TSan clean).
            const uint64_t g2 = gen_.load(std::memory_order_acquire);
            if (g2 - g1 < kSlots - 1) return PackedGlow::from_u32(found);
        }
        return PackedGlow{};
    }

private:
    struct AtomicEntry {
        std::atomic<uintptr_t> renderer{0};
        std::atomic<uint32_t> index{0};
        std::atomic<uint32_t> packed{0};
    };
    struct Slot {
        std::atomic<uint32_t> count{0};
        AtomicEntry entries[Cap];
    };
    mutable std::mutex write_mu_;
    std::atomic<uint64_t> gen_{0};
    std::atomic<uint32_t> fast_count_{0};
    Slot slots_[kSlots];
};

// World-thread tracker of currently applied weapon instances: computes exact dirty-marks and UploadTable updates.
struct AppliedInstance {
    KilnEntity owner = 0;
    uintptr_t renderer = 0;
    uint32_t handle = 0;
    uint32_t index = 0;
    PackedGlow packed{};
    uint64_t seen_step = 0;
};

struct DirtyMark {
    uintptr_t renderer = 0;
    uint32_t handle = 0;
};

class AppliedTracker {
public:
    void clear() { applied_.clear(); }

    uint32_t count() const noexcept { return static_cast<uint32_t>(applied_.size()); }

    // Called for each glowing weapon entity observed during dynamic_render_model slice on the world thread.
    // Returns true if the upload table needs republishing; appends any handle needing MarkDirty to `marks`.
    bool observe_weapon(KilnEntity weapon_entity, KilnEntity owner, uintptr_t renderer, uint32_t handle,
                        PackedGlow packed, uint64_t step, std::vector<DirtyMark>& marks) {
        if (!packed.active() || !handle || !renderer) {
            return remove_weapon(weapon_entity, marks);
        }
        const uint32_t index = handle & 0x00FFFFFFu;
        // Evict any stale weapon entry that previously held this same (renderer, index) slot so UploadTable never has
        // duplicate (renderer, index) entries after same-step handle recycling.
        bool evicted = false;
        for (auto eit = applied_.begin(); eit != applied_.end();) {
            if (eit->first != weapon_entity && eit->second.renderer == renderer && eit->second.index == index) {
                eit = applied_.erase(eit);
                evicted = true;
            } else {
                ++eit;
            }
        }
        auto it = applied_.find(weapon_entity);
        if (it == applied_.end()) {
            applied_[weapon_entity] = AppliedInstance{owner, renderer, handle, index, packed, step};
            marks.push_back({renderer, handle});
            return true;
        }
        AppliedInstance& cur = it->second;
        cur.seen_step = step;
        const bool changed = (cur.renderer != renderer || cur.handle != handle || cur.packed != packed || cur.owner != owner);
        if (changed) {
            if (cur.renderer && cur.handle && (cur.renderer != renderer || cur.handle != handle)) {
                marks.push_back({cur.renderer, cur.handle});  // clear old instance if still alive
            }
            cur.owner = owner;
            cur.renderer = renderer;
            cur.handle = handle;
            cur.index = index;
            cur.packed = packed;
            marks.push_back({renderer, handle});
            return true;
        }
        return evicted;
    }

    bool remove_weapon(KilnEntity weapon_entity, std::vector<DirtyMark>& marks) {
        auto it = applied_.find(weapon_entity);
        if (it == applied_.end()) return false;
        if (it->second.renderer && it->second.handle) marks.push_back({it->second.renderer, it->second.handle});
        applied_.erase(it);
        return true;
    }

    // Immediately drops entries whose renderer handle is already destroyed (prevents recycled-index glow bleed onto an
    // unrelated prop before the 1-step grace sweep expires).
    template <typename Pred>
    bool prune_dead(Pred&& is_alive) {
        bool changed = false;
        for (auto it = applied_.begin(); it != applied_.end();) {
            const AppliedInstance& a = it->second;
            if (!is_alive(a.renderer, a.handle)) {
                it = applied_.erase(it);
                changed = true;
            } else {
                ++it;
            }
        }
        return changed;
    }

    // Sweeps entries whose owner no longer has an active glow (immediate on step advance) or that were not observed
    // during the previous complete step (`seen_step + 1 < step`: despawned / unequipped / out of range).
    template <typename Pred>
    bool sweep(uint64_t step, Pred&& owner_active, std::vector<DirtyMark>& marks) {
        bool changed = false;
        for (auto it = applied_.begin(); it != applied_.end();) {
            const AppliedInstance& a = it->second;
            const bool owner_gone = !owner_active(a.owner);
            const bool stale = step > a.seen_step + 1;
            if (owner_gone || stale) {
                if (a.renderer && a.handle) marks.push_back({a.renderer, a.handle});
                it = applied_.erase(it);
                changed = true;
            } else {
                ++it;
            }
        }
        return changed;
    }

    // Rebuilds compact upload list for UploadTable::publish.
    void build_uploads(std::vector<UploadEntry>& out) const {
        out.clear();
        out.reserve(applied_.size());
        for (const auto& [_, a] : applied_) {
            if (a.packed.active() && a.renderer) out.push_back(UploadEntry{a.renderer, a.index, a.packed.to_u32()});
        }
    }

private:
    std::unordered_map<KilnEntity, AppliedInstance> applied_;
};

}  // namespace kui::mglow
