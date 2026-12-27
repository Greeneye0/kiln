// SPDX-License-Identifier: MIT
// kiln.combat's death drops (DROPS events): which loot entities near a watched corpse are its drops, without the game, so
// the host tests run it (tests/drops_test.cpp). combat.cpp scans the DestroyOnLoot entities every 12 steps while a corpse is
// watched (scan below) and, since 0.2.0-dev.32.37 (kiln#244), answers claim() when a player is about to open a container
// it has not reported yet: most enemy containers fill on that first open, so EntityDropsEvent has to come before it.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <iterator>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "../world/kiln_world_changes_internal.h"
#include "kiln_api.h"

namespace kc::drops {

struct Corpse {
    KilnVec3 at{};
    uint64_t at_ms = 0;  // when it died (kiln::play_clock): the newest corpse owns a shared drop
    uint32_t killer = 0;
    bool baseline = true;                     // next scan records what was already there
    std::unordered_set<uint32_t> before;      // loot entities near it at death (never reported)
    std::unordered_set<uint32_t> sighted;     // seen once; reported on the next scan
    std::unordered_set<uint32_t> reported;    // reported by a scan or claimed
};

using Corpses = std::unordered_map<uint32_t, Corpse>;

// A drop is within 4 m of the corpse.
inline bool within_4m(const KilnVec3& a, const KilnVec3& b) {
    const double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
    return dx * dx + dy * dy + dz * dz <= 16.0;
}

// Some corpse reported (or claimed) the loot entity already.
inline bool taken(const Corpses& corpses, uint32_t e) {
    for (const auto& [id, c] : corpses)
        if (c.reported.count(e)) return true;
    return false;
}

// The corpse a loot entity at `at` belongs to: the nearest watched corpse within 4 m that has taken its baseline and did
// not have it near at its death; on a tie, the latest death. 0: none, or another corpse took it already. One container is
// one drop (kiln#244 lab: enemies killed where another died moments before had their containers reported to both).
inline uint32_t owner(const Corpses& corpses, uint32_t e, const KilnVec3& at) {
    if (taken(corpses, e)) return 0;
    uint32_t best = 0;
    double best_d = 0;
    uint64_t best_at = 0;
    for (const auto& [id, c] : corpses) {
        if (c.baseline || c.before.count(e)) continue;
        const double dx = at.x - c.at.x, dy = at.y - c.at.y, dz = at.z - c.at.z, d = dx * dx + dy * dy + dz * dz;
        if (d > 16.0) continue;
        if (!best || d < best_d || (d == best_d && c.at_ms > best_at)) best = id, best_d = d, best_at = c.at_ms;
    }
    return best;
}

// One scan of one corpse. `nearby`: the loot entities within 4 m of it (and the corpse itself once it has an Inventory);
// is_loot(e): e is of a LootContainer_* template; owner_of(e): owner() of e at its position. Appends the containers to
// report now. The first scan after the death is the baseline (what was there before is never reported); a container is
// reported on its second sighting (>= 12 steps old), so a container the game fills as it appears (default_inventory) has
// filled; a container another corpse owns is left to it.
template <class IsLoot, class OwnerOf>
void scan(uint32_t corpse_id, Corpse& c, const std::vector<uint32_t>& nearby, IsLoot&& is_loot, OwnerOf&& owner_of,
          std::vector<uint32_t>& report) {
    if (c.baseline) {
        c.baseline = false;
        for (uint32_t e : nearby)
            if (e != corpse_id) c.before.insert(e);  // the corpse itself counts once it has an Inventory, whenever it got it
        return;
    }
    for (uint32_t e : nearby) {
        if (c.before.count(e) || c.reported.count(e)) continue;
        if (e != corpse_id && !is_loot(e)) {  // e.g. a player's grave next to the corpse: never touch it
            c.before.insert(e);
            continue;
        }
        if (e != corpse_id && owner_of(e) != corpse_id) continue;  // another corpse's (or reported by it)
        if (c.sighted.insert(e).second) continue;  // first sighting: report on the next scan (inventory filled)
        c.reported.insert(e);
        report.push_back(e);
    }
}

// A player is about to open `container` (kiln#244): when it is a drop of a watched corpse that no scan reported yet, it is
// claimed (marked reported: no scan reports it again) and its corpse returned; else 0 (not a drop, or reported already).
// at: the container's position (nullptr: unknown, only the corpse itself and containers already sighted are claimed);
// is_loot(e): of a LootContainer_* template; has_inventory(e): the corpse turned into loot. The corpse is owner()'s.
template <class IsLoot, class HasInventory>
uint32_t claim(Corpses& corpses, uint32_t container, const KilnVec3* at, IsLoot&& is_loot, HasInventory&& has_inventory) {
    if (!container || taken(corpses, container)) return 0;
    uint32_t id = 0;
    if (corpses.count(container)) {
        if (has_inventory(container)) id = container;
    } else if (at) {
        if (is_loot(container)) id = owner(corpses, container, *at);
    } else {
        for (const auto& [cid, c] : corpses)
            if (c.sighted.count(container)) {
                id = cid;
                break;
            }
    }
    if (!id) return 0;
    corpses[id].reported.insert(container);
    return id;
}

// Refresh radius for cached DestroyOnLoot positions (16 m squared = 4x the 4 m drop radius): settled entities
// farther than this from every watched corpse live in 16 m x 16 m spatial cells and are never visited or
// position-read during a scan until a corpse dies near them or kiln.internal.world.changes reports a change.
constexpr double kRefreshRadius = 16.0;
constexpr double kRefreshRadiusSq = kRefreshRadius * kRefreshRadius;
constexpr double kCellSize = kRefreshRadius;
constexpr double kCellCoordLimit = 1e7;  // keeps floor(coord / kCellSize) safely inside int32_t

struct CellKey {
    int32_t x = 0;
    int32_t z = 0;
    bool operator==(const CellKey&) const = default;
};

struct CellKeyHash {
    size_t operator()(const CellKey& k) const noexcept {
        const uint64_t h = (static_cast<uint64_t>(static_cast<uint32_t>(k.x)) << 32) |
                           static_cast<uint32_t>(k.z);
        return static_cast<size_t>((h ^ (h >> 30)) * 0xbf58476d1ce4e5b9ull);
    }
};

enum class TrackKind : uint8_t {
    Unsettled = 0,        // stored in unsettled_ at list_idx
    SettledPlaced = 1,    // stored in cells_[cell] at list_idx
    SettledUnplaced = 2,  // not in unsettled_ or cells_
};

struct TrackedLoot {
    KilnVec3 pos{};
    CellKey cell{};
    uint32_t list_idx = 0;
    uint32_t last_scan = 0;
    TrackKind kind = TrackKind::Unsettled;
    bool has_pos = false;
    bool observed_once = false;
};

// Incremental DestroyOnLoot tracker for scan_corpses, backed by kiln.internal.world.changes.
//   - On qualified builds (feed active), snaps the feed cursor before one full find(), tracks births, retirements and
//     kiln.world component-adds incrementally, keeps newly born / moving entities in unsettled_, and places stationary
//     entities (two identical observations) into 16 m x 16 m spatial cells. Steady scans do 0 find() calls and touch
//     only unsettled entities + settled entities in the 3x3 cells around watched corpses (within 16 m 3D) + watched
//     corpses themselves.
//   - On feed overflow or world stop (KILN_WORLD_CHANGES_RESYNC), clears state and resyncs via full find().
//   - On unqualified builds or a suspended observer (KILN_WORLD_CHANGES_INACTIVE), runs the full find() + live
//     position_of() scan every time and keeps no cache.
class LootTracker {
public:
    void clear() {
        synced_ = false;
        change_epoch_ = 0;
        change_cursor_ = 0;
        scan_seq_ = 0;
        entries_.clear();
        unsettled_.clear();
        cells_.clear();
    }

    bool is_synced() const { return synced_; }
    size_t tracked_count() const { return entries_.size(); }
    size_t unsettled_count() const { return unsettled_.size(); }

    static bool same_pos(const KilnVec3& a, const KilnVec3& b) {
        return a.x == b.x && a.y == b.y && a.z == b.z;
    }

    static bool near_any(const KilnVec3& p, const std::vector<std::pair<uint32_t, KilnVec3>>& watched, double max_sq) {
        for (const auto& w : watched) {
            const double dx = p.x - w.second.x, dy = p.y - w.second.y, dz = p.z - w.second.z;
            if (dx * dx + dy * dy + dz * dz <= max_sq) return true;
        }
        return false;
    }

    // Drains pending feed changes while no corpses are watched so the ring buffer does not overflow between deaths.
    // On RESYNC or INACTIVE, clears the tracker without doing a full find() (the next corpse scan will resync).
    template <class Ports>
    void drain_idle(Ports& ports) {
        if (!synced_) return;
        const int32_t rc = read_all_changes(ports);
        if (rc == KILN_WORLD_CHANGES_OK)
            apply_events(ports);
        else
            clear();
    }

    // Collects all live DestroyOnLoot entities within 4 m of at least one watched corpse, in ascending entity-id order.
    // Returns false only when a required full find_all() call failed.
    //
    // Ports provides:
    //   int32_t read_changes(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n);
    //   bool find_all(std::vector<uint32_t>& out);
    //   bool has_destroy_on_loot(uint32_t entity);
    //   bool position_of(uint32_t entity, KilnVec3* out);
    template <class Ports>
    bool collect_nearby(const std::vector<std::pair<uint32_t, KilnVec3>>& watched,
                        Ports& ports,
                        std::vector<std::pair<uint32_t, KilnVec3>>& out_near) {
        out_near.clear();
        if (watched.empty()) return true;

        bool need_full = !synced_;
        if (!need_full) {
            const int32_t rc = read_all_changes(ports);
            if (rc == KILN_WORLD_CHANGES_OK) {
                apply_events(ports);
            } else {
                // RESYNC (overflow or epoch invalidation) or INACTIVE (observer suspended): drop cache and resync.
                clear();
                need_full = true;
            }
        }

        if (need_full) {
            clear();
            // Snap the feed cursor before full find (on tick thread in Pre, no world job is live).
            uint64_t snap_epoch = 0, snap_cursor = 0;
            uint32_t dummy = 0;
            const bool feed_active =
                ports.read_changes(&snap_epoch, &snap_cursor, nullptr, 0, &dummy) != KILN_WORLD_CHANGES_INACTIVE;

            found_.clear();
            if (!ports.find_all(found_)) return false;

            if (!feed_active) {
                for (uint32_t e : found_) {
                    if (!e) continue;
                    KilnVec3 p{};
                    if (ports.position_of(e, &p) && near_any(p, watched, 16.0))
                        out_near.emplace_back(e, p);
                }
                sort_and_dedup_near(out_near);
                return true;
            }

            change_epoch_ = snap_epoch;
            change_cursor_ = snap_cursor;
            synced_ = true;
            if (found_.size() > 256) entries_.reserve(found_.size() + 512);
            unsettled_.reserve(found_.size());
            for (uint32_t e : found_) {
                if (!e || entries_.count(e)) continue;
                TrackedLoot en{};
                en.kind = TrackKind::Unsettled;
                en.observed_once = true;
                KilnVec3 p{};
                if (ports.position_of(e, &p)) {
                    en.has_pos = true;
                    en.pos = p;
                    if (near_any(p, watched, 16.0)) out_near.emplace_back(e, p);
                } else {
                    en.has_pos = false;
                }
                en.list_idx = static_cast<uint32_t>(unsettled_.size());
                unsettled_.push_back(e);
                entries_.emplace(e, en);
            }
            sort_and_dedup_near(out_near);
            return true;
        }

        // Incremental scan: probe only unsettled entities, watched corpses, and settled entities within 16 m 3D
        // (selected via the 3x3 spatial cells around each watched corpse).
        if (++scan_seq_ == 0) {
            for (auto& [id, en] : entries_) en.last_scan = 0;
            scan_seq_ = 1;
        }
        const uint32_t seq = scan_seq_;
        candidates_.clear();
        auto add_candidate = [&](uint32_t e) {
            auto it = entries_.find(e);
            if (it == entries_.end() || it->second.last_scan == seq) return;
            it->second.last_scan = seq;
            candidates_.push_back(e);
        };

        for (uint32_t e : unsettled_) add_candidate(e);
        for (const auto& w : watched) {
            add_candidate(w.first);
            if (!std::isfinite(w.second.x) || !std::isfinite(w.second.z) ||
                std::abs(w.second.x) > kCellCoordLimit + 1024.0 ||
                std::abs(w.second.z) > kCellCoordLimit + 1024.0)
                continue;
            const int32_t cx = static_cast<int32_t>(std::floor(w.second.x / kCellSize));
            const int32_t cz = static_cast<int32_t>(std::floor(w.second.z / kCellSize));
            for (int32_t dx = -1; dx <= 1; ++dx) {
                for (int32_t dz = -1; dz <= 1; ++dz) {
                    auto cit = cells_.find(CellKey{cx + dx, cz + dz});
                    if (cit == cells_.end()) continue;
                    for (uint32_t e : cit->second) {
                        auto eit = entries_.find(e);
                        if (eit != entries_.end() && eit->second.last_scan != seq &&
                            near_any(eit->second.pos, watched, kRefreshRadiusSq)) {
                            eit->second.last_scan = seq;
                            candidates_.push_back(e);
                        }
                    }
                }
            }
        }

        for (uint32_t e : candidates_) {
            auto it = entries_.find(e);
            if (it == entries_.end()) continue;
            TrackedLoot& en = it->second;
            KilnVec3 p{};
            const bool placed = ports.position_of(e, &p);
            if (placed) {
                const bool near_4m = near_any(p, watched, 16.0);
                if (near_4m && !ports.has_destroy_on_loot(e)) {
                    erase_entity(e);
                    continue;
                }
                if (en.observed_once && en.has_pos && same_pos(en.pos, p)) {
                    CellKey key{};
                    if (cell_of(p, &key))
                        move_to_cell(e, en, key);
                    else
                        move_to_unsettled(e, en);
                } else {
                    en.pos = p;
                    en.has_pos = true;
                    en.observed_once = true;
                    move_to_unsettled(e, en);
                }
                if (near_4m) out_near.emplace_back(e, p);
            } else {
                if (en.observed_once && !en.has_pos) {
                    remove_from_list(e, en);  // SettledUnplaced
                } else {
                    en.has_pos = false;
                    en.observed_once = true;
                    move_to_unsettled(e, en);
                }
            }
        }

        sort_and_dedup_near(out_near);
        return true;
    }

private:
    enum class PendingOp : uint8_t {
        Born = 1,
        Added = 2,
    };

    static bool cell_of(const KilnVec3& p, CellKey* out) {
        if (!std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z)) return false;
        if (std::abs(p.x) > kCellCoordLimit || std::abs(p.z) > kCellCoordLimit) return false;
        out->x = static_cast<int32_t>(std::floor(p.x / kCellSize));
        out->z = static_cast<int32_t>(std::floor(p.z / kCellSize));
        return true;
    }

    static void sort_and_dedup_near(std::vector<std::pair<uint32_t, KilnVec3>>& out_near) {
        std::sort(out_near.begin(), out_near.end(),
                  [](const auto& a, const auto& b) { return a.first < b.first; });
        out_near.erase(std::unique(out_near.begin(), out_near.end(),
                                   [](const auto& a, const auto& b) { return a.first == b.first; }),
                       out_near.end());
    }

    void remove_from_list(uint32_t e, TrackedLoot& en) {
        if (en.kind == TrackKind::Unsettled) {
            const uint32_t idx = en.list_idx;
            const uint32_t back = unsettled_.back();
            unsettled_[idx] = back;
            unsettled_.pop_back();
            if (back != e) entries_.at(back).list_idx = idx;
        } else if (en.kind == TrackKind::SettledPlaced) {
            auto cit = cells_.find(en.cell);
            if (cit != cells_.end()) {
                auto& vec = cit->second;
                const uint32_t idx = en.list_idx;
                const uint32_t back = vec.back();
                vec[idx] = back;
                vec.pop_back();
                if (back != e) entries_.at(back).list_idx = idx;
                if (vec.empty()) cells_.erase(cit);
            }
        }
        en.kind = TrackKind::SettledUnplaced;
        en.list_idx = 0;
    }

    void move_to_unsettled(uint32_t e, TrackedLoot& en) {
        if (en.kind == TrackKind::Unsettled) return;
        remove_from_list(e, en);
        en.kind = TrackKind::Unsettled;
        en.list_idx = static_cast<uint32_t>(unsettled_.size());
        unsettled_.push_back(e);
    }

    void move_to_cell(uint32_t e, TrackedLoot& en, const CellKey& key) {
        if (en.kind == TrackKind::SettledPlaced && en.cell == key) return;
        remove_from_list(e, en);
        auto& vec = cells_[key];
        en.cell = key;
        en.kind = TrackKind::SettledPlaced;
        en.list_idx = static_cast<uint32_t>(vec.size());
        vec.push_back(e);
    }

    void erase_entity(uint32_t e) {
        auto it = entries_.find(e);
        if (it == entries_.end()) return;
        remove_from_list(e, it->second);
        entries_.erase(it);
    }

    void insert_fresh_unsettled(uint32_t e) {
        erase_entity(e);
        TrackedLoot en{};
        en.kind = TrackKind::Unsettled;
        en.list_idx = static_cast<uint32_t>(unsettled_.size());
        unsettled_.push_back(e);
        entries_.emplace(e, en);
    }

    template <class Ports>
    int32_t read_all_changes(Ports& ports) {
        events_.clear();
        KilnWorldEntityChange buf[256];
        uint32_t n = 0;
        int32_t rc = ports.read_changes(&change_epoch_, &change_cursor_, buf, 256, &n);
        while (rc == KILN_WORLD_CHANGES_OK && n > 0) {
            events_.insert(events_.end(), buf, buf + n);
            if (n < 256) break;
            rc = ports.read_changes(&change_epoch_, &change_cursor_, buf, 256, &n);
        }
        return rc;
    }

    template <class Ports>
    void apply_events(Ports& ports) {
        if (events_.empty()) return;
        pending_ops_.clear();
        for (const auto& ev : events_) {
            if (ev.entity == 0) continue;
            if (ev.kind == KILN_WORLD_CHANGE_RETIRED) {
                erase_entity(ev.entity);
                pending_ops_.erase(ev.entity);
            } else if (ev.kind == KILN_WORLD_CHANGE_BORN) {
                erase_entity(ev.entity);  // rebirth invalidates prior cached state
                pending_ops_[ev.entity] = PendingOp::Born;
            } else if (ev.kind == KILN_WORLD_CHANGE_COMPONENT_ADDED) {
                auto [it, inserted] = pending_ops_.try_emplace(ev.entity, PendingOp::Added);
                if (!inserted && it->second != PendingOp::Born) it->second = PendingOp::Added;
            }
        }
        for (const auto& [e, op] : pending_ops_) {
            if (ports.has_destroy_on_loot(e))
                insert_fresh_unsettled(e);
            else
                erase_entity(e);
        }
    }

    bool synced_ = false;
    uint64_t change_epoch_ = 0;
    uint64_t change_cursor_ = 0;
    uint32_t scan_seq_ = 0;
    std::unordered_map<uint32_t, TrackedLoot> entries_;
    std::vector<uint32_t> unsettled_;
    std::unordered_map<CellKey, std::vector<uint32_t>, CellKeyHash> cells_;
    std::vector<uint32_t> found_;
    std::vector<KilnWorldEntityChange> events_;
    std::unordered_map<uint32_t, PendingOp> pending_ops_;
    std::vector<uint32_t> candidates_;
};

}  // namespace kc::drops
