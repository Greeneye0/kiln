// SPDX-License-Identifier: MIT
// kiln.decisions: incremental walk-over drop discovery and step-start position checks, with nothing of Windows in it.
//
// Why: calling world->find("PickupItemZone") at 60 Hz walks every entity in the world's entity map (~22,500 entities,
// ~1 ms/step) even when zero drops exist or nothing changed. Instead:
//   - On qualified builds (kiln.internal.world.changes active), the entity lifetime hooks (EntityMapEmplace,
//     EntityRetire) and kiln.world's queued component-add push report births, retirements and some adds. Between audits only
//     newly born/added entities are checked for PickupItemZone (O(delta) instead of O(all entities)).
//   - Audit even a quiet feed: game programs can add or remove a zone on a live entity without going through
//     kiln.world. With no observers use the original scan: an explicit id can replace another entity without
//     changing either the entity count or next_id.
//   - Only identity can be cached. A far drop can move onto a stationary player, and the pickup event
//     promises its position at the start of this step, even when no player locations are available.
#pragma once
#include <algorithm>
#include <cstdint>
#include <vector>

#include "../world/kiln_world_changes_internal.h"
#include "metadata.h"

namespace kiln::decisions::pickup {

class Discovery {
public:
    static constexpr uint64_t kAuditSteps = 60;

    void reset() {
        synced_ = false;
        last_full_ = 0;
        world_epoch_ = 0;
        change_epoch_ = 0;
        change_cursor_ = 0;
        last_misses_ = 0;
        zones_.clear();
    }

    // Ports provides:
    //   int32_t read_changes(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n);
    //   KilnResult find_zones(KilnEntity* out, uint32_t cap, uint32_t* count);
    //   bool has_zone(uint32_t entity);
    //   uint32_t incarnation(uint32_t entity);
    //   bool position(uint32_t entity, double pos[3]);
    //   uint64_t exposure_misses();
    template <class Ports>
    void update(uint64_t epoch, uint64_t step, Ports& ports, std::vector<uint32_t>& wanted,
                std::vector<StaticHint>& static_hints, std::vector<uint32_t>& reborn_ids) {
        const uint64_t misses = ports.exposure_misses();
        bool need_full = !synced_ || world_epoch_ != epoch || misses != last_misses_ ||
                         step < last_full_ || step - last_full_ >= kAuditSteps;

        bool inactive = false;
        if (!need_full) {
            events_.clear();
            KilnWorldEntityChange buf[256];
            uint32_t n = 0;
            int32_t rc = ports.read_changes(&change_epoch_, &change_cursor_, buf, 256, &n);
            while (rc == KILN_WORLD_CHANGES_OK && n > 0) {
                events_.insert(events_.end(), buf, buf + n);
                if (n < 256) break;
                rc = ports.read_changes(&change_epoch_, &change_cursor_, buf, 256, &n);
            }
            if (rc == KILN_WORLD_CHANGES_OK) {
                apply_events(ports);
            } else {
                inactive = rc == KILN_WORLD_CHANGES_INACTIVE;
                need_full = true;
            }
        }

        if (need_full) {
            // Snap the change-feed cursor before the full scan (no world job is live at window_begin).
            change_epoch_ = 0;
            change_cursor_ = 0;
            uint32_t dummy = 0;
            if (!inactive)
                inactive = ports.read_changes(&change_epoch_, &change_cursor_, nullptr, 0, &dummy) != KILN_WORLD_CHANGES_RESYNC;

            if (found_.empty()) found_.resize(1024);
            uint32_t count = 0;
            KilnResult rc = ports.find_zones(found_.data(), static_cast<uint32_t>(found_.size()), &count);
            if (rc == KILN_ERR_BUFFER_TOO_SMALL && count <= 4 * KILN_DECISIONS_MAX_METADATA) {
                found_.resize(count + 256);
                rc = ports.find_zones(found_.data(), static_cast<uint32_t>(found_.size()), &count);
            }
            world_epoch_ = epoch;
            // A missing world during startup is not an empty world. Retry at the next drained edge.
            synced_ = !inactive && rc == KILN_OK;
            last_full_ = step;
            last_misses_ = misses;
            if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
                zones_.clear();
                wanted.insert(wanted.end(), found_.begin(), found_.end());
                for (uint32_t i = 0; wanted.size() <= KILN_DECISIONS_MAX_METADATA; ++i)
                    wanted.push_back(0x7ffffe00u + i);
                return;
            }
            if (rc != KILN_OK) return;
            if (inactive) {
                // Metadata sorts and samples the live IDs itself. Keep only the last observed
                // incarnations for comparison when the feed resumes, never use them for discovery.
                wanted.insert(wanted.end(), found_.begin(), found_.begin() + std::min<size_t>(count, found_.size()));
                return;
            }
            {
                // Even a planned audit skips the intervening events. Compare the ledger only at resync
                // and on new drops: same-step reuse can have the same SpawnTime, while untouched drops
                // must keep a cancellation. A missing ledger falls back to the ordinary metadata check.
                previous_.swap(zones_);
                zones_.clear();
                const size_t n = std::min<size_t>(count, found_.size());
                std::sort(found_.begin(), found_.begin() + static_cast<ptrdiff_t>(n));
                const size_t uniq = static_cast<size_t>(
                    std::unique(found_.begin(), found_.begin() + static_cast<ptrdiff_t>(n)) - found_.begin());
                zones_.reserve(uniq);
                size_t old = 0;
                for (size_t i = 0; i < uniq; ++i) {
                    const uint32_t id = found_[i];
                    if (id == 0) continue;
                    while (old < previous_.size() && previous_[old].entity < id) ++old;
                    Zone z{id};
                    if (old < previous_.size() && previous_[old].entity == id)
                        z.incarnation = previous_[old].incarnation;
                    zones_.push_back(z);
                }
            }
        }
        last_misses_ = misses;

        for (Zone& z : zones_) {
            StaticHint h{};
            h.entity = z.entity;
            if (z.dirty || !ports.position(z.entity, h.position)) {
                if (z.dirty && change_epoch_) {
                    const uint32_t serial = ports.incarnation(z.entity);
                    if (serial && z.incarnation && serial != z.incarnation) z.reborn = true;
                    if (serial || z.reborn) z.incarnation = serial;
                }
                wanted.push_back(z.entity);
                if (z.reborn) reborn_ids.push_back(z.entity);
                z.dirty = false;
                z.reborn = false;
            } else {
                static_hints.push_back(h);
            }
        }
    }

private:
    struct Zone {
        uint32_t entity = 0;
        bool dirty = true;
        bool reborn = false;
        uint32_t incarnation = 0;
    };

    void erase_zone(uint32_t entity) {
        if (zones_.empty()) return;
        auto it = std::lower_bound(zones_.begin(), zones_.end(), entity,
                                   [](const Zone& z, uint32_t e) { return z.entity < e; });
        if (it != zones_.end() && it->entity == entity) zones_.erase(it);
    }

    void upsert_zone(uint32_t entity, bool reborn) {
        auto it = std::lower_bound(zones_.begin(), zones_.end(), entity,
                                   [](const Zone& z, uint32_t e) { return z.entity < e; });
        if (it != zones_.end() && it->entity == entity) {
            it->dirty = true;
            if (reborn) it->reborn = true;
        } else {
            zones_.insert(it, Zone{entity, true, reborn});
        }
    }

    template <class Ports>
    void apply_events(Ports& ports) {
        if (events_.empty()) return;
        born_.clear();
        added_.clear();
        for (const auto& ev : events_) {
            if (ev.entity == 0) continue;
            if (ev.kind == KILN_WORLD_CHANGE_RETIRED) {
                erase_zone(ev.entity);
            } else if (ev.kind == KILN_WORLD_CHANGE_BORN) {
                born_.push_back(ev.entity);
            } else if (ev.kind == KILN_WORLD_CHANGE_COMPONENT_ADDED) {
                added_.push_back(ev.entity);
            }
        }
        if (!born_.empty()) {
            std::sort(born_.begin(), born_.end());
            born_.erase(std::unique(born_.begin(), born_.end()), born_.end());
            for (uint32_t e : born_) {
                if (ports.has_zone(e)) upsert_zone(e, /*reborn=*/true);
                else erase_zone(e);
            }
        }
        if (!added_.empty()) {
            std::sort(added_.begin(), added_.end());
            added_.erase(std::unique(added_.begin(), added_.end()), added_.end());
            for (uint32_t e : added_) {
                if (std::binary_search(born_.begin(), born_.end(), e)) continue;
                if (ports.has_zone(e)) upsert_zone(e, /*reborn=*/false);
            }
        }
    }

    bool synced_ = false;
    uint64_t last_full_ = 0;
    uint64_t world_epoch_ = 0;
    uint64_t change_epoch_ = 0;
    uint64_t change_cursor_ = 0;
    uint64_t last_misses_ = 0;
    std::vector<Zone> zones_, previous_;
    std::vector<KilnEntity> found_;
    std::vector<KilnWorldEntityChange> events_;
    std::vector<uint32_t> born_;
    std::vector<uint32_t> added_;
};

}  // namespace kiln::decisions::pickup
