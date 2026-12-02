// SPDX-License-Identifier: MIT
#include "internal.h"
#include "seh.h"

#include <windows.h>

#include <array>
#include <cstring>

namespace kq {
namespace {

constexpr char kExe[] = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605";
constexpr unsigned kServer = KILN_WORLD_SERVER;
constexpr uintptr_t kStorageWorkers = 0x528, kWorkerCount = 0x530;
constexpr uintptr_t kWorkerScene = 0xa8;

KilnStr ks(const char* s) { return {s, std::strlen(s)}; }

struct Profile {
    uintptr_t storage = 0;
    uintptr_t grid_interface = 0;
    uintptr_t grid_ready = 0;
    uintptr_t grid_read = 0;
};

bool offset(const char* name, uintptr_t* out) {
    int64_t value = -1;
    if (g_api->constant(ks(name), &value) != KILN_OK || value < 0 || value > 0x2000000) return false;
    *out = static_cast<uintptr_t>(value);
    return true;
}

Profile resolve_profile() {
    KilnBuildInfo build{};
    build.size = sizeof build;
    Profile p{};
    if (g_api->build_info(&build) != KILN_OK || build.side != KILN_SIDE_SERVER || !build.verified ||
        !build.hooks_enabled || std::strcmp(build.exe_sha256, kExe) != 0 ||
        !offset("world.storage", &p.storage) || !p.storage ||
        !offset("build/grid.interface", &p.grid_interface) ||
        g_api->symbol(ks("build/VoxelGridReady"), &p.grid_ready) != KILN_OK || !p.grid_ready ||
        g_api->symbol(ks("build/VoxelGridRead"), &p.grid_read) != KILN_OK || !p.grid_read)
        return {};
    return p;
}

bool clock_matches(const Clock& expected) {
    const Clock current = now();
    return residency::matches(expected, current) && world_ready(current);
}

bool address_ok(uintptr_t p) { return p >= 0x10000 && p <= 0x00007fffffffffffull; }

template<class T>
bool read(uintptr_t base, uintptr_t delta, T* out) {
    return address_ok(base) && address_ok(base + delta) && seh_copy(base + delta, out, sizeof *out);
}

// Captured by the stock ProgramRunner when it builds Job+0x40/0x48. The worker record's
// Storage field is set by the engine before the dimensions and ref to its live scene mask.
struct Scene {
    uint32_t x, z;
    uintptr_t bits;
    bool operator==(const Scene&) const = default;
};

bool scene_now(uintptr_t storage, Scene* scene) {
    uintptr_t workers = 0, record_storage = 0;
    uint64_t count = 0;
    return read(storage, kStorageWorkers, &workers) && read(storage, kWorkerCount, &count) &&
           count && count <= 128 && read(workers, 0, &record_storage) && record_storage == storage &&
           read(workers, kWorkerScene, scene) && scene->x == residency::kSceneAxis &&
           scene->z == residency::kSceneAxis && address_ok(scene->bits);
}

bool scene_loaded(const Scene& scene, const residency::Cells& covered) {
    return residency::every(covered, [&](uint32_t tile) {
        uint64_t word = 0;
        return read(scene.bits, (tile / 64) * sizeof word, &word) && (word & (1ull << (tile % 64))) != 0;
    });
}

// Stock 0x57c910 accepts a read while the write/pending-write bits are clear, and releases
// via one atomic decrement. A placement check makes one CAS attempt and never waits on streaming.
bool try_read_lock(uintptr_t address) {
    if (!address_ok(address) || address % alignof(LONG)) return false;
    auto* lock = reinterpret_cast<volatile LONG*>(address);
    __try {
        const LONG value = *lock;
        return value >= 0 && value < 0xffff && InterlockedCompareExchange(lock, value + 1, value) == value;
    } __except (1) {
        return false;
    }
}

bool release_read(uintptr_t address) {
    __try {
        InterlockedDecrement(reinterpret_cast<volatile LONG*>(address));
        return true;
    } __except (1) {
        return false;
    }
}

bool resource_loaded(uintptr_t resources, uint32_t handle) {
    uintptr_t blocks = 0, records = 0;
    uint64_t count = 0, shift = 0, mask = 0, slots = 0;
    if (!handle || !read(resources, 0x190, &blocks) || !read(resources, 0x198, &count) ||
        !read(resources, 0x1b8, &shift) || !read(resources, 0x1c8, &mask) ||
        !shift || shift >= 24 || count > (1u << 16) || mask != ((1ull << shift) - 1)) return false;
    const uint64_t index = handle & 0xffffff;
    const uint64_t block = index >> shift;
    const uint64_t slot = index & mask;
    if (block >= count || !read(blocks, block * 64 + 8, &records) ||
        !read(blocks, block * 64 + 0x10, &slots) || slot >= slots || slots > (1ull << shift) ||
        !address_ok(records)) return false;
    const uintptr_t record = records + slot * 80;
    const uintptr_t lock = record + 0x4c;
    if (!try_read_lock(lock)) return false;
    uint32_t generation = 0, state = 0;
    const bool loaded = read(record, 0, &generation) && (generation & 0x7fffffffu) == (handle >> 24) &&
                        read(record, 0x48, &state) && state == 2;
    return release_read(lock) && loaded;
}

// Same root resource and level-6 tile table that the first native MovementCollider readiness check uses.
bool terrain_loaded(uintptr_t owner, const residency::Cells& cells) {
    const uintptr_t lock = owner + 0x174;
    if (!address_ok(owner) || !try_read_lock(lock)) return false;
    uint32_t initialized = 0, global = 0;
    uintptr_t store = 0, resources = 0, tiles = 0;
    uint8_t unavailable = 0;
    std::array<float, 3> origin{};
    std::array<uint32_t, 4> dimensions{};
    const bool shaped =
        read(owner, 0x14, &initialized) && initialized != 0 &&
        read(owner, 0x1a34, &global) && read(owner, 0x160, &resources) && address_ok(resources) &&
        read(owner, 0x1220, &store) && read(store, 0x2c3, &unavailable) && !unavailable &&
        read(owner, 0x30, &origin) && origin == std::array<float, 3>{0, 0, 0} &&
        read(owner, 0x130, &dimensions) &&
        dimensions == std::array<uint32_t, 4>{256, 256, residency::kTerrainAxis, residency::kTerrainAxis} &&
        read(owner, 0x148, &tiles) && address_ok(tiles);
    const bool loaded = shaped && (!global || resource_loaded(resources, global)) &&
        residency::every(cells, [&](uint32_t tile) {
            uint32_t handle = 0;
            return read(tiles, tile * sizeof handle, &handle) && resource_loaded(resources, handle);
        });
    return release_read(lock) && loaded;
}

uintptr_t terrain_owner(uintptr_t world, const Profile& profile) {
    std::array<uintptr_t, 4> interface{};
    const uintptr_t voxel_grid = g_api->singleton(world, ks("ecs::VoxelGrid"));
    uintptr_t owner = 0;
    if (!read(voxel_grid, profile.grid_interface, &interface) ||
        interface[1] != profile.grid_read || interface[3] != profile.grid_ready ||
        !read(interface[0], 8, &owner) || !address_ok(owner))
        return 0;
    return owner;
}
}  // namespace

bool check_collider_residency(const Clock& expected, uint32_t realm, const KilnVec3& center, const KilnVec3& half_extent) {
    residency::Coverage covered{};
    if (realm != 0 || !residency::coverage(center, half_extent, &covered) ||
        !g_api->on_tick_thread() || in_program() || !clock_matches(expected))
        return false;
    static const Profile profile = resolve_profile();
    if (!profile.storage) return false;
    const uintptr_t world = g_api->server_world();
    Scene start{}, finish{};
    if (!address_ok(world) || !scene_now(world + profile.storage, &start) || !scene_loaded(start, covered.scene))
        return false;
    const uintptr_t terrain = terrain_owner(world, profile);
    return terrain_loaded(terrain, covered.terrain) && g_api->server_world() == world && clock_matches(expected) &&
           terrain_owner(world, profile) == terrain && scene_now(world + profile.storage, &finish) &&
           start == finish && scene_loaded(finish, covered.scene);
}
}  // namespace kq
