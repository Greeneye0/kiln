// SPDX-License-Identifier: MIT
#include <cmath>
#include <cstddef>
#include <initializer_list>

#include "../../core/src/entity_stamp.h"
#include "rider_fall_book.h"
#include "rider_fall_internal.h"
#include "services/kiln_caps.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw::rider_fall {
namespace {
constexpr std::string_view row = "world.rider_fall";
constexpr std::string_view fall_type = "keen::ecs::DynamicFallDamage";
constexpr std::string_view velocity_type = "keen::ecs::Velocity";
constexpr std::string_view attr_component_type = "keen::ecs::AttributeComponent";
constexpr std::string_view attr_flags_type = "keen::ecs::AttributeFlags";
constexpr std::string_view float_attr_type = "keen::ecs::FloatAttribute";
constexpr std::string_view target_bonus_type = "keen::ecs::EnemyTargetSelectionBonus";

struct Fall {
    uint8_t was_falling;
    uint8_t reset_apex;
    uint8_t padding[2];
    float altitude;
    float distance;
    float percentage;
};
struct Velocity { float x, y, z; };
struct TargetBonus {
    uint32_t root_id;
    uint16_t storage_offset;
    uint8_t flags;
    uint8_t storage_count;
    float value;
};
static_assert(sizeof(TargetBonus) == 12 && alignof(TargetBonus) == 4 &&
              offsetof(TargetBonus, root_id) == 0 &&
              offsetof(TargetBonus, storage_offset) == 4 &&
              offsetof(TargetBonus, flags) == 6 &&
              offsetof(TargetBonus, storage_count) == 7 &&
              offsetof(TargetBonus, value) == 8);

Book book;
std::mutex book_mutex;
std::atomic<uint32_t> armed_count{0};
std::atomic<uintptr_t> armed_world{0};
kiln::entitystamp::Source players;
const KilnCapsApi* caps = nullptr;
const KilnRiderFallCombatApi* combat = nullptr;
uint32_t fall_hash = 0;
uint32_t velocity_hash = 0;
uint32_t target_bonus_hash = 0;
uint8_t target_bonus_init_mask = 0;
bool permitted_build = false;
uint64_t step = 0;
std::string_view reported = "not reported";

template <class T>
const T* service(std::string_view name, uint32_t version) {
    const auto* t = static_cast<const T*>(g_api->service(kstr(name), version));
    return t && t->header.size >= sizeof(T) && t->header.version == version ? t : nullptr;
}

struct Field { std::string_view name; size_t offset; size_t size; };
bool layout_matches(const KilnTypesApi* types, std::string_view name, size_t width, std::initializer_list<Field> needed) {
    const auto* type = types->type_by_name(kstr(name));
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (!type || types->type_info(type, &info) != KILN_OK || info.type_size != width) return false;
    for (auto expected : needed) {
        bool found = false;
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField field{};
            if (types->type_field(type, i, &field) != KILN_OK || sv(field.name) != expected.name) continue;
            KilnTypeInfo leaf{};
            leaf.size = sizeof leaf;
            found = field.offset == expected.offset && field.type &&
                types->type_info(field.type, &leaf) == KILN_OK && leaf.type_size == expected.size;
            break;
        }
        if (!found) return false;
    }
    return true;
}

bool base_is(const KilnTypesApi* types, std::string_view derived, std::string_view expected_base) {
    const auto* type = types->type_by_name(kstr(derived));
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (!type || types->type_info(type, &info) != KILN_OK || !info.inner) return false;
    KilnTypeInfo base{};
    base.size = sizeof base;
    return types->type_info(info.inner, &base) == KILN_OK && sv(base.qualified_name) == expected_base;
}

uint8_t enum_bit_mask(const KilnTypesApi* types, std::string_view enum_name, std::string_view value_name) {
    if (!types->type_enum) return 0;
    const auto* type = types->type_by_name(kstr(enum_name));
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (!type || types->type_info(type, &info) != KILN_OK) return 0;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr name{};
        int64_t val = -1;
        if (types->type_enum(type, i, &name, &val) != KILN_OK) continue;
        if (sv(name) == value_name) return val >= 0 && val < 8 ? static_cast<uint8_t>(1u << val) : 0;
    }
    return 0;
}

bool resolve_layouts() {
    const auto* types = service<KilnTypesApi>(KILN_TYPES_SERVICE, KILN_TYPES_VERSION);
    if (!types || !types->type_by_name || !types->type_info || !types->type_field) return false;
    if (!layout_matches(types, fall_type, sizeof(Fall), {
            {"wasFalling", offsetof(Fall, was_falling), 1},
            {"resetFallAltitudeOnApex", offsetof(Fall, reset_apex), 1},
            {"fallStartAltitude", offsetof(Fall, altitude), sizeof(float)},
            {"detectedFallDistance", offsetof(Fall, distance), sizeof(float)},
            {"detectedFallDamagePercentage", offsetof(Fall, percentage), sizeof(float)}}) ||
        !layout_matches(types, velocity_type, sizeof(Velocity), {{"velocity", 0, sizeof(Velocity)}})) return false;
    fall_hash = component_hash(fall_type);
    velocity_hash = component_hash(velocity_type);
    // Best-effort: target bonus redirection never blocks rider fall protection.
    const uint8_t init_mask = enum_bit_mask(types, attr_flags_type, "Initialized");
    if (init_mask &&
        layout_matches(types, attr_component_type, offsetof(TargetBonus, value), {
            {"rootId", offsetof(TargetBonus, root_id), sizeof(uint32_t)},
            {"storageOffset", offsetof(TargetBonus, storage_offset), sizeof(uint16_t)},
            {"flags", offsetof(TargetBonus, flags), sizeof(uint8_t)},
            {"storageCount", offsetof(TargetBonus, storage_count), sizeof(uint8_t)}}) &&
        base_is(types, target_bonus_type, float_attr_type) &&
        base_is(types, float_attr_type, attr_component_type) &&
        layout_matches(types, target_bonus_type, sizeof(TargetBonus),
                       {{"dataStorage", offsetof(TargetBonus, value), sizeof(float)}})) {
        target_bonus_init_mask = init_mask;
        target_bonus_hash = component_hash(target_bonus_type);
    }
    return true;
}

std::string_view blocked() {
    if (!permitted_build) return "mortal rider fall protection has no dedicated-server qualification for this executable";
    if (!g_api->feature(kstr("world.lifecycle")) || !F.entities)
        return "server-world identity and component reads are unavailable";
    if (!fall_hash && !resolve_layouts()) return "fall-state or velocity layout did not match";
    if (!combat) combat = service<KilnRiderFallCombatApi>(KILN_RIDER_FALL_COMBAT_SERVICE, KILN_RIDER_FALL_VERSION);
    if (!combat || !combat->ready || !combat->arm || !combat->ready()) return "fall-damage infliction backstop is unavailable";
    return {};
}

void report(std::string_view why) {
    if (!caps || !caps->report || reported == why) return;
    reported = why;
    caps->report(g_owner, kstr(row), why.empty() ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 why.empty() ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, kstr(why));
}

bool on_tick() { return g_api->on_tick_thread() && !game_in_slice(); }

enum class Identity { same, gone, unavailable };

Identity identity(const Key& key) {
    if (key.world != game_world_session(KILN_WORLD_SERVER)) return Identity::gone;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    const auto result = t_entity_open(g_owner, g_owner, KILN_WORLD_SERVER, key.world, key.entity, &ref);
    if (result == KILN_ERR_NOT_FOUND || result == KILN_ECS_ERR_STALE ||
        (result == KILN_OK && ref.generation != key.generation)) return Identity::gone;
    if (result != KILN_OK) return Identity::unavailable;
    uint64_t stamp = 0;
    return players.now(key.entity, kiln::entitystamp::kPlayers, &stamp) && stamp == key.session
        ? Identity::same : Identity::gone;
}

struct Sample {
    Fall* fall;
    Velocity* velocity;
    float altitude;
};

Sample sample(const Key& key) {
    uint32_t n = 0;
    const void* fall = component(key.entity, fall_hash, &n);
    if (!fall || n != sizeof(Fall) || !region_writable(reinterpret_cast<uintptr_t>(fall), n)) return {};
    const void* velocity = component(key.entity, velocity_hash, &n);
    if (!velocity || n != sizeof(Velocity) || !region_writable(reinterpret_cast<uintptr_t>(velocity), n)) return {};
    KilnVec3 location{};
    const auto y = position(key.entity, &location) == KILN_OK ? static_cast<float>(location.y) : NAN;
    if (!std::isfinite(y)) return {};
    return {static_cast<Fall*>(const_cast<void*>(fall)), static_cast<Velocity*>(const_cast<void*>(velocity)), y};
}

bool reset(const Sample& state) {
    __try {
        state.fall->was_falling = 0;
        state.fall->reset_apex = 0;
        state.fall->altitude = state.altitude;
        state.fall->distance = 0;
        *state.velocity = {};
        return true;
    } __except (1) {
        return false;
    }
}

TargetBonus* sample_target_bonus(const Key& key) {
    if (!target_bonus_hash || !target_bonus_init_mask || !F.entities) return nullptr;
    uint32_t n = 0;
    const void* comp = component(key.entity, target_bonus_hash, &n);
    const auto addr = reinterpret_cast<uintptr_t>(comp);
    if (!comp || n != sizeof(TargetBonus) || (addr & (alignof(TargetBonus) - 1)) != 0 ||
        !region_writable(addr, n))
        return nullptr;
    return static_cast<TargetBonus*>(const_cast<void*>(comp));
}

bool target_bonus_ready(const TargetBonus* bonus) {
    return (bonus->flags & target_bonus_init_mask) != 0 &&
           bonus->storage_offset == offsetof(TargetBonus, value) &&
           bonus->storage_count >= 1;
}

bool read_target_bonus(const TargetBonus* bonus, float* out) {
    if (!bonus || !out || !target_bonus_init_mask) return false;
    __try {
        if (!target_bonus_ready(bonus)) return false;
        *out = bonus->value;
        return true;
    } __except (1) {
        return false;
    }
}

bool write_target_bonus(TargetBonus* bonus, float value) {
    if (!bonus || !target_bonus_init_mask) return false;
    __try {
        if (!target_bonus_ready(bonus)) return false;
        bonus->value = value;
        return true;
    } __except (1) {
        return false;
    }
}

void maintain_target_bonus(Hold hold) {
    if (hold.target_bonus.active) return;
    TargetBonus* bonus = sample_target_bonus(hold.key);
    float current = 0.0f;
    if (!read_target_bonus(bonus, &current)) return;
    TargetBonusState next = hold.target_bonus;
    float desired = 0.0f;
    if (!next.apply(current, desired)) return;
    if (write_target_bonus(bonus, desired)) book.set_target_bonus(hold.handle, hold.key, next);
}

void restore_target_bonus(Hold hold) {
    if (!hold.target_bonus.active) return;
    TargetBonus* bonus = sample_target_bonus(hold.key);
    float current = 0.0f;
    if (!read_target_bonus(bonus, &current)) return;
    TargetBonusState next = hold.target_bonus;
    float restored = 0.0f;
    if (next.restore(current, restored)) write_target_bonus(bonus, restored);
}

KilnResult KILN_CALL begin(uint64_t world, KilnEntity child, uint32_t gen, uint64_t session, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!blocked().empty() || !step) return KILN_ERR_UNAVAILABLE;
    const Key key{world, child, gen, session};
    if (!child || child > MaxPlayer || !session || identity(key) != Identity::same) return KILN_ERR_NOT_FOUND;
    const auto state = sample(key);
    if (!state.fall) return KILN_ERR_UNAVAILABLE;
    KilnHandle token;
    {
        std::lock_guard lock(book_mutex);
        token = book.begin(key);
        if (!token) return KILN_ECS_ERR_CONFLICT;
        book.arm(token, key, &state.fall->percentage, step);
        armed_world.store(g_world.load(std::memory_order_acquire), std::memory_order_release);
        armed_count.fetch_add(1, std::memory_order_release);
    }
    // Combat Pre may already have run. Publish interest before requesting taps, outside the worker's lock.
    if (!combat->arm()) {
        std::lock_guard lock(book_mutex);
        if (book.release(token)) armed_count.fetch_sub(1, std::memory_order_release);
        return KILN_ERR_UNAVAILABLE;
    }
    {
        std::lock_guard lock(book_mutex);
        if (const auto* hold = book.find(token)) maintain_target_bonus(*hold);
    }
    *out = token;
    return KILN_OK;
}

bool KILN_CALL valid(KilnHandle handle) {
    if (!handle || !on_tick()) return false;
    std::lock_guard lock(book_mutex);
    const auto& hold = book.at(static_cast<uint32_t>(handle & MaxPlayer));
    return hold.handle == handle && hold.fall_record && hold.step == step && blocked().empty() &&
           identity(hold.key) == Identity::same;
}

KilnResult KILN_CALL release(KilnHandle handle) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(book_mutex);
    if (const auto* hold = book.find(handle)) {
        const auto world = g_world.load(std::memory_order_acquire);
        if (hold->target_bonus.active && world && world == armed_world.load(std::memory_order_acquire) &&
            identity(hold->key) == Identity::same)
            restore_target_bonus(*hold);
    }
    if (book.release(handle)) armed_count.fetch_sub(1, std::memory_order_release);
    return KILN_OK;
}

bool KILN_CALL armed() { return armed_count.load(std::memory_order_acquire) != 0; }

bool KILN_CALL suppress(KilnEntity entity, uintptr_t world, const float* record, uint64_t current_step) {
    if (!world || world != armed_world.load(std::memory_order_acquire) || !armed()) return false;
    uint64_t stamp = 0;
    if (!players.now(entity, kiln::entitystamp::kPlayers, &stamp)) return false;
    const auto session = game_world_session(KILN_WORLD_SERVER);
    std::lock_guard lock(book_mutex);
    return book.matches(entity, session, stamp, record, current_step);
}

const KilnRiderFallApi api{{sizeof(KilnRiderFallApi), KILN_RIDER_FALL_VERSION},
                           &begin, &valid, &release, &suppress, &armed};
}

void init() {
    static_assert(kiln::entitystamp::kMaxPlayerId == MaxPlayer);
    players.init(g_api);
    caps = service<KilnCapsApi>(KILN_CAPS_SERVICE, 1);
    KilnBuildInfo build{};
    build.size = sizeof build;
    permitted_build = g_api->build_info(&build) == KILN_OK && build.side == KILN_SIDE_SERVER &&
                      g_api->feature(kstr("qualified/world.rider_fall_guard"));
    if (g_api->register_service(g_owner, kstr(KILN_RIDER_FALL_SERVICE), &api) != KILN_OK)
        permitted_build = false;
}

void pre(const KilnTickInfo* tick) {
    step = tick->step;
    const auto why = blocked();
    report(why);
    if (!armed()) return;
    const auto world = g_world.load(std::memory_order_acquire);
    if (world != armed_world.load(std::memory_order_acquire)) {
        stopping();
        return;
    }
    std::lock_guard lock(book_mutex);
    for (uint32_t child = 1; child <= MaxPlayer; ++child) {
        const auto hold = book.at(child);
        if (!hold.handle) continue;
        const auto same = identity(hold.key);
        if (same == Identity::gone) {
            book.release(hold.handle);
            armed_count.fetch_sub(1, std::memory_order_release);
            continue;
        }
        const auto state = why.empty() && same == Identity::same ? sample(hold.key) : Sample{};
        const bool applied = state.fall && reset(state);
        book.arm(hold.handle, hold.key, applied ? &state.fall->percentage : nullptr, step);
        if (why.empty() && same == Identity::same) maintain_target_bonus(hold);
    }
}

void stopping() {
    std::lock_guard lock(book_mutex);
    const auto world = g_world.load(std::memory_order_acquire);
    if (armed_count.load(std::memory_order_acquire) != 0 && on_tick() &&
        world && world == armed_world.load(std::memory_order_acquire)) {
        // world.cpp advances game_world_session() and invalidates lifetime::ledger() before
        // calling rider_fall::stopping(), so identity() cannot match here; verify the player
        // session stamp directly against this still-intact world before WorldDestroy runs.
        for (uint32_t child = 1; child <= MaxPlayer; ++child) {
            const auto hold = book.at(child);
            if (!hold.handle || !hold.target_bonus.active) continue;
            uint64_t stamp = 0;
            if (players.now(hold.key.entity, kiln::entitystamp::kPlayers, &stamp) &&
                stamp == hold.key.session)
                restore_target_bonus(hold);
        }
    }
    book.clear();
    armed_count.store(0, std::memory_order_release);
    armed_world.store(0, std::memory_order_release);
    step = 0;
}

}  // namespace kw::rider_fall
