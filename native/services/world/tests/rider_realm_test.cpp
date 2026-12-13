// SPDX-License-Identifier: MIT
#include "../../../core/src/services/rider_realm.h"
#include "../rider_realm_book.h"
#include "../world_internal.h"
#include "../wraps.h"

#include <cassert>
#include <cstdio>
#include <cstring>
#include <string_view>

namespace kw::rider_realm {
void init();
void pre(const KilnTickInfo* tick);
void stopping();
}

namespace {

const KilnRiderRealmApi* realm_api = nullptr;
KilnTickFn post_cb = nullptr;
void* post_user = nullptr;

KilnWindowStateV1 fake_window{};
uint64_t fake_world_session = 54;
uint64_t fake_step = 918;
uintptr_t fake_server_world = 0x20000;
bool fake_on_tick = true;
bool fake_in_slice = false, fake_contracts_ok = true;
KilnAttachmentKey fake_open_key{};
KilnResult fake_open_rc = KILN_OK;

struct FakeGrid {
    uintptr_t table;
    uint64_t count;
};
uintptr_t fake_realm_backing[2]{};
FakeGrid fake_grid{};
uintptr_t fake_system_physics = 0x30000;
uint32_t fake_component_word = 1;

KilnResult KILN_CALL fake_window_get(KilnWindowStateV1* out) {
    *out = fake_window;
    return KILN_OK;
}
const KilnWindowClockApiV1 fake_window_clock{{sizeof(KilnWindowClockApiV1), KILN_WINDOW_CLOCK_VERSION},
                                             &fake_window_get};

KilnResult KILN_CALL fake_attachments_open(KilnOwner, KilnEntity entity, KilnAttachmentKey* out) {
    if (fake_open_rc != KILN_OK) return fake_open_rc;
    if (fake_open_key.entity != entity) return KILN_ERR_NOT_FOUND;
    *out = fake_open_key;
    return KILN_OK;
}
KilnAttachmentsApi make_attachments_api() {
    KilnAttachmentsApi t{};
    t.header = {sizeof(KilnAttachmentsApi), KILN_ATTACHMENTS_VERSION};
    t.open = &fake_attachments_open;
    return t;
}
const KilnAttachmentsApi fake_attachments = make_attachments_api();

static uint32_t process_side;
KilnResult KILN_CALL fake_build_info(KilnBuildInfo* out) {
    out->side = process_side;
    out->hooks_enabled = 1;
    out->verified = 1;
    return KILN_OK;
}
bool KILN_CALL fake_feature(KilnStr name) {
    return std::string_view(name.ptr, name.len) == "qualified/world.rider_realm";
}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_WINDOW_CLOCK_SERVICE) return &fake_window_clock;
    if (id == KILN_ATTACHMENTS_SERVICE) return &fake_attachments;
    return nullptr;
}
KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    const std::string_view id(name.ptr, name.len);
    if (id == "queries/grid.realms") return *out = 0, KILN_OK;
    if (id == "queries/grid.realm_count") return *out = 8, KILN_OK;
    if (id == "queries/realm.stride") return *out = 8, KILN_OK;
    if (id == "riderRealm/collider.physics") return *out = 0, KILN_OK;
    if (id == "riderRealm/queries.world_thread_realm") return *out = 0, KILN_OK;
    if (id == "riderRealm/actor.contract") return *out = 0x1111, KILN_OK;
    if (id == "riderRealm/movement.contract") return *out = 0x2222, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL fake_subscribe_tick(KilnOwner, int32_t phase, KilnTickFn fn, void* user, KilnHandle* out) {
    if (phase == KILN_TICK_POST) post_cb = fn, post_user = user;
    *out = 1;
    return KILN_OK;
}
KilnResult KILN_CALL fake_register_service(KilnOwner, KilnStr name, const void* table) {
    if (std::string_view(name.ptr, name.len) == KILN_RIDER_REALM_SERVICE)
        realm_api = static_cast<const KilnRiderRealmApi*>(table);
    return KILN_OK;
}
bool KILN_CALL fake_on_tick_thread() { return fake_on_tick; }
uintptr_t KILN_CALL fake_server_world_fn() { return fake_server_world; }
uintptr_t KILN_CALL fake_singleton(uintptr_t world, KilnStr name) {
    if (!world) return 0;
    const std::string_view id(name.ptr, name.len);
    if (id == "ecs::VoxelGrid") return reinterpret_cast<uintptr_t>(&fake_grid);
    if (id == "ecs::ColliderSystem") return reinterpret_cast<uintptr_t>(&fake_system_physics);
    return 0;
}
KilnResult KILN_CALL fake_session(KilnSessionInfo* out) {
    out->worlds[KILN_WORLD_SERVER] = fake_server_world;
    out->steps[KILN_WORLD_SERVER] = fake_step;
    return KILN_OK;
}

KilnApi make_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.build_info = &fake_build_info;
    a.feature = &fake_feature;
    a.service = &fake_service;
    a.constant = &fake_constant;
    a.subscribe_tick = &fake_subscribe_tick;
    a.register_service = &fake_register_service;
    a.on_tick_thread = &fake_on_tick_thread;
    a.server_world = &fake_server_world_fn;
    a.singleton = &fake_singleton;
    a.session = &fake_session;
    return a;
}
const KilnApi fake_api = make_api();

}  // namespace

namespace kw {
const KilnApi* g_api = &fake_api;
KilnOwner g_owner = 7;
Features F{};
thread_local bool t_in_program = false;

bool seh_copy(void* out, const void* source, size_t size) {
    std::memcpy(out, source, size);
    return true;
}
uint32_t component_hash(std::string_view name) {
    return name == "Collider" ? 1u : name == "MovementCollider" ? 2u : 0u;
}
const void* component(KilnEntity, uint32_t hash, uint32_t* out_size) {
    if (!hash) return nullptr;
    if (out_size) *out_size = sizeof(fake_component_word);
    return &fake_component_word;
}
bool game_in_slice() { return fake_in_slice; }
uint64_t KILN_CALL game_world_session(uint32_t kind) {
    return kind == KILN_WORLD_SERVER ? fake_world_session : 0;
}
int32_t KILN_CALL game_program_find(uint32_t kind, KilnStr name) {
    if (kind != KILN_WORLD_SERVER) return -1;
    const std::string_view id(name.ptr, name.len);
    if (id == "resolve_actor_collider") return 1;
    if (id == "movement_collider") return 2;
    return -1;
}
KilnResult KILN_CALL game_program_contract(uint32_t, int32_t index, uint32_t* out_contract, char*, uint32_t,
                                           uint32_t* out_size) {
    if (out_size) *out_size = 0;
    if (index == 1) return *out_contract = fake_contracts_ok ? 0x1111 : 0xdead, KILN_OK;
    if (index == 2) return *out_contract = fake_contracts_ok ? 0x2222 : 0xdead, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
}  // namespace kw

static void service_pre_order() {
    fake_realm_backing[0] = reinterpret_cast<uintptr_t>(&fake_grid);
    fake_realm_backing[1] = reinterpret_cast<uintptr_t>(&fake_grid);
    fake_grid.table = reinterpret_cast<uintptr_t>(fake_realm_backing);
    fake_grid.count = 2;
    kw::F.entities = true;
    kw::rider_realm::init();
    assert(realm_api && realm_api->resolve && realm_api->current && post_cb);

    const KilnAttachmentKey rider{16, 3, 54, 123};
    fake_open_key = rider;
    fake_open_rc = KILN_OK;
    fake_world_session = 54;
    fake_server_world = 0x20000;
    fake_on_tick = true;
    fake_in_slice = false;
    kw::t_in_program = false;

    const auto set_window = [](uint64_t step, uint32_t phase) {
        fake_window = {};
        fake_window.size = sizeof(fake_window);
        fake_window.step = step;
        fake_window.phase = phase;
    };

    // Step 918 completes normally: Pre opens the book, Post closes it (book.step_ becomes 0).
    fake_step = 918;
    set_window(918, KILN_WINDOW_PRE);
    KilnTickInfo tick{};
    tick.size = sizeof(tick);
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = 918;
    kw::rider_realm::pre(&tick);
    uint32_t realm = 99;
    assert(realm_api->resolve(&rider, &realm) && realm == 0);
    assert(realm_api->current(&rider, 0, 918));
    fake_step = 919;
    assert(!realm_api->resolve(&rider, &realm)); // cached frame no longer matches the live server
    fake_step = 918;
    assert(!realm_api->current(&rider, 0, 918));
    assert(realm_api->resolve(&rider, &realm));
    set_window(918, KILN_WINDOW_POST);
    assert(!realm_api->resolve(&rider, &realm) && !realm_api->current(&rider, 0, 918));
    post_cb(&tick, post_user);
    assert(!realm_api->current(&rider, 0, 918));

    // Step 919 begins: window_clock is KILN_WINDOW_PRE and the server step is live, while an earlier Pre subscriber
    // (kiln-chat, kiln-net, kiln-gameplay, or kiln.tasks tick_hops) calls voluntary exit look-ahead BEFORE kiln.world's
    // own Pre runs rider_realm::pre(). resolve() must open the current Pre frame and publish the proof, and kiln.world's
    // later Pre in the same step must keep that proof current.
    fake_step = 919;
    set_window(919, KILN_WINDOW_PRE);
    realm = 99;
    assert(realm_api->resolve(&rider, &realm) && realm == 0);
    assert(realm_api->current(&rider, 0, 919));

    tick.step = 919;
    kw::rider_realm::pre(&tick);
    assert(realm_api->current(&rider, 0, 919));

    // Outside KILN_WINDOW_PRE, resolve() still refuses even when the server step is live.
    for (uint32_t bad_phase : {KILN_WINDOW_NONE, KILN_WINDOW_PREPARING, KILN_WINDOW_AFTER_JOBS, KILN_WINDOW_POST}) {
        set_window(920, bad_phase);
        fake_step = 920;
        assert(!realm_api->resolve(&rider, &realm));
    }

    // Stale world session, mismatched server step, faulted server world, or wrong phase/thread still refuse.
    set_window(920, KILN_WINDOW_PRE);
    fake_step = 920;
    auto stale_world = rider;
    stale_world.world = 53;
    fake_open_key = stale_world;
    assert(!realm_api->resolve(&stale_world, &realm));
    fake_open_key = rider;

    fake_step = 919;  // session step lags window_clock
    assert(!realm_api->resolve(&rider, &realm));
    fake_step = 920;

    fake_server_world = 0;  // tick hook faulted
    assert(!realm_api->resolve(&rider, &realm));
    fake_server_world = 0x20000;

    fake_on_tick = false;
    assert(!realm_api->resolve(&rider, &realm));
    fake_on_tick = true;

    kw::t_in_program = true;
    assert(!realm_api->resolve(&rider, &realm));
    kw::t_in_program = false;

    fake_in_slice = true;
    assert(!realm_api->resolve(&rider, &realm));
    fake_in_slice = false;

    // Advancing to step 920 without Post running still invalidates step 919's proof once step 920 resolves.
    assert(realm_api->resolve(&rider, &realm) && realm == 0);
    assert(!realm_api->current(&rider, 0, 919) && realm_api->current(&rider, 0, 920));

    kw::rider_realm::stopping();
    assert(!realm_api->current(&rider, 0, 920));
    std::puts("PASS rider realm service: early-Pre subscribers resolve before kiln.world Pre; non-Pre and stale worlds refused");
}

int main(int argc, char**) {
    process_side = argc > 1 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
    kw::rider_realm::Book<1023> book;
    const KilnAttachmentKey rider{16, 0, 54, 123};
    bool live = true;
    const auto current = [&](const auto& key, uint32_t realm, uint64_t step) {
        return book.current(key, realm, step, [&](uint64_t, uint64_t) { return live; });
    };
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_PRE));
    book.begin(54, 918);
    assert(!current(rider, 0, 918));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_PREPARING));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_AFTER_JOBS));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_POST));
    assert(book.publish(rider, 0, 918, KILN_WINDOW_PRE));
    assert(current(rider, 0, 918));
    live = false;  // disabled tick delivery does not run the Book's normal stop callback
    assert(!current(rider, 0, 918));
    live = true;
    assert(!current(rider, 1, 918));
    assert(!current(rider, 0, 917));
    assert(!current(rider, 0, 919));

    auto other = rider;
    other.entity = 15;
    assert(!current(other, 0, 918));
    auto new_spawn = rider;
    new_spawn.generation++;
    assert(!current(new_spawn, 0, 918));
    auto relog = rider;
    relog.player_session++;
    assert(!current(relog, 0, 918));
    assert(book.publish(other, 0, 918, KILN_WINDOW_PRE));
    assert(current(other, 0, 918) && current(rider, 0, 918));

    book.invalidate(16);
    assert(!current(rider, 0, 918) && current(other, 0, 918));
    assert(book.publish(relog, 0, 918, KILN_WINDOW_PRE));
    assert(!current(rider, 0, 918) && current(relog, 0, 918));
    book.stop();
    assert(!current(relog, 0, 918));

    book.begin(54, 918);
    assert(!current(relog, 0, 918) && !current(other, 0, 918)); // same step and session after a restart
    book.begin(55, 918);
    assert(!current(relog, 0, 918));
    auto next_world = relog;
    next_world.world = 55;
    assert(!current(next_world, 0, 918));
    assert(book.publish(next_world, 0, 918, KILN_WINDOW_PRE));
    assert(current(next_world, 0, 918));
    book.begin(55, 919);
    assert(!current(next_world, 0, 918) && !current(next_world, 0, 919));

    auto nobody = rider;
    nobody.entity = 1024;
    assert(!book.publish(nobody, 0, 919, KILN_WINDOW_PRE));

    book.stop();
    assert(!book.ensure(55, 920, KILN_WINDOW_POST));
    assert(!book.ensure(55, 920, KILN_WINDOW_PREPARING));
    assert(!book.ensure(0, 920, KILN_WINDOW_PRE));
    assert(!book.ensure(55, 0, KILN_WINDOW_PRE));
    assert(book.ensure(55, 920, KILN_WINDOW_PRE));
    assert(book.publish(next_world, 0, 920, KILN_WINDOW_PRE));
    assert(book.ensure(55, 920, KILN_WINDOW_PRE) && current(next_world, 0, 920));
    assert(book.ensure(55, 921, KILN_WINDOW_PRE) && !current(next_world, 0, 920));
    std::puts("PASS rider provenance: exact player, generation, world, realm and native step");

    // Identity: the exact key kiln.attachments opens. Only while kiln.attachments is held (the entity lifetime hold
    // answers KILN_ERR_UNAVAILABLE) may the lab drill's direct player check stand in; a refusal of any other kind,
    // or a different key, never falls back.
    int asked = 0;
    const auto lab_yes = [&] { ++asked; return true; };
    const auto lab_no = [&] { ++asked; return false; };
    using kw::rider_realm::identity;
    assert(identity(KILN_OK, rider, rider, lab_no) && asked == 0);
    for (auto changed : {relog, next_world, other}) assert(!identity(KILN_OK, changed, rider, lab_yes));
    assert(asked == 0);
    assert(identity(KILN_ERR_UNAVAILABLE, KilnAttachmentKey{}, rider, lab_yes) && asked == 1);
    assert(!identity(KILN_ERR_UNAVAILABLE, KilnAttachmentKey{}, rider, lab_no) && asked == 2);
    for (auto refused : {KILN_ERR_NOT_FOUND, KILN_ERR_WRONG_THREAD, KILN_ERR_REVOKED, KILN_ERR_INVALID_ARGUMENT})
        assert(!identity(refused, KilnAttachmentKey{}, rider, lab_yes));
    assert(asked == 2);
    std::puts("PASS rider identity: exact attachment key; lab player check only while attachments are held");

    service_pre_order();

    // After stopping(), program contracts must be re-verified even if the world session number repeats.
    fake_open_key = rider;
    fake_contracts_ok = false;
    fake_window = {};
    fake_window.size = sizeof(fake_window);
    fake_window.step = 921;
    fake_window.phase = KILN_WINDOW_PRE;
    fake_step = 921;
    uint32_t realm_after = 99;
    assert(!realm_api->resolve(&rider, &realm_after));
    fake_contracts_ok = true;
    assert(realm_api->resolve(&rider, &realm_after) && realm_after == 0);
    assert(realm_api->current(&rider, 0, 921));
    ++fake_open_key.player_session;
    assert(!realm_api->resolve(&rider, &realm_after));
    assert(!realm_api->current(&rider, 0, 921));
    kw::rider_realm::stopping();
}
