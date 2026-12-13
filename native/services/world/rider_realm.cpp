// SPDX-License-Identifier: MIT
// gate: binder rider_realm (verified world registry and stock geometry reads)
#include "../../core/src/entity_stamp.h"
#include "../../core/src/services/rider_realm.h"
#include "rider_realm_book.h"
#include "wraps.h"

namespace kw::rider_realm {
namespace {

Book<kiln::entitystamp::kMaxPlayerId> book;
const KilnWindowClockApiV1* window_clock{};
int64_t grid_realms{}, grid_count{}, realm_stride{}, collider_physics{}, world_thread_grid{};
int64_t actor_contract{}, movement_contract{};
bool enabled{};
bool (*lab_player)(const KilnAttachmentKey&){};  // set only by the lab drill (rider_recovery.cpp)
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
        !read(grid + grid_realms, table) || !table || !read(grid + grid_count, count) ||
        count <= static_cast<uint64_t>(world_thread_grid) || count > 256)
        return false;
    for (uint64_t i = 0; i < count; ++i) {
        uintptr_t backing{};
        if (!read(table + i * realm_stride, backing) || backing != grid) return false;
    }
    return true;
}

// The core clears live world pointers immediately when its tick hook faults, even if Post/STOPPING cannot run.
bool server_live(uint64_t world, uint64_t step) {
    KilnSessionInfo live{};
    live.size = sizeof live;
    return g_api->session(&live) == KILN_OK && live.worlds[KILN_WORLD_SERVER] &&
           live.steps[KILN_WORLD_SERVER] == step && game_world_session(KILN_WORLD_SERVER) == world;
}

bool KILN_CALL resolve(const KilnAttachmentKey* rider, uint32_t* realm) {
    if (!enabled || !rider || !realm || !book.player(*rider) || !g_api->on_tick_thread() ||
        t_in_program || game_in_slice()) return false;
    KilnWindowStateV1 window{};
    if (window_clock->get(&window) != KILN_OK || window.phase != KILN_WINDOW_PRE ||
        (!book.frame(rider->world, window.step) && !server_live(rider->world, window.step)))
        return false;

    // A failed refresh must also withdraw a proof issued earlier in this Pre.
    book.invalidate(rider->entity);
    const auto* attachments = static_cast<const KilnAttachmentsApi*>(
        g_api->service(kstr(KILN_ATTACHMENTS_SERVICE), KILN_ATTACHMENTS_VERSION));
    KilnAttachmentKey observed{};
    const KilnResult opened = attachments && attachments->header.size >= sizeof(*attachments) && attachments->open
                                  ? attachments->open(g_owner, rider->entity, &observed) : KILN_ERR_UNAVAILABLE;
    if (!identity(opened, observed, *rider, [&] { return lab_player && lab_player(*rider); })) return false;
    uint32_t bytes{};
    if (!component(rider->entity, collider, &bytes) || !bytes ||
        !component(rider->entity, movement, &bytes) || !bytes || !shared_geometry(g_api->server_world()))
        return false;

    if (programs_world != rider->world) {
        if (!contract("resolve_actor_collider", static_cast<uint32_t>(actor_contract)) || !contract("movement_collider", static_cast<uint32_t>(movement_contract)))
            return false;
        programs_world = rider->world;
    }
    const auto index = static_cast<uint32_t>(world_thread_grid);
    if (!book.ensure(rider->world, window.step, window.phase) ||
        !book.publish(*rider, index, window.step, window.phase)) return false;
    *realm = index;
    return true;
}

bool KILN_CALL current(const KilnAttachmentKey* rider, uint32_t realm, uint64_t native_step) {
    return rider && book.current(*rider, realm, native_step, &server_live);
}

void KILN_CALL post(const KilnTickInfo*, void*) { book.stop(); }

const KilnRiderRealmApi api{{sizeof(KilnRiderRealmApi), KILN_RIDER_REALM_VERSION}, &resolve, &current};

}

void init() {
    KilnBuildInfo build{};
    build.size = sizeof(build);
    if (g_api->build_info(&build) != KILN_OK || build.side != KILN_SIDE_SERVER || !build.verified ||
        !F.entities || !g_api->feature(kstr("qualified/world.rider_realm")))
        return;
    window_clock = static_cast<const KilnWindowClockApiV1*>(g_api->service(kstr(KILN_WINDOW_CLOCK_SERVICE),
                                                                           KILN_WINDOW_CLOCK_VERSION));
    if (!window_clock || window_clock->header.size < sizeof *window_clock || !window_clock->get) return;
    if (g_api->constant(kstr("queries/grid.realms"), &grid_realms) != KILN_OK ||
        g_api->constant(kstr("queries/grid.realm_count"), &grid_count) != KILN_OK ||
        g_api->constant(kstr("queries/realm.stride"), &realm_stride) != KILN_OK ||
        g_api->constant(kstr("riderRealm/collider.physics"), &collider_physics) != KILN_OK ||
        g_api->constant(kstr("riderRealm/queries.world_thread_realm"), &world_thread_grid) != KILN_OK ||
        g_api->constant(kstr("riderRealm/actor.contract"), &actor_contract) != KILN_OK ||
        g_api->constant(kstr("riderRealm/movement.contract"), &movement_contract) != KILN_OK)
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
    if (world && tick && tick->step) book.ensure(world, tick->step, KILN_WINDOW_PRE);
    else book.stop();
}

void stopping() {
    programs_world = 0;
    book.stop();
}

// Lab drill only: the rider's player identity while kiln.attachments is held by the entity lifetime hold.
void set_lab_player(bool (*check)(const KilnAttachmentKey&)) { lab_player = check; }

}
