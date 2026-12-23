// SPDX-License-Identifier: MIT
// kiln.queries.cells, the pure half (no game memory, since 0.2.0-dev.33.28): the blocks of a world's half-metre cells that
// were read, how high the ground is under a point, and how far a ball or a box is free on a straight way.
//
// The field is kiln.camera's (native/services/camera/voxel_field.h, COLLISION_CLOSER): a cell is as solid as it is full
// (terrain; a sliver, fill 8 or less, is air, as for the game's own rays), a building's block is full, and between the
// cells' middles it goes smoothly, so 0.5 is the drawn surface. One thing is not the camera's: a building's block is solid
// right up to its faces, also one that stands alone (smoothly it would be half as wide, and slip between a shape's
// places). Water, creatures, players and props are not in the cells.
//
// A block the game has not loaded is never taken for air: the question says so.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace kq::cells {

constexpr int32_t kEdge = 8;  // cells of a block along each side (4 m: one block of the game's own store)
constexpr uint32_t kBlockCells = 512;
constexpr int64_t kFreshNs = 250'000'000;  // how old a block may get (somebody digs or builds); also how long "not loaded" is kept
constexpr double kMaxDown = 256.0;         // ground: metres
constexpr double kMaxCast = 64.0;          // cast: metres
constexpr double kMaxHalf = 4.0;           // cast: a ball's radius, a box's half sides (metres)
constexpr double kSpacing = 0.45;          // a shape's sample points are no further apart: no building's block slips between

struct Grid {
    double origin[3] = {0, 0, 0};  // the world place of cell 0, 0, 0's low corner
    double cell = 0;               // metres
    int32_t cells[3] = {0, 0, 0};  // how many there are along each axis
};

enum class Read { Loaded, NotLoaded, Failed };

class Source {
public:
    virtual ~Source() = default;
    // The 8x8x8 cells from `first` on (multiples of 8, inside the grid): x first, then y, then z.
    virtual Read read(const int32_t first[3], uint16_t out[kBlockCells]) = 0;
};

// A packed cell: material in the low byte (1..127 terrain, 128..255 a building's block), fill in the high byte.
inline uint8_t material_of(uint16_t v) { return static_cast<uint8_t>(v & 0xff); }
inline uint8_t fill_of(uint16_t v) { return static_cast<uint8_t>(v >> 8); }
inline bool is_building(uint16_t v) { return material_of(v) >= 128 && fill_of(v) != 0; }
// How full of terrain a cell is, 0..255 (a building's block: 0).
inline uint8_t terrain_of(uint16_t v) { return material_of(v) && material_of(v) < 128 && fill_of(v) >= 9 ? fill_of(v) : 0; }
// How solid a cell is, 0..255, as the camera's field.
inline uint8_t solid_of(uint16_t v) { return is_building(v) ? 255 : terrain_of(v); }

// The blocks read so far. Not thread safe: the caller holds its own lock.
class Cache {
public:
    void clear() {
        for (Entry& e : entries_) e.used = 0;
    }
    // The cell at x, y, z (inside the grid). Loaded: *out is it, else *out is 0.
    Read cell(Source& source, int64_t now, int32_t x, int32_t y, int32_t z, uint16_t* out) {
        *out = 0;
        const Entry& e = block(source, now, x >> 3, y >> 3, z >> 3);
        if (e.state == Read::Loaded && !e.empty) *out = e.cells[((z & 7) * 8 + (y & 7)) * 8 + (x & 7)];
        return e.state;
    }
    // Is the block of this cell loaded and empty air: the usual case, answered without looking at cells.
    bool air(Source& source, int64_t now, int32_t x, int32_t y, int32_t z) {
        const Entry& e = block(source, now, x >> 3, y >> 3, z >> 3);
        return e.state == Read::Loaded && e.empty;
    }
    // Blocks the game was asked for so far.
    uint64_t reads() const { return reads_; }

private:
    static constexpr uint32_t kSets = 32, kWays = 4;  // 128 blocks: 128 KB
    struct Entry {
        int32_t at[3] = {0, 0, 0};
        uint64_t used = 0;  // 0: nothing here
        int64_t read_ns = 0;
        Read state = Read::NotLoaded;
        bool empty = true;
        uint16_t cells[kBlockCells] = {};
    };

    const Entry& block(Source& source, int64_t now, int32_t x, int32_t y, int32_t z) {
        const uint32_t h = (static_cast<uint32_t>(x) * 73856093u) ^ (static_cast<uint32_t>(y) * 19349663u) ^ (static_cast<uint32_t>(z) * 83492791u);
        Entry* set = &entries_[((h ^ h >> 13) % kSets) * kWays];
        Entry* oldest = set;
        for (uint32_t i = 0; i < kWays; ++i) {
            Entry& e = set[i];
            if (e.used && e.at[0] == x && e.at[1] == y && e.at[2] == z) {
                e.used = ++tick_;
                if (now - e.read_ns >= kFreshNs || e.state == Read::Failed) fetch(source, now, e);
                return e;
            }
            if (e.used < oldest->used) oldest = &e;
        }
        oldest->at[0] = x, oldest->at[1] = y, oldest->at[2] = z;
        oldest->used = ++tick_;
        fetch(source, now, *oldest);
        return *oldest;
    }

    void fetch(Source& source, int64_t now, Entry& e) {
        ++reads_;
        e.read_ns = now;
        const int32_t first[3] = {e.at[0] * kEdge, e.at[1] * kEdge, e.at[2] * kEdge};
        e.state = source.read(first, e.cells);
        uint16_t any = 0;
        if (e.state == Read::Loaded)
            for (uint16_t v : e.cells) any = static_cast<uint16_t>(any | solid_of(v));
        e.empty = !any;
    }

    Entry entries_[kSets * kWays];
    uint64_t tick_ = 0, reads_ = 0;
};

enum class Answer {
    Ground,      // ground: its height
    None,        // ground: nothing within reach
    Clear,       // cast: free all the way
    Hit,         // cast: something is in the way
    Inside,      // the start is already in something
    NotLoaded,   // the game has not loaded what had to be seen
    OutOfGrid,   // a point is outside the world's cells
    ReadFailed,  // the game's reader failed
};

inline bool inside_grid(const Grid& g, double x, double y, double z) {
    const double p[3] = {x, y, z};
    for (int a = 0; a < 3; ++a) {
        const double c = (p[a] - g.origin[a]) / g.cell;
        if (!(c >= 0 && c < g.cells[a])) return false;
    }
    return true;
}

// How solid the world is at a point (kiln.camera's VoxelField::solid, but 1 anywhere in a building's block): 0 air, 1
// inside, 0.5 the surface. `failed` keeps the first block that could not be seen (the value is then not to be used).
class Field {
public:
    Field(const Grid& grid, Cache& cache, Source& source, int64_t now) : grid_(grid), cache_(cache), source_(source), now_(now) {}
    Read failed() const { return failed_; }

    double solid(double x, double y, double z) {
        const double p[3] = {x, y, z};
        double f[3];
        int32_t c[3];
        for (int a = 0; a < 3; ++a) {
            const double v = (p[a] - grid_.origin[a]) / grid_.cell - 0.5;
            if (!(std::fabs(v) < 1e9)) return 0;
            const double low = std::floor(v);
            c[a] = static_cast<int32_t>(low);
            f[a] = v - low;
        }
        // all eight in one empty block: air (the usual case)
        if ((c[0] & 7) != 7 && (c[1] & 7) != 7 && (c[2] & 7) != 7 && has(c[0], c[1], c[2]) && cache_.air(source_, now_, c[0], c[1], c[2])) return 0;
        double sum = 0;
        for (int i = 0; i < 8; ++i) {
            const int dx = i & 1, dy = i >> 1 & 1, dz = i >> 2 & 1;
            const double w = (dx ? f[0] : 1 - f[0]) * (dy ? f[1] : 1 - f[1]) * (dz ? f[2] : 1 - f[2]);
            if (!(w > 0)) continue;
            const uint16_t v = cell(c[0] + dx, c[1] + dy, c[2] + dz);
            if (is_building(v) && dx == (f[0] >= 0.5) && dy == (f[1] >= 0.5) && dz == (f[2] >= 0.5)) return 1;  // the point's own cell
            sum += w * solid_of(v);
        }
        return sum / 255.0;
    }

private:
    bool has(int32_t x, int32_t y, int32_t z) const {
        return x >= 0 && y >= 0 && z >= 0 && x < grid_.cells[0] && y < grid_.cells[1] && z < grid_.cells[2];
    }
    uint16_t cell(int32_t x, int32_t y, int32_t z) {
        if (y < 0) return 255 << 8 | 1;  // under the world: full ground, as the game's own reader says
        if (!has(x, y, z)) return 0;
        uint16_t v = 0;
        const Read r = cache_.cell(source_, now_, x, y, z, &v);
        if (r != Read::Loaded && (failed_ == Read::Loaded || r == Read::Failed)) failed_ = r;
        return v;
    }

    const Grid& grid_;
    Cache& cache_;
    Source& source_;
    int64_t now_;
    Read failed_ = Read::Loaded;
};

// ---- ball and box ------------------------------------------------------------------------------------------------------

struct Shape {
    bool ball = true;
    double half[3] = {0, 0, 0};  // a ball: half[0] is its radius
    double yaw = 0;              // a box, radians about +y: 0 its z side along +z, a quarter turn along +x
};

// The places of a shape that are asked, around its middle: a lattice no coarser than kSpacing. `all(fn)` visits every
// place (the start: nothing may be inside), `shell(fn)` only the outer ones (the way: what enters passes them). Each stops
// and returns true as soon as fn does.
class Samples {
public:
    explicit Samples(const Shape& s) : shape_(s), sin_(s.ball ? 0 : std::sin(s.yaw)), cos_(s.ball ? 1 : std::cos(s.yaw)) {
        for (int a = 0; a < 3; ++a) {
            const double h = s.ball ? s.half[0] : s.half[a];
            half_[a] = h;
            // an odd number, so that the middle and the ends along each axis are places of their own
            n_[a] = h > 0 ? (std::max(3, static_cast<int>(std::ceil(2 * h / kSpacing)) + 1) | 1) : 1;
        }
    }
    double size() const { return std::max({half_[0], half_[1], half_[2]}); }

    template <class Fn>
    bool shell(Fn&& fn) const {
        return visit(false, fn);
    }
    template <class Fn>
    bool all(Fn&& fn) const {
        return visit(true, fn);
    }

private:
    template <class Fn>
    bool visit(bool inner, Fn& fn) const {
        for (int i = 0; i < n_[0]; ++i)
            for (int j = 0; j < n_[1]; ++j)
                for (int k = 0; k < n_[2]; ++k) {
                    const bool outer = i == 0 || i == n_[0] - 1 || j == 0 || j == n_[1] - 1 || k == 0 || k == n_[2] - 1;
                    double p[3] = {at(0, i), at(1, j), at(2, k)};
                    if (shape_.ball) {
                        const double d = std::sqrt(p[0] * p[0] + p[1] * p[1] + p[2] * p[2]), r = half_[0];
                        if (outer && d > 0) {  // the cube's surface, drawn in to the ball's
                            for (double& v : p) v *= r / d;
                        } else if (!outer && d > r) {
                            continue;
                        }
                    }
                    if (!outer && !inner) continue;
                    if (fn(cos_ * p[0] + sin_ * p[2], p[1], cos_ * p[2] - sin_ * p[0])) return true;
                }
        return false;
    }
    double at(int a, int i) const { return n_[a] == 1 ? 0.0 : -half_[a] + 2 * half_[a] * i / (n_[a] - 1); }

    Shape shape_;
    double sin_, cos_;
    double half_[3] = {0, 0, 0};
    int n_[3] = {1, 1, 1};
};

struct Cast {
    Answer answer = Answer::Clear;
    double distance = 0;  // how far the shape is free from `from`; NotLoaded: how far it was seen to be free
};

// The shape's way from `from` to `to` (finite, at most kMaxCast apart).
inline Cast cast(const Grid& grid, Cache& cache, Source& source, int64_t now, const Shape& shape, const double from[3], const double to[3]) {
    Cast out;
    if (!(grid.cell > 0) || !inside_grid(grid, from[0], from[1], from[2]) || !inside_grid(grid, to[0], to[1], to[2])) {
        out.answer = Answer::OutOfGrid;
        return out;
    }
    double way[3] = {to[0] - from[0], to[1] - from[1], to[2] - from[2]};
    const double length = std::sqrt(way[0] * way[0] + way[1] * way[1] + way[2] * way[2]);
    for (double& v : way) v = length > 0 ? v / length : 0;
    const Samples samples(shape);
    Field field(grid, cache, source, now);
    const auto touches = [&](double d, bool whole) {
        const double m[3] = {from[0] + way[0] * d, from[1] + way[1] * d, from[2] + way[2] * d};
        const auto solid = [&](double x, double y, double z) { return field.solid(m[0] + x, m[1] + y, m[2] + z) >= 0.5; };
        return whole ? samples.all(solid) : samples.shell(solid);
    };
    const auto unseen = [&](double seen) {
        out.answer = field.failed() == Read::Failed ? Answer::ReadFailed : Answer::NotLoaded;
        out.distance = seen;
        return out;
    };
    const bool start = touches(0, true);
    if (field.failed() != Read::Loaded) return unseen(0);
    if (start) {
        out.answer = Answer::Inside;
        return out;
    }
    const double step = std::clamp(samples.size() * 0.5, 0.1, 0.25);
    double clear = 0;
    while (clear < length) {
        const double next = std::min(clear + step, length);
        const bool hit = touches(next, false);
        if (field.failed() != Read::Loaded) return unseen(clear);
        if (hit) {
            double lo = clear, hi = next;
            for (int i = 0; i < 7; ++i) {
                const double mid = (lo + hi) / 2;
                (touches(mid, false) ? hi : lo) = mid;
            }
            // nearer places ask places of the shape that the first one found solid spared
            if (field.failed() != Read::Loaded) return unseen(clear);
            out.answer = Answer::Hit;
            out.distance = lo;
            return out;
        }
        clear = next;
    }
    out.distance = length;
    return out;
}

// ---- the ground under a point ------------------------------------------------------------------------------------------

struct Ground {
    Answer answer = Answer::None;
    double y = 0;        // Ground and Inside (then: the point's own height)
    uint16_t voxel = 0;  // the ground's cell
};

// How high the ground is at or under (x, y, z), at most max_down metres down: the short form of a cast straight down, made
// for feet. Terrain: the field's surface (between the four cells round the point, smoothly). A building's block: a flat
// floor at its top face, in the point's own column only, so a wall beside the point never lifts the ground.
inline Ground ground_below(const Grid& grid, Cache& cache, Source& source, int64_t now, double x, double y, double z, double max_down) {
    Ground out;
    const double cell = grid.cell;
    const auto stop = [&](Answer a) {
        out.answer = a;
        return out;
    };
    if (!(cell > 0) || !inside_grid(grid, x, y, z)) return stop(Answer::OutOfGrid);
    const double local[3] = {(x - grid.origin[0]) / cell, (y - grid.origin[1]) / cell, (z - grid.origin[2]) / cell};
    const int32_t own_x = static_cast<int32_t>(local[0]), own_y = static_cast<int32_t>(local[1]), own_z = static_cast<int32_t>(local[2]);
    // the four columns whose middles surround the point, with their weights
    const double mx = local[0] - 0.5, mz = local[2] - 0.5;
    const int32_t x0 = static_cast<int32_t>(std::floor(mx)), z0 = static_cast<int32_t>(std::floor(mz));
    const double fx = mx - x0, fz = mz - z0;
    const double weight[4] = {(1 - fx) * (1 - fz), fx * (1 - fz), (1 - fx) * fz, fx * fz};

    Read failed = Read::Loaded;
    const auto at = [&](int32_t cx, int32_t cy, int32_t cz) -> uint16_t {
        uint16_t v = 0;
        if (cy < 0 || cy >= grid.cells[1] || cx < 0 || cx >= grid.cells[0] || cz < 0 || cz >= grid.cells[2]) return 0;
        const Read r = cache.cell(source, now, cx, cy, cz, &v);
        if (r != Read::Loaded && (failed == Read::Loaded || r == Read::Failed)) failed = r;
        return v;
    };
    // the field of terrain at the middle height of level cy, mixed over the four columns; a corner that is a building's
    // block (a wall beside the point) counts as the point's own column does
    const auto terrain = [&](int32_t cy, uint16_t* heaviest) {
        const uint16_t own = at(own_x, cy, own_z);
        double sum = 0, best = 0;
        for (int i = 0; i < 4; ++i) {
            uint16_t v = at(x0 + (i & 1), cy, z0 + (i >> 1));
            if (is_building(v)) v = is_building(own) ? 0 : own;
            const double part = weight[i] * terrain_of(v) / 255.0;
            sum += part;
            if (heaviest && part > best) best = part, *heaviest = v;
        }
        if (heaviest && terrain_of(own)) *heaviest = own;
        return sum;
    };

    const uint16_t here = at(own_x, own_y, own_z);
    // the point itself: the field at its own height
    const double my = local[1] - 0.5;
    const int32_t y0 = static_cast<int32_t>(std::floor(my));
    const double fy = my - y0;
    uint16_t low = 0, high = 0;
    const double below_point = terrain(y0, &low) * (1 - fy), above_point = terrain(y0 + 1, &high) * fy;
    const double point = below_point + above_point;
    if (failed != Read::Loaded) return stop(failed == Read::Failed ? Answer::ReadFailed : Answer::NotLoaded);
    if (is_building(here) || point >= 0.5) {
        out.y = y;
        out.voxel = is_building(here) || terrain_of(here) ? here : below_point >= above_point ? low : high;  // never air
        return stop(Answer::Inside);
    }

    const double lowest = y - max_down;
    // going down: `above` is the field at `above_y` (the point, then each level's middle)
    double above = point, above_y = y;
    for (int32_t cy = own_y; cy >= 0; --cy) {
        const double middle = grid.origin[1] + (cy + 0.5) * cell, top = grid.origin[1] + (cy + 1) * cell;
        if (middle + cell < lowest) break;  // the sample above is already below the reach: nothing lower counts
        const uint16_t own = at(own_x, cy, own_z);
        const bool floor = is_building(own) && cy != own_y;
        uint16_t voxel = 0;
        const bool below = middle < above_y;
        const double v = below ? terrain(cy, &voxel) : 0;
        if (failed != Read::Loaded) return stop(failed == Read::Failed ? Answer::ReadFailed : Answer::NotLoaded);
        // the surface of the terrain between the sample above and this one
        const bool crossed = below && v >= 0.5;
        const double surface = crossed ? above_y + (middle - above_y) * (0.5 - above) / (v - above) : 0;
        if (floor && (!crossed || top >= surface)) {
            if (top < lowest) break;
            out.y = top;
            out.voxel = own;
            return stop(Answer::Ground);
        }
        if (crossed) {
            if (surface < lowest) break;
            out.y = surface;
            out.voxel = voxel;
            return stop(Answer::Ground);
        }
        if (below) above = v, above_y = middle;
    }
    return stop(Answer::None);
}

}  // namespace kq::cells
