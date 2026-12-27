// SPDX-License-Identifier: MIT
#include <cmath>
#include <initializer_list>

#include "attachment_rider.h"
#include "rider_fall_book.h"
#include "rider_fall_internal.h"
#include "services/kiln_caps.h"
#include "world_internal.h"
#include "wraps.h"
#ifdef _WIN32
#include "../../core/src/page_fault.h"
#endif

namespace kw::rider_fall {
static bool same_rider(Key key, rider_identity::AdmittedRider rider);
namespace {
constexpr std::string_view row = "world.rider_fall";
constexpr std::string_view fall_type = "keen::ecs::DynamicFallDamage";
constexpr std::string_view velocity_type = "keen::ecs::Velocity";

struct Fall {
    uint8_t was_falling;
    uint8_t reset_apex;
    uint8_t padding[2];
    float altitude;
    float distance;
    float percentage;
};
struct Velocity { float x, y, z; };

Book book;
std::mutex book_mutex;
std::atomic<uint32_t> armed_count{0};
std::atomic<uintptr_t> armed_world{0};
uintptr_t prepared_world = 0;
uint64_t prepared_session = 0;
const KilnCapsApi* caps = nullptr;
const KilnRiderFallCombatApi* combat = nullptr;
uint32_t fall_hash = 0;
uint32_t velocity_hash = 0;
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
    return true;
}

std::string_view blocked() {
    if (!permitted_build) return "mortal rider fall protection has no qualification for this executable";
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

using rider_identity::Identity;

Identity identity(const Key& key) {
    if (key.world != game_world_session(KILN_WORLD_SERVER)) return Identity::gone;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    const auto result = t_entity_open(g_owner, g_owner, KILN_WORLD_SERVER, key.world, key.entity, &ref);
    if (entity_replaced(result, ref, key.generation)) return Identity::gone;
    if (result != KILN_OK) return Identity::unavailable;
    return rider_identity::player(g_api, key.entity, key.session);
}

struct Sample {
    Fall* fall;
    Velocity* velocity;
    float altitude;
};

Sample sample(const Key& key) {
    if (prepared_world != g_world.load(std::memory_order_acquire) || prepared_session != key.world) return {};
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

bool zero(const Sample& state) {
#ifdef _WIN32
    __try {
#endif
        *state.velocity = {}; return true;
#ifdef _WIN32
    } __except (kiln::pages::memory_fault(GetExceptionInformation())) { return false; }
#endif
}

// still: the rider is carried (or just got off), so its velocity goes too. A falling rider keeps it.
bool reset(const Sample& state, bool still) {
#ifdef _WIN32
    __try {
#endif
        state.fall->was_falling = 0;
        state.fall->reset_apex = 0;
        state.fall->altitude = state.altitude;
        state.fall->distance = 0;
        if (still) *state.velocity = {};
        return true;
#ifdef _WIN32
    } __except (kiln::pages::memory_fault(GetExceptionInformation())) { return false; }
#endif
}

KilnResult KILN_CALL begin(uint64_t world, KilnEntity child, uint32_t gen, uint64_t session, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto world_ptr = g_world.load(std::memory_order_acquire);
    if (!blocked().empty() || !step || !world_ptr) return KILN_ERR_UNAVAILABLE;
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
        armed_world.store(world_ptr, std::memory_order_release);
        armed_count.fetch_add(1, std::memory_order_release);
    }
    // Combat Pre may already have run. Publish interest before requesting taps, outside the worker's lock.
    if (!combat->arm() || world_ptr != g_world.load(std::memory_order_acquire) || identity(key) != Identity::same) {
        std::lock_guard lock(book_mutex);
        if (book.release(token) && armed_count.fetch_sub(1, std::memory_order_acq_rel) == 1)
            armed_world.store(0, std::memory_order_release);
        return KILN_ERR_UNAVAILABLE;
    }
    *out = token;
    return KILN_OK;
}

bool KILN_CALL valid(KilnHandle handle) {
    if (!handle || !on_tick()) return false;
    const auto world_ptr = g_world.load(std::memory_order_acquire);
    std::lock_guard lock(book_mutex);
    const auto& hold = book.at(static_cast<uint32_t>(handle & MaxPlayer));
    return hold.handle == handle && hold.fall_record && hold.step == step && world_ptr &&
           world_ptr == armed_world.load(std::memory_order_acquire) && blocked().empty() &&
           identity(hold.key) == Identity::same && (!hold.rider.bound() || same_rider(hold.key, hold.rider));
}

KilnResult KILN_CALL release(KilnHandle handle) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(book_mutex);
    if (book.release(handle) && armed_count.fetch_sub(1, std::memory_order_acq_rel) == 1)
        armed_world.store(0, std::memory_order_release);
    return KILN_OK;
}

bool KILN_CALL armed() { return armed_count.load(std::memory_order_acquire) != 0; }

bool KILN_CALL suppress(KilnEntity entity, uintptr_t world, const float* record, uint64_t current_step) {
    if (!world || world != armed_world.load(std::memory_order_acquire) || !armed() ||
        world != g_world.load(std::memory_order_acquire) || !entity || entity > MaxPlayer) return false;
    Hold hold{};
    {
        std::lock_guard lock(book_mutex);
        hold = book.at(entity);
        if (!book.matches(entity, hold.key.world, hold.key.session, record, current_step)) return false;
    }
    // Read the two any-thread snapshots outside the book lock, then recheck for release or replacement.
    // The bound rider is checked by its own source: the bot roster (lab) or the player roster (player).
    const auto& key = hold.key;
    auto rider = hold.rider;
    if (identity(key) != Identity::same || (rider.bound() &&
        !attachments::admitted_rider({entity, key.generation, key.world, key.session}, {},
            attachments::lab_bots(g_api), attachments::rider_players(g_api), nullptr, &rider, true))) return false;
    std::lock_guard lock(book_mutex);
    return book.at(entity).handle == hold.handle && book.at(entity).rider == hold.rider &&
           book.matches(entity, key.world, key.session, record, current_step) &&
           armed_world.load(std::memory_order_acquire) == world && g_world.load(std::memory_order_acquire) == world;
}

bool KILN_CALL set_falling(KilnHandle handle, bool falling) {
    if (!handle || !on_tick()) return false;
    std::lock_guard lock(book_mutex);
    const auto* hold = book.find(handle);
    if (!hold) return false;
    if (hold->falling == falling) return true;
    bool once = false;
    if (falling) {
        // The velocity it was carried with goes now, in the step the rider got off; later steps leave it alone.
        const auto state = identity(hold->key) == Identity::same ? sample(hold->key) : Sample{};
        once = !(state.velocity && zero(state));
    }
    return book.set_mode(handle, falling, once);
}

const KilnRiderFallApi api{{sizeof(KilnRiderFallApi), KILN_RIDER_FALL_VERSION},
                           &begin, &valid, &release, &suppress, &armed, &set_falling};
}

// Tick thread: the bound rider is still exactly the one admitted, by its own source.
static bool same_rider(Key key, rider_identity::AdmittedRider rider) {
    return rider.complete() && attachments::admitted_rider({key.entity, key.generation, key.world, key.session}, {},
        attachments::lab_bots(g_api), attachments::rider_players(g_api), attachments::rider_player_state(g_api), &rider);
}

bool bind_rider(KilnHandle protection, const rider_identity::AdmittedRider& rider) {
    if (!on_tick() || !rider.complete()) return false;
    std::lock_guard lock(book_mutex);
    const auto* hold = book.find(protection);
    return hold && same_rider(hold->key, rider) && book.bind(protection, rider);
}

bool current(KilnHandle protection, const KilnAttachmentKey& rider, uint64_t current_step) {
    const auto world = armed_world.load(std::memory_order_acquire);
    return world && world == g_world.load(std::memory_order_acquire) &&
           book.current(protection, {rider.world, rider.entity, rider.generation, rider.player_session}, current_step);
}

bool ready() { return on_tick() && step && g_world.load(std::memory_order_acquire) && blocked().empty(); }

void init() {
    static_assert(kiln::entitystamp::kMaxPlayerId == MaxPlayer);
    caps = service<KilnCapsApi>(KILN_CAPS_SERVICE, 1);
    KilnBuildInfo build{};
    build.size = sizeof build;
    permitted_build = g_api->build_info(&build) == KILN_OK && build.verified && build.hooks_enabled &&
                      g_api->feature(kstr("qualified/world.rider_fall_guard"));
    if (g_api->register_service(g_owner, kstr(KILN_RIDER_FALL_SERVICE), &api) != KILN_OK)
        permitted_build = false;
}

void pre(const KilnTickInfo* tick) {
    if (!tick || tick->world_kind != KILN_WORLD_SERVER) return;
    prepared_world = g_world.load(std::memory_order_acquire);
    prepared_session = game_world_session(KILN_WORLD_SERVER);
    step = prepared_world && prepared_session ? tick->step : 0;
    const auto why = blocked();
    report(why);
    if (!armed()) return;
    if (!prepared_world || prepared_world != armed_world.load(std::memory_order_acquire)) {
        std::lock_guard lock(book_mutex);
        book.clear();
        armed_count.store(0, std::memory_order_release);
        armed_world.store(0, std::memory_order_release);
        return;
    }
    std::lock_guard lock(book_mutex);
    for (uint32_t child = 1; child <= MaxPlayer; ++child) {
        const auto hold = book.at(child);
        if (!hold.handle) continue;
        const auto same = identity(hold.key);
        if (same == Identity::gone) {
            if (book.release(hold.handle) && armed_count.fetch_sub(1, std::memory_order_acq_rel) == 1)
                armed_world.store(0, std::memory_order_release);
            continue;
        }
        // Synthetic identity can change while the ECS entity and roster stamp still compare equal; a player's
        // machine can too. Only the exact admitted rider keeps its fall state reset.
        const bool same_admitted = !hold.rider.bound() || same_rider(hold.key, hold.rider);
        const auto state = step && why.empty() && same == Identity::same && same_admitted ? sample(hold.key) : Sample{};
        const bool applied =
            state.fall && identity(hold.key) == Identity::same && reset(state, !hold.falling || hold.zero_once);
        if (applied && hold.zero_once) book.set_mode(hold.handle, hold.falling, false);
        book.arm(hold.handle, hold.key, applied ? &state.fall->percentage : nullptr, step);
    }
}

void stopping() {
    std::lock_guard lock(book_mutex);
    book.clear();
    armed_count.store(0, std::memory_order_release);
    armed_world.store(0, std::memory_order_release);
    step = 0;
    prepared_world = prepared_session = 0;
}

}  // namespace kw::rider_fall
