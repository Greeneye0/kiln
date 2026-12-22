// SPDX-License-Identifier: MIT
#include "placement_voxels.h"

#include "internal.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <optional>

namespace kq {
namespace {

constexpr int32_t block_edge = 8;  // the verified Build voxel block
constexpr uint32_t max_cells = 4096;
constexpr double max_extent = 16.0;
constexpr auto max_time = std::chrono::milliseconds(2); // the Build terrain-read time budget
constexpr KilnVoxel unread_voxel = 0xffff;

using Timer = std::chrono::steady_clock;

struct Stamp {
    uintptr_t world;
    uint32_t generation;

    bool operator==(const Stamp&) const = default;
};

std::optional<Stamp> current(const KilnApi& api, const Clock& expected) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    KilnTickInfo tick{};
    if (!expected.world || !expected.session || !expected.step ||
        api.session(&session) != KILN_OK || !session.lifecycle ||
        (session.state != KILN_SESSION_HOST && session.state != KILN_SESSION_DEDICATED) ||
        session.sessions[KILN_WORLD_SERVER] != expected.session ||
        !session.worlds[KILN_WORLD_SERVER] || api.server_world() != session.worlds[KILN_WORLD_SERVER] ||
        api.tick_info(&tick) != KILN_OK || tick.step != expected.step)
        return std::nullopt;
    return Stamp{session.worlds[KILN_WORLD_SERVER], session.generation};
}

struct Cells {
    int32_t low[3], end[3];
};

enum class Bounds { Ok, Grid, Outside, Limit };

Bounds cell_bounds(const KilnBuildGrid& grid, const VoxelPlacementBox& body, Cells& cells) {
    if (grid.size < sizeof grid || grid.level != 6 || grid.cell_size != 0.5 || grid.block != block_edge ||
        !grid.tile_cells[0] || !grid.tile_cells[1] || !grid.tiles[0] || !grid.tiles[1] ||
        uint64_t{grid.tile_cells[0]} * grid.tiles[0] != static_cast<uint64_t>(grid.cells_max[0]) ||
        uint64_t{grid.tile_cells[1]} * grid.tiles[1] != static_cast<uint64_t>(grid.cells_max[2]))
        return Bounds::Grid;
    const double origin[3]{grid.origin.x, grid.origin.y, grid.origin.z};
    const double low[3]{body.min.x, body.min.y, body.min.z};
    const double end[3]{body.max.x, body.max.y, body.max.z};
    uint32_t count = 1;
    for (int i = 0; i < 3; ++i) {
        // The verified Build grid is a 0.5 m lattice. Keep its transform exactly representable at cell boundaries.
        if (!std::isfinite(origin[i]) || std::abs(origin[i]) > (1 << 24) ||
            std::floor(origin[i] * 2) != origin[i] * 2 ||
            grid.cells_min[i] != 0 || grid.cells_max[i] <= 0 || grid.cells_max[i] > (1 << 24))
            return Bounds::Grid;
        if (!std::isfinite(low[i]) || !std::isfinite(end[i]) || low[i] >= end[i] ||
            low[i] < origin[i] || end[i] > origin[i] + grid.cells_max[i] * 0.5)
            return Bounds::Outside;
        if (end[i] - low[i] > max_extent) return Bounds::Limit;
        auto low_cell = static_cast<int32_t>(std::floor((low[i] - origin[i]) * 2));
        auto end_cell = static_cast<int32_t>(std::ceil((end[i] - origin[i]) * 2));
        // A rounded subtraction must never drop a touched cell. Check the boundaries in world metres as well.
        if (low[i] < origin[i] + low_cell * 0.5) --low_cell;
        if (end[i] > origin[i] + end_cell * 0.5) ++end_cell;
        if (low_cell < grid.cells_min[i] || end_cell > grid.cells_max[i] || low_cell >= end_cell) return Bounds::Outside;
        const auto length = static_cast<uint32_t>(end_cell - low_cell);
        if (length > max_cells / count) return Bounds::Limit;
        count *= length;
        cells.low[i] = low_cell;
        cells.end[i] = end_cell;
    }
    return Bounds::Ok;
}

int32_t block_end(int32_t current, int32_t end) {
    return std::min(((current / block_edge) + 1) * block_edge, end);
}

double outer_face(double center, double offset) {
    const double face = center + offset;
    const double applied_offset = face - center;
    // TwoSum recovers the sign of the rounding error while preserving exact half-open boundaries.
    const double error = (center - (face - applied_offset)) + (offset - applied_offset);
    if ((offset > 0 && error > 0) || (offset < 0 && error < 0))
        return std::nextafter(face, offset > 0 ? HUGE_VAL : -HUGE_VAL);
    return face;
}

}  // namespace

VoxelPlacementBox placement_voxel_box(KilnVec3 c, KilnVec3 h, uint32_t realm) {
    return {{outer_face(c.x, -h.x), outer_face(c.y, -h.y), outer_face(c.z, -h.z)},
            {outer_face(c.x, h.x), outer_face(c.y, h.y), outer_face(c.z, h.z)}, realm};
}

VoxelPlacementAnswer check_placement_voxels(const KilnApi* api, const KilnBuildApi* build, const Clock& expected,
                                           const VoxelPlacementBox& box) {
    using Status = VoxelPlacementStatus;
    if (box.realm != 0) return {Status::Unresolved, "VoxelRealmUnavailable", 0};
    if (!api || api->size < offsetof(KilnApi, session) + sizeof(api->session) ||
        !api->on_tick_thread || !api->on_tick_thread() || !api->session || !api->tick_info || !api->server_world)
        return {Status::Unresolved, "VoxelWorldNotReady", 0};
    if (!api->feature || !api->feature(KilnStr{"build.read", sizeof("build.read") - 1}) ||
        !build || build->header.version < KILN_BUILD_VERSION ||
        build->header.size < offsetof(KilnBuildApi, terrain_budget_charge) + sizeof(build->terrain_budget_charge) ||
        !build->status || !build->grid || !build->read || !build->terrain_budget_reserve || !build->terrain_budget_charge)
        return {Status::Unresolved, "VoxelVolumeUnavailable", 0};

    const auto start = Timer::now();
    const auto stamp = current(*api, expected);
    if (!stamp) return {Status::Unresolved, "VoxelWorldNotReady", 0};
    KilnBuildStatus status{};
    status.size = sizeof status;
    if (build->status(&status) != KILN_OK || status.read != 1 || status.world != 1)
        return {Status::Unresolved, "VoxelWorldNotReady", 0};
    KilnBuildGrid grid{};
    grid.size = sizeof grid;
    if (build->grid(&grid) != KILN_OK) return {Status::Unresolved, "VoxelGridUnavailable", 0};

    Cells cells{};
    switch (cell_bounds(grid, box, cells)) {
        case Bounds::Grid: return {Status::Unresolved, "VoxelGridUnavailable", 0};
        case Bounds::Outside: return {Status::Unresolved, "VoxelVolumeOutOfGrid", 0};
        case Bounds::Limit: return {Status::Unresolved, "VoxelVolumeLimit", 0};
        case Bounds::Ok: break;
    }

    uint32_t seen = 0;
    std::array<KilnVoxel, block_edge * block_edge * block_edge> raw;
    for (int32_t z = cells.low[2]; z < cells.end[2]; z = block_end(z, cells.end[2]))
        for (int32_t y = cells.low[1]; y < cells.end[1]; y = block_end(y, cells.end[1]))
            for (int32_t x = cells.low[0]; x < cells.end[0]; x = block_end(x, cells.end[0])) {
                if (current(*api, expected) != stamp) return {Status::Unresolved, "VoxelWorldChanged", seen};
                const int32_t low[3]{x, y, z};
                const uint32_t dims[3]{static_cast<uint32_t>(block_end(x, cells.end[0]) - x),
                                       static_cast<uint32_t>(block_end(y, cells.end[1]) - y),
                                       static_cast<uint32_t>(block_end(z, cells.end[2]) - z)};
                const uint32_t count = dims[0] * dims[1] * dims[2];
                if (Timer::now() - start >= max_time || build->terrain_budget_reserve(count, 0) != KILN_OK)
                    return {Status::PendingBudget, "VoxelVolumeBudget", seen};

                std::fill_n(raw.begin(), count, unread_voxel);
                const auto before = Timer::now();
                const auto rc = build->read(low, dims, raw.data(), count);
                const auto elapsed = Timer::now() - before;
                build->terrain_budget_charge(std::chrono::duration<double, std::milli>(elapsed).count());

                if (current(*api, expected) != stamp) return {Status::Unresolved, "VoxelWorldChanged", seen};
                if (rc == KILN_ERR_UNAVAILABLE) return {Status::Unresolved, "VoxelVolumeNotLoaded", seen};
                if (rc != KILN_OK) return {Status::Unresolved, "VoxelVolumeReadFailed", seen};
                seen += count;
                if (Timer::now() - start >= max_time) return {Status::PendingBudget, "VoxelVolumeBudget", seen};

                bool uncertain = false;
                for (uint32_t i = 0; i < count; ++i) {
                    // Fill 0 is air whatever its material: the game paints the air next to a surface with that
                    // surface's material (docs/re/build.md).
                    if (raw[i] == KILN_VOXEL_AIR || !KILN_VOXEL_FILL(raw[i])) continue;
                    if (raw[i] != unread_voxel && KILN_VOXEL_MATERIAL(raw[i]) && KILN_VOXEL_FILL(raw[i]) == 255)
                        return {Status::Blocked, "VoxelVolumeOccupied", seen};
                    uncertain = true;
                }
                if (uncertain) return {Status::Unresolved, "VoxelVolumeUncertain", seen};
            }
    if (Timer::now() - start >= max_time) return {Status::PendingBudget, "VoxelVolumeBudget", seen};
    return {Status::Clear, nullptr, seen};
}

}  // namespace kq
