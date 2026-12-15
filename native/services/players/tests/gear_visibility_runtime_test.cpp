// SPDX-License-Identifier: MIT
// Exercise the real submission, change and callback glue with an in-memory world. No game or Windows SEH.
#include "../gear_visibility.cpp"

#include <cassert>
#include <cstdio>

// The fake game's PlayerInput of entity 1 (what the hook after the game's input copy writes through).
static uint8_t g_input[1480];
static bool g_input_present = true;
static uint64_t g_input_size = sizeof g_input;
namespace kiln::playerstate {
KilnResult read_player_state_mask(KilnEntity, uint32_t, uint64_t, uint32_t*, uint32_t*) { return KILN_ERR_NOT_FOUND; }
uint8_t* player_input_bytes(uintptr_t, KilnEntity e, uint64_t* size) {
    *size = g_input_size;
    return e == 1 && g_input_present ? g_input : nullptr;
}
}

using namespace kiln::playerstate::gear;

struct KilnType { uint32_t kind, size, count; };
namespace {
KilnType state_type{KILN_TYPE_STRUCT, 4, 1};
KilnType mask_type{KILN_TYPE_BITMASK32, 4, 0};
KilnType flags_type{KILN_TYPE_ENUM, 1, 6};
// PlayerInput (1480 B) with fromClientSettings at 1460, ClientPlayerSettings (16 B) with flags at +4, and the setting bits
KilnType input_type{KILN_TYPE_STRUCT, 1480, 1};
KilnType client_settings_type{KILN_TYPE_STRUCT, 16, 1};
KilnType settings_mask_type{KILN_TYPE_BITMASK16, 2, 0};
KilnType setting_flags_type{KILN_TYPE_ENUM, 1, 5};
bool no_settings_types = false;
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
        if (!no_settings_types) {
            if (name == kPlayerInputType) return &input_type;
            if (name == kClientSettingsType) return &client_settings_type;
            if (name == kSettingFlagsType) return &setting_flags_type;
        }
        return name == kPlayerStateType ? &state_type : name == kPlayerFlagsType ? &flags_type : nullptr;
    };
    types.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        info->kind = type->kind;
        info->type_size = type->size;
        info->field_count = type->count;
        if (type == &mask_type) info->inner = &flags_type;
        if (type == &settings_mask_type) info->inner = &setting_flags_type;
        return KILN_OK;
    };
    types.type_field = [](const KilnType* type, uint32_t, KilnTypeField* field) -> KilnResult {
        if (type == &input_type) {
            *field = KilnTypeField{kstr(kSettingsField), &client_settings_type, 1460};
        } else if (type == &client_settings_type) {
            *field = KilnTypeField{kstr(kSettingsFlagsField), &settings_mask_type, 4};
        } else {
            field->name = kstr(kMaskField);
            field->type = &mask_type;
        }
        return KILN_OK;
    };
    types.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        if (type == &setting_flags_type) {
            *name = kstr(kGearSlots[i].flag_name);
            *value = 6 + i;
            return KILN_OK;
        }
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

    // ---- The hold on the player's own Hide settings (PlayerInput.fromClientSettings.flags) ----
    assert(g_settings.valid && g_settings.input_size == 1480 && g_settings.flags_offset == 1464);
    ev.event = KILN_WORLD_STARTED;
    ev.session = 5;
    on_world_event(&ev, nullptr);
    pre(11);
    connection = 64;
    auto client_flags = [](uint16_t v) { std::memcpy(g_input + 1464, &v, sizeof v); };
    auto flags_now = []() { uint16_t v = 0; std::memcpy(&v, g_input + 1464, sizeof v); return v; };
    constexpr uint16_t helmet_bit = 1u << 6, gloves_bit = 1u << 10;
    constexpr uint16_t other_settings = (1u << 0) | (1u << 5) | (1u << 11) | (1u << 12) | (1u << 14);
    client_flags(other_settings);  // a real client: its own Hide settings are all off

    // No hold point on this build: the write goes ahead as before and nothing is held (result has no HELD flag).
    set_hold_point(false);
    submit();
    assert(!holds_active() && g_holds[0].mask == 0);
    assert(request.change(1, &mask, sizeof mask, request.user));
    complete(KILN_WORLD_WRITE_DONE, KILN_WORLD_WROTE_CHECKED);
    assert(!(result.flags & KILN_GEAR_FLAG_HELD));
    hold_point(123);
    assert(flags_now() == other_settings);

    // With the hold point: the slot is held, and the hook puts it into the client's own settings, nothing else.
    set_hold_point(true);
    submit();
    assert(holds_active() && g_holds[0].mask == KILN_GEAR_SLOT_HELMET && g_holds[0].hidden == KILN_GEAR_SLOT_HELMET);
    assert(request.change(1, &mask, sizeof mask, request.user));
    complete(KILN_WORLD_WRITE_DONE, KILN_WORLD_WROTE_CHECKED);
    assert(result.flags & KILN_GEAR_FLAG_HELD);
    hold_point(123);
    assert(flags_now() == (other_settings | helmet_bit));
    // The game's input copy brings the client's own settings back every step: the hook sets the slot again, every time.
    for (int step = 0; step < 3; ++step) {
        client_flags(other_settings);
        hold_point(123);
        assert(flags_now() == (other_settings | helmet_bit));
    }
    // The player's own menu shows the helmet; other slots the player sets are theirs.
    client_flags(other_settings | gloves_bit);
    hold_point(123);
    assert(flags_now() == (other_settings | helmet_bit | gloves_bit));

    // A later write for the slot replaces its earlier one; a second slot is added.
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_GLOVES, nullptr, nullptr, nullptr) == KILN_OK);
    assert(g_holds[0].mask == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES) && g_holds[0].hidden == KILN_GEAR_SLOT_GLOVES);
    client_flags(other_settings | helmet_bit);
    hold_point(123);
    assert(flags_now() == (other_settings | gloves_bit));

    // The component is not there yet (the player is still joining), or is not the reflected size: nothing is written
    // and the hold waits; another build's layout is never written through.
    client_flags(other_settings);
    g_input_present = false;
    hold_point(123);
    assert(holds_active() && g_holds[0].mask != 0 && flags_now() == other_settings);
    g_input_present = true;
    g_input_size = 1479;
    hold_point(123);
    assert(flags_now() == other_settings);
    g_input_size = sizeof g_input;
    // Another world's address, or no world: not ours to write.
    hold_point(124);
    hold_point(0);
    assert(flags_now() == other_settings);

    // The player left (connection changed): the hold ends with it and never reaches the next player in the slot.
    connection += 64;
    hold_point(123);
    assert(!holds_active() && g_holds[0].mask == 0 && flags_now() == other_settings);
    connection -= 64;

    // A write the world refuses holds nothing of its own, and keeps what was held before it.
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET, nullptr, nullptr, nullptr) == KILN_OK);
    const auto good_submit = world.write_submit;
    world.write_submit = [](KilnOwner, const KilnWorldWriteRequest*, uint64_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_GLOVES, nullptr, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
    world.write_submit = good_submit;
    assert(g_holds[0].mask == KILN_GEAR_SLOT_HELMET && g_holds[0].hidden == KILN_GEAR_SLOT_HELMET);
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == (other_settings | helmet_bit));

    // A request the world turns down later (refused, dropped, faulted) takes back its own slots, and its result does not
    // say HELD; a slot a later request holds stays held.
    submit();  // helmet hidden, held by this request
    assert(g_holds[0].mask == KILN_GEAR_SLOT_HELMET);
    complete(KILN_WORLD_WRITE_REFUSED);
    assert(result.status == KILN_GEAR_WRITE_REFUSED && !(result.flags & KILN_GEAR_FLAG_HELD));
    assert(g_holds[0].mask == 0 && hold_empty(g_holds[0]));
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == other_settings && !holds_active());
    submit();
    const KilnWorldWriteRequest first = request;
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_GLOVES, nullptr, nullptr,
                 nullptr) == KILN_OK);
    const KilnWorldWriteRequest second = request;
    request = first;
    complete(KILN_WORLD_WRITE_FAULTED);  // the older request: the later one holds both slots now
    assert(g_holds[0].mask == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES) && g_holds[0].hidden == KILN_GEAR_SLOT_GLOVES);
    request = second;
    complete(KILN_WORLD_WRITE_DROPPED);  // no callback (nullptr) and still taken back
    assert(g_holds[0].mask == 0);
    // A mod that unloaded before its result came: its request is taken back as well.
    submit();
    revoked = true;
    complete(KILN_WORLD_WRITE_REFUSED);
    revoked = false;
    assert(g_holds[0].mask == 0);

    // release hands slots back to the player's own settings: the next step brings the client's own bits.
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_ALL, nullptr, nullptr,
                 nullptr) == KILN_OK);
    complete(KILN_WORLD_WRITE_DONE, KILN_WORLD_WROTE_CHECKED);
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == (other_settings | helmet_bit | gloves_bit));
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_OK);
    assert(g_holds[0].mask == KILN_GEAR_SLOT_GLOVES && g_holds[0].hidden == KILN_GEAR_SLOT_GLOVES);
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == (other_settings | gloves_bit));
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_OK);  // not held: fine, nothing changes
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_ALL) == KILN_OK && g_holds[0].mask == 0);
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == other_settings && !holds_active());
    // A later failed result of a released request changes nothing.
    submit();
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_OK && g_holds[0].mask == 0);
    complete(KILN_WORLD_WRITE_REFUSED);
    assert(g_holds[0].mask == 0);
    // Arguments, caller, thread and session are checked as for a write.
    assert(release(5, 0, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_ERR_INVALID_ARGUMENT);
    assert(release(5, 1, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    assert(release(5, 1, nullptr, 1u << 5) == KILN_ERR_INVALID_ARGUMENT);
    revoked = true;
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_ERR_REVOKED);
    revoked = false;
    const KilnPlayerInputSession stale{1, 7, 1, 64 + 64, 0, 0};
    assert(release(5, 1, &stale, KILN_GEAR_SLOT_HELMET) == KILN_ERR_NOT_FOUND);
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT; };
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_ERR_WRONG_THREAD);
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_SERVER; };
    world.in_program = []() -> uint32_t { return 1; };
    assert(release(5, 1, nullptr, KILN_GEAR_SLOT_HELMET) == KILN_ERR_WRONG_THREAD);
    world.in_program = []() -> uint32_t { return 0; };

    // The server world stops: a hold belongs to one world's connection.
    ev.event = KILN_WORLD_STOPPING;
    on_world_event(&ev, nullptr);
    assert(!holds_active() && g_holds[0].mask == 0);
    client_flags(other_settings);
    hold_point(123);
    assert(flags_now() == other_settings);

    // A build whose reflection lacks the settings: no hold, and the write behaves as before.
    no_settings_types = true;
    g_layout_settled = false;
    assert(current_layout().valid && !g_settings.valid && !g_settings_why.empty());
    ev.event = KILN_WORLD_STARTED;
    ev.session = 6;
    on_world_event(&ev, nullptr);
    assert(write(5, 1, nullptr, KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET, nullptr, nullptr, nullptr) == KILN_OK);
    assert(!holds_active() && g_holds[0].mask == 0);
    std::puts("gear_visibility_runtime_test: passed");
}
