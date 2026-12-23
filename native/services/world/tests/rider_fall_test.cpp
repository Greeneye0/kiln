// SPDX-License-Identifier: MIT
#include "../rider_fall_book.h"
#include <cassert>

using namespace kw::rider_fall;

static void test_book_fall_holds() {
    Book book;
    const Key first{4, 16, 0, 101};
    const Key same_slot{4, 16, 8, 102};
    const Key another{4, 15, 7, 103};
    float record{}, other_record{};
    const auto handle = book.begin(first);
    assert(handle && !book.begin(first) && !book.begin(same_slot));
    assert(book.begin(another));
    assert(book.valid(handle) && !book.arm(0, first, &record, 10));
    assert(book.arm(handle, first, &record, 10));
    assert(book.matches(16, 4, 101, &record, 10));
    assert(book.current(handle, first, 10) && !book.current(handle, first, 11));
    using kw::rider_identity::RiderSource;
    const kw::rider_identity::AdmittedRider bot{42, 79, 4, 3, 1, 2, RiderSource::lab};
    // Only a complete binding binds: no source, a lab bot without its ID or machine, a player carrying bot fields.
    assert(!book.bind(handle, {}) && !book.bind(handle, {42, 79, 4, 3, 1, 2}));
    assert(!book.bind(handle, {0, 79, 4, 3, 1, 2, RiderSource::lab}) && !book.bind(handle, {42, 79, 0, 3, 1, 2, RiderSource::lab}));
    assert(!book.bind(handle, {42, 79, 4, 3, 0, 0, RiderSource::player}) && !book.bind(handle, {0, 0, 4, 3, 0, 0, RiderSource::player}));
    assert(book.bind(handle, bot) && !book.bind(handle, bot));
    assert(!book.bind(handle, {0, 79, 4, 3, 0, 0, RiderSource::player}));  // bound once, never rebound to another source
    assert(book.find(handle)->rider == bot);
    assert(!book.current(handle, same_slot, 10) && !book.current(handle, another, 10));
    assert(!book.current(handle, {4, 16, 0, 102}, 10) && !book.current(handle, {4, 16, 8, 101}, 10));
    assert(!book.current(handle, {5, 16, 0, 101}, 10));
    assert(!book.matches(16, 5, 101, &record, 10));
    assert(!book.matches(16, 4, 102, &record, 10));
    assert(!book.matches(16, 4, 101, &other_record, 10));
    assert(!book.matches(16, 4, 101, &record, 11));
    assert(!book.arm(handle, same_slot, &record, 11));
    assert(!book.matches(15, 4, 103, &record, 10));
    assert(book.release(handle) && !book.valid(handle));
    assert(!book.matches(16, 4, 101, &record, 10));
    assert(!book.release(handle) && !book.current(handle, first, 10));
    const auto second = book.begin(same_slot);
    assert(second && second != handle && !book.arm(handle, first, &record, 11));
    assert(!book.find(second)->rider.bound() && !book.bind(handle, bot));
    // A player's hold binds the same way (the local machine of a hosted world may be machine 0).
    assert(book.bind(second, {0, 79, 0, 3, 0, 0, RiderSource::player}) && book.find(second)->rider.source == RiderSource::player);
    assert(book.arm(second, same_slot, &record, 11));
    assert(book.matches(16, 4, 102, &record, 11));
    assert(book.current(second, same_slot, 11) && !book.current(handle, same_slot, 11));
    assert(book.arm(second, same_slot, nullptr, 12) && !book.current(second, same_slot, 12));
    assert(!book.current(second, same_slot, 11));
    assert(book.arm(second, same_slot, &record, 13) && book.current(second, same_slot, 13));
    book.clear();
    assert(!book.current(second, same_slot, 13));
    assert(!book.valid(second) && !book.matches(16, 4, 102, &record, 13));
    assert(book.begin(same_slot) != second);
}

#include "../rider_fall_internal.h"
#include "../attachment_rider.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "../../core/src/entity_stamp.h"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"

#include <cmath>
#include <cstdio>
#include <cstring>
#include <string_view>

namespace {

struct FakeFall {
    uint8_t was_falling;
    uint8_t reset_apex;
    uint8_t padding[2];
    float altitude;
    float distance;
    float percentage;
};
struct FakeVelocity { float x, y, z; };
struct FakeTargetBonus {
    uint32_t root_id;
    uint16_t storage_offset;
    uint8_t flags;
    uint8_t storage_count;
    float value;
};

struct FakeField {
    const char* name;
    uint64_t offset;
    uint32_t size;
};
struct FakeType {
    const char* name;
    uint8_t kind;
    uint32_t size;
    const FakeField* fields;
    uint32_t field_count;
};

constexpr FakeType kU8{"u8", KILN_TYPE_U8, 1, nullptr, 0};
constexpr FakeType kF32{"f32", KILN_TYPE_F32, 4, nullptr, 0};
constexpr FakeType kVec3f{"vec3f", KILN_TYPE_STRUCT, 12, nullptr, 0};

constexpr FakeField kFallFields[] = {
    {"wasFalling", 0, 1},
    {"resetFallAltitudeOnApex", 1, 1},
    {"fallStartAltitude", 4, 4},
    {"detectedFallDistance", 8, 4},
    {"detectedFallDamagePercentage", 12, 4},
};
constexpr FakeField kVelFields[] = {{"velocity", 0, 12}};

constexpr FakeType kTypes[] = {
    {"keen::ecs::DynamicFallDamage", KILN_TYPE_STRUCT, sizeof(FakeFall), kFallFields, 5},
    {"keen::ecs::Velocity", KILN_TYPE_STRUCT, sizeof(FakeVelocity), kVelFields, 1},
};

const KilnType* type_for_size(uint32_t sz) {
    if (sz == 1) return reinterpret_cast<const KilnType*>(&kU8);
    if (sz == 4) return reinterpret_cast<const KilnType*>(&kF32);
    return reinterpret_cast<const KilnType*>(&kVec3f);
}

const KilnType* KILN_CALL fake_type_by_name(KilnStr name) {
    const std::string_view sv(name.ptr, name.len);
    for (const auto& t : kTypes)
        if (sv == t.name) return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}
KilnResult KILN_CALL fake_type_info(const KilnType* ty, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(ty);
    out->kind = t->kind;
    out->type_size = t->size;
    out->field_count = t->field_count;
    return KILN_OK;
}
KilnResult KILN_CALL fake_type_field(const KilnType* ty, uint32_t idx, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(ty);
    if (idx >= t->field_count) return KILN_ERR_NOT_FOUND;
    const auto& f = t->fields[idx];
    out->name = {f.name, std::strlen(f.name)};
    out->offset = static_cast<uint32_t>(f.offset);
    out->type = type_for_size(f.size);
    return KILN_OK;
}
KilnTypesApi make_types() {
    KilnTypesApi a{};
    a.header = {sizeof a, KILN_TYPES_VERSION};
    a.type_by_name = &fake_type_by_name;
    a.type_info = &fake_type_info;
    a.type_field = &fake_type_field;
    return a;
}
const KilnTypesApi fake_types = make_types();

const KilnRiderFallApi* svc_fall = nullptr;
bool fake_on_tick = true;
bool fake_in_slice = false;
bool fake_combat_ready = true;
bool fake_combat_arm_ok = true;
bool fake_combat_saw_armed = false;
uint32_t fake_combat_arm_calls = 0;
uint64_t fake_world_session = 7;
uint32_t fake_peer = 42;  // the machine the live input session reports for every slot

struct FakePlayerSlot {
    bool in_game = false;
    uint32_t generation = 0;
    uint32_t handle = 0;
    uint64_t joined_step = 0;
    KilnVec3 pos{10.0, 50.0, 10.0};
    FakeFall fall{};
    FakeVelocity velocity{};
    FakeTargetBonus target_bonus{1, 8, 1, 1, 0.25f};
    bool has_fall = true;
};

FakePlayerSlot fake_slots[32]{};
uint32_t fake_target_bonus_reads = 0;

bool fake_roster_error = false;
bool fake_layout_change = false;
bool KILN_CALL fake_combat_is_ready() { return fake_combat_ready; }
bool KILN_CALL fake_combat_arm() {
    ++fake_combat_arm_calls;
    fake_combat_saw_armed = svc_fall && svc_fall->armed && svc_fall->armed();
    return fake_combat_ready && fake_combat_arm_ok;
}
const KilnRiderFallCombatApi fake_combat{
    {sizeof(KilnRiderFallCombatApi), KILN_RIDER_FALL_VERSION},
    &fake_combat_is_ready,
    &fake_combat_arm,
};

KilnResult KILN_CALL fake_players_get(KilnEntity entity, KilnPlayer* out) {
    if (fake_roster_error) return KILN_ERR_UNAVAILABLE;
    if (!entity || entity >= 32 || !fake_slots[entity].in_game) return KILN_ERR_NOT_FOUND;
    const auto& s = fake_slots[entity];
    out->entity = entity;
    out->slot = entity - 1;
    out->handle = s.handle;
    out->joined_step = s.joined_step;
    out->state = KILN_PLAYER_IN_GAME;
    out->flags = KILN_PLAYER_FROM_RECORDS;
    return KILN_OK;
}
KilnPlayersApi make_players() {
    KilnPlayersApi p{};
    p.header = {sizeof p, KILN_PLAYERS_VERSION};
    p.get = &fake_players_get;
    return p;
}
const KilnPlayersApi fake_players = make_players();

static uint32_t process_side;
KilnResult KILN_CALL fake_build_info(KilnBuildInfo* out) {
    out->side = process_side;
    out->hooks_enabled = 1;
    out->verified = 1;
    return KILN_OK;
}
bool KILN_CALL fake_feature(KilnStr name) {
    const std::string_view sv(name.ptr, name.len);
    return sv == "qualified/world.rider_fall_guard" || sv == "world.lifecycle";
}
bool KILN_CALL fake_on_tick_fn() { return fake_on_tick; }
uint32_t bot_id = 17;
const KilnLabBotApi bots = [] {
    KilnLabBotApi t{};
    t.header = {offsetof(KilnLabBotApi, drive), KILN_LABBOT_VERSION};
    t.status = [](KilnLabBotStatus* out) -> KilnResult { out->available = 1; return KILN_OK; };
    t.list = [](KilnLabBotInfo* rows, uint32_t capacity, uint32_t* count) -> KilnResult {
        assert(capacity);
        *count = 1;
        rows[0].id = bot_id;
        rows[0].entity = 16;
        rows[0].slot = 15;
        rows[0].phase = KILN_LABBOT_IN_GAME;
        rows[0].joined_step = 1;
        rows[0].in_game_step = 2;
        rows[0].player = fake_slots[16].handle;
        rows[0].machine = 42;
        return KILN_OK;
    };
    return t;
}();
const KilnPlayerStateApi state_api = [] {
    KilnPlayerStateApi t{};
    t.header = {offsetof(KilnPlayerStateApi, read_input), KILN_PLAYERSTATE_VERSION};
    t.input_session = [](KilnEntity e, KilnPlayerInputSession* session) -> KilnResult {
        assert(fake_on_tick);
        *session = {fake_world_session, 5, e, fake_slots[e].handle, fake_peer, 0};
        return KILN_OK;
    };
    return t;
}();
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string_view sv(name.ptr, name.len);
    if (sv == KILN_TYPES_SERVICE) return &fake_types;
    if (sv == KILN_RIDER_FALL_COMBAT_SERVICE) return &fake_combat;
    if (sv == KILN_PLAYERS_SERVICE) return &fake_players;
    if (sv == KILN_LABBOT_SERVICE) return &bots;
    if (sv == KILN_PLAYERSTATE_SERVICE) return &state_api;
    return nullptr;
}
KilnResult KILN_CALL fake_register_service(KilnOwner, KilnStr name, const void* table) {
    if (std::string_view(name.ptr, name.len) == KILN_RIDER_FALL_SERVICE)
        svc_fall = static_cast<const KilnRiderFallApi*>(table);
    return KILN_OK;
}

KilnApi make_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.build_info = &fake_build_info;
    a.feature = &fake_feature;
    a.on_tick_thread = &fake_on_tick_fn;
    a.service = &fake_service;
    a.register_service = &fake_register_service;
    return a;
}
const KilnApi fake_api = make_api();

constexpr uint32_t kFallHash = 0x11111111u;
constexpr uint32_t kVelHash = 0x22222222u;
constexpr uint32_t kTargetBonusHash = 0x33333333u;

void reset_slot(uint32_t entity, uint32_t gen, uint32_t handle, uint64_t joined_step) {
    fake_slots[entity] = {};
    fake_slots[entity].in_game = true;
    fake_slots[entity].generation = gen;
    fake_slots[entity].handle = handle;
    fake_slots[entity].joined_step = joined_step;
    fake_slots[entity].pos = {10.0, 50.0, 10.0};
    fake_slots[entity].fall = {1, 1, {}, 75.0f, 25.0f, 0.0f};
    fake_slots[entity].velocity = {3.0f, -29.0f, -4.0f};
    fake_slots[entity].target_bonus = {1, 8, 1, 1, 0.25f};
    fake_slots[entity].has_fall = true;
}

}  // namespace

namespace kw {
const KilnApi* g_api = &fake_api;
KilnOwner g_owner = 7;
Features F{};
std::atomic<uintptr_t> g_world{0};

uint32_t component_hash(std::string_view name) {
    if (name == "keen::ecs::DynamicFallDamage") return kFallHash;
    if (name == "keen::ecs::Velocity") return kVelHash;
    if (name == "keen::ecs::EnemyTargetSelectionBonus") return kTargetBonusHash;
    return 0;
}
bool game_in_slice() { return fake_in_slice; }
uint64_t KILN_CALL game_world_session(uint32_t kind) {
    return kind == KILN_WORLD_SERVER ? fake_world_session : 0;
}
KilnResult KILN_CALL t_entity_open(KilnOwner, uint64_t, uint32_t kind, uint64_t world, KilnEntity entity,
                                   KilnObjectRef* out) {
    if (kind != KILN_WORLD_SERVER || world != fake_world_session || !entity || entity >= 32 ||
        !fake_slots[entity].in_game)
        return KILN_ERR_NOT_FOUND;
    if (fake_layout_change) return KILN_ECS_ERR_STALE;
    out->entity = entity;
    out->generation = fake_slots[entity].generation;
    out->session = world;
    return KILN_OK;
}
const void* component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (!entity || entity >= 32 || !fake_slots[entity].in_game) return nullptr;
    if (hash == kFallHash && fake_slots[entity].has_fall) {
        if (out_size) *out_size = sizeof(FakeFall);
        return &fake_slots[entity].fall;
    }
    if (hash == kVelHash) {
        if (out_size) *out_size = sizeof(FakeVelocity);
        return &fake_slots[entity].velocity;
    }
    if (hash == kTargetBonusHash) {
        ++fake_target_bonus_reads;
        if (out_size) *out_size = sizeof(FakeTargetBonus);
        return &fake_slots[entity].target_bonus;
    }
    return nullptr;
}
bool region_writable(uintptr_t addr, size_t size) { return addr != 0 && size > 0; }
KilnResult position(KilnEntity entity, KilnVec3* out) {
    if (!entity || entity >= 32 || !fake_slots[entity].in_game) return KILN_ERR_NOT_FOUND;
    *out = fake_slots[entity].pos;
    return KILN_OK;
}
}  // namespace kw

static void test_service_lifecycle_handshake_and_no_global_target_bonus() {
    kw::F.entities = true;
    kw::rider_fall::init();
    assert(svc_fall && svc_fall->begin && svc_fall->valid && svc_fall->release && svc_fall->suppress && svc_fall->armed);

    reset_slot(16, 2, 0x10f, 5);
    reset_slot(17, 4, 0x200, 9);
    const uint64_t s16 = kiln::entitystamp::player(0x10f, 5);
    const uint64_t s17 = kiln::entitystamp::player(0x200, 9);

    // Before first Pre (step == 0) or with g_world == 0, admission refuses cleanly.
    KilnHandle h = 0;
    kw::g_world.store(0);
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_ERR_UNAVAILABLE && !h && !svc_fall->armed());

    KilnTickInfo tick{};
    tick.size = sizeof tick;
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = 100;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_ERR_UNAVAILABLE && !h && !svc_fall->armed());

    // Failed lazy tap arm rolls back the reservation, count and armed_world without mutating any component.
    kw::g_world.store(0x40000);
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) != KILN_OK && !h);
    kw::rider_fall::pre(&tick);
    fake_combat_arm_ok = false;
    fake_combat_arm_calls = 0;
    fake_combat_saw_armed = false;
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_ERR_UNAVAILABLE);
    assert(!h && !svc_fall->armed() && fake_combat_arm_calls == 1 && fake_combat_saw_armed);
    assert(fake_slots[16].target_bonus.value == 0.25f && fake_target_bonus_reads == 0);

    // Stale generation and stale session are refused without calling combat->arm().
    fake_combat_arm_ok = true;
    assert(svc_fall->begin(fake_world_session, 16, 3, s16, &h) == KILN_ERR_NOT_FOUND && !h);
    assert(svc_fall->begin(fake_world_session, 16, 2, s16 + 1, &h) == KILN_ERR_NOT_FOUND && !h);
    assert(fake_combat_arm_calls == 1);

    // Successful admission arms combat taps with reservation published, and never touches EnemyTargetSelectionBonus.
    KilnHandle h16 = 0, h17 = 0;
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h16) == KILN_OK && h16 && svc_fall->valid(h16));
    assert(svc_fall->armed() && fake_combat_arm_calls == 2 && fake_combat_saw_armed);
    assert(svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 100));
    assert(!svc_fall->suppress(16, 0x50000, &fake_slots[16].fall.percentage, 100));
    assert(!svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 101));
    assert(!svc_fall->suppress(17, 0x40000, &fake_slots[17].fall.percentage, 100));
    assert(fake_slots[16].target_bonus.value == 0.25f && fake_target_bonus_reads == 0);

    ++fake_slots[16].generation;
    assert(!svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 100));
    --fake_slots[16].generation;
    kw::g_world.store(0x50000);
    assert(!svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 100));
    assert(svc_fall->begin(fake_world_session, 17, 4, s17, &h) != KILN_OK && !h);
    kw::g_world.store(0x40000);

    // An archetype change between the two ECS reads denies the step, but is
    // not evidence that the rider left. A later stable read can arm the hold again.
    fake_layout_change = true;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->armed() && !svc_fall->valid(h16));
    fake_layout_change = false;
    assert(!svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, tick.step));
    kw::rider_fall::pre(&tick);
    assert(svc_fall->valid(h16));

    // Second rider boards concurrently; Pre resets DynamicFallDamage + Velocity only, never EnemyTargetSelectionBonus.
    assert(svc_fall->begin(fake_world_session, 17, 4, s17, &h17) == KILN_OK && h17 && svc_fall->valid(h17));
    tick.step = 101;
    fake_slots[16].pos.y = 62.5;
    kw::rider_fall::pre(&tick);
    assert(fake_slots[16].fall.was_falling == 0 && fake_slots[16].fall.reset_apex == 0);
    assert(fake_slots[16].fall.distance == 0.0f && std::fabs(fake_slots[16].fall.altitude - 62.5f) < 1e-6f);
    assert(fake_slots[16].velocity.x == 0.0f && fake_slots[16].velocity.y == 0.0f && fake_slots[16].velocity.z == 0.0f);
    assert(fake_slots[16].target_bonus.value == 0.25f && fake_slots[17].target_bonus.value == 0.25f &&
           fake_target_bonus_reads == 0);
    const KilnAttachmentKey child{16, 2, fake_world_session, s16};
    assert(kw::rider_fall::current(h16, child, 101) && !kw::rider_fall::current(h16, child, 100));
    assert(!kw::rider_fall::current(h17, child, 101));
    assert(svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 101));
    assert(svc_fall->suppress(17, 0x40000, &fake_slots[17].fall.percentage, 101));

    // Releasing rider 16 immediately allows its next normal fall (suppress == false) while rider 17 stays protected.
    assert(svc_fall->release(h16) == KILN_OK);
    assert(!svc_fall->valid(h16) && !svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 101));
    assert(!kw::rider_fall::current(h16, child, 101));
    assert(svc_fall->armed() && svc_fall->valid(h17) && svc_fall->suppress(17, 0x40000, &fake_slots[17].fall.percentage, 101));
    // Double release is idempotent; a stale handle cannot release a replacement hold on the same entity slot.
    assert(svc_fall->release(h16) == KILN_OK);
    KilnHandle h16_next = 0;
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h16_next) == KILN_OK && h16_next != h16);
    assert(svc_fall->release(h16) == KILN_OK && svc_fall->valid(h16_next));

    // Releasing all holds drops armed() cleanly so the next normal fall on both riders is unsuppressed.
    assert(svc_fall->release(h16_next) == KILN_OK && svc_fall->release(h17) == KILN_OK);
    assert(!svc_fall->armed());
    assert(!svc_fall->suppress(16, 0x40000, &fake_slots[16].fall.percentage, 101));
    assert(!svc_fall->suppress(17, 0x40000, &fake_slots[17].fall.percentage, 101));

    // World pointer change in Pre clears old holds without zeroing step for the new world.
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_OK && svc_fall->armed());
    kw::g_world.store(0x50000);
    ++fake_world_session;
    tick.step = 102;
    kw::rider_fall::pre(&tick);
    assert(!svc_fall->armed() && !svc_fall->valid(h));
    KilnHandle h_new_world = 0;
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h_new_world) == KILN_OK && svc_fall->valid(h_new_world));

    fake_roster_error = true;
    fake_slots[16].velocity.y = -10;
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->armed() && !svc_fall->valid(h_new_world) && fake_slots[16].velocity.y == -10);
    fake_roster_error = false;
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->valid(h_new_world) && fake_slots[16].velocity.y == 0);
    const kw::rider_identity::AdmittedRider bot{bot_id, 0x10f, 42, 5, 1, 2, kw::rider_identity::RiderSource::lab};
    assert(kw::rider_fall::bind_rider(h_new_world, bot));
    assert(!kw::rider_fall::bind_rider(h_new_world, bot));
    fake_on_tick = false;
    assert(svc_fall->suppress(16, 0x50000, &fake_slots[16].fall.percentage, tick.step));
    ++bot_id;
    assert(!svc_fall->suppress(16, 0x50000, &fake_slots[16].fall.percentage, tick.step));
    fake_on_tick = true;
    assert(!svc_fall->valid(h_new_world)); // a replacement loses the old protection even before the next Pre
    fake_slots[16].velocity.y = -20;
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(fake_slots[16].velocity.y == -20 && !svc_fall->valid(h_new_world));
    assert(!kw::rider_fall::current(h_new_world, {16, 2, fake_world_session, s16}, tick.step));
    ++fake_world_session; // world session recycled the pointer
    assert(svc_fall->begin(fake_world_session, 17, 4, s17, &h) != KILN_OK && !h);
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(!svc_fall->armed() && !svc_fall->valid(h_new_world));
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h_new_world) == KILN_OK);
    // stopping() clears holds and resets step until the next world's Pre runs.
    kw::rider_fall::stopping();
    assert(!svc_fall->armed() && !svc_fall->valid(h_new_world));
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_ERR_UNAVAILABLE && !h);
    assert(fake_target_bonus_reads == 0);
    std::puts("PASS rider fall lifecycle, lazy tap handshake rollback, release -> normal fall, and zero hidden target bonus");
}

// A real player's hold (the player source): bound to the game's own record (connection, machine, join step). The fall
// state is reset each Pre and fall damage suppressed on the worker only while the exact player is still that record; a
// machine swap, a reconnect into the same slot or a roster outage withdraws it at once, as for a replaced lab bot.
static void test_player_rider_fall_hold() {
    using kw::rider_identity::AdmittedRider;
    using kw::rider_identity::RiderSource;
    ++fake_world_session;
    kw::g_world.store(0x60000);
    reset_slot(17, 4, 0x250, 5);  // slot 16: 0x250 & 63 == 16
    const uint64_t s17 = kiln::entitystamp::player(0x250, 5);
    KilnTickInfo tick{};
    tick.size = sizeof tick;
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = 500;
    kw::rider_fall::pre(&tick);
    KilnHandle h = 0;
    assert(svc_fall->begin(fake_world_session, 17, 4, s17, &h) == KILN_OK && h && svc_fall->valid(h));
    const AdmittedRider player{0, 0x250, 42, 5, 0, 0, RiderSource::player};
    auto other = player;
    other.peer = 43;
    assert(!kw::rider_fall::bind_rider(h, other));          // another machine
    other = player;
    other.joined = 6;
    assert(!kw::rider_fall::bind_rider(h, other));          // another join
    other = player;
    other.connection = 0x290;
    assert(!kw::rider_fall::bind_rider(h, other));          // another connection
    other = player;
    other.source = RiderSource::lab;
    assert(!kw::rider_fall::bind_rider(h, other));          // the player is not a lab bot
    fake_on_tick = false;
    assert(!kw::rider_fall::bind_rider(h, player));         // tick thread only
    fake_on_tick = true;
    assert(kw::rider_fall::bind_rider(h, player) && !kw::rider_fall::bind_rider(h, player));
    // Worker: the bound handles and the roster snapshot. Tick: the live input session as well.
    fake_on_tick = false;
    assert(svc_fall->suppress(17, 0x60000, &fake_slots[17].fall.percentage, tick.step));
    fake_on_tick = true;
    ++tick.step;
    fake_slots[17].velocity.y = -12;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->valid(h) && fake_slots[17].velocity.y == 0 && fake_slots[17].fall.was_falling == 0);
    // The slot's machine changes under the same record and stamp: the tick refuses at once and Pre stops resetting.
    fake_peer = 43;
    assert(!svc_fall->valid(h));
    fake_slots[17].velocity.y = -12;
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(fake_slots[17].velocity.y == -12 && !kw::rider_fall::current(h, {17, 4, fake_world_session, s17}, tick.step));
    fake_peer = 42;
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(svc_fall->valid(h) && fake_slots[17].velocity.y == 0);
    // A roster outage is not a disconnect: the hold stays but authorizes nothing (no suppression on the worker).
    fake_roster_error = true;
    fake_on_tick = false;
    assert(!svc_fall->suppress(17, 0x60000, &fake_slots[17].fall.percentage, tick.step));
    fake_on_tick = true;
    assert(!svc_fall->valid(h));
    fake_roster_error = false;
    assert(svc_fall->valid(h));
    // A reconnect into the same slot (a new connection generation): the old hold never protects the new session.
    fake_slots[17].handle = 0x290;
    fake_on_tick = false;
    assert(!svc_fall->suppress(17, 0x60000, &fake_slots[17].fall.percentage, tick.step));
    fake_on_tick = true;
    assert(!svc_fall->valid(h));
    ++tick.step;
    kw::rider_fall::pre(&tick);
    assert(!svc_fall->valid(h) && !svc_fall->armed());  // released by the Pre that saw the player gone
    kw::rider_fall::stopping();
    std::puts("PASS player rider fall hold: bound to connection, machine and join; machine swap, outage, reconnect withdraw it");
}

// Getting off (since 0.2.0-dev.33.28): the hold goes over into falling. The fall record is still reset and fall damage suppressed,
// the velocity is zeroed once at that moment and then left to the game, so the rider walks or falls at its speed.
static void test_falling_hold() {
    ++fake_world_session;
    kw::g_world.store(0x70000);
    reset_slot(16, 2, 0x10f, 5);
    const uint64_t s16 = kiln::entitystamp::player(0x10f, 5);
    KilnTickInfo tick{};
    tick.size = sizeof tick;
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = 700;
    kw::rider_fall::pre(&tick);
    KilnHandle h = 0;
    assert(svc_fall->begin(fake_world_session, 16, 2, s16, &h) == KILN_OK && h);
    assert(svc_fall->set_falling);
    auto next = [&](FakeVelocity v) {
        fake_slots[16].velocity = v;
        fake_slots[16].fall = {1, 1, {}, 75.0f, 25.0f, 0.0f};
        ++tick.step;
        kw::rider_fall::pre(&tick);
    };
    auto velocity_is = [&](float x, float y, float z) {
        const auto& v = fake_slots[16].velocity;
        return v.x == x && v.y == y && v.z == z;
    };
    next({3, -9, 4});  // carried: the velocity is held at zero
    assert(velocity_is(0, 0, 0));
    fake_slots[16].velocity = {5, -2, 1};
    assert(svc_fall->set_falling(h, true) && velocity_is(0, 0, 0));  // zeroed once, at the switch
    fake_slots[16].pos.y = 41.0;
    next({1, -20, 0});
    assert(velocity_is(1, -20, 0));  // left to the game
    assert(fake_slots[16].fall.was_falling == 0 && fake_slots[16].fall.distance == 0.0f &&
           std::fabs(fake_slots[16].fall.altitude - 41.0f) < 1e-6f);  // the record is still reset
    assert(svc_fall->valid(h) && svc_fall->suppress(16, 0x70000, &fake_slots[16].fall.percentage, tick.step));
    fake_slots[16].velocity = {2, -5, 0};
    assert(svc_fall->set_falling(h, true) && velocity_is(2, -5, 0));  // asking again zeroes nothing
    next({6, -30, 6});
    assert(velocity_is(6, -30, 6));
    // The same hold taken over by a new ride is carried again.
    assert(svc_fall->set_falling(h, false));
    next({3, 3, 3});
    assert(velocity_is(0, 0, 0));
    // The records can't be read at the switch: the next Pre that reads them zeroes the velocity, once.
    fake_slots[16].has_fall = false;
    fake_slots[16].velocity = {7, -7, 7};
    assert(svc_fall->set_falling(h, true) && velocity_is(7, -7, 7));
    fake_slots[16].has_fall = true;
    next({7, -7, 7});
    assert(velocity_is(0, 0, 0));
    next({8, -8, 8});
    assert(velocity_is(8, -8, 8));
    fake_on_tick = false;
    assert(!svc_fall->set_falling(h, false));  // tick thread only
    fake_on_tick = true;
    assert(svc_fall->release(h) == KILN_OK && !svc_fall->set_falling(h, true));  // a released hold takes no mode
    kw::rider_fall::stopping();
    std::puts("PASS falling hold: record reset, velocity zeroed once and then the game's");
}

int main(int argc, char**) {
    process_side = argc > 1 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
    test_book_fall_holds();
    test_service_lifecycle_handshake_and_no_global_target_bonus();
    test_player_rider_fall_hold();
    test_falling_hold();
    return 0;
}
