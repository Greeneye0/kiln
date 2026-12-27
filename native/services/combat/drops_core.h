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
#include "../world/placement_origins_api.h"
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

// The feed has no movement events, and a vanilla component add can be silent. A previous position (even
// one unchanged for many steps) can never exclude a container. Use the feed to delimit a verified snapshot:
// compare the bounded column reader with find + GetEntityTransform at first use and on each resync. Between
// those checks the reader audits live membership and positions together, in find order, with one service call.
// No engine pointer, map slot, or decision about a container survives a scan. Server Pre only.
class LootTracker {
    enum class Batch { Unverified, Compared, Live };

public:
    void clear() {
        epoch_ = cursor_ = 0;
        batch_ = Batch::Unverified;
        skip_ = delay_ = 0;
        reason_ = nullptr;
    }

    bool is_synced() const { return batch_ != Batch::Unverified; }
    const char* reason() const { return reason_; }

    static bool same_pos(const KilnVec3& a, const KilnVec3& b) {
        return a.x == b.x && a.y == b.y && a.z == b.z;
    }

    using Locations = std::vector<std::pair<uint32_t, KilnVec3>>;

    static bool near_any(const KilnVec3& p, const Locations& watched) {
        for (const auto& w : watched)
            if (within_4m(p, w.second)) return true;
        return false;
    }

    template <class Ports>
    void drain_idle(Ports& ports) {
        if (is_synced() && !advance(ports)) clear();
    }

    template <class Ports>
    bool collect_nearby(const Locations& watched, Ports& ports, Locations& out) {
        out.clear();
        if (watched.empty()) return true;
        if (skip_) {
            --skip_;
            return full(watched, ports, out, false);
        }
        if (is_synced() && advance(ports)) {
            uint32_t n = 0;
            if (positions(ports, n)) {
                bool valid = true;
                for (uint32_t i = 0; i < n; ++i) {
                    const auto& row = rows_[i];
                    if (!near_any(row.position, watched)) continue;
                    KilnVec3 pos{};
                    if (!ports.has_destroy_on_loot(row.entity) || !ports.position_of(row.entity, &pos) ||
                        !same_pos(pos, row.position)) {
                        valid = false;
                        break;
                    }
                    out.emplace_back(row.entity, pos);
                }
                if (valid) {
                    batch_ = Batch::Live;
                    delay_ = 0;
                    return true;
                }
                reason_ = "nearby position or membership disagreed";
                out.clear();
            }
            // A partial, late or inconsistent batch is never a baseline or a sighting.
            rejected();
            return full(watched, ports, out, false);
        }
        if (batch_ == Batch::Compared) {
            // Repeated feed resets can otherwise pay for a comparison every scan without
            // ever using it. An isolated reset after a live pass still resyncs immediately.
            reason_ = "change feed interrupted before first live batch";
            rejected();
            return full(watched, ports, out, false);
        }
        batch_ = Batch::Unverified;
        epoch_ = cursor_ = 0;
        uint32_t ignored = 0;
        const bool active = ports.read_changes(&epoch_, &cursor_, nullptr, 0, &ignored) == KILN_WORLD_CHANGES_RESYNC;
        if (!active) reason_ = "change feed inactive";
        return full(watched, ports, out, active);
    }

private:
    // Skip only the extra comparison, never a scan. Reset the delay after an actual fast pass:
    // a good comparison followed by a late live read must not restart the cycle every other scan.
    void rejected() {
        batch_ = Batch::Unverified;
        delay_ = delay_ ? std::min(32u, delay_ * 2) : 1;
        skip_ = delay_;
    }

    template <class Ports>
    bool positions(Ports& ports, uint32_t& n) {
        switch (ports.positions(rows_.data(), static_cast<uint32_t>(rows_.size()), &n)) {
            case KILN_OK:
                if (n <= rows_.size()) return true;
                [[fallthrough]];
            case KILN_ERR_BUFFER_TOO_SMALL: reason_ = "position buffer too small"; break;
            case kWorldRowsDeadline: reason_ = "position batch deadline exceeded"; break;
            case kWorldRowsLimit: reason_ = "world exceeds position scan limits"; break;
            case kWorldRowsClock: reason_ = "server clock or phase changed"; break;
            case kWorldRowsLayout: reason_ = "component layout unverified or changed"; break;
            case kWorldRowsUnreadable: reason_ = "entity map unreadable or changed"; break;
            default: reason_ = "position reader unavailable"; break;
        }
        return false;
    }

    // A zero-capacity read still checks our own cursor for overflow. The next snapshot consumes the
    // whole interval: its contents (including queued-but-not-yet-applied adds) cannot replace the live pass.
    template <class Ports>
    bool advance(Ports& ports) {
        uint32_t ignored = 0;
        if (ports.read_changes(&epoch_, &cursor_, nullptr, 0, &ignored) != KILN_WORLD_CHANGES_OK) return false;
        uint64_t epoch = 0;
        return ports.read_changes(&epoch, &cursor_, nullptr, 0, &ignored) == KILN_WORLD_CHANGES_RESYNC && epoch == epoch_;
    }

    template <class Ports>
    bool full(const Locations& watched, Ports& ports, Locations& out, bool verify) {
        if (!ports.find_all(found_)) return false;
        uint32_t n = 0, i = 0;
        const bool attempted = verify;
        if (verify) {
            if (rows_.size() < found_.size() + 256) rows_.resize(found_.size() + 256);
            verify = positions(ports, n);
            if (verify) reason_ = "position rows disagree with full scan";
        }
        for (uint32_t e : found_) {
            KilnVec3 p{};
            if (!ports.position_of(e, &p)) continue;
            if (verify && (i >= n || rows_[i].entity != e || !same_pos(rows_[i].position, p))) verify = false;
            ++i;
            if (near_any(p, watched)) out.emplace_back(e, p);
        }
        if (verify && i == n) {
            batch_ = Batch::Compared;
            reason_ = nullptr;
        } else if (attempted) rejected();
        return true;
    }

    uint64_t epoch_ = 0, cursor_ = 0;
    Batch batch_ = Batch::Unverified;
    uint32_t skip_ = 0, delay_ = 0;
    const char* reason_ = nullptr;
    std::vector<uint32_t> found_;
    std::vector<KilnWorldOriginRow> rows_;
};

}  // namespace kc::drops
