// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's zone and base checks of the build and terrain actions)
// Who may edit where.
//  - Zones: Kiln's edits never pass the game's building programs, so kiln.gameplay's zone hooks do not see them. With
//    KILN_BUILD_F_RESPECT_ZONES no part of the edit's box may lie in a zone that denies its actor (zone_denies_box).
//  - Player bases: the game's own BuildZoneSystem singleton holds the base build zones the server's
//    add_buildzones_server program rebuilds every step (list build/bzs.bases: {data, count, capacity, ...}, entries of
//    0x48 bytes {i64 min[3], i64 max[3] (32.32 metres), BaseId[16], u32 entity (the altar), u8 flag, u8 owner kind,
//    u8 abandoned-derived}). Edits that touch one are refused unless the caller says KILN_BUILD_F_IN_BASES.
#include <algorithm>
#include <set>
#include <tuple>

#include "internal.h"

namespace kb {
namespace {

struct Base {
    KilnEntity altar;
    KilnVec3 lo, hi;
    bool abandoned;
};

bool read_bases(std::vector<Base>& out) {
    out.clear();
    if (!F.zones) return false;
    const uintptr_t w = server_world();
    if (!w) return false;
    const uintptr_t bzs = g_api->singleton(w, kstr("BuildZoneSystem"));
    if (!bzs) return false;
    uint64_t list[2] = {};
    if (!seh_copy(list, reinterpret_cast<const void*>(bzs + static_cast<uintptr_t>(L.bzs_bases)), sizeof list)) return false;
    if (!list[0] || list[1] > 4096) return list[1] == 0;
    std::vector<uint8_t> raw(static_cast<size_t>(list[1] * L.zone_stride));
    if (!seh_copy(raw.data(), reinterpret_cast<const void*>(list[0]), raw.size())) return false;
    for (uint64_t i = 0; i < list[1]; ++i) {
        const uint8_t* e = raw.data() + i * L.zone_stride;
        int64_t mm[6];
        std::memcpy(mm, e, sizeof mm);
        Base b{};
        std::memcpy(&b.altar, e + L.zone_entity, 4);
        b.lo = KilnVec3{fixed_to_m(mm[0]), fixed_to_m(mm[1]), fixed_to_m(mm[2])};
        b.hi = KilnVec3{fixed_to_m(mm[3]), fixed_to_m(mm[4]), fixed_to_m(mm[5])};
        b.abandoned = L.zone_abandoned > 0 && e[L.zone_abandoned] != 0;
        if (b.hi.x < b.lo.x || b.hi.y < b.lo.y || b.hi.z < b.lo.z) continue;
        out.push_back(b);
    }
    return true;
}

// ---- RespectZones: is any part of an edit's box inside a zone that denies the actor? ----
// Touching is not inside: the box checked is the edit's, kZoneTouch smaller on every face. kiln.gameplay answers two
// questions: a point (zone_denies) and a sphere, "denied anywhere in it" (zone_denies_sphere, never wrongly "no"). So
// the box is split in halves until every part is proven free by a sphere over it, or a denied point is found. A sphere
// over a part that lies against a zone also reaches into the zone; pushed away from that face it stops short of it, so
// an edit beside one zone costs a few queries whatever its size. Where no sphere can stop short (two zones flush at
// once, the inside of a "smallest wins" hole) the parts left at one cell or less are decided by their corners.
constexpr uint32_t kZoneEdits = KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_BREAK | KILN_GAMEPLAY_DENY_TERRAFORM;
constexpr double kZoneTouch = 0.01;     // m, taken from the edit's box, never from a zone
constexpr double kZoneLeaf = 0.009;     // a part's sphere this small stays inside the edit's box: what it meets is in the edit
constexpr double kZoneCell = 0.5;       // m: parts this small may be decided by their points
constexpr size_t kZoneFineParts = 256;  // more parts than this at one cell or less are not split further
constexpr int kZonePushTries = 16;      // a face no pushed sphere has helped with this often is tried 1 time in 16

struct Part {
    double lo[3], hi[3];
};

// the box without its outer kZoneTouch (an axis thinner than twice that: its middle)
Part touch_free(KilnVec3 lo, KilnVec3 hi) {
    const double a[3] = {lo.x, lo.y, lo.z}, b[3] = {hi.x, hi.y, hi.z};
    Part p{};
    for (int i = 0; i < 3; ++i) {
        const double t = std::min(kZoneTouch, (b[i] - a[i]) / 2);
        p.lo[i] = a[i] + t, p.hi[i] = b[i] - t;
    }
    return p;
}

bool zone_checker() {
    return g_gameplay && g_gameplay->header.size >= offsetof(KilnGameplayApi, zone_denies) + sizeof(void*) &&
           g_gameplay->zone_denies;
}
bool zone_sphere_check() {  // since 0.2.0-dev.32.16: an older kiln.gameplay has points only
    return g_gameplay->header.size >= offsetof(KilnGameplayApi, zone_denies_sphere) + sizeof(void*) &&
           g_gameplay->zone_denies_sphere;
}

// One edit's zone queries. Every query is counted against `left`; at 0 the check ends with out_of_queries.
struct ZoneBox {
    KilnEntity actor;
    long& left;
    bool out_of_queries = false;
    // points found allowed: a part's centre is a corner of its halves' parts, and neighbours share their corners
    std::set<std::tuple<double, double, double, uint32_t>> clear_points{};

    bool spend() {
        if (left <= 0) {
            out_of_queries = true;
            return false;
        }
        --left;
        return true;
    }

    // the zone denying one of `bits` at p, or 0
    uint32_t point(const KilnVec3& p, uint32_t bits) {
        if (!clear_points.insert({p.x, p.y, p.z, bits}).second) return 0;
        for (uint32_t bit = 1; bit <= KILN_GAMEPLAY_DENY_TERRAFORM; bit <<= 1) {
            if (!(bits & bit) || !spend()) continue;
            uint32_t zone = 0;
            if (g_gameplay->zone_denies(actor, p, bit, &zone)) return zone ? zone : ~0u;
        }
        return 0;
    }

    // `bits` without those the sphere proves free, asked until one is not (*zone = the zone met)
    uint32_t sphere(const KilnVec3& center, double radius, uint32_t bits, uint32_t* zone) {
        for (uint32_t bit = 1; bit <= KILN_GAMEPLAY_DENY_TERRAFORM; bit <<= 1) {
            if (!(bits & bit)) continue;
            if (!spend()) return bits;
            uint32_t z = 0;
            if (g_gameplay->zone_denies_sphere(actor, center, radius, bit, &z)) {
                *zone = z ? z : ~0u;
                return bits;
            }
            bits &= ~bit;
        }
        return bits;
    }

    // How the pushed spheres have done against each face in the level being split.
    struct Pushes {
        int tried[6] = {}, helped[6] = {};
    };

    // Spheres over part `p` (the level's `index`th) that keep short of the edit's face on one side, for each face the part
    // is close to (`all`: the whole box checked). Returns the bits no sphere proved free.
    uint32_t pushed(const Part& p, const Part& all, const double half[3], uint32_t bits, Pushes& pushes, size_t index) {
        const double longest = std::max({half[0], half[1], half[2]});
        for (int a = 0; a < 3; ++a)
            for (int side = 0; side < 2 && bits; ++side) {
                const int face = a * 2 + side;
                if (!pushes.helped[face] && pushes.tried[face] >= kZonePushTries && index % 16) continue;
                const double gap = side ? all.hi[a] - p.hi[a] : p.lo[a] - all.lo[a];
                if (gap > longest) continue;  // the sphere round the part barely reaches that face: nothing to gain
                // how far past the part the sphere may reach on this side: 1 mm short of the edit's own face
                const double past = gap + kZoneTouch - 0.001;
                const double across = half[(a + 1) % 3] * half[(a + 1) % 3] + half[(a + 2) % 3] * half[(a + 2) % 3];
                const double reach = (across - past * past) / (2 * past);  // centre's distance from that side
                if (!(reach > half[a]) || reach > 1e9) continue;           // the sphere round the part, asked already
                double c[3] = {p.lo[0] + half[0], p.lo[1] + half[1], p.lo[2] + half[2]};
                c[a] = side ? p.hi[a] - reach : p.lo[a] + reach;
                uint32_t zone = 0;
                const uint32_t before = bits;
                bits = sphere(KilnVec3{c[0], c[1], c[2]}, std::sqrt(reach * reach + across) + 1e-7, bits, &zone);
                ++pushes.tried[face];
                if (bits != before) ++pushes.helped[face];
            }
        return bits;
    }

    // the zone denying `action` somewhere in `all`, or 0 (out_of_queries: undecided)
    uint32_t split(const Part& all, uint32_t action) {
        struct Todo {
            Part part;
            uint32_t bits;
        };
        std::vector<Todo> level{{all, action}}, next;
        bool first = true;
        while (!level.empty()) {
            // level by level, so a zone is met while the parts are still large
            bool fine = true;
            for (const Todo& t : level)
                for (int a = 0; a < 3; ++a) fine = fine && t.part.hi[a] - t.part.lo[a] <= kZoneCell;
            if (fine && (level.size() > kZoneFineParts || left < static_cast<long>(level.size()) * 8)) {
                for (const Todo& t : level)
                    for (int corner = 0; corner < 8; ++corner) {
                        const KilnVec3 p{corner & 1 ? t.part.hi[0] : t.part.lo[0], corner & 2 ? t.part.hi[1] : t.part.lo[1],
                                         corner & 4 ? t.part.hi[2] : t.part.lo[2]};
                        if (const uint32_t zone = point(p, t.bits)) return zone;
                        if (out_of_queries) return 0;
                    }
                return 0;
            }
            next.clear();
            Pushes pushes;
            for (size_t index = 0; index < level.size(); ++index) {
                const Todo& t = level[index];
                const Part& p = t.part;
                const double half[3] = {(p.hi[0] - p.lo[0]) / 2, (p.hi[1] - p.lo[1]) / 2, (p.hi[2] - p.lo[2]) / 2};
                const KilnVec3 center{p.lo[0] + half[0], p.lo[1] + half[1], p.lo[2] + half[2]};
                const double radius = std::sqrt(half[0] * half[0] + half[1] * half[1] + half[2] * half[2]);
                uint32_t met = 0, bits = t.bits;
                if (radius > 0 && !(bits = sphere(center, radius, bits, &met))) continue;
                if (const uint32_t zone = point(center, bits)) return zone;
                if (out_of_queries) return 0;
                if (!(radius > 0) || !(bits = pushed(p, all, half, bits, pushes, index))) continue;
                if (out_of_queries) return 0;
                if (radius <= kZoneLeaf) return met;  // a zone smaller than any point could show
                // the whole box needs splitting: its grid first, which finds at once a zone reaching across a face
                if (first)
                    if (const uint32_t zone = grid(all, bits)) return zone;
                if (out_of_queries) return 0;
                const int axis = half[0] >= half[1] && half[0] >= half[2] ? 0 : half[1] >= half[2] ? 1 : 2;
                // halves, on a cell's edge of the box where one is near: the small parts' corners are then the cells'
                const double from = all.lo[axis] - kZoneTouch;
                double middle = p.lo[axis] + half[axis];
                if (2 * half[axis] > kZoneCell) {
                    const double edge = from + std::round((middle - from) / kZoneCell) * kZoneCell;
                    if (edge > p.lo[axis] + kZoneTouch && edge < p.hi[axis] - kZoneTouch) middle = edge;
                }
                Todo low{p, bits}, high{p, bits};
                low.part.hi[axis] = high.part.lo[axis] = middle;
                next.push_back(low);
                next.push_back(high);
            }
            level.swap(next);
            first = false;
        }
        return 0;
    }

    // A grid of at most 9^3 points, spacing <= 4 m where the box allows, corners and centre included. All an older
    // kiln.gameplay allows: zones between the points are missed.
    uint32_t grid(const Part& p, uint32_t action) {
        int steps[3];
        double ext[3];
        for (int a = 0; a < 3; ++a) {
            ext[a] = p.hi[a] - p.lo[a];
            steps[a] = std::clamp(static_cast<int>(std::ceil(ext[a] / 4.0)), 1, 8);
        }
        for (int i = 0; i <= steps[0]; ++i)
            for (int j = 0; j <= steps[1]; ++j)
                for (int k = 0; k <= steps[2]; ++k) {
                    const KilnVec3 at{p.lo[0] + ext[0] * i / steps[0], p.lo[1] + ext[1] * j / steps[1],
                                      p.lo[2] + ext[2] * k / steps[2]};
                    if (const uint32_t zone = point(at, action)) return zone;
                }
        return 0;
    }
};

}  // namespace

uint32_t zone_denies_box(KilnEntity actor, KilnVec3 lo, KilnVec3 hi, uint32_t action, long* budget) {
    if (!action) return 0;
    if (!zone_checker()) {
        set_detail("protection-zone checks unavailable; edit refused");
        return ~0u;
    }
    for (double v : {lo.x, lo.y, lo.z, hi.x, hi.y, hi.z})
        if (!std::isfinite(v)) {
            set_detail("protection zones cannot be checked for a box that is not finite; edit refused");
            return ~0u;
        }
    action &= kZoneEdits;
    if (!action) return 0;
    long own = kZoneQueries;
    ZoneBox check{actor, budget ? *budget : own};
    const uint32_t zone = zone_sphere_check() ? check.split(touch_free(lo, hi), action) : check.grid(touch_free(lo, hi), action);
    if (check.out_of_queries) {
        set_detail("the protection zones around this edit are too intricate to check; edit refused: edit a smaller part of it");
        return ~0u;
    }
    return zone;
}

bool zone_box_clear(KilnEntity actor, KilnVec3 lo, KilnVec3 hi, uint32_t action, long* budget) {
    if (!action) return true;
    if (!zone_checker() || !zone_sphere_check()) return false;
    for (double v : {lo.x, lo.y, lo.z, hi.x, hi.y, hi.z})
        if (!std::isfinite(v)) return false;
    ZoneBox check{actor, *budget};
    action &= kZoneEdits;
    const Part all = touch_free(lo, hi);
    const KilnVec3 half{(all.hi[0] - all.lo[0]) / 2, (all.hi[1] - all.lo[1]) / 2, (all.hi[2] - all.lo[2]) / 2};
    const KilnVec3 center{all.lo[0] + half.x, all.lo[1] + half.y, all.lo[2] + half.z};
    const double radius = std::sqrt(half.x * half.x + half.y * half.y + half.z * half.z);
    uint32_t zone = 0;
    return radius > 0 && !check.sphere(center, radius, action, &zone) && !check.out_of_queries;
}

bool touches_base(KilnVec3 lo, KilnVec3 hi, KilnEntity* altar) {
    std::vector<Base> bases;
    if (!read_bases(bases)) {
        set_detail("player-base mapping unavailable or unreadable; edit refused (IN_BASES is not set)");
        return true;
    }
    for (const auto& b : bases) {
        if (hi.x < b.lo.x || lo.x > b.hi.x || hi.y < b.lo.y || lo.y > b.hi.y || hi.z < b.lo.z || lo.z > b.hi.z) continue;
        if (altar) *altar = b.altar;
        return true;
    }
    return false;
}

size_t first_touching_base(const std::vector<std::array<KilnVec3, 2>>& boxes, KilnEntity* altar) {
    if (boxes.empty()) return 0;
    std::vector<Base> bases;
    if (!read_bases(bases)) {
        set_detail("player-base mapping unavailable or unreadable; edit refused (IN_BASES is not set)");
        return 0;
    }
    for (size_t i = 0; i < boxes.size(); ++i) {
        const KilnVec3 lo = boxes[i][0], hi = boxes[i][1];
        for (const auto& b : bases) {
            if (hi.x < b.lo.x || lo.x > b.hi.x || hi.y < b.lo.y || lo.y > b.hi.y || hi.z < b.lo.z || lo.z > b.hi.z) continue;
            if (altar) *altar = b.altar;
            return i;
        }
    }
    return boxes.size();
}

KilnResult bases_list(KilnBuildBase* out, size_t capacity, size_t* count) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!F.zones) return KILN_ERR_UNAVAILABLE;
    std::vector<Base> bases;
    if (!read_bases(bases)) return KILN_ERR_UNAVAILABLE;
    if (count) *count = bases.size();
    for (size_t i = 0; i < bases.size() && i < capacity && out; ++i) {
        if (out[i].size < sizeof(KilnBuildBase)) return KILN_ERR_INVALID_ARGUMENT;
        out[i].altar = bases[i].altar;
        out[i].center = KilnVec3{(bases[i].lo.x + bases[i].hi.x) / 2, (bases[i].lo.y + bases[i].hi.y) / 2,
                                 (bases[i].lo.z + bases[i].hi.z) / 2};
        out[i].half = KilnVec3{(bases[i].hi.x - bases[i].lo.x) / 2, (bases[i].hi.y - bases[i].lo.y) / 2,
                               (bases[i].hi.z - bases[i].lo.z) / 2};
        out[i].abandoned = bases[i].abandoned ? 1u : 0u;
        out[i].reserved = 0;
    }
    return capacity < bases.size() && out ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

}  // namespace kb
