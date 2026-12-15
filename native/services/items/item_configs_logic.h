// SPDX-License-Identifier: MIT
// Pure portable logic for per-instance item impact config overrides and base-buff overrides (row 21).
// Tested directly on the host under ASan + UBSan (native/services/items/tests/item_configs_test.cpp).
#pragma once

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <shared_mutex>
#include <unordered_map>
#include <iterator>

#include "services/kiln_items.h"

namespace kitems::cfg {

// Game impact variable type hashes verified in server-27410843 applySimpleConfig (0x99ea40) and KFC reflection.
inline constexpr uint32_t kTypeHashSint32 = 0x9859f31eu;  // 4 bytes
inline constexpr uint32_t kTypeHashUint32 = 0x32940becu;  // 4 bytes
inline constexpr uint32_t kTypeHashFloat  = 0xe89f7410u;  // 4 bytes
inline constexpr uint32_t kTypeHashTime   = 0xdfe4e404u;  // 8 bytes (int64 nanoseconds)
inline constexpr uint32_t kTypeHashBool   = 0xc894953du;  // 1 byte

// Game BuffDuration config ID read directly by applyBuffCore (0x161024 / 0x3b851d).
inline constexpr uint32_t kConfigBuffDuration = 0xbee6d4a9u;

// Impact program variable descriptor layout (stride 0x18 bytes; applySimpleConfig 0x99eb02..0x99ec58).
inline constexpr size_t kImpactVarStride = 0x18;
inline constexpr size_t kImpactVarConfigId = 0x04;
inline constexpr size_t kImpactVarTypeHash = 0x08;
inline constexpr size_t kImpactVarOffset = 0x0e;

// Scaled config array in ImpactInstance (applyScaledConfig 0x99e0b3..0x99e1e2): max 4 entries of 0x20 bytes.
inline constexpr uint32_t kScaledMax = 4;
inline constexpr size_t kScaledStride = 0x20;

inline constexpr size_t kMaxItems = 16384;
inline constexpr size_t kMaxActiveImpacts = 16384;
inline constexpr size_t kMaxBuffEntities = 8192;

static_assert(sizeof(KilnItemsConfigOverride) == 16);  // kiln-game-value: not a game value: KilnItemsConfigOverride ABI
static_assert(sizeof(KilnItemsConfigState) == 2072);    // kiln-game-value: not a game value: KilnItemsConfigState ABI
static_assert(offsetof(KilnItemsConfigState, entries) == 24);

inline bool is_numeric_type_hash(uint32_t th) noexcept {
    return th == kTypeHashSint32 || th == kTypeHashUint32 || th == kTypeHashFloat || th == kTypeHashTime ||
           th == kTypeHashBool;
}

inline size_t type_hash_width(uint32_t th) noexcept {
    switch (th) {
        case kTypeHashBool: return 1;
        case kTypeHashSint32:
        case kTypeHashUint32:
        case kTypeHashFloat: return 4;
        case kTypeHashTime: return 8;
        default: return 0;
    }
}

// Compare against the exclusive upper bound. INT64_MAX rounded to a double is already 2^63.
inline bool nanoseconds(double seconds, int64_t& out) noexcept {
    const double ns = std::round(seconds * 1e9);
    if (!std::isfinite(ns) || ns < -0x1p63 || ns >= 0x1p63) return false;
    out = static_cast<int64_t>(ns);
    return true;
}

inline bool validate_override(const KilnItemsConfigOverride& ov) noexcept {
    if (ov.config_id == 0 || ov.flags != 0 || ov.reserved != 0 || ov.kind > KILN_ITEMS_CFG_NUMBER) return false;
    if (ov.config_id == kConfigBuffDuration && ov.kind != KILN_ITEMS_CFG_CLEAR &&
        ov.kind != KILN_ITEMS_CFG_TIME && ov.kind != KILN_ITEMS_CFG_NUMBER) return false;
    switch (ov.kind) {
        case KILN_ITEMS_CFG_CLEAR:
            return ov.raw == 0;
        case KILN_ITEMS_CFG_SINT32:
            return ov.raw >= std::numeric_limits<int32_t>::min() && ov.raw <= std::numeric_limits<int32_t>::max();
        case KILN_ITEMS_CFG_UINT32:
            return ov.raw >= 0 && ov.raw <= static_cast<int64_t>(std::numeric_limits<uint32_t>::max());
        case KILN_ITEMS_CFG_FLOAT: {
            const uint32_t bits = static_cast<uint32_t>(static_cast<uint64_t>(ov.raw) & 0xFFFFFFFFu);
            if ((static_cast<uint64_t>(ov.raw) >> 32) != 0) return false;
            float f = 0.0f;
            std::memcpy(&f, &bits, sizeof f);
            return std::isfinite(f);
        }
        case KILN_ITEMS_CFG_TIME:
            return ov.config_id != kConfigBuffDuration || ov.raw >= 0;
        case KILN_ITEMS_CFG_BOOL:
            return ov.raw == 0 || ov.raw == 1;
        case KILN_ITEMS_CFG_NUMBER: {
            double d = 0.0;
            std::memcpy(&d, &ov.raw, sizeof d);
            int64_t ns = 0;
            return std::isfinite(d) && std::abs(d) <= std::numeric_limits<float>::max() &&
                   (ov.config_id != kConfigBuffDuration || (d >= 0 && nanoseconds(d, ns)));
        }
        default:
            return false;
    }
}

inline bool validate_request(const KilnItemsConfigState& req) noexcept {
    if (req.size != sizeof(KilnItemsConfigState)) return false;
    if (req.entity == 0 || req.stamp == 0 || req.item == 0 || req.count > KILN_ITEMS_CONFIG_MAX) return false;
    for (uint32_t i = 0; i < req.count; ++i) {
        if (!validate_override(req.entries[i])) return false;
        for (uint32_t j = 0; j < i; ++j)
            if (req.entries[j].config_id == req.entries[i].config_id) return false;
    }
    return true;
}

// Writes one override into `data + offset_bytes` checking bounds and exact or numeric-converted game type hash.
inline bool write_var_value(uint8_t* data, size_t data_size, uint16_t offset_bytes, uint32_t var_type_hash,
                            const KilnItemsConfigOverride& ov) noexcept {
    const size_t width = type_hash_width(var_type_hash);
    if (!data || width == 0 || static_cast<size_t>(offset_bytes) + width > data_size) return false;
    uint8_t* dst = data + offset_bytes;
    if (ov.kind == KILN_ITEMS_CFG_CLEAR) {
        std::memset(dst, 0, width);
        return true;
    }
    if (ov.kind == KILN_ITEMS_CFG_NUMBER) {
        double d = 0.0;
        std::memcpy(&d, &ov.raw, sizeof d);
        if (!std::isfinite(d)) return false;
        switch (var_type_hash) {
            case kTypeHashFloat: {
                const float f = static_cast<float>(d);
                if (!std::isfinite(f)) return false;
                std::memcpy(dst, &f, 4);
                return true;
            }
            case kTypeHashSint32: {
                const double r = std::round(d);
                const int32_t v = r >= 2147483647.0  ? std::numeric_limits<int32_t>::max()
                                : r <= -2147483648.0 ? std::numeric_limits<int32_t>::min()
                                                     : static_cast<int32_t>(r);
                std::memcpy(dst, &v, 4);
                return true;
            }
            case kTypeHashUint32: {
                const double r = std::round(d);
                const uint32_t v = r <= 0.0          ? 0u
                                 : r >= 4294967295.0 ? std::numeric_limits<uint32_t>::max()
                                                     : static_cast<uint32_t>(r);
                std::memcpy(dst, &v, 4);
                return true;
            }
            case kTypeHashTime: {
                int64_t v = 0;
                if (!nanoseconds(d, v)) return false;
                std::memcpy(dst, &v, 8);
                return true;
            }
            case kTypeHashBool: {
                const uint8_t b = d != 0.0 ? 1u : 0u;
                *dst = b;
                return true;
            }
            default:
                return false;
        }
    }
    switch (ov.kind) {
        case KILN_ITEMS_CFG_SINT32: {
            if (var_type_hash != kTypeHashSint32) return false;
            const int32_t v = static_cast<int32_t>(ov.raw);
            std::memcpy(dst, &v, 4);
            return true;
        }
        case KILN_ITEMS_CFG_UINT32: {
            if (var_type_hash != kTypeHashUint32) return false;
            const uint32_t v = static_cast<uint32_t>(ov.raw);
            std::memcpy(dst, &v, 4);
            return true;
        }
        case KILN_ITEMS_CFG_FLOAT: {
            if (var_type_hash != kTypeHashFloat) return false;
            const uint32_t bits = static_cast<uint32_t>(static_cast<uint64_t>(ov.raw) & 0xFFFFFFFFu);
            std::memcpy(dst, &bits, 4);
            return true;
        }
        case KILN_ITEMS_CFG_TIME: {
            if (var_type_hash != kTypeHashTime) return false;
            const int64_t v = ov.raw;
            std::memcpy(dst, &v, 8);
            return true;
        }
        case KILN_ITEMS_CFG_BOOL: {
            if (var_type_hash != kTypeHashBool) return false;
            *dst = ov.raw ? 1u : 0u;
            return true;
        }
        default:
            return false;
    }
}

// Removes any scaled entry for `config_id` from ImpactInstance's 4-slot scaled array so a flat override sticks.
inline bool remove_scaled_entry(uint8_t* instance_bytes, size_t scaled_base_off, size_t scaled_id_off,
                                size_t scaled_count_off, uint32_t config_id) noexcept {
    if (!instance_bytes || scaled_id_off < scaled_base_off || scaled_id_off - scaled_base_off + 4 > kScaledStride)
        return false;
    uint8_t count = instance_bytes[scaled_count_off];
    if (count == 0 || count > kScaledMax) return false;
    const size_t id_rel = scaled_id_off - scaled_base_off;
    bool removed = false;
    for (uint8_t i = 0; i < count;) {
        uint8_t* elem = instance_bytes + scaled_base_off + static_cast<size_t>(i) * kScaledStride;
        uint32_t cid = 0;
        std::memcpy(&cid, elem + id_rel, 4);
        if (cid == config_id) {
            const uint8_t tail = static_cast<uint8_t>(count - 1 - i);
            if (tail > 0) std::memmove(elem, elem + kScaledStride, static_cast<size_t>(tail) * kScaledStride);
            std::memset(instance_bytes + scaled_base_off + static_cast<size_t>(count - 1) * kScaledStride, 0,
                        kScaledStride);
            --count;
            removed = true;
        } else {
            ++i;
        }
    }
    if (removed) instance_bytes[scaled_count_off] = count;
    return removed;
}

// Applies all overrides in `entries[0..count)` to an initialized impact instance buffer + optional scaled array.
// Returns how many variables were written.
inline uint32_t apply_to_instance(uint8_t* instance_bytes, uint8_t* data, size_t data_size, const uint8_t* vars,
                                  uint32_t var_count, size_t scaled_base_off, size_t scaled_id_off,
                                  size_t scaled_count_off, const KilnItemsConfigOverride* entries,
                                  uint32_t count) noexcept {
    if (!data || !vars || !entries || count == 0 || var_count == 0 || var_count > 4096) return 0;
    uint32_t applied = 0;
    for (uint32_t e = 0; e < count; ++e) {
        const auto& ov = entries[e];
        for (uint32_t v = 0; v < var_count; ++v) {
            const uint8_t* desc = vars + static_cast<size_t>(v) * kImpactVarStride;
            uint32_t cid = 0, th = 0;
            uint16_t off = 0;
            std::memcpy(&cid, desc + kImpactVarConfigId, 4);
            if (cid != ov.config_id) continue;
            std::memcpy(&th, desc + kImpactVarTypeHash, 4);
            std::memcpy(&off, desc + kImpactVarOffset, 2);
            if (write_var_value(data, data_size, off, th, ov)) {
                ++applied;
                if (instance_bytes)
                    remove_scaled_entry(instance_bytes, scaled_base_off, scaled_id_off, scaled_count_off, cid);
            }
            break;
        }
    }
    return applied;
}

inline bool extract_buff_duration_ns(const KilnItemsConfigOverride* entries, uint32_t count, int64_t& out_ns) noexcept {
    for (uint32_t i = 0; i < count; ++i) {
        if (entries[i].config_id != kConfigBuffDuration) continue;
        if (entries[i].kind == KILN_ITEMS_CFG_TIME) {
            out_ns = entries[i].raw;
            return true;
        }
        if (entries[i].kind == KILN_ITEMS_CFG_CLEAR) {
            out_ns = 0;
            return true;
        }
        if (entries[i].kind == KILN_ITEMS_CFG_NUMBER) {
            double d = 0.0;
            std::memcpy(&d, &entries[i].raw, sizeof d);
            return nanoseconds(d, out_ns);
        }
        return false;
    }
    return false;
}

struct Row {
    KilnItemsConfigState state{};
    uint32_t last_restarted_rev = 0;
    uint32_t last_restarted_entity = 0;
    uint32_t equipped_rev = 0;
    uint32_t equipped_entity = 0;
};

struct ImpactMark {
    uint32_t item_entity = 0;
    uint32_t revision = 0;
    uint32_t stamp = 0;
};

class ConfigTable {
public:
    void reset(uint64_t new_epoch) {
        std::unique_lock lock(mu_);
        entries_.clear();
        impacts_.clear();
        buffs_.clear();
        epoch_ = new_epoch;
    }

    uint64_t epoch() const {
        std::shared_lock lock(mu_);
        return epoch_;
    }

    bool empty() const {
        std::shared_lock lock(mu_);
        return entries_.empty() && buffs_.empty();
    }

    bool has_pending_buffs() const {
        std::shared_lock lock(mu_);
        return !buffs_.empty();
    }

    size_t entry_count() const {
        std::shared_lock lock(mu_);
        return entries_.size();
    }

    // Atomically replaces an item's overrides, bumping its revision. Keeps a count=0 tombstone when an existing
    // entry is cleared so already-equipped impacts restart and return to type defaults.
    KilnResult write(const KilnItemsConfigState& req, uint64_t cur_epoch, uint32_t* out_rev = nullptr) {
        if (!validate_request(req)) return KILN_ERR_INVALID_ARGUMENT;
        std::unique_lock lock(mu_);
        if (epoch_ != cur_epoch) {
            entries_.clear();
            impacts_.clear();
            buffs_.clear();
            epoch_ = cur_epoch;
        }
        auto it = entries_.find(req.entity);
        if (it == entries_.end()) {
            if (req.count == 0) {
                if (out_rev) *out_rev = 0;
                return KILN_OK;
            }
            if (entries_.size() >= kMaxItems) return KILN_ERR_BUFFER_TOO_SMALL;
            Row r{};
            r.state = req;
            r.state.revision = 1;
            entries_.emplace(req.entity, r);
            if (out_rev) *out_rev = 1;
            return KILN_OK;
        }
        Row& row = it->second;
        const bool same_stamp = row.state.stamp == req.stamp && row.state.item == req.item;
        const uint32_t next_rev = same_stamp ? (row.state.revision + 1u) : 1u;
        if (next_rev == 0) {
            // Wrap guard (after 2^32 edits on one item)
            row.state.revision = 1;
        } else {
            row.state.revision = next_rev;
        }
        row.state.size = sizeof(KilnItemsConfigState);
        row.state.entity = req.entity;
        row.state.stamp = req.stamp;
        row.state.item = req.item;
        row.state.count = req.count;
        if (req.count > 0) std::memcpy(row.state.entries, req.entries, req.count * sizeof(KilnItemsConfigOverride));
        if (req.count < KILN_ITEMS_CONFIG_MAX)
            std::memset(row.state.entries + req.count, 0,
                        (KILN_ITEMS_CONFIG_MAX - req.count) * sizeof(KilnItemsConfigOverride));
        if (!same_stamp) {
            row.last_restarted_rev = 0;
            row.last_restarted_entity = 0;
        }
        row.equipped_rev = 0;
        row.equipped_entity = 0;
        if (out_rev) *out_rev = row.state.revision;
        return KILN_OK;
    }

    bool read(uint32_t entity, uint32_t stamp, uint32_t item, uint64_t cur_epoch, KilnItemsConfigState& out) const {
        std::shared_lock lock(mu_);
        if (epoch_ != cur_epoch) return false;
        const auto it = entries_.find(entity);
        if (it == entries_.end() || it->second.state.stamp != stamp || it->second.state.item != item) return false;
        out = it->second.state;
        return true;
    }

    // Lookup for ApplyItemConfigs / ApplyBuffDuration: returns false if no row or stale stamp/item/epoch.
    // Even if count == 0 (tombstone), returns true so ApplyItemConfigs records the cleared revision on `owner_entity`.
    template <typename PeekFn>
    bool lookup_live(uint32_t entity, uint32_t item, uint64_t cur_epoch, PeekFn&& peek,
                     KilnItemsConfigState& out) const {
        if (!entity || !item) return false;
        std::shared_lock lock(mu_);
        if (epoch_ != cur_epoch) return false;
        const auto it = entries_.find(entity);
        if (it == entries_.end() || it->second.state.item != item || peek(entity) != it->second.state.stamp)
            return false;
        out = it->second.state;
        return true;
    }

    // Called from ApplyItemConfigs once an impact entity initializes with `rev`.
    void record_impact_applied(uint32_t impact_entity, uint32_t item_entity, uint32_t rev, uint32_t stamp, uint64_t epoch) {
        if (!impact_entity || !item_entity || !rev) return;
        std::unique_lock lock(mu_);
        if (epoch_ != epoch) return;
        const auto it = entries_.find(item_entity);
        if (it == entries_.end() || it->second.state.stamp != stamp) return;
        // Transient uses can fill this cache. Keep confirmed equipment on its own row
        // so a busy world cannot force unrelated equipped items to restart.
        if (impacts_.size() >= kMaxActiveImpacts && impacts_.find(impact_entity) == impacts_.end())
            impacts_.erase(impacts_.begin());
        impacts_[impact_entity] = ImpactMark{item_entity, rev, stamp};
    }

    // Called from EquipImpactSlot when an equipped slot has active_impact_entity != 0 and matching pide.
    // Returns true iff the slot should be retired & respawned so the live impact picks up the copy's current revision.
    // Guaranteed not to loop even if equipment_impacts runs before impact_initialize on a newly spawned impact entity.
    template <typename PeekFn>
    bool needs_equip_restart(uint32_t pide, uint32_t item, uint32_t active_impact_entity, uint64_t cur_epoch,
                             PeekFn&& peek) {
        if (!pide || !item || !active_impact_entity) return false;
        // Fast path under shared lock: untouched items and already-current impacts take no exclusive lock.
        {
            std::shared_lock lock(mu_);
            if (epoch_ != cur_epoch) return false;
            const auto it = entries_.find(pide);
            if (it == entries_.end() || it->second.state.item != item || peek(pide) != it->second.state.stamp)
                return false;
            const uint32_t want = it->second.state.revision;
            if (want == 0) return false;
            if (it->second.equipped_rev == want && it->second.equipped_entity == active_impact_entity) return false;
        }
        std::unique_lock lock(mu_);
        if (epoch_ != cur_epoch) return false;
        auto it = entries_.find(pide);
        if (it == entries_.end() || it->second.state.item != item || peek(pide) != it->second.state.stamp)
            return false;
        Row& row = it->second;
        const uint32_t want = row.state.revision;
        if (!want || (row.equipped_rev == want && row.equipped_entity == active_impact_entity)) return false;
        const auto mi = impacts_.find(active_impact_entity);
        if (mi != impacts_.end()) {
            if (mi->second.item_entity == pide && mi->second.stamp == row.state.stamp && mi->second.revision == want) {
                row.equipped_rev = want;
                row.equipped_entity = active_impact_entity;
                return false;
            }
            row.last_restarted_rev = want;
            row.last_restarted_entity = active_impact_entity;
            return true;
        }
        // Impact entity not yet seen by ApplyItemConfigs: if we already triggered a restart for this revision on a
        // DIFFERENT (previous) impact entity, this entity is the freshly spawned replacement waiting for impact_initialize.
        if (row.last_restarted_rev == want && row.last_restarted_entity != active_impact_entity) {
            row.equipped_rev = want;
            row.equipped_entity = active_impact_entity;
            return false;
        }
        // Otherwise either this impact was already live before our write (rev 0), or retireImpact was busy last tick
        // and kept last_restarted_entity alive. Trigger/retry mismatch now.
        row.last_restarted_rev = want;
        row.last_restarted_entity = active_impact_entity;
        return true;
    }

    // Called from ApplyBuffSpawn when a buff entity spawns from a stamped item copy that has active overrides.
    template <typename PeekFn>
    void record_buff_spawn(uint32_t buff_entity, uint32_t pide, uint32_t item, uint64_t cur_epoch, PeekFn&& peek) {
        if (!buff_entity) return;
        std::unique_lock lock(mu_);
        if (epoch_ != cur_epoch) return;
        // Invalidate even for an unmodified sibling or a spawn with no source copy.
        buffs_.erase(buff_entity);
        const auto it = entries_.find(pide);
        if (it == entries_.end() || it->second.state.count == 0 || it->second.state.item != item ||
            peek(pide) != it->second.state.stamp || buffs_.size() >= kMaxBuffEntities) return;
        buffs_.emplace(buff_entity, it->second.state);
    }

    // Some initializers retain the source PIDE. Require it to agree when present, and
    // consume the spawn snapshot once even when another item has reused this owner.
    template <typename PeekFn>
    bool lookup_buff_overrides(uint32_t buff_entity, uint32_t item, uint32_t pide, uint64_t cur_epoch, PeekFn&& peek,
                               KilnItemsConfigState& out) {
        if (!buff_entity) return false;
        std::unique_lock lock(mu_);
        if (epoch_ != cur_epoch) return false;
        const auto bi = buffs_.find(buff_entity);
        if (bi == buffs_.end()) return false;
        const bool match = bi->second.item == item && (!pide || pide == bi->second.entity) &&
                           peek(bi->second.entity) == bi->second.stamp;
        if (match) out = bi->second;
        buffs_.erase(bi);
        return match;
    }

    template <typename PeekFn>
    size_t prune(uint64_t cur_epoch, PeekFn&& peek) {
        std::unique_lock lock(mu_);
        if (epoch_ != cur_epoch) {
            const size_t n = entries_.size();
            entries_.clear();
            impacts_.clear();
            buffs_.clear();
            epoch_ = cur_epoch;
            return n;
        }
        size_t removed = 0;
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (peek(it->first) != it->second.state.stamp) {
                it = entries_.erase(it);
                ++removed;
            } else {
                ++it;
            }
        }
        if (removed > 0) {
            for (auto it = impacts_.begin(); it != impacts_.end();)
                it = entries_.find(it->second.item_entity) == entries_.end() ? impacts_.erase(it) : std::next(it);
        }
        for (auto it = buffs_.begin(); it != buffs_.end();)
            it = peek(it->second.entity) != it->second.stamp ? buffs_.erase(it) : std::next(it);
        return removed;
    }

private:
    mutable std::shared_mutex mu_;
    std::unordered_map<uint32_t, Row> entries_;
    std::unordered_map<uint32_t, ImpactMark> impacts_;
    std::unordered_map<uint32_t, KilnItemsConfigState> buffs_;
    uint64_t epoch_ = 0;
};

}  // namespace kitems::cfg
