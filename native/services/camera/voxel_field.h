// SPDX-License-Identifier: MIT
// kiln.camera: the rock and the walls round the camera, as COLLISION_CLOSER (closer.h) asks for them in every frame.
//
// The game keeps terrain and buildings in one grid of half-metre cells: a material and how full the cell is. This keeps the
// few blocks of it the camera is near (8x8x8 cells, 4 m: one block of the game's own store) and answers from them, so a
// frame's many questions are plain arithmetic and the game is asked only for a block that is new here or has grown old.
//
// solid(p): 0 in the air, 1 inside, and 0.5 on the surface: the cells' fill between their centres, which is where the
// drawn ground lies too (a half full cell under air has its surface in the middle of the cell). A thin sliver of ground
// (fill 8 or less) is air, as for the game's own rays; a building's cell counts as full. Water, creatures, players and props are
// not in this grid. A block the game has not loaded is air: a view is never held by what nobody knows.
//
// No game memory here (voxel_source.cpp has it). One thread: the render selection's.
#ifndef KILN_CAMERA_VOXEL_FIELD_H
#define KILN_CAMERA_VOXEL_FIELD_H

#include <cmath>
#include <cstdint>
#include <cstring>

#include "cam_math.h"

namespace kcam {

constexpr int32_t kBlockCells = 8;
constexpr uint32_t kBlockCellCount = 8 * 8 * 8;

struct VoxelGeometry {
    double origin[3] = {0, 0, 0};  // the world place of cell 0, 0, 0's low corner
    double cell = 0;               // metres
    int32_t cells[3] = {0, 0, 0};  // how many there are along each axis
};

// Where the cells come from (the client world's own grid; a made up world in the tests).
class VoxelSource {
public:
    virtual ~VoxelSource() = default;
    // The grid of the client world `epoch`. False: there is none, or not yet.
    virtual bool geometry(uint32_t epoch, VoxelGeometry* out) = 0;
    // The 8x8x8 cells from `cell` on (multiples of 8, inside the grid), x first, then y, then z. False: not loaded now.
    virtual bool read(uint32_t epoch, const int32_t cell[3], uint16_t out[kBlockCellCount]) = 0;
};

class VoxelField {
public:
    explicit VoxelField(VoxelSource* source) : source_(source) {}

    // How old a block may get while it is in use (somebody digs, builds or opens a way), how soon one that was not loaded
    // is asked for again, and how many blocks one frame reads at most: new ones (and as many old ones), and ones that were
    // not loaded.
    static constexpr int64_t kFreshNs = 500'000'000, kRetryNs = 250'000'000;
    static constexpr uint32_t kNewPerFrame = 48, kRetryPerFrame = 2;

    // Once per frame, before the first solid(). False: this world has no grid (nothing is solid).
    bool begin(uint32_t epoch, int64_t now) {
        if (epoch != epoch_) {
            for (Block& b : blocks_) b.used = 0;
            epoch_ = epoch;
            round_ns_ = now;
            there_ = false;
        }
        now_ = now;
        ++frame_;
        new_ = again_ = retried_ = 0;
        last_ = nullptr;
        if (!there_) there_ = epoch && source_ && source_->geometry(epoch, &geo_) && geo_.cell > 0;
        // The blocks in use grow old together and are read again together: half a roof that is gone and half of it that is
        // still remembered would be a hole with rock round it, and the view would jump for as long as that lasts.
        if (there_ && now - round_ns_ >= kFreshNs) {
            round_ns_ = now;
            for (Block& b : blocks_)
                if (b.used && b.used + 1 == frame_ && b.loaded && again_ < kNewPerFrame) ++again_, fetch(&b);
        }
        return there_;
    }

    // How solid the world is at p: 0 air, 1 inside, 0.5 the surface.
    double solid(const Vec3& p) {
        if (!there_ || !finite(p)) return 0;
        double g[3] = {(p.x - geo_.origin[0]) / geo_.cell - 0.5, (p.y - geo_.origin[1]) / geo_.cell - 0.5, (p.z - geo_.origin[2]) / geo_.cell - 0.5};
        int32_t c[3];
        for (int a = 0; a < 3; ++a) {
            if (!(std::fabs(g[a]) < 1e9)) return 0;
            const double f = std::floor(g[a]);
            c[a] = static_cast<int32_t>(f);
            g[a] -= f;
        }
        // all eight in one empty block: air (the usual case)
        if ((c[0] & 7) != 7 && (c[1] & 7) != 7 && (c[2] & 7) != 7) {
            const Block* b = block(c[0] >> 3, c[1] >> 3, c[2] >> 3);
            if (!b && c[1] < 0) return 1;
            if (!b || b->empty) return 0;
        }
        double v = 0;
        for (int i = 0; i < 8; ++i) {
            const int dx = i & 1, dy = i >> 1 & 1, dz = i >> 2 & 1;
            const double w = (dx ? g[0] : 1 - g[0]) * (dy ? g[1] : 1 - g[1]) * (dz ? g[2] : 1 - g[2]);
            if (w > 0) v += w * cell(c[0] + dx, c[1] + dy, c[2] + dz);
        }
        return v / 255.0;
    }

    // What the game was asked for so far (the log and the tests).
    uint64_t reads() const { return reads_; }
    uint32_t reads_this_frame() const { return new_ + again_ + retried_; }

private:
    static constexpr uint32_t kSets = 32, kWays = 4;
    struct Block {
        int32_t at[3] = {0, 0, 0};
        uint64_t used = 0;  // the frame that needed it last; 0: nothing here
        int64_t read_ns = 0;
        bool empty = true, loaded = false;
        uint8_t fill[kBlockCellCount] = {};
    };

    static uint8_t fill_of(uint16_t raw) {
        const uint8_t material = static_cast<uint8_t>(raw & 0xff), fill = static_cast<uint8_t>(raw >> 8);
        if (material >= 128) return fill ? 255 : 0;  // a building's block
        return material && fill >= 9 ? fill : 0;     // terrain
    }

    uint8_t cell(int32_t x, int32_t y, int32_t z) {
        if (y < 0) return 255;  // under the world: ground, as the game's own reader says
        const Block* b = block(x >> 3, y >> 3, z >> 3);
        return !b || b->empty ? 0 : b->fill[((z & 7) * 8 + (y & 7)) * 8 + (x & 7)];
    }

    // The block, read now if it has to be. Null: outside the grid, or this frame has read enough (it comes in the next).
    const Block* block(int32_t x, int32_t y, int32_t z) {
        if (last_ && last_->at[0] == x && last_->at[1] == y && last_->at[2] == z) return last_;
        if (x < 0 || y < 0 || z < 0 || x >= geo_.cells[0] >> 3 || y >= geo_.cells[1] >> 3 || z >= geo_.cells[2] >> 3) return nullptr;
        const uint32_t h = (static_cast<uint32_t>(x) * 73856093u) ^ (static_cast<uint32_t>(y) * 19349663u) ^ (static_cast<uint32_t>(z) * 83492791u);
        Block* set = &blocks_[((h ^ h >> 13) % kSets) * kWays];
        Block* oldest = set;
        for (uint32_t i = 0; i < kWays; ++i) {
            Block& b = set[i];
            if (b.used && b.at[0] == x && b.at[1] == y && b.at[2] == z) {
                b.used = frame_;
                if (b.loaded) {
                    if (now_ - b.read_ns >= kFreshNs && again_ < kNewPerFrame) ++again_, fetch(&b);  // back in use after a while
                } else if (now_ - b.read_ns >= kRetryNs && retried_ < kRetryPerFrame) {
                    ++retried_, fetch(&b);
                }
                return last_ = &b;
            }
            if (b.used < oldest->used) oldest = &b;
        }
        if (new_ >= kNewPerFrame) return nullptr;
        ++new_;
        oldest->at[0] = x, oldest->at[1] = y, oldest->at[2] = z;
        oldest->used = frame_;
        oldest->loaded = false, oldest->empty = true;
        fetch(oldest);
        return last_ = oldest;
    }

    void fetch(Block* b) {
        ++reads_;
        b->read_ns = now_;
        const int32_t first[3] = {b->at[0] * kBlockCells, b->at[1] * kBlockCells, b->at[2] * kBlockCells};
        uint16_t raw[kBlockCellCount];
        if (!source_->read(epoch_, first, raw)) return;  // what was known of it stays
        b->loaded = true;
        uint8_t any = 0;
        for (uint32_t i = 0; i < kBlockCellCount; ++i) any = static_cast<uint8_t>(any | (b->fill[i] = fill_of(raw[i])));
        b->empty = !any;
    }

    VoxelSource* source_;
    VoxelGeometry geo_{};
    uint32_t epoch_ = 0;
    bool there_ = false;
    int64_t now_ = 0, round_ns_ = 0;
    uint64_t frame_ = 0, reads_ = 0;
    uint32_t new_ = 0, again_ = 0, retried_ = 0;
    const Block* last_ = nullptr;
    Block blocks_[kSets * kWays];  // about 70 KB
};

}  // namespace kcam
#endif
