// SPDX-License-Identifier: MIT
// Fake interaction offers and two calls from one local use, under the move test's existing job and hook shims.
#include "fake_types.h"
#include "services/kiln_client.h"
namespace station_fixture {
using namespace deposit_fixture;
using namespace kitems::deposit;
KilnClientApi client{};
KilnWorldApi world{};
fake_types::Catalog catalogue;
KilnTypesApi types{};
int events = 0, offers = 0, original = 0;
uint32_t sequence_value = 2217063924u, replacement = 0;
bool cancel_use = false;
uint32_t generation = 1;
uint64_t steps = 12;
void* game_event(void* queue, uint32_t, uint32_t, uint16_t) { ++original; return queue; }
StationEmit emit;
uint8_t KILN_CALL listener(uint32_t player, uint32_t entity, const uint8_t* id) {
    ++events;
    check(player == P && (entity == A || entity == B) && id && id[0] == entity,
          "station use: local player, station entity and template");
    return cancel_use;
}
void test() {
    check(!station_installed && !station_listener.load() && !mid && !offers, "station use: no listener, no hook or read");
    hooks.header = {sizeof hooks, KILN_HOOKS_VERSION};
    hooks.mid2_checked = [](KilnOwner, uintptr_t, const KilnHookOrder*, KilnMidFn fn, void* use, KilnHandle* out,
                            uint32_t* unchecked) -> KilnResult {
        mid = fn; user = use; *out = 1; *unchecked = 0; return KILN_OK;
    };
    gate = *gf_test_shim::api();
    gate.wrap_call = [](KilnOwner, KilnStr name, const KilnHookOrder*, void* fn, void** orig, KilnHandle* out) -> KilnResult {
        if (std::string_view(name.ptr, name.len) != "players.useInteraction#useEvent") return KILN_ERR_INVALID_ARGUMENT;
        emit = reinterpret_cast<StationEmit>(fn);
        *orig = reinterpret_cast<void*>(&game_event);
        *out = 1;
        return KILN_OK;
    };
    fns::bind(&gate);
    catalogue.add("keen::u32", 4, KILN_TYPE_U32);
    catalogue.add_struct("keen::ecs::InteractionOfferRuntime", 16, {{"defaultSequence", "keen::u32", 8}, {"overrideSequence", "keen::u32", 12}});
    types = fake_types::api(&catalogue);
    // game_enum::types also requires the enum entry point on a field-only lookup.
    types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    client.state = [](KilnClientState* cs) -> KilnResult {
        cs->local_player = P;
        cs->generation = generation;
        cs->client_steps = steps;
        return KILN_OK;
    };
    world.header = {sizeof world, KILN_WORLD_VERSION};
    world.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        ref->entity = e; return KILN_OK;
    };
    world.ecs_template_uuid = [](KilnOwner, const KilnObjectRef* ref, uint8_t* id) -> KilnResult {
        id[0] = static_cast<uint8_t>(ref->entity); return KILN_OK;
    };
    api = *hooks_shim::api();
    api.on_tick_thread = [] { return true; };
    api.feature = [](KilnStr) { return true; };
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? reinterpret_cast<uintptr_t>(g_storage_bytes) - 8 : 0; };
    api.symbol = [](KilnStr, uintptr_t* out) -> KilnResult { *out = 123; return KILN_OK; };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        std::string_view name(n.ptr, n.len);
        if (name == KILN_TYPES_SERVICE) return &types;
        if (name == KILN_WORLD_SERVICE) return &world;
        if (name == KILN_CLIENT_SERVICE) return &client;
        return &hooks;
    };
    deposit_api = &api;
    E.world_storage = 8;
    current = P;
    auto id = fns::world::currentEntityId::set_fake([](void*, void* out) {
        *static_cast<uint32_t*>(out) = current; return out;
    });
    auto offer = fns::world::getComponent::set_fake([](void* out, void*, uint32_t, uint32_t) {
        ++offers;
        static uint32_t data[4];
        data[2] = sequence_value;
        data[3] = replacement;
        *static_cast<PtrSize*>(out) = {data, sizeof data};
        return out;
    });
    check(station_listen(&listener) == KILN_OK && emit && mid && station_listening(), "station use: lazy installation at named call");
    if (!emit || !mid) return;
    FakeTx tx;
    auto use = [&](uint32_t target, bool paired = true) {
        KilnRegisters regs{};
        regs.r13 = reinterpret_cast<uintptr_t>(tx.words[0]);
        regs.rax = reinterpret_cast<uintptr_t>(&tx) + (paired ? 0 : 8);
        regs.rdi = target;
        mid(&regs, user);
        return emit(&tx, 0x82e404b2, 24, 7);
    };
    check(use(A, false) && !events && !offers && original == 1, "station use: wrong output queue passes untouched");
    original = 0;
    current = A;
    check(use(A) && !events && !offers, "station use: ignores another player");
    current = P;
    E.world_storage = 9;
    check(use(A) && !events && !offers, "station use: ignores the hosting server");
    E.world_storage = 8;
    replacement = 123;
    check(use(A) && !events && offers == 1, "station use: respects a replacement offer");
    replacement = 0;
    sequence_value = 123;
    check(use(A) && !events && offers == 2, "station use: other stations pass through");
    sequence_value = 2217063924u;
    check(use(A) && use(A) && events == 1 && original == 6, "station use: one notice for the two allocations, both proceed");
    cancel_use = true;
    check(!use(B) && !use(B) && events == 2 && original == 6, "station use: a different station can cancel both calls");
    steps += 30;
    check(!use(B) && events == 3, "station use: a new press at the same station");
    ++generation;
    check(!use(B) && events == 4, "station use: the next world gets its own verdict");
    auto reads = offers;
    check(station_listen(nullptr) == KILN_OK && !station_listening() && use(B) && events == 4 && offers == reads,
          "station use: unload leaves no per-entity read");
}
}  // namespace station_fixture
