// SPDX-License-Identifier: MIT
// gate: binder localCamera (reads the client world's ecs::VoxelGrid so that a follow camera stays out of rock: the
// client-owned kind localCamera's COLLISION_CLOSER leases, schema/registry/localCamera.json; DESIGN 8.1 G15)
// gate: raw-function calls build/VoxelGridRead and build/VoxelGridReady, resolved through kiln::gate::functions, at their addresses: their typed calls are bound to the server's tick thread, this is the client's render selection; build/voxel.base_size is a global float
//
// ecs::VoxelGrid of the client world holds the interface the game filled in: {wrapper, read, origin, ready, ...} (sigdb
// feature build.read, docs/re/build.md; native/services/build/voxel.cpp reads the server world's the same way, and
// client_build_cursor_voxel.cpp the client's). `ready` says whether the streaming tile under a point is loaded and `read`
// copies a box of cells. Both take the engine's own reader locks and allocate nothing, and `ready` is always asked first,
// so nothing is streamed in for a camera.
//
// They are called at their addresses, in a guard of our own: the typed calls belong to the server's tick thread, and this
// is the client's main thread, in the render selection, after the client world's jobs are done (as local.cpp's GetComponent).
#include "voxel_source.h"

#include <cmath>
#include <cstring>

#ifdef _WIN32
#include <windows.h>
#endif

#include "game_functions/build.g.h"

namespace kcam {
namespace gf = kiln::gate::functions;

namespace {

constexpr int32_t kVerticalCells = 8192;  // as kiln.build
constexpr int64_t kMaxField = 0x10000;

struct ReadRequest {
    uint16_t* data;
    uint64_t count;
    uint32_t dims[3];
    uint32_t level;
    int32_t origin[3];
    uint32_t pad;
};
// kiln-game-value: sigdb build/VoxelGridRead (its 48-byte request, shared with kiln.build)
static_assert(sizeof(ReadRequest) == 48, "the engine's voxel read request");
using ReadFn = bool (*)(const ReadRequest* request, void* wrapper);
using ReadyFn = bool (*)(void* wrapper, const float* point4);

// No object with a destructor in these frames, as __try requires. False: it faulted.
bool guarded_copy(void* dst, uintptr_t src, size_t n) {
    if (src <= 0x10000) return false;
#ifdef _WIN32
    __try {
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(dst, reinterpret_cast<const void*>(src), n);
    return true;
#endif
}
bool guarded_ready(uintptr_t fn, uintptr_t wrapper, const float* point4, bool* out) {
#ifdef _WIN32
    __try {
        *out = reinterpret_cast<ReadyFn>(fn)(reinterpret_cast<void*>(wrapper), point4);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    *out = reinterpret_cast<ReadyFn>(fn)(reinterpret_cast<void*>(wrapper), point4);
    return true;
#endif
}
bool guarded_read(uintptr_t fn, uintptr_t wrapper, const ReadRequest* request, bool* out) {
#ifdef _WIN32
    __try {
        *out = reinterpret_cast<ReadFn>(fn)(request, reinterpret_cast<void*>(wrapper));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    *out = reinterpret_cast<ReadFn>(fn)(request, reinterpret_cast<void*>(wrapper));
    return true;
#endif
}

class GameVoxels final : public VoxelSource {
public:
    bool setup(const KilnApi* api, void (*on_fault)(uint32_t), std::string* why) {
        api_ = api;
        on_fault_ = on_fault;
        const auto str = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
        for (const char* row : {"build.read", "singletons"})
            if (!api->feature(str(row))) return *why = std::string("the sigdb row ") + row + " is off on this game build", false;
        if (!api->singleton) return *why = "this Kiln core has no singleton lookup", false;
        read_ = gf::build::voxelGridRead::address();
        ready_ = gf::build::voxelGridReady::address();
        if (!read_ || !ready_) return *why = "symbols build/VoxelGridRead and build/VoxelGridReady: not resolved on this game build", false;
        const struct {
            const char* name;
            int64_t* out;
            int64_t max;
        } constants[] = {{"build/grid.interface", &grid_, kMaxField},          {"build/wrapper.world", &world_, kMaxField},
                         {"build/voxel.level", &level_, 12},                   {"build/world.initialized", &initialized_, kMaxField},
                         {"build/world.store", &store_, kMaxField},            {"build/store.unavailable", &unavailable_, kMaxField},
                         {"build/world.origin", &origin_, kMaxField},          {"build/world.levels", &levels_, kMaxField},
                         {"build/level.stride", &stride_, kMaxField}};
        for (const auto& c : constants)
            if (api->constant(str(c.name), c.out) != KILN_OK || *c.out < 0 || *c.out >= c.max)
                return *why = std::string("constant ") + c.name + ": not usable on this game build", false;
        uintptr_t at = 0;
        float base = 0;
        if (api->symbol(str("build/voxel.base_size"), &at) != KILN_OK || !guarded_copy(&base, at, sizeof base) || !(base > 0 && base < 1024))
            return *why = "symbol build/voxel.base_size: not usable on this game build", false;
        cell_ = static_cast<double>(base) / static_cast<double>(1u << level_);
        if (!(cell_ > 0.01 && cell_ < 64)) return *why = "the size of a cell looks wrong on this game build", false;
        return true;
    }

    bool geometry(uint32_t epoch, VoxelGeometry* out) override {
        if (!epoch || faulted_ == epoch) return false;
        wrapper_ = 0;
        const uintptr_t w = api_->world(KILN_WORLD_CLIENT);
        const uintptr_t grid = w ? api_->singleton(w, KilnStr{"ecs::VoxelGrid", 14}) : 0;
        if (!grid) return false;
        uint64_t iface[4] = {};
        if (!guarded_copy(iface, grid + static_cast<uintptr_t>(grid_), sizeof iface)) return false;
        const uintptr_t wrapper = static_cast<uintptr_t>(iface[0]);
        if (!wrapper || static_cast<uintptr_t>(iface[1]) != read_ || static_cast<uintptr_t>(iface[3]) != ready_) return false;
        uintptr_t voxels = 0, store = 0;
        uint32_t initialized = 0, level[4] = {};  // cells of a tile along x and z, tiles along x and z
        uint8_t unavailable = 1;
        float origin[3] = {};
        if (!guarded_copy(&voxels, wrapper + static_cast<uintptr_t>(world_), sizeof voxels) ||
            !guarded_copy(&initialized, voxels + static_cast<uintptr_t>(initialized_), sizeof initialized) || !initialized ||
            !guarded_copy(&store, voxels + static_cast<uintptr_t>(store_), sizeof store) ||
            !guarded_copy(&unavailable, store + static_cast<uintptr_t>(unavailable_), sizeof unavailable) || unavailable ||
            !guarded_copy(origin, voxels + static_cast<uintptr_t>(origin_), sizeof origin) ||
            !guarded_copy(level, voxels + static_cast<uintptr_t>(levels_ + level_ * stride_), sizeof level))
            return false;
        for (int i = 0; i < 2; ++i)
            if (level[i] < 8 || level[i] % 8 || level[i] > 65536 || !level[2 + i] || level[2 + i] > 65536 ||
                static_cast<uint64_t>(level[i]) * level[2 + i] > (uint64_t(1) << 24))
                return false;
        for (int a = 0; a < 3; ++a) {
            if (!std::isfinite(origin[a])) return false;
            geo_.origin[a] = origin[a];
        }
        tile_[0] = static_cast<int32_t>(level[0]), tile_[1] = static_cast<int32_t>(level[1]);
        geo_.cell = cell_;
        geo_.cells[0] = static_cast<int32_t>(level[0] * level[2]), geo_.cells[1] = kVerticalCells, geo_.cells[2] = static_cast<int32_t>(level[1] * level[3]);
        wrapper_ = wrapper;
        *out = geo_;
        return true;
    }

    bool read(uint32_t epoch, const int32_t cell[3], uint16_t out[kBlockCellCount]) override {
        if (!wrapper_ || faulted_ == epoch) return false;
        // tiles are whole blocks, so a block is in one tile: its middle is asked
        const int32_t tx = cell[0] / tile_[0], tz = cell[2] / tile_[1];
        alignas(16) const float middle[4] = {static_cast<float>(geo_.origin[0] + (tx + 0.5) * tile_[0] * geo_.cell),
                                             static_cast<float>(geo_.origin[1] + (cell[1] + 0.5) * geo_.cell),
                                             static_cast<float>(geo_.origin[2] + (tz + 0.5) * tile_[1] * geo_.cell), 0.0f};
        bool ready = false, ok = false;
        if (!guarded_ready(ready_, wrapper_, middle, &ready)) return fault(epoch);
        if (!ready) return false;
        const ReadRequest request{out, kBlockCellCount, {8, 8, 8}, static_cast<uint32_t>(level_), {cell[0], cell[1], cell[2]}, 0};
        if (!guarded_read(read_, wrapper_, &request, &ok)) return fault(epoch);
        return ok;
    }

private:
    bool fault(uint32_t epoch) {
        faulted_ = epoch;
        if (on_fault_) on_fault_(epoch);
        return false;
    }

    const KilnApi* api_ = nullptr;
    void (*on_fault_)(uint32_t) = nullptr;
    uintptr_t read_ = 0, ready_ = 0, wrapper_ = 0;
    int64_t grid_ = 0, world_ = 0, level_ = 0, initialized_ = 0, store_ = 0, unavailable_ = 0, origin_ = 0, levels_ = 0, stride_ = 0;
    double cell_ = 0;
    VoxelGeometry geo_{};
    int32_t tile_[2] = {0, 0};
    uint32_t faulted_ = 0;  // the world it faulted in
};

}  // namespace

VoxelSource* game_voxels(const KilnApi* api, void (*on_fault)(uint32_t epoch), std::string* why) {
    static GameVoxels voxels;
    return voxels.setup(api, on_fault, why) ? &voxels : nullptr;
}

}  // namespace kcam
