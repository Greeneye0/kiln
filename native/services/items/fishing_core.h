// SPDX-License-Identifier: MIT
// gate: binder itemState (kiln.fishing portable core: catch count rules, registry catchCountFactor, Fish/Boot/Treasure
// classification, and 1-tick hold/verdict queue for cancelable FishCaughtEvent)
// Portable core of kiln.fishing without Windows/game headers (host-tested under ASan/UBSan and TSan).
#pragma once

#include "../owner_retire.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "services/kiln_fishing.h"

namespace kitems::fishing_core {

constexpr float kWarnFactorThreshold = 100.0f;
constexpr uint32_t kWarnCountThreshold = 100u;
constexpr uint32_t kHoldTimeoutSteps = 10u;
constexpr size_t kMaxPendingHolds = 256u;
// The game asks again on the next step. A verdict not collected after this many ticks belongs to a player who logged out or
// left the state in between: it is dropped, so it neither decides that player's next catch nor keeps its place in the queue.
constexpr uint32_t kUncollectedTicks = 60u;

using Guid = std::array<uint8_t, 16>;

inline Guid to_guid(const uint8_t g[16]) {
    Guid out{};
    if (g) std::memcpy(out.data(), g, 16);
    return out;
}

inline bool is_zero_guid(const Guid& g) {
    for (uint8_t b : g)
        if (b != 0) return false;
    return true;
}

inline uint32_t kind_to_mask(uint32_t kind) {
    switch (kind) {
        case KILN_FISHING_KIND_FISH: return KILN_FISHING_MASK_FISH;
        case KILN_FISHING_KIND_BOOT: return KILN_FISHING_MASK_BOOT;
        case KILN_FISHING_KIND_TREASURE: return KILN_FISHING_MASK_TREASURE;
        default: return KILN_FISHING_MASK_OTHER;
    }
}

// Deterministic CatchKind classification from Fishable.isFish + template/item debug names (case-insensitive).
inline bool contains_ci(const char* haystack, const char* needle) {
    if (!haystack || !needle || !*needle) return false;
    const size_t nlen = std::strlen(needle);
    for (const char* p = haystack; *p; ++p) {
        size_t i = 0;
        while (i < nlen && p[i]) {
            char a = p[i];
            char b = needle[i];
            if (a >= 'A' && a <= 'Z') a = static_cast<char>(a - 'A' + 'a');
            if (b >= 'A' && b <= 'Z') b = static_cast<char>(b - 'A' + 'a');
            if (a != b) break;
            ++i;
        }
        if (i == nlen) return true;
    }
    return false;
}

// The game's two catch templates that are no fish (docs/re/fishing.md 2), as keen::Guid memory order.
// TreasureContainer c08981eb-9f1d-4e68-a8a8-10884ba8fb04, TreasureContainer_Shoe 398cdee9-ddd8-4e8e-8be9-7b99d003614c.
// kiln-game-value: kept: resource GUID of a shipped catch template, a content id that is the same on every build (docs/re/fishing.md 2; reviewed in the fishing lane)
inline constexpr Guid kTreasureTemplate{0xeb, 0x81, 0x89, 0xc0, 0x1d, 0x9f, 0x68, 0x4e, 0xa8, 0xa8, 0x10, 0x88, 0x4b, 0xa8, 0xfb, 0x04};
// kiln-game-value: kept: resource GUID of a shipped catch template, a content id that is the same on every build (docs/re/fishing.md 2; reviewed in the fishing lane)
inline constexpr Guid kBootTemplate{0xe9, 0xde, 0x8c, 0x39, 0xd8, 0xdd, 0x8e, 0x4e, 0x8b, 0xe9, 0x7b, 0x99, 0xd0, 0x03, 0x61, 0x4c};

// What was caught. An item with a catch minigame of its own (FishableItemSetup) is a fish, unless that minigame is the
// boot's or the treasure container's; an item a mod gives another minigame is told by its name. An item without one comes
// from a trash loot table (potions, rings, gems, weapons): treasure.
inline uint32_t classify_catch(bool has_fishable_setup, const Guid& catch_template, const char* item_name) {
    if (has_fishable_setup) {
        if (catch_template == kBootTemplate) return KILN_FISHING_KIND_BOOT;
        if (catch_template == kTreasureTemplate) return KILN_FISHING_KIND_TREASURE;
        if (contains_ci(item_name, "shoe") || contains_ci(item_name, "boot")) return KILN_FISHING_KIND_BOOT;
        if (contains_ci(item_name, "treasure")) return KILN_FISHING_KIND_TREASURE;
        return KILN_FISHING_KIND_FISH;
    }
    if (contains_ci(item_name, "shoe") || contains_ci(item_name, "boot")) return KILN_FISHING_KIND_BOOT;
    if (item_name && *item_name) return KILN_FISHING_KIND_TREASURE;
    return KILN_FISHING_KIND_OTHER;
}

inline bool valid_rule(const KilnFishingRule& r) {
    if (r.size < sizeof(KilnFishingRule)) return false;
    if (r.kind_mask == 0 || (r.kind_mask & ~KILN_FISHING_MASK_ALL) != 0) return false;
    if (r.override_count < -1) return false;
    if (r.override_count < 0) {
        if (!std::isfinite(r.factor) || r.factor < 0.0f) return false;
    }
    return true;
}

// Compute effective catch count from base_count (normally 1), registry factor, and matching rules in registration order.
// Rules apply sequentially in handle order: each matching rule either overrides the current count or scales by factor
// and adds flat_add (rounded to nearest integer, clamped to [0, UINT32_MAX]).
struct RuleRecord {
    uint64_t handle = 0;
    KilnOwner owner = 0;
    KilnFishingRule rule{};
};

struct CatchKey {
    KilnEntity player = 0;
    uint32_t item_id = 0;
    bool operator<(const CatchKey& o) const {
        return player != o.player ? player < o.player : item_id < o.item_id;
    }
};

struct PendingCatch {
    CatchKey key{};
    uint32_t catch_kind = KILN_FISHING_KIND_OTHER;
    uint32_t base_count = 1;
    uint32_t initial_count = 1;
    Guid spawn_table_guid{};
    uint32_t wait_steps = 0;
    uint32_t resolved_ticks = 0;
    bool dispatched = false;
    bool resolved = false;
    bool canceled = false;
    uint32_t final_count = 1;
};

struct SubscriberRecord {
    uint64_t handle = 0;
    KilnOwner owner = 0;
    KilnFishingCatchFn fn = nullptr;
    void* user = nullptr;
};

// Decision returned to the WaitForLootFishAddItemCall mid-hook.
enum class HookAction : uint8_t {
    Pass = 0,    // proceed with AddItem using count (usually modified or 1)
    Cancel = 1,  // skip AddItem, commit empty tx, *transition = 1 (finish cleanly with no item)
    Hold = 2,    // skip AddItem, jump to cleanup leaving *transition = 0 (retry next tick after event runs)
};

struct HookDecision {
    HookAction action = HookAction::Pass;
    uint32_t count = 1;
};

class Engine {
   public:
    bool needs_hook() const {
        std::lock_guard lk(mu_);
        return needs_hook_locked();
    }

    // Returns true if this owner crossed the high-count warning threshold for the first time.
    bool set_registry_factor(const uint8_t guid[16], float factor, KilnOwner owner, bool* out_warn_high = nullptr) {
        if (out_warn_high) *out_warn_high = false;
        if (!guid || !std::isfinite(factor)) return false;
        const Guid g = to_guid(guid);
        std::lock_guard lk(mu_);
        if (factor < 0.0f) {
            reg_factors_.erase(g);
            return true;
        }
        if (kiln::retire::gone(owner)) return false;
        reg_factors_[g] = {factor, owner};
        if (factor > kWarnFactorThreshold && warned_owners_.insert(owner).second) {
            if (out_warn_high) *out_warn_high = true;
        }
        return true;
    }

    bool get_registry_factor(const uint8_t guid[16], float* out_factor, uint32_t* out_has_registry) const {
        if (!guid || !out_factor || !out_has_registry) return false;
        const Guid g = to_guid(guid);
        std::lock_guard lk(mu_);
        const auto it = reg_factors_.find(g);
        if (it == reg_factors_.end()) {
            *out_factor = 1.0f;
            *out_has_registry = 0;
            return true;
        }
        *out_factor = it->second.first;
        *out_has_registry = 1;
        return true;
    }

    void register_catch_template(const uint8_t guid[16], uint32_t catch_kind) {
        if (!guid) return;
        std::lock_guard lk(mu_);
        template_kinds_[to_guid(guid)] = catch_kind;
    }

    bool lookup_catch_template_kind(const uint8_t guid[16], uint32_t* out_kind) const {
        if (!guid || !out_kind) return false;
        std::lock_guard lk(mu_);
        const auto it = template_kinds_.find(to_guid(guid));
        if (it == template_kinds_.end()) return false;
        *out_kind = it->second;
        return true;
    }

    KilnResult set_rule(KilnOwner owner, const KilnFishingRule& rule, uint64_t* out_handle, bool* out_warn_high = nullptr) {
        if (out_warn_high) *out_warn_high = false;
        if (!valid_rule(rule)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        const uint64_t h = ++next_handle_;
        RuleRecord rec{};
        rec.handle = h;
        rec.owner = owner;
        rec.rule = rule;
        rec.rule.size = sizeof(KilnFishingRule);
        rules_.push_back(rec);
        const bool high = (rule.override_count >= 0 && static_cast<uint32_t>(rule.override_count) > kWarnCountThreshold) ||
                          (rule.override_count < 0 && (rule.factor > kWarnFactorThreshold || rule.flat_add > static_cast<int32_t>(kWarnCountThreshold)));
        if (high && warned_owners_.insert(owner).second) {
            if (out_warn_high) *out_warn_high = true;
        }
        if (out_handle) *out_handle = h;
        return KILN_OK;
    }

    KilnResult remove_rule(uint64_t handle) {
        std::lock_guard lk(mu_);
        const auto it = std::find_if(rules_.begin(), rules_.end(), [handle](const RuleRecord& r) { return r.handle == handle; });
        if (it == rules_.end()) return KILN_ERR_NOT_FOUND;
        rules_.erase(it);
        return KILN_OK;
    }

    KilnResult get_rule(uint64_t handle, KilnFishingRule* out) const {
        if (!out || out->size < sizeof(KilnFishingRule)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        const auto it = std::find_if(rules_.begin(), rules_.end(), [handle](const RuleRecord& r) { return r.handle == handle; });
        if (it == rules_.end()) return KILN_ERR_NOT_FOUND;
        *out = it->rule;
        return KILN_OK;
    }

    KilnResult list_rules(KilnFishingRuleEntry* buf, uint32_t capacity, uint32_t* out_count) const {
        if (!out_count || (capacity > 0 && !buf)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        *out_count = static_cast<uint32_t>(rules_.size());
        const uint32_t n = std::min<uint32_t>(capacity, static_cast<uint32_t>(rules_.size()));
        for (uint32_t i = 0; i < n; ++i) {
            buf[i].size = sizeof(KilnFishingRuleEntry);
            buf[i].reserved = 0;
            buf[i].handle = rules_[i].handle;
            buf[i].owner = rules_[i].owner;
            buf[i].rule = rules_[i].rule;
        }
        return KILN_OK;
    }

    KilnResult subscribe_catch(KilnOwner owner, KilnFishingCatchFn fn, void* user, uint64_t* out_handle) {
        if (!fn || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        const uint64_t h = ++next_handle_;
        subs_.push_back({h, owner, fn, user});
        *out_handle = h;
        return KILN_OK;
    }

    KilnResult unsubscribe_catch(uint64_t handle) {
        std::lock_guard lk(mu_);
        const auto it = std::find_if(subs_.begin(), subs_.end(), [handle](const SubscriberRecord& s) { return s.handle == handle; });
        if (it == subs_.end()) return KILN_ERR_NOT_FOUND;
        subs_.erase(it);
        return KILN_OK;
    }

    void clear_owner(KilnOwner owner) {
        std::lock_guard lk(mu_);
        rules_.erase(std::remove_if(rules_.begin(), rules_.end(), [owner](const RuleRecord& r) { return r.owner == owner; }), rules_.end());
        subs_.erase(std::remove_if(subs_.begin(), subs_.end(), [owner](const SubscriberRecord& s) { return s.owner == owner; }), subs_.end());
        std::erase_if(reg_factors_, [owner](const auto& entry) { return entry.second.second == owner; });
        warned_owners_.erase(owner);
    }

    void world_stop() {
        std::lock_guard lk(mu_);
        pending_.clear();
    }

    // Pure rule+registry count calculation (locked).
    uint32_t compute_count_locked(KilnEntity player, uint32_t item_id, uint32_t catch_kind,
                                  const Guid& catch_template_guid, uint32_t base_count) const {
        double val = static_cast<double>(base_count);
        if (!is_zero_guid(catch_template_guid)) {
            const auto it = reg_factors_.find(catch_template_guid);
            if (it != reg_factors_.end()) val *= static_cast<double>(it->second.first);
        }
        const uint32_t mask = kind_to_mask(catch_kind);
        for (const RuleRecord& rec : rules_) {
            const KilnFishingRule& r = rec.rule;
            if ((r.kind_mask & mask) == 0) continue;
            if (r.player != 0 && r.player != player) continue;
            if (r.item_id != 0 && r.item_id != item_id) continue;
            if (r.override_count >= 0) {
                val = static_cast<double>(r.override_count);
            } else {
                val = val * static_cast<double>(r.factor) + static_cast<double>(r.flat_add);
            }
            if (val < 0.0) val = 0.0;
        }
        if (!std::isfinite(val) || val <= 0.0) return 0u;
        const double rounded = std::round(val);
        if (rounded >= static_cast<double>(std::numeric_limits<uint32_t>::max())) return std::numeric_limits<uint32_t>::max();
        return static_cast<uint32_t>(rounded);
    }

    // Called from the WaitForLootFishAddItemCall mid-hook (may run on a simulation worker thread).
    HookDecision evaluate_catch(KilnEntity player, uint32_t item_id, uint32_t catch_kind,
                                const Guid& catch_template_guid, const Guid& spawn_table_guid,
                                uint32_t base_count) {
        std::lock_guard lk(mu_);
        const CatchKey key{player, item_id};
        // Check if a previously held catch already has a tick-thread verdict (or timed out).
        if (const auto pit = pending_.find(key); pit != pending_.end()) {
            if (pit->second.resolved) {
                const bool canceled = pit->second.canceled || pit->second.final_count == 0;
                const uint32_t final_count = pit->second.final_count;
                pending_.erase(pit);
                ++catches_seen_;
                if (canceled) {
                    ++catches_canceled_;
                    return {HookAction::Cancel, 0};
                }
                if (final_count != base_count) ++catches_modified_;
                return {HookAction::Pass, final_count};
            }
            if (++pit->second.wait_steps >= kHoldTimeoutSteps) {
                const uint32_t fallback = pit->second.initial_count;
                pending_.erase(pit);
                ++held_timeouts_;
                ++catches_seen_;
                if (fallback == 0) {
                    ++catches_canceled_;
                    return {HookAction::Cancel, 0};
                }
                if (fallback != base_count) ++catches_modified_;
                return {HookAction::Pass, fallback};
            }
            return {HookAction::Hold, base_count};
        }

        const uint32_t effective = compute_count_locked(player, item_id, catch_kind, catch_template_guid, base_count);

        // Fast path: no event subscribers -> apply immediately with zero tick delay!
        if (subs_.empty()) {
            ++catches_seen_;
            if (effective == 0) {
                ++catches_canceled_;
                return {HookAction::Cancel, 0};
            }
            if (effective != base_count) ++catches_modified_;
            return {HookAction::Pass, effective};
        }

        // Subscriber path: hold 1 tick if queue has room, so subscribers run safely on the tick thread.
        if (pending_.size() >= kMaxPendingHolds) {
            ++held_timeouts_;
            ++catches_seen_;
            if (effective == 0) {
                ++catches_canceled_;
                return {HookAction::Cancel, 0};
            }
            if (effective != base_count) ++catches_modified_;
            return {HookAction::Pass, effective};
        }
        PendingCatch pc{};
        pc.key = key;
        pc.catch_kind = catch_kind;
        pc.base_count = base_count;
        pc.initial_count = effective;
        pc.spawn_table_guid = spawn_table_guid;
        pc.final_count = effective;
        pending_.emplace(key, pc);
        return {HookAction::Hold, base_count};
    }

    // Called on the tick thread in KILN_TICK_PRE to dispatch held catches to subscribers.
    // Returns number of catches dispatched.
    size_t pump_tick_events() {
        std::vector<PendingCatch> batch;
        std::vector<SubscriberRecord> subs;
        {
            std::lock_guard lk(mu_);
            if (pending_.empty()) return 0;
            subs = subs_;
            for (auto it = pending_.begin(); it != pending_.end();) {
                PendingCatch& pc = it->second;
                if (pc.resolved && ++pc.resolved_ticks > kUncollectedTicks) {
                    it = pending_.erase(it);
                    continue;
                }
                if (!pc.dispatched && !pc.resolved) {
                    pc.dispatched = true;
                    batch.push_back(pc);
                }
                ++it;
            }
        }
        if (batch.empty()) return 0;

        for (PendingCatch& pc : batch) {
            KilnFishingCatchEvent ev{};
            ev.size = sizeof(KilnFishingCatchEvent);
            ev.catch_kind = pc.catch_kind;
            ev.player = pc.key.player;
            ev.item_id = pc.key.item_id;
            ev.base_count = pc.base_count;
            ev.count = pc.initial_count;
            ev.canceled = pc.initial_count == 0 ? 1u : 0u;
            std::memcpy(ev.spawn_table_guid, pc.spawn_table_guid.data(), 16);

            for (const SubscriberRecord& s : subs) {
                // a handler may have taken this one away since (a mod unloading another)
                if (s.fn && !kiln::retire::gone(s.owner) && subscribed(s.handle)) s.fn(&ev, s.user);
            }

            std::lock_guard lk(mu_);
            if (const auto it = pending_.find(pc.key); it != pending_.end()) {
                it->second.resolved = true;
                it->second.canceled = ev.canceled != 0 || ev.count == 0;
                it->second.final_count = it->second.canceled ? 0u : ev.count;
            }
        }
        return batch.size();
    }

    struct Metrics {
        uint32_t active_registry_factors = 0;
        uint32_t active_rules = 0;
        uint32_t subscribers = 0;
        uint64_t catches_seen = 0;
        uint64_t catches_modified = 0;
        uint64_t catches_canceled = 0;
        uint64_t held_timeouts = 0;
    };

    Metrics metrics() const {
        std::lock_guard lk(mu_);
        Metrics m{};
        for (const auto& [g, p] : reg_factors_) {
            if (std::fabs(p.first - 1.0f) > 1e-6f) ++m.active_registry_factors;
        }
        m.active_rules = static_cast<uint32_t>(rules_.size());
        m.subscribers = static_cast<uint32_t>(subs_.size());
        m.catches_seen = catches_seen_;
        m.catches_modified = catches_modified_;
        m.catches_canceled = catches_canceled_;
        m.held_timeouts = held_timeouts_;
        return m;
    }

   private:
    bool subscribed(uint64_t handle) const {
        std::lock_guard lk(mu_);
        return std::any_of(subs_.begin(), subs_.end(), [handle](const SubscriberRecord& s) { return s.handle == handle; });
    }

    bool needs_hook_locked() const {
        if (!rules_.empty() || !subs_.empty()) return true;
        for (const auto& [g, p] : reg_factors_) {
            if (std::fabs(p.first - 1.0f) > 1e-6f) return true;
        }
        return false;
    }

    mutable std::mutex mu_;
    uint64_t next_handle_ = 0;
    std::map<Guid, std::pair<float, KilnOwner>> reg_factors_;
    std::map<Guid, uint32_t> template_kinds_;
    std::vector<RuleRecord> rules_;
    std::vector<SubscriberRecord> subs_;
    std::map<CatchKey, PendingCatch> pending_;
    std::set<KilnOwner> warned_owners_;
    uint64_t catches_seen_ = 0;
    uint64_t catches_modified_ = 0;
    uint64_t catches_canceled_ = 0;
    uint64_t held_timeouts_ = 0;
};

}  // namespace kitems::fishing_core
