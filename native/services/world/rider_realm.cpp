// SPDX-License-Identifier: MIT
#include "../../core/src/entity_stamp.h"
#include "../../core/src/services/rider_realm.h"
#include "rider_realm_book.h"
#include "wraps.h"

namespace kw::rider_realm {
namespace {

constexpr std::string_view qualified_server = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605";
constexpr uint32_t actor_contract = 0x1e83c1df, movement_contract = 0x919cf345;
// The world's own movement_collider job uses the world-thread cache slot. Actor collision workers use other
// cache slots, but all of them must point at this very VoxelGrid. See docs/re/rider-realm.md.
constexpr uint32_t world_thread_grid = 0;
constexpr uintptr_t collider_physics = 0x1a0;

Book<kiln::entitystamp::kMaxPlayerId> book;
int64_t grid_realms{}, grid_count{}, realm_stride{};
bool enabled{};
uint64_t programs_world{};
uint32_t collider{}, movement{};

template <typename T> bool read(uintptr_t addr, T& out) {
    return addr > 0x10000 && seh_copy(&out, reinterpret_cast<const void*>(addr), sizeof(out));
}

bool contract(std::string_view program, uint32_t expected) {
    const auto index = game_program_find(KILN_WORLD_SERVER, kstr(program));
    if (index < 0) return false;
    uint32_t hash{}, size{};
    auto rc = game_program_contract(KILN_WORLD_SERVER, index, &hash, nullptr, 0, &size);
    return (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) && hash == expected;
}

bool shared_geometry(uintptr_t world) {
    const auto grid = g_api->singleton(world, kstr("ecs::VoxelGrid"));
    const auto system = g_api->singleton(world, kstr("ecs::ColliderSystem"));
    uintptr_t table{}, physics{};
    uint64_t count{};
    if (!grid || !system || !read(system + collider_physics, physics) || !physics ||
        !read(grid + grid_realms, table) || !table || !read(grid + grid_count, count) || !count || count > 256)
        return false;
    for (uint64_t i = 0; i < count; ++i) {
        uintptr_t backing{};
        if (!read(table + i * realm_stride, backing) || backing != grid) return false;
    }
    return true;
}

bool KILN_CALL resolve(const KilnAttachmentKey* rider, uint32_t* realm) {
    if (!enabled || !rider || !realm || !book.player(*rider) || !g_api->on_tick_thread() ||
        t_in_program || game_in_slice()) return false;
    KilnTickInfo tick{};
    if (g_api->tick_info(&tick) != KILN_OK || tick.world_kind != KILN_WORLD_SERVER ||
        !book.frame(rider->world, tick.step)) return false;
    book.invalidate(rider->entity);

    const auto* attachments = static_cast<const KilnAttachmentsApi*>(
        g_api->service(kstr(KILN_ATTACHMENTS_SERVICE), KILN_ATTACHMENTS_VERSION));
    KilnAttachmentKey observed{};
    if (!attachments || attachments->header.size < sizeof(*attachments) || !attachments->open ||
        attachments->open(g_owner, rider->entity, &observed) != KILN_OK || observed.entity != rider->entity ||
        observed.generation != rider->generation || observed.world != rider->world ||
        observed.player_session != rider->player_session) return false;
    uint32_t bytes{};
    if (!component(rider->entity, collider, &bytes) || !bytes ||
        !component(rider->entity, movement, &bytes) || !bytes || !shared_geometry(g_api->server_world()))
        return false;

    if (programs_world != rider->world) {
        if (!contract("resolve_actor_collider", actor_contract) || !contract("movement_collider", movement_contract))
            return false;
        programs_world = rider->world;
    }
    if (!book.publish(*rider, world_thread_grid, tick.step)) return false;
    *realm = world_thread_grid;
    return true;
}

bool KILN_CALL current(const KilnAttachmentKey* rider, uint32_t realm, uint64_t native_step) {
    return rider && book.current(*rider, realm, native_step);
}

void KILN_CALL post(const KilnTickInfo*, void*) { book.stop(); }

const KilnRiderRealmApi api{{sizeof(KilnRiderRealmApi), KILN_RIDER_REALM_VERSION}, &resolve, &current};

}

void init() {
    KilnBuildInfo build{};
    build.size = sizeof(build);
    if (g_api->build_info(&build) != KILN_OK || build.side != KILN_SIDE_SERVER || !build.verified ||
        build.exe_sha256 != qualified_server || !F.entities || !g_api->feature(kstr("world.lifecycle")) ||
        !g_api->feature(kstr("tick.wait_jobs")) || !g_api->feature(kstr("queries.voxel_ray")))
        return;
    if (g_api->constant(kstr("queries/grid.realms"), &grid_realms) != KILN_OK || grid_realms != 0x1bf8 ||
        g_api->constant(kstr("queries/grid.realm_count"), &grid_count) != KILN_OK || grid_count != 0x1c00 ||
        g_api->constant(kstr("queries/realm.stride"), &realm_stride) != KILN_OK || realm_stride != 0x3870)
        return;
    collider = component_hash("Collider");
    movement = component_hash("MovementCollider");
    KilnHandle hook{};
    if (g_api->subscribe_tick(g_owner, KILN_TICK_POST, &post, nullptr, &hook) != KILN_OK) return;
    enabled = g_api->register_service(g_owner, kstr(KILN_RIDER_REALM_SERVICE), &api) == KILN_OK;
}

void pre(const KilnTickInfo* tick) {
    if (!enabled) return;
    const uint64_t world = game_world_session(KILN_WORLD_SERVER);
    if (world && tick) book.begin(world, tick->step);
    else book.stop();
}

void stopping() { book.stop(); }

}
