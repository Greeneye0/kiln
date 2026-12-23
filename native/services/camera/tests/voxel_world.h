// SPDX-License-Identifier: MIT
// A made up world of half-metre cells for the COLLISION_CLOSER tests: a function says what a cell is.
#ifndef KILN_CAMERA_TESTS_VOXEL_WORLD_H
#define KILN_CAMERA_TESTS_VOXEL_WORLD_H

#include <functional>

#include "../voxel_field.h"

constexpr uint16_t kAir = 0, kRock = 0xff01, kWall = 0x01c8;  // terrain, all full; a building's block (its fill does not count)

struct VoxelWorld : kcam::VoxelSource {
    // the cell whose middle is at x, y, z (metres)
    std::function<uint16_t(double, double, double)> at = [](double, double, double) { return kAir; };
    std::function<bool(double, double)> loaded = [](double, double) { return true; };  // by the block's low corner
    bool there = true;
    uint64_t reads = 0;
    bool geometry(uint32_t epoch, kcam::VoxelGeometry* out) override {
        if (!epoch || !there) return false;
        out->cell = 0.5;
        out->cells[0] = out->cells[2] = 20480, out->cells[1] = 8192;
        return true;
    }
    bool read(uint32_t, const int32_t c[3], uint16_t out[kcam::kBlockCellCount]) override {
        ++reads;
        if (!loaded(c[0] * 0.5, c[2] * 0.5)) return false;
        for (int z = 0; z < 8; ++z)
            for (int y = 0; y < 8; ++y)
                for (int x = 0; x < 8; ++x) out[(z * 8 + y) * 8 + x] = at((c[0] + x + 0.5) * 0.5, (c[1] + y + 0.5) * 0.5, (c[2] + z + 0.5) * 0.5);
        return true;
    }
};
#endif
