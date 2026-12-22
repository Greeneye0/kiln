// SPDX-License-Identifier: MIT
// kiln.map v5 (dev.33 lane atlas): the parts of map canvases (Q6) and pan limits (Q7) that touch no game memory: the
// checks of what a mod passes, the projection of a canvas's world bounds into its rectangle, the clamp of the world map's
// view and the limits' intersection. Header-only so host tests check the arithmetic on its own.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "services/kiln_map.h"

namespace kiln::uivalues::mapcanvas {

inline bool finite(double v) { return std::isfinite(v); }

// Bounds a mod may pass: finite, max > min on both axes, and not so far out that float metres lose them.
inline bool bounds_ok(const KilnMapWorldBounds& b) {
    // kiln-game-value: not a game value: past 1e7 m a float centre no longer resolves a metre (the world is ~10 km)
    constexpr double kFar = 1e7;
    return finite(b.min_x) && finite(b.min_z) && finite(b.max_x) && finite(b.max_z) && b.max_x > b.min_x &&
           b.max_z > b.min_z && std::fabs(b.min_x) <= kFar && std::fabs(b.max_x) <= kFar && std::fabs(b.min_z) <= kFar &&
           std::fabs(b.max_z) <= kFar;
}

// The overlap of a and b; false (out untouched) when they do not overlap with an area.
inline bool intersect(const KilnMapWorldBounds& a, const KilnMapWorldBounds& b, KilnMapWorldBounds* out) {
    KilnMapWorldBounds r{std::fmax(a.min_x, b.min_x), std::fmax(a.min_z, b.min_z), std::fmin(a.max_x, b.max_x),
                         std::fmin(a.max_z, b.max_z)};
    if (!(r.max_x > r.min_x) || !(r.max_z > r.min_z)) return false;
    *out = r;
    return true;
}

// A display name: UTF-8 bytes, not empty, no NUL inside; kept up to KILN_MAP_LAYER_NAME - 1 bytes (cut on a character).
inline bool name_of(const KilnStr& s, std::string* out) {
    if (!s.ptr || s.len == 0) return false;
    if (std::memchr(s.ptr, 0, s.len)) return false;
    size_t n = s.len < KILN_MAP_LAYER_NAME - 1 ? s.len : KILN_MAP_LAYER_NAME - 1;
    while (n > 0 && n < s.len && (static_cast<unsigned char>(s.ptr[n]) & 0xC0) == 0x80) --n;  // not inside a character
    if (n == 0) return false;
    out->assign(s.ptr, n);
    return true;
}

constexpr uint32_t kKnownFlags = KILN_MAP_CANVAS_HIDDEN | KILN_MAP_CANVAS_ALL_SCREENS | KILN_MAP_CANVAS_ROUND;

// A canvas description as canvas_create / canvas_update take it (the name copied into *name).
inline bool desc_ok(const KilnMapCanvasDesc* d, std::string* name) {
    if (!d || d->size < sizeof(KilnMapCanvasDesc)) return false;
    if ((d->flags & ~kKnownFlags) || d->reserved[0] || d->reserved[1]) return false;
    if (!name_of(d->display_name, name)) return false;
    if (!bounds_ok(d->world)) return false;
    const float c[4] = {d->clip_x, d->clip_y, d->clip_width, d->clip_height};
    for (float v : c)
        if (!std::isfinite(v) || std::fabs(v) > 1e6f) return false;
    if (!(d->clip_width > 0 && d->clip_height > 0)) return false;
    const float scale = static_cast<float>(std::fmin(d->clip_width / (d->world.max_x - d->world.min_x),
                                                     d->clip_height / (d->world.max_z - d->world.min_z)));
    return scale > 0 && std::isfinite(scale);
}

// Where the game's map goes so that `world` shows whole and centred in `clip` (UI units, top-left x, y, width, height)
// at one scale, north up. The game's map is a scope whose rectangle is the whole world: x east from its left edge, z
// north from its bottom edge (map metres run down the screen: y = depth - z), `units_per_metre` UI units a metre.
struct Projection {
    float map[4] = {};             // the scope's rectangle: x, y, width, height (UI units)
    float units_per_metre = 0;     // MapCanvasDraw's zoom
    KilnMapWorldBounds visible{};  // the world the clip shows (world widened on the axis with room to spare)
};
inline bool project(const KilnMapWorldBounds& world, const float clip[4], float world_width, float world_depth,
                    Projection* out) {
    if (!bounds_ok(world) || !(world_width > 0) || !(world_depth > 0) || !std::isfinite(world_width) ||
        !std::isfinite(world_depth))
        return false;
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(clip[i])) return false;
    if (!(clip[2] > 0) || !(clip[3] > 0)) return false;
    const double bw = world.max_x - world.min_x, bd = world.max_z - world.min_z;
    const double s = std::fmin(clip[2] / bw, clip[3] / bd);  // contain: the whole bounds fit
    if (!(s > 0) || !std::isfinite(s)) return false;
    const double mx = 0.5 * (world.min_x + world.max_x), mz = 0.5 * (world.min_z + world.max_z);
    const double cx = clip[0] + 0.5 * clip[2], cy = clip[1] + 0.5 * clip[3];
    const double half_x = 0.5 * clip[2] / s, half_z = 0.5 * clip[3] / s;
    Projection p;
    p.units_per_metre = static_cast<float>(s);
    p.map[0] = static_cast<float>(cx - mx * s);
    p.map[1] = static_cast<float>(cy - (static_cast<double>(world_depth) - mz) * s);
    p.map[2] = static_cast<float>(world_width * s);
    p.map[3] = static_cast<float>(world_depth * s);
    p.visible = {mx - half_x, mz - half_z, mx + half_x, mz + half_z};
    for (float v : p.map)
        if (!std::isfinite(v)) return false;
    if (!(p.units_per_metre > 0)) return false;
    *out = p;
    return true;
}

// The game's map fit for a world of that size, as its view init sets it: base / the shorter side (1 when that is 0 or
// less). MapCanvasDraw divides the zoom by it to pick its level of detail.
inline float fit_of(float base, float world_width, float world_depth) {
    const float shorter = std::fmin(world_width, world_depth);
    return shorter > 0 ? base / shorter : 1.0f;
}

// FNV-1a 64 of a UI node name: the hash UiScopeOpen's name argument carries ("mapScaled" = 0x6211bce57d3fd2f3).
inline uint64_t fnv1a64(const char* s, size_t n) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < n; ++i) {
        h ^= static_cast<unsigned char>(s[i]);
        h *= 0x100000001b3ull;
    }
    return h;
}

// KILN_MAP_CANVAS_ROUND (0.2.0-dev.33.17, kiln#329): the ellipse inscribed in `clip` (x, y, width, height; a circle
// when square) as disjoint rectangles, because the game's UI scissor only cuts rectangles. The ellipse's inscribed
// rectangle (half-axes a/sqrt 2, b/sqrt 2) first, then the top and bottom caps of ny strips each, then the left and right
// caps of nx strips each: ny (nx) the fewest strips no deeper than KILN_MAP_CANVAS_ROUND_EDGE units for the caps' depth
// b (1 - 1/sqrt 2) (a (1 - 1/sqrt 2)), 1..6. Strip k of a cap covers the normalised band [t_k, t_k+1] of [1/sqrt 2, 1]
// across the ellipse's chord at the band's middle, so the outline is within half a strip of the true ellipse (at most
// 2 units while 6 strips of 4 units cover a cap: a circle up to about 160 units across; a larger one has 6 strips of
// about 1/40 of its diameter). The pieces never overlap (the map's fog is translucent: an overlap would draw it twice),
// share exact edges (no gap between neighbours) and lie inside `clip`. Returns how many pieces it wrote (1 + 2 ny +
// 2 nx, at most kRoundPieces), 0 for a clip without area.
constexpr int kRoundPieces = static_cast<int>(KILN_MAP_CANVAS_ROUND_PIECES);
constexpr int kRoundStrips = (kRoundPieces - 1) / 4;
inline int round_strips(double half_axis, double k) {
    const int n = static_cast<int>(std::ceil(half_axis * (1.0 - k) / static_cast<double>(KILN_MAP_CANVAS_ROUND_EDGE)));
    return n < 1 ? 1 : n > kRoundStrips ? kRoundStrips : n;
}
// How many pieces round_pieces writes.
inline int round_count(const float clip[4]) {
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(clip[i])) return 0;
    if (!(clip[2] > 0) || !(clip[3] > 0)) return 0;
    const double k = 1.0 / std::sqrt(2.0);
    return 1 + 2 * round_strips(0.5 * clip[3], k) + 2 * round_strips(0.5 * clip[2], k);
}
inline int round_pieces(const float clip[4], float out[][4]) {
    if (!round_count(clip)) return 0;
    const double a = 0.5 * clip[2], b = 0.5 * clip[3];
    const double cx = clip[0] + a, cy = clip[1] + b;
    const double k = 1.0 / std::sqrt(2.0);
    const int ny = round_strips(b, k), nx = round_strips(a, k);  // strips of the top/bottom and the left/right caps
    auto put = [&](int i, double x0, double y0, double x1, double y1) {
        out[i][0] = static_cast<float>(x0);
        out[i][1] = static_cast<float>(y0);
        out[i][2] = static_cast<float>(x1) - static_cast<float>(x0);  // from the rounded edges: neighbours share them
        out[i][3] = static_cast<float>(y1) - static_cast<float>(y0);
    };
    // band s of n: its edges (the innermost exactly 1/sqrt 2, the inscribed rectangle's; the outermost exactly 1, the
    // clip's own edge) and the chord's half-width at its middle (<= 1/sqrt 2)
    auto band = [&](int s, int n, double* t0, double* t1) {
        *t0 = s == 0 ? k : k + (1.0 - k) * s / n;
        *t1 = s + 1 == n ? 1.0 : k + (1.0 - k) * (s + 1) / n;
        const double tm = 0.5 * (*t0 + *t1);
        return std::sqrt(std::fmax(0.0, 1.0 - tm * tm));
    };
    put(0, cx - a * k, cy - b * k, cx + a * k, cy + b * k);
    int i = 1;
    double t0 = 0, t1 = 0;
    for (int s = 0; s < ny; ++s) {
        const double u = band(s, ny, &t0, &t1);
        put(i++, cx - a * u, cy - b * t1, cx + a * u, cy - b * t0);  // top
        put(i++, cx - a * u, cy + b * t0, cx + a * u, cy + b * t1);  // bottom
    }
    for (int s = 0; s < nx; ++s) {
        const double u = band(s, nx, &t0, &t1);
        put(i++, cx - a * t1, cy - b * u, cx - a * t0, cy + b * u);  // left
        put(i++, cx + a * t0, cy - b * u, cx + a * t1, cy + b * u);  // right
    }
    return i;
}

// The frame's draw limit (0.2.0-dev.33.27). ClipPush adds a rectangle to the draw list's scissor rectangles and
// ClipPop leaves it there; the game reserves that list once a frame and does not let it grow (sigdb map-canvas.json).
// A map draw adds up to kRectsPerDraw: Kiln's clip and the four MapCanvasDraw clips its own parts to.
constexpr uint64_t kRectsPerDraw = 5;
// kiln-game-value: not a game value: what Kiln leaves of the list for the game. The game's own UI so far, an open menu
// included, is counted as it is; after the canvases the UI frame only draws its transition / respawn screen, the QR code
// popup and the error message. Each reaches at most 106 ClipPush calls when every call site of it runs once (static
// reading, clients 27234833 and 27410447), and a full list would draw them uncut.
constexpr uint64_t kGameReserve = 128;
// kiln-game-value: not a game value: how many UI frames the game's recent use of the list counts against the canvases
constexpr uint32_t kUseHeld = 300;

// The game's own use of the list before the canvases, as its recent peak: a canvas at the edge of the room does not come
// and go with a HUD line that does. A rise counts at once. After kUseHeld frames below the peak it falls to the highest
// use of those frames, not to the last one's, which may be a dip; another world or HUD screen starts again.
struct HeldUse {
    uint64_t session = 0, peak = 0, since = 0;  // since: the highest use since the peak
    uint32_t screen = 0, below = 0;
    uint64_t take(uint64_t used, uint64_t in_session, uint32_t on_screen) {
        if (in_session != session || on_screen != screen || used >= peak) {
            session = in_session, screen = on_screen, peak = used, since = 0, below = 0;
        } else {
            since = std::max(since, used);
            if (++below >= kUseHeld) peak = since, since = 0, below = 0;
        }
        return peak;
    }
};

// One canvas asking for room: its owner, the rectangles all its pieces may add, and whether it gets them.
struct Claim {
    uint64_t owner = 0, cost = 0;
    bool fits = false;
};
// Which canvases of a frame fit whole into `room` rectangles; `claims` in creation order. Every owner's first canvas is
// asked before any owner's second, and so on, each round in creation order: one mod's many canvases do not push out
// another's only one. One that does not fit is passed over, and a smaller one after it still has its turn. The same
// canvases and room give the same answer.
inline void share_room(std::vector<Claim>& claims, uint64_t room) {
    std::unordered_map<uint64_t, size_t> seen;
    std::vector<std::pair<size_t, size_t>> order;  // the owner's round, the claim
    order.reserve(claims.size());
    for (size_t i = 0; i < claims.size(); ++i) order.emplace_back(seen[claims[i].owner]++, i);
    std::sort(order.begin(), order.end());
    for (const auto& [round, i] : order) {
        Claim& c = claims[i];
        c.fits = c.cost <= room;
        if (c.fits) room -= c.cost;
    }
}

// Does the canvas's rectangle meet the UI canvas (0, 0, width, height)? Unknown canvas size (0): assume it does.
inline bool on_screen(const float clip[4], float canvas_w, float canvas_h) {
    if (!(canvas_w > 0) || !(canvas_h > 0)) return true;
    return clip[0] < canvas_w && clip[1] < canvas_h && clip[0] + clip[2] > 0 && clip[1] + clip[3] > 0;
}

}  // namespace kiln::uivalues::mapcanvas

namespace kiln::uivalues::mappan {

// The world map's view block as the update has it at the merge point: map metres with y down for the centre, UI units
// for the frame and the pivot, UI units a metre for the zoom.
struct ViewNow {
    float centre[2] = {};  // map/view.centre
    float pivot[2] = {};   // map/view.pivot: the zoom-about-the-cursor offset, UI units
    float frame[2] = {};   // map/view.frame: the visible frame's width and height, UI units
    float zoom = 0;        // map/view.zoom
    float size[2] = {};    // map/view.size: the world's width and depth, metres
};

// The shown middle of the map in world metres (x east, z north): centre - pivot / zoom (map metres, y down), z = depth - y.
inline bool middle_of(const ViewNow& v, double* x, double* z) {
    if (!(v.zoom > 0) || !std::isfinite(v.zoom)) return false;
    const double my = static_cast<double>(v.centre[1]) - v.pivot[1] / static_cast<double>(v.zoom);
    *x = static_cast<double>(v.centre[0]) - v.pivot[0] / static_cast<double>(v.zoom);
    *z = static_cast<double>(v.size[1]) - my;
    return std::isfinite(*x) && std::isfinite(*z);
}

// How far the centre must move (map metres, y down) so the view shows only `b`, centred on an axis where it is wider
// than b. False when the view's numbers are not usable (nothing is moved then); *moved false when it is inside already.
inline bool clamp(const ViewNow& v, const KilnMapWorldBounds& b, float delta[2], bool* moved) {
    for (float f : {v.centre[0], v.centre[1], v.pivot[0], v.pivot[1], v.frame[0], v.frame[1], v.size[0], v.size[1]})
        if (!std::isfinite(f)) return false;
    if (!(v.frame[0] > 0) || !(v.frame[1] > 0) || !(v.size[0] > 0) || !(v.size[1] > 0)) return false;
    double x = 0, z = 0;
    if (!middle_of(v, &x, &z)) return false;
    const double hx = 0.5 * v.frame[0] / v.zoom, hz = 0.5 * v.frame[1] / v.zoom;
    auto keep = [](double at, double half, double lo, double hi) {
        if (2 * half >= hi - lo) return 0.5 * (lo + hi);
        return std::fmin(std::fmax(at, lo + half), hi - half);
    };
    const double nx = keep(x, hx, b.min_x, b.max_x), nz = keep(z, hz, b.min_z, b.max_z);
    const double dx = nx - x, dz = nz - z;
    // Round the requested centre first. Apply only the motion the game's float can represent,
    // so repeated edge updates cannot advance the drag base while the centre stays still.
    delta[0] = static_cast<float>(v.centre[0] + dx) - v.centre[0];
    delta[1] = static_cast<float>(v.centre[1] - dz) - v.centre[1];  // map metres run down: north is -y
    *moved = delta[0] != 0 || delta[1] != 0;
    return std::isfinite(delta[0]) && std::isfinite(delta[1]);
}

}  // namespace kiln::uivalues::mappan
