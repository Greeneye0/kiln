// SPDX-License-Identifier: MIT
// Exercise the real submission, change and callback glue with an in-memory world. No game or Windows SEH.
#include "../gear_visibility.cpp"

#include <cassert>
#include <cstdio>

namespace kiln::playerstate {
KilnResult read_player_state_mask(KilnEntity, uint32_t, uint64_t, uint32_t*, uint32_t*) { return KILN_ERR_NOT_FOUND; }
}

using namespace kiln::playerstate::gear;

struct KilnType { uint32_t kind, size, count; };
namespace {
KilnType state_type{KILN_TYPE_STRUCT, 4, 1};
KilnType mask_type{KILN_TYPE_BITMASK32, 4, 0};
KilnType flags_type{KILN_TYPE_ENUM, 1, 6};
KilnTypesApi types{};
bool alias = false;
KilnWorldWriteRequest request{};
KilnPlayerGearWriteResult result{};
int deliveries = 0;
bool revoked = false;
uint64_t raw_account = 7;
uint32_t connection = 64;
uint32_t mask = 0;
uint32_t bytes = sizeof mask;

void submit() {
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET,
                 [](const KilnPlayerGearWriteResult* r, void*) {
                     ++deliveries;
                     result = *r;
                     result.reason = {};
                 }, nullptr, nullptr) == KILN_OK);
}
void complete(uint32_t status, uint32_t flags = 0) {
    KilnWorldWriteResult r{};
    r.size = sizeof r;
    r.status = status;
    r.flags = flags;
    request.callback(&r, request.user);
}
void pre(uint64_t step) {
    KilnTickInfo tick{};
    tick.step = step;
    on_server_pre(&tick, nullptr);
}
}

int main() {
    KilnApi api{};
    api.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string_view(name.ptr, name.len) == KILN_TYPES_SERVICE ? &types : nullptr;
    };
    types.header.size = sizeof types;
    types.type_count = []() -> uint32_t { return 3; };
    types.type_by_name = [](KilnStr n) -> const KilnType* {
        const std::string_view name(n.ptr, n.len);
        return name == kPlayerStateType ? &state_type : name == kPlayerFlagsType ? &flags_type : nullptr;
    };
    types.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        info->kind = type->kind;
        info->type_size = type->size;
        info->field_count = type->count;
        if (type == &mask_type) info->inner = &flags_type;
        return KILN_OK;
    };
    types.type_field = [](const KilnType*, uint32_t, KilnTypeField* field) -> KilnResult {
        field->name = kstr(kMaskField);
        field->type = &mask_type;
        return KILN_OK;
    };
    types.type_enum = [](const KilnType*, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        constexpr int64_t bits[] = {2, 5, 7, 11, 19, 3};
        *name = kstr(i == 5 ? "OtherGameplayFlag" : kGearSlots[i].flag_name);
        *value = i == 5 && alias ? bits[0] : bits[i];
        return KILN_OK;
    };
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_SERVER; };
    api.feature = [](KilnStr) { return true; };
    api.world = [](uint32_t) -> uintptr_t { return 123; };
    KilnOwnersInternalApi owners{};
    owners.grants = [](KilnOwner, uint32_t*) -> KilnResult { return revoked ? KILN_ERR_REVOKED : KILN_OK; };
    g_owners = &owners;
    KilnPlayersApi players{};
    players.header.size = sizeof players;
    players.raw_slot = [](uint32_t slot, KilnPlayerSlotRaw* p) -> KilnResult {
        if (slot) return KILN_ERR_NOT_FOUND;
        p->state = 3;
        p->entity = 1;
        p->handle = connection;
        p->account_id = raw_account;
        return KILN_OK;
    };
    players.get = [](KilnEntity, KilnPlayer* p) -> KilnResult {
        p->flags = KILN_PLAYER_FROM_RECORDS;
        p->state = KILN_PLAYER_IN_GAME;
        p->entity = 1;
        p->handle = connection;
        p->account_id = 7;
        return KILN_OK;
    };
    KilnWorldApi world{};
    world.header.size = sizeof world;
    world.capabilities = []() -> uint32_t { return KILN_WORLD_CAP_TRACKED_WRITES; };
    world.component_hash = [](KilnStr) -> uint32_t { return 42; };
    world.component = [](KilnEntity, uint32_t, uint32_t* n) -> const void* { *n = bytes; return &mask; };
    world.write_info = [](KilnStr, uint32_t, KilnWorldWriteInfo* i) -> KilnResult {
        i->state = KILN_WORLD_WRITES_READY;
        i->component_size = sizeof mask;
        i->writers = 1;
        return KILN_OK;
    };
    world.write_submit = [](KilnOwner, const KilnWorldWriteRequest* r, uint64_t* ticket) -> KilnResult {
        request = *r;
        *ticket = 1;
        return KILN_OK;
    };
    g_api = &api;
    g_players = &players;
    g_world = &world;
    g_server_world = 123;
    g_world_session = 1;
    g_component_hash = 42;
    alias = true;
    assert(!current_layout().valid);
    g_layout_settled = false;
    alias = false;
    assert(current_layout().valid);
    // The server thread may itself be running a program. Refuse before reading or scheduling anything.
    KilnPlayerGearVisibility visibility{};
    visibility.size = sizeof visibility;
    assert(read(1, &visibility) == KILN_ERR_UNAVAILABLE);
    assert(write(5, 1, nullptr, 1, 1, nullptr, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
    world.in_program = []() -> uint32_t { return 1; };
    world.header.size = offsetof(KilnWorldApi, in_program);
    assert(read(1, &visibility) == KILN_ERR_UNAVAILABLE);
    world.header.size = sizeof world;
    assert(read(1, &visibility) == KILN_ERR_WRONG_THREAD);
    assert(write(5, 1, nullptr, 1, 1, nullptr, nullptr, nullptr) == KILN_ERR_WRONG_THREAD);
    assert(g_pending.empty() && !request.change);
    g_write_hooks_failed = true;
    assert(read(1, &visibility) == KILN_ERR_WRONG_THREAD);
    world.in_program = []() -> uint32_t { return 0; };
    assert(read(1, &visibility) == KILN_ERR_NOT_FOUND);  // reached the read stub despite missing write hooks
    g_write_hooks_failed = false;
    pre(2);
    submit();
    assert(request.change(1, &mask, sizeof mask, request.user) && mask == 4);
    pre(3);
    mask = 1;  // settings overwrite + unrelated gameplay bit
    complete(KILN_WORLD_WRITE_DONE, KILN_WORLD_WROTE_CHECKED);
    assert(deliveries == 1 && (result.flags & KILN_GEAR_FLAG_CHECKED) && !(result.flags & KILN_GEAR_FLAG_KEPT));
    pre(4);
    mask = 4;
    submit();
    assert(request.change(1, &mask, sizeof mask, request.user));
    // Unlike a changed write, kiln.world completes an unchanged job before the next game update.
    complete(KILN_WORLD_WRITE_UNCHANGED);
    pre(5);
    assert(deliveries == 1);
    mask = 0;
    pre(6);
    assert(deliveries == 2 && (result.flags & KILN_GEAR_FLAG_CHECKED) && !(result.flags & KILN_GEAR_FLAG_KEPT));

    submit();
    revoked = true;
    assert(!request.change(1, &mask, sizeof mask, request.user) && mask == 0);
    complete(KILN_WORLD_WRITE_REFUSED);
    assert(deliveries == 2);
    revoked = false;
    raw_account = 8;
    assert(write(5, 1, nullptr, 1, 1, nullptr, nullptr, nullptr) == KILN_ERR_NOT_FOUND);
    raw_account = 7;
    submit();
    assert(!request.change(1, &mask, sizeof mask + 1, request.user));
    complete(KILN_WORLD_WRITE_REFUSED);
    assert(result.status == KILN_GEAR_WRITE_OUT_OF_RANGE);
    submit();
    connection += 64;
    pre(7);
    assert(!request.change(1, &mask, sizeof mask, request.user) && mask == 0);
    complete(KILN_WORLD_WRITE_REFUSED);
    assert(result.status == KILN_GEAR_WRITE_STALE_SESSION);

    submit();
    assert(request.change(1, &mask, sizeof mask, request.user));
    KilnWorldEvent ev{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 123};
    on_world_event(&ev, nullptr);
    complete(KILN_WORLD_WRITE_DONE);
    assert(result.status == KILN_GEAR_WRITE_STALE_SESSION && g_pending.empty());
    // A deferred no-op with no remaining world callback must end on the next server Pre.
    ev.event = KILN_WORLD_STARTED;
    ev.session = 2;
    on_world_event(&ev, nullptr);
    pre(8);
    submit();
    assert(request.change(1, &mask, sizeof mask, request.user));
    complete(KILN_WORLD_WRITE_UNCHANGED);
    ev.session = 3;
    on_world_event(&ev, nullptr);
    pre(9);
    assert(result.status == KILN_GEAR_WRITE_STALE_SESSION && g_pending.empty());
    submit();
    const int before = deliveries;
    ev.session = 4;
    on_world_event(&ev, nullptr);
    pre(10);
    assert(deliveries == before + 1 && result.status == KILN_GEAR_WRITE_STALE_SESSION && g_pending.empty());
    complete(KILN_WORLD_WRITE_DROPPED);
    assert(deliveries == before + 1);  // late delivery after rejoin is harmless
    std::puts("gear_visibility_runtime_test: passed");
}
