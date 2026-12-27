// SPDX-License-Identifier: MIT
// kiln.decisions: incremental walk-over drop discovery and bounded movement checks, with nothing of Windows in it.
//
// Why: calling world->find("PickupItemZone") at 60 Hz walks every entity in the world's entity map (~22,500 entities,
// ~1 ms/step) even when zero drops exist or nothing changed. Instead:
//   - On qualified builds (kiln.internal.world.changes active), the entity lifetime hooks (EntityMapEmplace,
//     EntityRetire) and kiln.world's queued component-add push feed exact per-step births, retirements and adds; only
//     newly born/added entities are checked for PickupItemZone (O(delta) instead of O(all entities)).
//   - On unqualified builds (feed inactive), a full find runs only when (world_epoch, entity_count, next_id) changes or
//     a metadata miss happens.
//   - Known drops stay cached across steps. Every drop's Row remains in the published Table (so even an instant player
//     teleport onto a far drop is held on step 0), while position checks run every step for near/recently-moved/exposed
//     drops (and all drops when <= kAlwaysCheckMax or any player's position is unknown) and round-robin for stationary
//     far drops (> 64 m from all players). Reborn IDs and post-rollback/post-resync drops are always full-sampled.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <vector>

#include "../world/kiln_world_changes_internal.h"
#include "metadata.h"

namespace kiln::decisions::pickup {

struct PlayerLocation {
    double x = 0, y = 0, z = 0;
};

class Discovery {
public:
    static constexpr size_t kAlwaysCheckMax = 32;
    static constexpr double kNearRadius = 64.0;
    static constexpr double kNearRadiusSq = kNearRadius * kNearRadius;
    static constexpr uint64_t kRecentMoveSteps = 60;
    static constexpr size_t kFarChecksPerStep = 16;

    void reset() {
        synced_ = false;
        fallback_valid_ = false;
        had_overflow_ = false;
        world_epoch_ = 0;
        change_epoch_ = 0;
        change_cursor_ = 0;
        last_misses_ = 0;
        last_ec_ = 0;
        last_nid_ = 0;
        far_cursor_ = 0;
        zones_.clear();
    }

    // Ports provides:
    //   int32_t read_changes(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n);
    //   KilnResult find_zones(KilnEntity* out, uint32_t cap, uint32_t* count);
    //   bool has_zone(uint32_t entity);
    //   bool position(uint32_t entity, double pos[3]);
    //   bool world_counters(uint32_t* entity_count, uint32_t* next_id);
    //   uint64_t exposure_misses();
    //   bool has_exposure(uint32_t entity);
    template <class Ports>
    void update(uint64_t epoch, uint64_t step, const Table& current_table,
                const std::vector<PlayerLocation>& player_locs, bool all_players_located,
                Ports& ports, std::vector<uint32_t>& wanted,
                std::vector<StaticHint>& static_hints, std::vector<uint32_t>& reborn_ids) {
        const uint64_t misses = ports.exposure_misses();
        bool need_full = !synced_ || world_epoch_ != epoch || had_overflow_ || misses != last_misses_;
        bool using_feed = false;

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
                using_feed = true;
                apply_events(step, ports);
            } else if (rc == KILN_WORLD_CHANGES_RESYNC) {
                need_full = true;
            } else {
                // Unqualified build or suspended observer: fall back to entity_count + next_id change detection.
                uint32_t ec = 0, nid = 0;
                const bool ok = ports.world_counters(&ec, &nid);
                if (!ok || !fallback_valid_ || ec != last_ec_ || nid != last_nid_) need_full = true;
            }
        }

        if (need_full) {
            // Snap the change-feed cursor before the full scan (no world job is live at window_begin).
            change_epoch_ = 0;
            change_cursor_ = 0;
            uint32_t dummy = 0;
            using_feed = ports.read_changes(&change_epoch_, &change_cursor_, nullptr, 0, &dummy) != KILN_WORLD_CHANGES_INACTIVE;

            fallback_valid_ = ports.world_counters(&last_ec_, &last_nid_);
            if (found_.empty()) found_.resize(1024);
            uint32_t count = 0;
            KilnResult rc = ports.find_zones(found_.data(), static_cast<uint32_t>(found_.size()), &count);
            if (rc == KILN_ERR_BUFFER_TOO_SMALL && count <= 4 * KILN_DECISIONS_MAX_METADATA) {
                found_.resize(count + 256);
                rc = ports.find_zones(found_.data(), static_cast<uint32_t>(found_.size()), &count);
            }
            world_epoch_ = epoch;
            synced_ = true;
            last_misses_ = misses;
            if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
                had_overflow_ = true;
                zones_.clear();
                wanted.insert(wanted.end(), found_.begin(), found_.end());
                for (uint32_t i = 0; wanted.size() <= KILN_DECISIONS_MAX_METADATA; ++i)
                    wanted.push_back(0x7ffffe00u + i);
                return;
            }
            had_overflow_ = false;
            zones_.clear();
            if (rc == KILN_OK) {
                const size_t n = std::min<size_t>(count, found_.size());
                std::sort(found_.begin(), found_.begin() + static_cast<ptrdiff_t>(n));
                const size_t uniq = static_cast<size_t>(
                    std::unique(found_.begin(), found_.begin() + static_cast<ptrdiff_t>(n)) - found_.begin());
                zones_.reserve(uniq);
                for (size_t i = 0; i < uniq; ++i) {
                    if (found_[i] == 0) continue;
                    zones_.push_back(Zone{found_[i], true, false, step});
                }
            }
            far_cursor_ = 0;
        }
        last_misses_ = misses;

        if (zones_.empty()) return;

        const bool table_valid = current_table.world_epoch == epoch;
        const bool check_all = !all_players_located || zones_.size() <= kAlwaysCheckMax;
        size_t far_budget = check_all ? 0 : kFarChecksPerStep;
        const size_t total = zones_.size();
        if (far_cursor_ >= total) far_cursor_ = 0;
        const size_t rr_start = far_cursor_;
        size_t rr_checked = 0;

        for (size_t idx = 0; idx < total; ++idx) {
            Zone& z = zones_[idx];
            const Row* cached = table_valid ? current_table.find(z.entity) : nullptr;
            if (z.dirty || !cached) {
                wanted.push_back(z.entity);
                if (z.reborn) reborn_ids.push_back(z.entity);
                z.dirty = false;
                z.reborn = false;
                continue;
            }

            bool check_pos = check_all || !cached->has_position ||
                             (step >= z.moved_step && step - z.moved_step < kRecentMoveSteps) ||
                             ports.has_exposure(z.entity) ||
                             near_any(cached->position, player_locs);
            if (!check_pos && far_budget > 0) {
                // Round-robin selection across stationary far drops: check the kFarChecksPerStep indices
                // starting at rr_start (wrapping around total).
                const size_t dist = idx >= rr_start ? idx - rr_start : (total - rr_start) + idx;
                if (dist < kFarChecksPerStep) {
                    check_pos = true;
                    --far_budget;
                    ++rr_checked;
                }
            }

            if (check_pos) {
                if (!using_feed) {
                    // Without exact birth/retire hooks, full-sample checked drops so SpawnTime catches balanced ID reuse
                    // even if entity_count and next_id happened not to move.
                    wanted.push_back(z.entity);
                } else {
                    double pos[3]{};
                    if (ports.position(z.entity, pos)) {
                        if (!cached->has_position || pos[0] != cached->position[0] || pos[1] != cached->position[1] ||
                            pos[2] != cached->position[2]) {
                            z.moved_step = step;
                        }
                        StaticHint h{};
                        h.entity = z.entity;
                        h.pos_checked = true;
                        h.has_position = true;
                        std::memcpy(h.position, pos, sizeof pos);
                        static_hints.push_back(h);
                    } else {
                        // Entity disappeared or lost CurrentTransform: full-sample it.
                        wanted.push_back(z.entity);
                        z.moved_step = step;
                    }
                }
            } else {
                StaticHint h{};
                h.entity = z.entity;
                h.pos_checked = false;
                h.has_position = cached->has_position != 0;
                if (h.has_position) std::memcpy(h.position, cached->position, sizeof h.position);
                static_hints.push_back(h);
            }
        }
        if (!check_all && total > 0) {
            far_cursor_ = (rr_start + (rr_checked > 0 ? kFarChecksPerStep : 1)) % total;
        }
    }

private:
    struct Zone {
        uint32_t entity = 0;
        bool dirty = true;
        bool reborn = false;
        uint64_t moved_step = 0;
    };

    static bool near_any(const double pos[3], const std::vector<PlayerLocation>& players) {
        for (const auto& p : players) {
            const double dx = pos[0] - p.x;
            const double dy = pos[1] - p.y;
            const double dz = pos[2] - p.z;
            if (dx * dx + dy * dy + dz * dz <= kNearRadiusSq) return true;
        }
        return false;
    }

    void erase_zone(uint32_t entity) {
        if (zones_.empty()) return;
        auto it = std::lower_bound(zones_.begin(), zones_.end(), entity,
                                   [](const Zone& z, uint32_t e) { return z.entity < e; });
        if (it != zones_.end() && it->entity == entity) zones_.erase(it);
    }

    void upsert_zone(uint32_t entity, bool reborn, uint64_t step) {
        auto it = std::lower_bound(zones_.begin(), zones_.end(), entity,
                                   [](const Zone& z, uint32_t e) { return z.entity < e; });
        if (it != zones_.end() && it->entity == entity) {
            it->dirty = true;
            if (reborn) it->reborn = true;
            it->moved_step = step;
        } else {
            zones_.insert(it, Zone{entity, true, reborn, step});
        }
    }

    template <class Ports>
    void apply_events(uint64_t step, Ports& ports) {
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
                if (ports.has_zone(e)) upsert_zone(e, /*reborn=*/true, step);
                else erase_zone(e);
            }
        }
        if (!added_.empty()) {
            std::sort(added_.begin(), added_.end());
            added_.erase(std::unique(added_.begin(), added_.end()), added_.end());
            for (uint32_t e : added_) {
                if (std::binary_search(born_.begin(), born_.end(), e)) continue;
                if (ports.has_zone(e)) upsert_zone(e, /*reborn=*/false, step);
            }
        }
    }

    bool synced_ = false;
    bool fallback_valid_ = false;
    bool had_overflow_ = false;
    uint64_t world_epoch_ = 0;
    uint64_t change_epoch_ = 0;
    uint64_t change_cursor_ = 0;
    uint64_t last_misses_ = 0;
    uint32_t last_ec_ = 0;
    uint32_t last_nid_ = 0;
    size_t far_cursor_ = 0;
    std::vector<Zone> zones_;
    std::vector<KilnEntity> found_;
    std::vector<KilnWorldEntityChange> events_;
    std::vector<uint32_t> born_;
    std::vector<uint32_t> added_;
};

}  // namespace kiln::decisions::pickup
