// SPDX-License-Identifier: MIT
// gate: binder gameplay (zones: owned rule tables; a zone's denial is an event:Gameplay zone write of its owner)
// Protection zones: checked synchronously inside the game's building / terraforming / spawning code (worker threads)
// and in Pre for the intercepted events. Zone sets are immutable snapshots published with an atomic pointer; the old
// snapshot is freed in Post of the next step, after WaitWorldJobs, when no worker can still be reading it.
// Overlaps: a zone without KILN_GAMEPLAY_ZONE_SMALLEST_WINS denies wherever it holds. The flagged zones (since
// 0.2.0-dev.32.16) resolve among themselves: at a position only the smallest flagged zone that contains it decides (a tie:
// the newest), whatever its deny bits, so a small flagged zone inside a big one lifts the big one's denies (zone_rank.h).
// The sphere check (zone_check_sphere) follows the same order: a flagged zone's deny that reaches the sphere is lifted
// only when the whole sphere lies inside a flagged zone that ranks before it and allows the action there.
#include <algorithm>
#include <cmath>
#include <limits>

#include "internal.h"
#include "zone_rank.h"
#include "../../core/src/gate_counter.h"
#include "services/kiln_players.h"

namespace kg {
namespace {

struct ZoneSet {
    std::vector<Zone> zones;
    uint32_t deny_union = 0;
    uint32_t ranked_deny = 0;  // the denies of the SMALLEST_WINS zones: their overlap is resolved only for these actions
};

std::atomic<const ZoneSet*> g_current{nullptr};
std::vector<const ZoneSet*> g_retired;  // tick thread
std::vector<Zone> g_zones;              // master copy, tick thread
uint32_t g_next_id = 1;
const KilnPlayersApi* g_players = nullptr;

struct PlayerBits {
    KilnEntity entity;
    uint64_t steam;
    bool admin;
};
std::vector<PlayerBits> g_last_players;
bool g_dirty = true;

uint64_t mask_for(const Zone& z, const std::vector<PlayerBits>& players) {
    uint64_t m = 0;
    for (auto& p : players) {
        if (p.entity < 1 || p.entity > 64) continue;
        const bool allowed = ((z.flags & KILN_GAMEPLAY_ZONE_ALLOW_ADMINS) && p.admin) ||
                             (p.steam && std::find(z.allowed.begin(), z.allowed.end(), p.steam) != z.allowed.end());
        if (allowed) m |= 1ull << (p.entity - 1);
    }
    return m;
}

void publish() {
    auto* s = new ZoneSet;
    s->zones = g_zones;
    for (auto& z : s->zones) {
        z.allowed_mask = mask_for(z, g_last_players);
        s->deny_union |= z.deny;
        if (z.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) s->ranked_deny |= z.deny;
    }
    const ZoneSet* old = g_current.exchange(s, std::memory_order_acq_rel);
    if (old) g_retired.push_back(old);
    g_dirty = false;
}

bool contains(const Zone& z, double x, double y, double z_) {
    return zone_rank::contains(z.shape, z.center, z.radius, z.min, z.max, x, y, z_);
}

// Whether zone `z` (which holds the position) refuses `action` to `player` there.
bool zone_refuses(const Zone& zn, KilnEntity player, uint32_t action, uint32_t kind) {
    if (!(zn.deny & action)) return false;
    // a zone limited to some kinds of hosts (kiln.gameplay.protect zone_kinds) denies these three on those only
    if (zn.kinds != KILN_GAMEPLAY_KIND_ALL && kind != KILN_GAMEPLAY_KIND_ALL && !(zn.kinds & kind) &&
        (action & (KILN_GAMEPLAY_DENY_INTERACT | KILN_GAMEPLAY_DENY_LOOT | KILN_GAMEPLAY_DENY_TRANSFER)))
        return false;
    return !(action != KILN_GAMEPLAY_DENY_SPAWN && player <= 64 && (zn.allowed_mask & (1ull << (player - 1))));
}

KilnResult copy_in(const KilnGameplayZone* in, Zone* z) {
    if (!in || in->size < sizeof(KilnGameplayZone)) return KILN_ERR_INVALID_ARGUMENT;
    // a SMALLEST_WINS zone may deny nothing: it still decides where it is the smallest (it lifts a bigger zone's denies)
    const bool ranked = (in->flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) != 0;
    if (in->shape > KILN_GAMEPLAY_ZONE_BOX || (in->deny & ~KILN_GAMEPLAY_DENY_ALL3) || (in->deny == 0 && !ranked))
        return KILN_ERR_INVALID_ARGUMENT;
    if (in->shape != KILN_GAMEPLAY_ZONE_BOX && !(in->radius > 0 && in->radius < 1e6)) return KILN_ERR_INVALID_ARGUMENT;
    if (in->shape != KILN_GAMEPLAY_ZONE_SPHERE && !(in->max.y >= in->min.y)) return KILN_ERR_INVALID_ARGUMENT;
    if (in->shape == KILN_GAMEPLAY_ZONE_BOX && !(in->max.x >= in->min.x && in->max.z >= in->min.z))
        return KILN_ERR_INVALID_ARGUMENT;
    if (in->allowed_count > 4096 || (in->allowed_count && !in->allowed_steam_ids)) return KILN_ERR_INVALID_ARGUMENT;
    z->deny = in->deny;
    z->shape = in->shape;
    z->flags = in->flags;
    z->center = in->center;
    z->radius = in->radius;
    z->min = in->min;
    z->max = in->max;
    z->allowed.assign(in->allowed_steam_ids, in->allowed_steam_ids + in->allowed_count);
    z->name.assign(sv(in->name).substr(0, 128));
    z->volume = zone_rank::volume(z->shape, z->radius, z->min, z->max);
    return KILN_OK;
}

}  // namespace

void zones_set_players_service(const void* p) { g_players = static_cast<const KilnPlayersApi*>(p); }

uint32_t zone_check(KilnEntity player, double x, double y, double z, uint32_t action, uint32_t kind) {
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    if (!s || !(s->deny_union & action)) return 0;
    const bool is_player = player >= 1 && player <= 1023;
    // zones restrict players, and (since 0.2.0-dev.32.37) KILN_GAMEPLAY_UNOWNED: an explosion or a creature, which no
    // zone allows; any other entity passes
    if (action != KILN_GAMEPLAY_DENY_SPAWN && !is_player && player != KILN_GAMEPLAY_UNOWNED) return 0;
    // the SMALLEST_WINS zones: only the smallest that holds the position decides, whatever its own denies (so it is
    // looked for only when one of them denies this action at all)
    const bool ranked = (s->ranked_deny & action) != 0;
    const Zone* best = nullptr;
    for (auto& zn : s->zones) {
        if (zn.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) {
            if (ranked && (!best || zone_rank::before(zn.volume, zn.id, best->volume, best->id)) && contains(zn, x, y, z))
                best = &zn;
            continue;
        }
        if (!(zn.deny & action) || !contains(zn, x, y, z)) continue;
        if (zone_refuses(zn, player, action, kind)) return zn.id;
    }
    return best && zone_refuses(*best, player, action, kind) ? best->id : 0;
}

namespace {
// The squared distance from a point to a zone's solid (0 inside).
double distance2(const Zone& z, const KilnVec3& p) {
    const auto out = [](double v, double lo, double hi) { return v < lo ? lo - v : v > hi ? v - hi : 0.0; };
    switch (z.shape) {
    case KILN_GAMEPLAY_ZONE_SPHERE: {
        const double dx = p.x - z.center.x, dy = p.y - z.center.y, dz = p.z - z.center.z;
        const double d = std::sqrt(dx * dx + dy * dy + dz * dz) - z.radius;
        return d > 0 ? d * d : 0.0;
    }
    case KILN_GAMEPLAY_ZONE_CYLINDER: {
        const double dx = p.x - z.center.x, dz = p.z - z.center.z;
        const double h = std::sqrt(dx * dx + dz * dz) - z.radius, v = out(p.y, z.min.y, z.max.y);
        return (h > 0 ? h * h : 0.0) + v * v;
    }
    case KILN_GAMEPLAY_ZONE_BOX: {
        const double dx = out(p.x, z.min.x, z.max.x), dy = out(p.y, z.min.y, z.max.y), dz = out(p.z, z.min.z, z.max.z);
        return dx * dx + dy * dy + dz * dz;
    }
    default:
        return std::numeric_limits<double>::infinity();
    }
}
}  // namespace

// A ranked exception can lift a denial only when it covers the entire edit. An ordinary
// denial anywhere inside the edit still wins. Check both predicates on the same snapshot.
template<class Holds, class Intersects>
static uint32_t zone_check_volume(const ZoneSet* s, KilnEntity player, uint32_t action, Holds holds, Intersects intersects) {
    const Zone* holder = nullptr;
    if (s->ranked_deny & action)
        for (auto& zn : s->zones)
            if ((zn.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) &&
                (!holder || zone_rank::before(zn.volume, zn.id, holder->volume, holder->id)) &&
                holds(zn))
                holder = &zn;
    if (holder && zone_refuses(*holder, player, action, KILN_GAMEPLAY_KIND_ALL)) holder = nullptr;
    for (auto& zn : s->zones) {
        if (!(zn.deny & action)) continue;
        if (!intersects(zn)) continue;
        if (action != KILN_GAMEPLAY_DENY_SPAWN && player <= 64 && (zn.allowed_mask & (1ull << (player - 1)))) continue;
        if (holder && (zn.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) &&
            zone_rank::before(holder->volume, holder->id, zn.volume, zn.id))
            continue;  // lifted: the entire affected volume is in a smaller (or as big and newer) flagged zone that allows it
        return zn.id;
    }
    return 0;
}

uint32_t zone_check_sphere(KilnEntity player, KilnVec3 c, double radius, uint32_t action) {
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    if (!s || !(s->deny_union & action)) return 0;
    const bool is_player = player >= 1 && player <= 1023;
    if (action != KILN_GAMEPLAY_DENY_SPAWN && !is_player && player != KILN_GAMEPLAY_UNOWNED) return 0;  // as zone_check
    if (!(radius > 0) || !std::isfinite(radius) || !std::isfinite(c.x) || !std::isfinite(c.y) || !std::isfinite(c.z))
        return kZoneUndecided;
    return zone_check_volume(s, player, action,
        [&](const Zone& zn) { return zone_rank::holds_sphere(zn.shape, zn.center, zn.radius, zn.min, zn.max, c, radius); },
        [&](const Zone& zn) { return distance2(zn, c) <= radius * radius; });
}

uint32_t zone_check_box(KilnEntity player, KilnVec3 lo, KilnVec3 hi, uint32_t action) {
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    if (!s || !(s->deny_union & action)) return 0;
    if ((player < 1 || player > 1023) && player != KILN_GAMEPLAY_UNOWNED) return 0;
    return zone_check_volume(s, player, action, [&](const Zone& zn) {
        // All three supported solids are convex.
        for (double x : {lo.x, hi.x})
            for (double y : {lo.y, hi.y})
                for (double z : {lo.z, hi.z})
                    if (!contains(zn, x, y, z)) return false;
        return true;
    }, [&](const Zone& zn) {
        if (zn.shape == KILN_GAMEPLAY_ZONE_BOX)
            return lo.x <= zn.max.x && hi.x >= zn.min.x && lo.y <= zn.max.y && hi.y >= zn.min.y &&
                   lo.z <= zn.max.z && hi.z >= zn.min.z;
        // Nearest point to the sphere centre or cylinder axis, including tangency.
        const auto y = zn.shape == KILN_GAMEPLAY_ZONE_CYLINDER ? zn.min.y : zn.center.y;
        return contains(zn, std::clamp(zn.center.x, lo.x, hi.x), std::clamp(y, lo.y, hi.y),
                        std::clamp(zn.center.z, lo.z, hi.z));
    });
}

// ---- the exact box question (kiln.internal.zone_box; since 0.2.0-dev.33.26) ----
// zone_check's answer over every point of a box. A plain zone denies wherever it reaches into the box. A SMALLEST_WINS
// zone that refuses denies where no flagged zone that ranks before it and allows holds: the box's part in it is open
// when some of it lies outside all of those. Box zones are cut away exactly. Spheres and cylinders are convex, so a piece
// with all corners in one is in it, and two are tested together (hold_together); a piece still undecided is split, and
// refused when it gets small or the question has taken too much work.
namespace {
constexpr uint32_t kBoxActions = KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_BREAK | KILN_GAMEPLAY_DENY_TERRAFORM;
// The bound on one question, in zones tested against pieces and points (some ns each: under half a millisecond with a
// few zones). Many zones in one box take more, all of it in proportion.
constexpr uint32_t kMaxTests = 50000, kMaxTestsPerZone = 100;
constexpr double kSmallPiece = 0.01;  // m
// m: allowing zones that share a face or a surface may miss each other by this much. Plots worked out as centre and
// half size, or kept as floats (1 mm steps past 8 km), leave such gaps, and nobody drew them.
constexpr double kSeam = 0.001;

struct Part {
    double lo[3], hi[3];
};

// The point of `p` nearest a sphere's centre or a cylinder's axis; for a box zone, nearest its low corner.
KilnVec3 nearest(const Zone& z, const Part& p) {
    const KilnVec3 to = z.shape == KILN_GAMEPLAY_ZONE_BOX ? z.min : z.center;
    const double y = z.shape == KILN_GAMEPLAY_ZONE_SPHERE ? to.y : z.min.y;
    return KilnVec3{std::clamp(to.x, p.lo[0], p.hi[0]), std::clamp(y, p.lo[1], p.hi[1]), std::clamp(to.z, p.lo[2], p.hi[2])};
}

// Whether `z` holds a point of `p`. `inside`: it must share volume with `p`, a touch of its surface does not count (an
// axis on which `p` is flat still counts a touch).
bool reaches(const Zone& z, const Part& p, bool inside) {
    if (!inside) {
        const KilnVec3 q = nearest(z, p);
        return contains(z, q.x, q.y, q.z);
    }
    const auto spans = [&](int a, double lo, double hi) {
        return p.lo[a] < p.hi[a] ? lo < p.hi[a] && hi > p.lo[a] : lo <= p.lo[a] && hi >= p.lo[a];
    };
    if (z.shape == KILN_GAMEPLAY_ZONE_BOX)
        return spans(0, z.min.x, z.max.x) && spans(1, z.min.y, z.max.y) && spans(2, z.min.z, z.max.z);
    const KilnVec3 q = nearest(z, p);
    const double dx = q.x - z.center.x, dy = q.y - z.center.y, dz = q.z - z.center.z;
    if (z.shape == KILN_GAMEPLAY_ZONE_SPHERE) return dx * dx + dy * dy + dz * dz < z.radius * z.radius;
    return dx * dx + dz * dz < z.radius * z.radius && spans(1, z.min.y, z.max.y);
}

KilnVec3 corner(const Part& p, int c) {
    return KilnVec3{c & 1 ? p.hi[0] : p.lo[0], c & 2 ? p.hi[1] : p.lo[1], c & 4 ? p.hi[2] : p.lo[2]};
}

bool holds(const Zone& z, const Part& p) {  // all three solids are convex
    for (int c = 0; c < 8; ++c)
        if (const KilnVec3 q = corner(p, c); !contains(z, q.x, q.y, q.z)) return false;
    return true;
}

// Whether `c` holds all of the round zone `d` there is in `p`, but for kSeam. Corners alone never show it where the two
// share a curved surface: a plot drawn exactly as its town, or a floor of a round tower's own radius.
bool holds_round(const Zone& c, const Zone& d, const Part& p) {
    if (d.shape == KILN_GAMEPLAY_ZONE_BOX || c.shape == KILN_GAMEPLAY_ZONE_BOX) return false;
    const double dx = d.center.x - c.center.x, dz = d.center.z - c.center.z;
    if (c.shape == KILN_GAMEPLAY_ZONE_SPHERE) {
        const double dy = d.center.y - c.center.y;
        return d.shape == KILN_GAMEPLAY_ZONE_SPHERE && std::sqrt(dx * dx + dy * dy + dz * dz) + d.radius <= c.radius + kSeam;
    }
    const bool ball = d.shape == KILN_GAMEPLAY_ZONE_SPHERE;
    return std::sqrt(dx * dx + dz * dz) + d.radius <= c.radius + kSeam &&
           std::max(p.lo[1], ball ? d.center.y - d.radius : d.min.y) >= c.min.y - kSeam &&
           std::min(p.hi[1], ball ? d.center.y + d.radius : d.max.y) <= c.max.y + kSeam;
}

// Whether two round zones hold `p` between them: exact for two spheres and for two cylinders that both span p's height. A
// sphere beside a cylinder counts as the upright cylinder inside it over p's height, which gets exact as p gets lower.
// Where the squared distance to the centre (the axis) less the squared radius is the same for both lies a plane, and on
// each side of it one of the two holds whatever either holds. The part of `p` on one side is convex, so its corners
// decide: p's own, and where p's edges meet the plane. Without this the seam between two claims would be split all along
// into pieces as small as their overlap.
bool hold_together(const Zone& a, const Zone& b, const Part& p) {
    if (a.shape == KILN_GAMEPLAY_ZONE_BOX || b.shape == KILN_GAMEPLAY_ZONE_BOX) return false;
    const bool balls = a.shape == KILN_GAMEPLAY_ZONE_SPHERE && b.shape == KILN_GAMEPLAY_ZONE_SPHERE;
    const auto square = [&](const Zone& z) {  // the squared radius that counts; below 0: none does
        if (balls) return z.radius * z.radius;
        if (z.shape == KILN_GAMEPLAY_ZONE_CYLINDER)
            return z.min.y <= p.lo[1] && z.max.y >= p.hi[1] ? z.radius * z.radius : -1.0;
        const double h = std::max(std::fabs(p.lo[1] - z.center.y), std::fabs(p.hi[1] - z.center.y));
        return z.radius * z.radius - h * h;
    };
    const double ra = square(a), rb = square(b);
    if (!(ra >= 0 && rb >= 0)) return false;
    const auto within = [&](const Zone& z, double r, const KilnVec3& q) {
        const double x = q.x - z.center.x, y = balls ? q.y - z.center.y : 0, w = q.z - z.center.z;
        return x * x + y * y + w * w <= r;
    };
    const double dx = b.center.x - a.center.x, dy = balls ? b.center.y - a.center.y : 0, dz = b.center.z - a.center.z;
    const double level = dx * dx + dy * dy + dz * dz + ra - rb;
    double side[8];  // up to 0: a's side of the plane
    for (int c = 0; c < 8; ++c) {
        const KilnVec3 q = corner(p, c);
        side[c] = 2 * ((q.x - a.center.x) * dx + (q.y - a.center.y) * dy + (q.z - a.center.z) * dz) - level;
        if (!(side[c] <= 0 ? within(a, ra, q) : within(b, rb, q))) return false;
    }
    for (int c = 0; c < 8; ++c)
        for (const int bit : {1, 2, 4}) {
            const int e = c | bit;
            if (e == c || (side[c] <= 0) == (side[e] <= 0)) continue;
            const KilnVec3 q = corner(p, c), r = corner(p, e);
            const double t = side[c] / (side[c] - side[e]);
            const KilnVec3 m{q.x + (r.x - q.x) * t, q.y + (r.y - q.y) * t, q.z + (r.z - q.z) * t};
            if (!within(a, ra, m) || !within(b, rb, m)) return false;
        }
    return true;
}

// Whether two of `zones` do. The largest are tried first, and only so many: splitting decides the rest.
bool two_hold(const std::vector<const Zone*>& zones, const Part& p, ZoneBoxWork& work) {
    int tries = 16;
    for (auto a = zones.rbegin(); a != zones.rend(); ++a) {
        if ((*a)->shape == KILN_GAMEPLAY_ZONE_BOX || !contains(**a, p.lo[0], p.lo[1], p.lo[2])) continue;
        for (auto b = zones.rbegin(); b != zones.rend(); ++b) {
            if (a == b || (*b)->shape == KILN_GAMEPLAY_ZONE_BOX) continue;
            work.tests += 8;
            if (hold_together(**a, **b, p)) return true;
            if (--tries == 0) return false;
        }
    }
    return false;
}

// Is part of `start` outside every zone of the cover? `d` refuses: `start` lies in it (a box) or it reaches into
// `start`. The cover is the flagged zones that rank before `d` and allow. 0 = no, d.id = yes, kZoneUndecided = too much
// work.
uint32_t open_to(const Zone& d, const Part& start, const std::vector<const Zone*>& boxes,
                 const std::vector<const Zone*>& round, uint32_t max_tests, ZoneBoxWork& work) {
    struct Piece {
        Part part;
        size_t box;  // the box zones before this one are cut away already
        bool cut;    // its faces are not all the edit's, so `d` only touching it says nothing
    };
    const auto sliver = [&](const Part& p) {  // what a rounding gap between two zones of the cover leaves
        for (int a = 0; a < 3; ++a)
            if (p.hi[a] - p.lo[a] <= kSeam && start.hi[a] - start.lo[a] > kSeam) return true;
        return false;
    };
    std::vector<Piece> todo{{start, 0, false}};
    std::vector<const Zone*> cover;  // the zones of the cover at this piece
    while (!todo.empty()) {
        const Piece piece = todo.back();
        todo.pop_back();
        const Part& p = piece.part;
        if (work.tests >= max_tests) return kZoneUndecided;
        ++work.pieces, ++work.tests;
        if (piece.cut && (sliver(p) || !reaches(d, p, true))) continue;
        size_t i = piece.box;
        while (i < boxes.size() && !reaches(*boxes[i], p, true)) ++i;
        work.tests += static_cast<uint32_t>(i - piece.box);
        if (i < boxes.size()) {  // keep what lies outside this box zone
            const Zone& c = *boxes[i];
            const double lo[3] = {c.min.x, c.min.y, c.min.z}, hi[3] = {c.max.x, c.max.y, c.max.z};
            Part rest = p;
            for (int a = 0; a < 3; ++a) {
                if (rest.lo[a] < lo[a]) {
                    Part out = rest;
                    out.hi[a] = rest.lo[a] = lo[a];
                    todo.push_back({out, i + 1, true});
                }
                if (rest.hi[a] > hi[a]) {
                    Part out = rest;
                    out.lo[a] = rest.hi[a] = hi[a];
                    todo.push_back({out, i + 1, true});
                }
            }
            continue;
        }
        cover.clear();
        for (const auto* zones : {&round, &boxes})
            for (const Zone* c : *zones)
                if (reaches(*c, p, false)) cover.push_back(c);
        work.tests += static_cast<uint32_t>(round.size() + boxes.size() + 12 * cover.size());
        if (std::any_of(cover.begin(), cover.end(), [&](const Zone* c) { return holds(*c, p) || holds_round(*c, d, p); }) ||
            two_hold(cover, p, work))
            continue;
        const double mid[3] = {(p.lo[0] + p.hi[0]) / 2, (p.lo[1] + p.hi[1]) / 2, (p.lo[2] + p.hi[2]) / 2};
        const auto split = [&](int axis, double at) {
            Piece low{p, i, true}, high{p, i, true};
            low.part.hi[axis] = high.part.lo[axis] = at;
            todo.push_back(low);
            todo.push_back(high);
        };
        // at a cylinder's floor or ceiling inside the piece first: no half would be held otherwise, and the gap between
        // two floors is a piece of its own then (a sliver)
        const auto split_flat = [&](const Zone& z) {
            if (z.shape != KILN_GAMEPLAY_ZONE_CYLINDER) return false;
            for (const double y : {z.min.y, z.max.y})
                if (y > p.lo[1] && y < p.hi[1]) return split(1, y), true;
            return false;
        };
        if (split_flat(d) || std::any_of(cover.begin(), cover.end(), [&](const Zone* c) { return split_flat(*c); })) continue;
        // a point inside the piece that `d` holds and the cover does not: its centre, the point nearest d, its corners
        const auto found = [&](double x, double y, double z) {
            constexpr double in = 1e-6;  // off the piece's faces, where a box zone cut away may still hold
            KilnVec3 q{x + (mid[0] - x) * in, y + (mid[1] - y) * in, z + (mid[2] - z) * in};
            if (!contains(d, q.x, q.y, q.z)) q = {x, y, z};  // pushed off a floor or the side of `d`: the point itself
            if (!contains(d, q.x, q.y, q.z) ||
                std::any_of(cover.begin(), cover.end(), [&](const Zone* c) { return contains(*c, q.x, q.y, q.z); }))
                return false;
            work.found = true;
            work.at = q;
            return true;
        };
        const KilnVec3 near = nearest(d, p);
        if (found(mid[0], mid[1], mid[2]) || found(near.x, near.y, near.z)) return d.id;
        for (int c = 0; c < 8; ++c)
            if (const KilnVec3 q = corner(p, c); found(q.x, q.y, q.z)) return d.id;
        if (std::none_of(cover.begin(), cover.end(), [&](const Zone* c) { return reaches(*c, p, true); })) return d.id;
        // in half; with no floor inside the piece, only a sphere changes with the height
        const auto ball = [](const Zone* c) { return c->shape == KILN_GAMEPLAY_ZONE_SPHERE; };
        const bool tall = ball(&d) || std::any_of(cover.begin(), cover.end(), ball);
        const double side[3] = {p.hi[0] - p.lo[0], tall ? p.hi[1] - p.lo[1] : 0, p.hi[2] - p.lo[2]};
        const int axis = side[0] >= side[1] && side[0] >= side[2] ? 0 : side[1] >= side[2] ? 1 : 2;
        if (!(side[axis] > kSmallPiece)) return d.id;  // still undecided: refused
        split(axis, mid[axis]);
    }
    return 0;
}
}  // namespace

uint32_t zone_box_check(KilnEntity player, KilnVec3 lo, KilnVec3 hi, uint32_t actions, ZoneBoxWork* out_work) {
    ZoneBoxWork own;
    ZoneBoxWork& work = out_work ? *out_work : own;
    work = {};
    actions &= kBoxActions;
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    if (!s || !(s->deny_union & actions)) return 0;
    if ((player < 1 || player > 1023) && player != KILN_GAMEPLAY_UNOWNED) return 0;  // as zone_check
    const Part box{{lo.x, lo.y, lo.z}, {hi.x, hi.y, hi.z}};
    for (int a = 0; a < 3; ++a)
        if (!std::isfinite(box.lo[a]) || !std::isfinite(box.hi[a]) || box.lo[a] > box.hi[a]) return kZoneUndecided;
    // one pass over the table: a plain zone that reaches into the box answers, the flagged ones that do are kept
    std::vector<const Zone*> ranked;
    for (auto& zn : s->zones) {
        ++work.zones;
        if (!reaches(zn, box, false)) continue;
        if (zn.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) {
            ranked.push_back(&zn);
        } else if (zone_refuses(zn, player, actions, KILN_GAMEPLAY_KIND_ALL)) {
            work.found = true;
            work.at = nearest(zn, box);
            return zn.id;
        }
    }
    if (ranked.empty() || !(s->ranked_deny & actions)) return 0;
    // smallest first, as zone_check ranks them, so the zone found is the one that decides there
    std::sort(ranked.begin(), ranked.end(),
              [](const Zone* a, const Zone* b) { return zone_rank::before(a->volume, a->id, b->volume, b->id); });
    const uint32_t max_tests = kMaxTests + kMaxTestsPerZone * static_cast<uint32_t>(ranked.size());
    std::vector<const Zone*> boxes, round;  // the ones passed that allow
    for (const Zone* zn : ranked) {
        if (!zone_refuses(*zn, player, actions, KILN_GAMEPLAY_KIND_ALL)) {
            (zn->shape == KILN_GAMEPLAY_ZONE_BOX ? boxes : round).push_back(zn);
            continue;
        }
        Part part = box;
        if (zn->shape == KILN_GAMEPLAY_ZONE_BOX) {
            const double zlo[3] = {zn->min.x, zn->min.y, zn->min.z}, zhi[3] = {zn->max.x, zn->max.y, zn->max.z};
            for (int a = 0; a < 3; ++a) part.lo[a] = std::max(box.lo[a], zlo[a]), part.hi[a] = std::min(box.hi[a], zhi[a]);
        }
        if (const uint32_t found = open_to(*zn, part, boxes, round, max_tests, work)) return found;
    }
    return 0;
}

size_t zone_count() { return g_zones.size(); }

bool zones_any(uint32_t action_mask) {
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    return s && (s->deny_union & action_mask);
}

void zones_refresh() {
    if (g_zones.empty()) {
        if (g_dirty) publish();
        return;
    }
    std::vector<PlayerBits> now;
    if (g_players) {
        KilnPlayer buf[64];
        uint32_t n = 0;
        const KilnResult rc = g_players->list(0, buf, 64, &n);
        if (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) {
            n = std::min<uint32_t>(n, 64);
            for (uint32_t i = 0; i < n; ++i)
                now.push_back({buf[i].entity, buf[i].steam_id, buf[i].is_admin != 0});
        }
    }
    bool same = now.size() == g_last_players.size();
    for (size_t i = 0; same && i < now.size(); ++i)
        same = now[i].entity == g_last_players[i].entity && now[i].steam == g_last_players[i].steam &&
               now[i].admin == g_last_players[i].admin;
    if (!same) {
        g_last_players = std::move(now);
        g_dirty = true;
    }
    if (g_dirty) publish();
}

void zones_retire() {
    // Post: WaitWorldJobs returned, so no worker reads a snapshot published before this step's Pre.
    for (auto* s : g_retired) delete s;
    g_retired.clear();
}

KilnResult zone_add(KilnOwner owner, const KilnGameplayZone* in, uint32_t* out) {
    Zone z;
    if (KilnResult rc = copy_in(in, &z); rc != KILN_OK) return rc;
    if (g_zones.size() >= 1024) return KILN_ERR_BUFFER_TOO_SMALL;
    const bool others=hooks_denies(z.deny,owner);
    if ((z.deny & (KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_BREAK)) &&
        (!build_request(owner) || !build_installed())) {
        KG_W("zone add refused: %s", build_reason().c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    if (!others) return KILN_ERR_UNAVAILABLE;
    z.id = g_next_id++;
    z.owner = owner;
    g_zones.push_back(std::move(z));
    g_dirty = true;
    publish();
    if (out) *out = g_zones.back().id;
    const Zone& b = g_zones.back();
    KG_I("zone %u '%s' added: deny 0x%x, shape %u, center (%.1f, %.1f, %.1f) r %.1f, %zu allowed player(s)%s%s", b.id,
         b.name.c_str(), b.deny, b.shape, b.center.x, b.center.y, b.center.z, b.radius, b.allowed.size(),
         (b.flags & KILN_GAMEPLAY_ZONE_ALLOW_ADMINS) ? " + admins" : "",
         (b.flags & KILN_GAMEPLAY_ZONE_SMALLEST_WINS) ? ", smallest wins" : "");
    return KILN_OK;
}

KilnResult zone_update(uint32_t id, const KilnGameplayZone* in) {
    for (auto& z : g_zones) {
        if (z.id != id) continue;
        Zone n = z;
        if (KilnResult rc = copy_in(in, &n); rc != KILN_OK) return rc;
        const bool others=hooks_denies(n.deny,n.owner);
        if ((n.deny & (KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_BREAK)) &&
            (!build_request(n.owner) || !build_installed())) {
            KG_W("zone update refused: %s", build_reason().c_str());
            return KILN_ERR_UNAVAILABLE;
        }
        if (!others) return KILN_ERR_UNAVAILABLE;
        z = std::move(n);
        g_dirty = true;
        publish();
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

KilnResult zone_remove(uint32_t id) {
    auto it = std::find_if(g_zones.begin(), g_zones.end(), [&](const Zone& z) { return z.id == id; });
    if (it == g_zones.end()) return KILN_ERR_NOT_FOUND;
    KG_I("zone %u '%s' removed", it->id, it->name.c_str());
    g_zones.erase(it);
    g_dirty = true;
    publish();
    return KILN_OK;
}

kiln::gate::UseCounter& zone_uses() {
    static kiln::gate::UseCounter c;
    return c;
}

void gate_zone_denied(uint32_t zone_id) {
    if (const KilnOwner o = zone_owner(zone_id)) zone_uses().bump(o);
}

KilnOwner zone_owner(uint32_t id) {
    const ZoneSet* s = g_current.load(std::memory_order_acquire);
    if (!s || !id) return 0;
    for (auto& zn : s->zones)
        if (zn.id == id) return zn.owner;
    return 0;
}

KilnResult zone_set_kinds(uint32_t id, uint32_t kinds) {
    for (auto& z : g_zones) {
        if (z.id != id) continue;
        if (z.kinds == kinds) return KILN_OK;
        z.kinds = kinds;
        g_dirty = true;
        publish();
        KG_I("zone %u '%s': its interact, loot and transfer denies cover host kinds 0x%x", z.id, z.name.c_str(), kinds);
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

bool zone_denies(KilnEntity player, KilnVec3 p, uint32_t action, uint32_t* out_zone) {
    const uint32_t z = zone_check(player, p.x, p.y, p.z, action);
    if (out_zone) *out_zone = z;
    return z != 0;
}

}  // namespace kg
