// SPDX-License-Identifier: MIT
#include "../internal.h"
#include "../placement_voxels.h"

#include <array>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <string_view>
#include <thread>
#include <vector>

namespace {
using namespace kq;
using Cell = std::array<int32_t, 3>;

struct Fixture {
    KilnApi api{};
    KilnBuildApi build{};
    KilnBuildGrid grid{};
    Clock clock{3, 99, true};
    uintptr_t world = 0x100000;
    uint32_t state = KILN_SESSION_DEDICATED, generation = 7;
    bool tick = true, lifecycle = true, feature = true, running = true, budget = true;
    bool advance = false, replace_world = false, bump_generation = false, slow = false;
    uint32_t unloaded_batch = 0;
    KilnResult read_result = KILN_OK;
    uint32_t budget_cells = 0, read_calls = 0, charges = 0;
    std::map<Cell, KilnVoxel> cells;
    std::vector<Cell> visited;
    static Fixture* active;

    Fixture() {
        active = this;
        api.size = sizeof api;
        grid.size = sizeof grid;
        grid.cell_size = 0.5;
        grid.level = 6;
        grid.origin = {-10, 20, -5};
        grid.cells_max[0] = grid.cells_max[2] = 32;
        grid.cells_max[1] = 128;
        grid.tile_cells[0] = grid.tile_cells[1] = 16;
        grid.tiles[0] = grid.tiles[1] = 2;
        grid.block = 8;
        api.on_tick_thread = [] { return active->tick; };
        api.feature = [](KilnStr name) {
            return active->feature && std::string_view(name.ptr, name.len) == "build.read";
        };
        api.server_world = [] { return active->world; };
        api.session = [](KilnSessionInfo* out) -> KilnResult {
            out->state = active->state;
            out->generation = active->generation;
            out->lifecycle = active->lifecycle;
            out->worlds[KILN_WORLD_SERVER] = active->world;
            out->sessions[KILN_WORLD_SERVER] = active->clock.session;
            return KILN_OK;
        };
        api.tick_info = [](KilnTickInfo* out) -> KilnResult {
            out->step = active->clock.step;
            return KILN_OK;
        };
        build.header = {sizeof build, KILN_BUILD_VERSION};
        build.status = [](KilnBuildStatus* out) -> KilnResult {
            out->read = active->feature;
            out->world = active->running;
            return KILN_OK;
        };
        build.grid = [](KilnBuildGrid* out) -> KilnResult {
            *out = active->grid;
            return KILN_OK;
        };
        build.terrain_budget_reserve = [](uint32_t read, uint32_t write) -> KilnResult {
            if (!active->budget || write) return KILN_ERR_UNAVAILABLE;
            active->budget_cells += read;
            return KILN_OK;
        };
        build.terrain_budget_charge = [](double) { ++active->charges; };
        build.read = [](const int32_t lo[3], const uint32_t dims[3], KilnVoxel* out, size_t capacity) -> KilnResult {
            auto& f = *active;
            ++f.read_calls;
            if (f.slow) std::this_thread::sleep_for(std::chrono::milliseconds(3));
            if (f.advance) ++f.clock.step;
            if (f.replace_world) f.world += 0x10000;
            if (f.bump_generation) ++f.generation;
            size_t index = 0;
            for (uint32_t z = 0; z < dims[2]; ++z)
                for (uint32_t y = 0; y < dims[1]; ++y)
                    for (uint32_t x = 0; x < dims[0]; ++x) {
                        const Cell cell{lo[0] + static_cast<int32_t>(x), lo[1] + static_cast<int32_t>(y),
                                        lo[2] + static_cast<int32_t>(z)};
                        const auto at = f.cells.find(cell);
                        f.visited.push_back(cell);
                        if (index < capacity) out[index++] = at == f.cells.end() ? KILN_VOXEL_AIR : at->second;
                    }
            return f.read_calls == f.unloaded_batch ? KILN_ERR_UNAVAILABLE : f.read_result;
        };
    }

    VoxelPlacementAnswer run(VoxelPlacementBox box = {{-9, 21, -4}, {-8, 22, -3}, 0}) {
        const Clock stamp = clock;
        return check_placement_voxels(&api, &build, stamp, box);
    }
};
Fixture* Fixture::active;

void check(bool condition, const char* claim) {
    if (condition) return;
    std::fprintf(stderr, "%s\n", claim);
    std::exit(1);
}
}

int main() {
    {
        Fixture f;
        const auto r = f.run();
        check(r.status == VoxelPlacementStatus::Clear && r.cells == 8 && f.budget_cells == 8 && f.visited.size() == 8,
              "exact half-open box checks its eight cells; outside neighbor is excluded");
        check(f.visited.front() == Cell{2, 2, 2} && f.visited.back() == Cell{3, 3, 3}, "grid origin offset and x-fastest order");
    }
    {
        Fixture f;
        f.cells[{3, 3, 3}] = KILN_VOXEL_MAKE(129, 255);
        check(f.run().status == VoxelPlacementStatus::Blocked, "a solid voxel anywhere in the footprint blocks");
    }
    {
        Fixture f;
        for (auto value : {KILN_VOXEL_MAKE(1, 1), KILN_VOXEL_MAKE(138, 254), KILN_VOXEL_MAKE(0, 255)}) {
            f.cells[{3, 3, 3}] = value;
            check(f.run().status == VoxelPlacementStatus::Unresolved, "thin, shape-dependent and anomalous voxels do not prove clearance");
        }
    }
    {
        // The game paints the air next to a surface with the surface's material (docs/re/build.md).
        Fixture f;
        f.cells[{3, 3, 3}] = KILN_VOXEL_MAKE(138, 0);
        check(f.run().status == VoxelPlacementStatus::Clear, "a cell with fill 0 is air, whatever its material");
    }
    {
        Fixture f;
        f.read_result = KILN_ERR_UNAVAILABLE;
        check(f.run().status == VoxelPlacementStatus::Unresolved, "an unloaded batch refuses even when it filled air bytes");
    }
    {
        Fixture f;
        check(f.run({{-6.5, 23.5, -1.5}, {-5.5, 24.5, -0.5}, 0}).status == VoxelPlacementStatus::Clear &&
                  f.read_calls == 8 && f.visited.size() == 8,
              "native 8-cube boundaries split a box without dropping cells at corners");
    }
    {
        Fixture f;
        f.unloaded_batch = 8;
        const auto r = f.run({{-6.5, 23.5, -1.5}, {-5.5, 24.5, -0.5}, 0});
        check(r.status == VoxelPlacementStatus::Unresolved && r.cells == 7,
              "an unloaded final batch cannot inherit clearance from earlier loaded batches");
    }
    {
        Fixture f;
        f.cells[{4, 3, 3}] = KILN_VOXEL_MAKE(1, 255);
        const VoxelPlacementBox exact{{-9, 21, -4}, {-8, 22, -3}, 0};
        check(f.run(exact).status == VoxelPlacementStatus::Clear, "touching a cell boundary does not enter the next cell");
        VoxelPlacementBox beyond = exact;
        beyond.max.x = std::nextafter(exact.max.x, -7.0);
        check(f.run(beyond).status == VoxelPlacementStatus::Blocked, "even a narrow penetration includes the next cell");
    }
    {
        Fixture f;
        f.cells[{4, 3, 3}] = KILN_VOXEL_MAKE(1, 255);
        const KilnVec3 center{-8.5, 21.5, -3.5};
        const KilnVec3 exact_half{0.5, 0.5, 0.5};
        check(f.run(placement_voxel_box(center, exact_half, 0)).status == VoxelPlacementStatus::Clear,
              "an exact face on the cell boundary stays half-open");
        auto larger_half = exact_half;
        larger_half.x = std::nextafter(larger_half.x, 1.0);
        check(f.run(placement_voxel_box(center, larger_half, 0)).status == VoxelPlacementStatus::Blocked,
              "rounded center plus extent includes the touched cell");
    }
    {
        Fixture f;
        const VoxelPlacementBox outside{{-10.01, 20, -5}, {-9, 21, -4}, 0};
        const VoxelPlacementBox realm{{-9, 21, -4}, {-8, 22, -3}, 2};
        check(f.run(outside).status == VoxelPlacementStatus::Unresolved, "out-of-grid cells cannot look like air");
        check(f.run(realm).status == VoxelPlacementStatus::Unresolved && f.read_calls == 0, "another realm cannot use the default Build grid");
    }
    {
        Fixture f;
        f.advance = true;
        check(f.run().status == VoxelPlacementStatus::Unresolved, "advancing the step invalidates a completed read");
        f.advance = false;
        f.replace_world = true;
        check(f.run().status == VoxelPlacementStatus::Unresolved, "a world-pointer change invalidates the observation");
        f.replace_world = false;
        f.bump_generation = true;
        check(f.run().status == VoxelPlacementStatus::Unresolved, "pointer reuse after a lifecycle change invalidates the observation");
    }
    {
        Fixture f;
        f.running = false;
        check(f.run().status == VoxelPlacementStatus::Unresolved && f.read_calls == 0, "a world still loading is not eligible");
        f.running = true;
        f.build.header.size = offsetof(KilnBuildApi, terrain_budget_charge);
        check(f.run().status == VoxelPlacementStatus::Unresolved && f.read_calls == 0, "a short Build table cannot serve placement");
    }
    {
        Fixture f;
        f.budget = false;
        check(f.run().status == VoxelPlacementStatus::PendingBudget && f.read_calls == 0, "shared Build budget must admit the read");
        f.budget = true;
        f.slow = true;
        check(f.run().status == VoxelPlacementStatus::PendingBudget && f.read_calls == 1 && f.charges == 1,
              "a batch over the time limit prevents success and is charged");
    }
    std::puts("placement voxel volume: passed");
}
